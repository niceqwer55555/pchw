using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

// HUAWEI VR Glass 三模式一键启动器（命令行）
//   --mode 3dof ：NOLO huaweicv1pro 头显 + CF20 手柄 + SteamVR（默认）
//   --mode 6dof ：华为官方 huaweiVR 驱动（SLAM 空间定位 + 原生左右手柄）+ SteamVR
//   --mode cast ：HwVRDesktop 桌面镜像直出眼镜屏，不启动 SteamVR、禁用全部驱动
// SteamVR 加载项（driver_huaweicv1pro / driver_cf20vive / driver_huaweiVR）随 --mode 自动切换。
internal static class Program
{
    const string GlassMonitorTag = "HWV0003";
    const string GlassHidId = "HID\\VID_12D1&PID_1092";
    const int TargetWidth = 3200;
    const int TargetHeight = 1600;
    const int TargetHz = 90;
    const int TargetX = 0;
    const int TargetY = -1600;

    // 运行模块
    const int MODE_3DOF = 0, MODE_6DOF = 1, MODE_CAST = 2;

    // NOLO HOME 根目录：优先读配置的 Nolo 字段，再探测常见位置。
    // 绿色版常放在启动器同目录或 F:\PY\1\NOLO HOME，不能写死 Program Files。
    static string NoloRoot = @"C:\Program Files (x86)\NOLO HOME";

    static string FindNoloRoot()
    {
        try
        {
            string cfg = Path.Combine(ExeDir, "VrGlassLauncher.config.json");
            if (File.Exists(cfg))
            {
                var ser = new JavaScriptSerializer();
                var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                object v;
                if (d != null && d.TryGetValue("Nolo", out v))
                {
                    string p = v as string;
                    if (!string.IsNullOrEmpty(p) && File.Exists(Path.Combine(p.TrimEnd('\\'), "NOLO_HOME.exe")))
                        return p.TrimEnd('\\');
                }
            }
        }
        catch { }
        var cands = new List<string> {
            Path.Combine(ExeDir, "NOLO HOME"),
            Path.Combine(ExeDir, "nolo"),
            @"C:\Program Files (x86)\NOLO HOME",
            @"C:\Program Files\NOLO HOME",
            @"D:\Program Files (x86)\NOLO HOME",
            @"F:\PY\1\NOLO HOME"
        };
        foreach (string c in cands)
            if (File.Exists(Path.Combine(c, "NOLO_HOME.exe"))) return c;
        return @"C:\Program Files (x86)\NOLO HOME";
    }

    // SteamVR 加载项（各组名与 driver.vrdrivermanifest 的 name 对应）
    static readonly string[] ManagedAddons = { "driver_huaweicv1pro", "driver_cf20vive", "driver_huaweiVR" };

    static bool _admin;
    static int _errors;
    static string _glassDevice;
    // --steamvr-dir 指定的 SteamVR 目录（6DoF 自定义版本用）；为空则自动探测
    static string _steamVrDir = "";

    // huaweicv1pro 驱动 Init 必读的 NOLO/ALVR 命名共享内存：名字必须一致。
    const string NoloSharedMemoryName = "ALVR_DRIVER_FILEMAPPING_0B124897-7730-4B84-AA32-088E9B92851F";
    const int NoloMapSize = 4096;
    static MemoryMappedFile _noloMap;

    // 启动器/驱动所在目录（随包分发时 driver\ 在 exe 同目录）
    static string ExeDir
    {
        get
        {
            try
            {
                string d = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                return string.IsNullOrEmpty(d) ? AppDomain.CurrentDomain.BaseDirectory : d;
            }
            catch { return AppDomain.CurrentDomain.BaseDirectory; }
        }
    }

    static string DriverDir3Dof
    {
        get
        {
            string local = Path.Combine(ExeDir, @"driver\huaweicv1pro");
            if (Directory.Exists(local)) return local;
            return Path.Combine(NoloRoot, @"NoloAllDrivers\huaweicv1pro");
        }
    }

    static string DriverDir6Dof
    {
        get
        {
            // 与注册表 Path 拼出的 <Path>\steamVRDriver\huaweiVR\bin\win64\ 一致；
            // 老版本只有 driver\huaweiVR 时回退到它。
            string p = Path.Combine(ExeDir, @"steamVRDriver\huaweiVR");
            if (Directory.Exists(p)) return p;
            p = Path.Combine(ExeDir, @"driver\huaweiVR");
            return Directory.Exists(p) ? p : null;
        }
    }

    // 6DoF 关键：driver_huaweiVR.dll 从注册表读安装根路径，再拼
    // <Path>\steamVRDriver\huaweiVR\bin\win64\ 找 VR6DOF.dll 和 data\map\Map_*.bin。
    const string HwPcvrRegKey = @"SOFTWARE\HuaweiPCVRAssistant";

    static string ReadHwInstallPath()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(HwPcvrRegKey))
                if (k != null) return k.GetValue("Path", "") as string ?? "";
        }
        catch { }
        return "";
    }

    static void WriteHwInstallPath(string packRoot, string steamVrDir)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(HwPcvrRegKey))
            {
                k.SetValue("Path", packRoot, RegistryValueKind.String);
                if (!string.IsNullOrEmpty(steamVrDir))
                    k.SetValue("SteamVRInstalledPath", steamVrDir, RegistryValueKind.String);
            }
            Console.WriteLine("    [6DoF] 驱动根路径已写入注册表: " + packRoot);
        }
        catch (Exception e) { Console.WriteLine("    [6DoF] 写注册表失败: " + e.Message); }
    }

    static string FindHwAssistant()
    {
        try
        {
            string cfg = Path.Combine(ExeDir, "VrGlassLauncher.config.json");
            if (File.Exists(cfg))
            {
                var ser = new JavaScriptSerializer();
                var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                object v;
                if (d != null && d.TryGetValue("Assistant", out v))
                {
                    string p = v as string;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
            }
        }
        catch { }
        string[] cands = {
            @"D:\Program Files (x86)\HwPCVR Assistant\HwPCVRAssistant.exe",
            @"C:\Program Files\HwPCVR Assistant\HwPCVRAssistant.exe",
            @"C:\Program Files (x86)\HwPCVR Assistant\HwPCVRAssistant.exe"
        };
        foreach (string c in cands) if (File.Exists(c)) return c;
        return "";
    }

    static bool StartHwAssistant(string packRoot, string steamVrDir)
    {
        string asst = FindHwAssistant();
        if (asst.Length == 0)
        {
            Console.WriteLine("    未找到 PCVR 助手（6DoF 追踪需要）；驱动仍会启动，但头显可能无法定位");
            return false;
        }
        try
        {
            if (Process.GetProcessesByName("HwPCVRAssistant").Length > 0)
                Console.WriteLine("    PCVR 助手已在运行，复用");
            else
            {
                Process.Start(new ProcessStartInfo(asst)
                {
                    WorkingDirectory = Path.GetDirectoryName(asst),
                    UseShellExecute = true
                });
                Console.WriteLine("    已启动 PCVR 助手（6DoF 追踪）: " + asst);
                System.Threading.Thread.Sleep(2000);
            }
            // 助手启动会改写注册表 Path，这里写回驱动包根路径
            WriteHwInstallPath(packRoot, steamVrDir);
            return true;
        }
        catch (Exception e) { Console.WriteLine("    启动 PCVR 助手失败: " + e.Message); return false; }
    }

    static string DriverDirForMode(int mode)
    {
        if (mode == MODE_6DOF) return DriverDir6Dof;
        if (mode == MODE_CAST) return null;
        return DriverDir3Dof;
    }

    static string CastExePath
    {
        get
        {
            // 打包版与启动器同目录；源码版在 desktop-mode\ 子目录。
            string[] cands = {
                Path.Combine(ExeDir, "HwVRDesktop.exe"),
                Path.Combine(ExeDir, @"desktop-mode\HwVRDesktop.exe"),
                Path.Combine(Environment.CurrentDirectory, "HwVRDesktop.exe"),
                Path.Combine(Environment.CurrentDirectory, @"desktop-mode\HwVRDesktop.exe")
            };
            foreach (string p in cands) if (File.Exists(p)) return p;
            return null;
        }
    }

    static string ModeName(int mode)
    {
        return mode == MODE_6DOF ? "6DoF" : (mode == MODE_CAST ? "投屏" : "3DoF");
    }

    static int Main(string[] argv)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var opt = new Options(argv);
        if (opt.Help) { PrintUsage(); return 0; }
        if (opt.HoldNolo) { HoldNoloMapping(); return 0; }

        // 6DoF 自定义 SteamVR 目录：仅该选项生效时用于驱动登记 / 加载项 / 启动
        _steamVrDir = string.IsNullOrEmpty(opt.SteamVrDir) ? "" : opt.SteamVrDir.TrimEnd('\\');
        if (_steamVrDir.Length > 0) Console.WriteLine("SteamVR 目录(自定义): " + _steamVrDir);

        NoloRoot = FindNoloRoot();
        _admin = IsAdmin();
        Console.WriteLine("=== HUAWEI VR Glass 一键启动（" + ModeName(opt.Mode) + " 模式）===");
        Console.WriteLine("管理员权限: " + (_admin ? "是" : "否"));

        if (opt.Check)
        {
            CheckHardware(opt.Mode);
            CheckDrivers(opt.Mode);
            return _errors == 0 ? 0 : 1;
        }

        if (!_admin && !opt.NoElevate)
        {
            Console.WriteLine("需要管理员权限，正在提升……");
            Elevate(argv);
            return 0;
        }

        // 与参考版 VrGlassLite 的 [0/6] 对齐：先清残留进程与强制安全模式的崩溃标记。
        // 不清这一步，SteamVR 会把刚写好的驱动再次标记 blocked_by_safe_mode。
        if (!opt.DryRun)
        {
            Console.WriteLine("[0] 清理 SteamVR 残留进程与崩溃标记");
            StopSteamVrProcesses();
            ClearCrashTimestamp();
        }

        bool glassOk = CheckHardware(opt.Mode);
        EnsureNvidiaWhitelist(opt.DryRun);

        if (glassOk && !opt.NoDisplay)
            ApplyDisplayMode(opt.DryRun, opt.Move);

        // ===== 投屏模式：不启动 SteamVR，禁用全部驱动 =====
        if (opt.Mode == MODE_CAST)
        {
            Console.WriteLine("[4] 投屏模式：同步 SteamVR 加载项（全部禁用）");
            SetAddonsForMode(MODE_CAST, opt.DryRun);
            Console.WriteLine("[5] 启动桌面投屏 HwVRDesktop");
            _errors += StartCast(opt.DryRun);
            Console.WriteLine();
            Console.WriteLine(_errors == 0 ? "完成。" : "完成，但有 " + _errors + " 个警告（见上）。");
            return Pause(opt, _errors == 0 ? 0 : 1);
        }

        // ===== 3DoF / 6DoF：登记对应外部驱动并切换加载项 =====
        Console.WriteLine("[4] SteamVR 外部驱动（" + ModeName(opt.Mode) + "）");
        if (opt.Mode == MODE_6DOF && DriverDir6Dof != null)
        {
            // driver_huaweiVR.dll 硬编码按 <Path>\steamVRDriver\huaweiVR\bin\win64\ 找
            // VR6DOF.dll 和 data\map\Map_*.bin；不写注册表 Path 驱动 Init 会卡死。
            string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(DriverDir6Dof));
            Console.WriteLine("    [6DoF] 原注册表 Path: " + (ReadHwInstallPath().Length > 0 ? ReadHwInstallPath() : "(无)"));
            WriteHwInstallPath(packRoot, DetectSteamVrDir(opt.Mode));
        }
        CheckDrivers(opt.Mode);
        RegisterDriverForMode(opt.Mode, opt.DryRun, opt.Unregister);
        if (!opt.Unregister) PruneStaleDrivers(opt.Mode, opt.DryRun);

        if (opt.Unregister)
        {
            Console.WriteLine("已请求解除驱动登记。");
            return Pause(opt, 0);
        }

        Console.WriteLine("[5] SteamVR 加载项随模式同步");
        SetAddonsForMode(opt.Mode, opt.DryRun);
        ClearSafeModeBlocks();

        Console.WriteLine("[6] 外设与追踪服务");
        if (opt.Mode == MODE_6DOF)
        {
            Console.WriteLine("    6DoF：华为官方驱动 + PCVR 助手（提供 6DoF 头部追踪），跳过 CF20 / NOLO。");
            if (DriverDir6Dof != null)
            {
                string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(DriverDir6Dof));
                StartHwAssistant(packRoot, DetectSteamVrDir(opt.Mode)); // 助手改写 Path 后内部已复位
            }
        }
        else
        {
            if (!opt.NoNolo) StartNoloHome();
            // huaweicv1pro 的 CServerDriver::Init 会读这个命名共享内存；
            // 没有它驱动会卡在 Init，最后 vrserver 报 HmdNotFound(108)。
            EnsureNoloSharedMemory();
        }

        if (!opt.NoSteamVr)
            StartSteamVr(opt.Mode);

        Console.WriteLine();
        Console.WriteLine(_errors == 0 ? "完成。" : "完成，但有 " + _errors + " 个警告（见上）。");
        return Pause(opt, _errors == 0 ? 0 : 1);
    }

    // ---------------- 步骤 1：硬件检测 ----------------

    static bool CheckHardware(int mode)
    {
        bool glass = false;
        Console.WriteLine("[1] 检测 VR Glass");
        for (int i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;
            if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
            var dd2 = new DISPLAY_DEVICE();
            dd2.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevices(dd.DeviceName, 0, ref dd2, 0)) continue;
            string id = dd2.DeviceID ?? "";
            string name = dd2.DeviceString ?? "";
            if (id.IndexOf(GlassMonitorTag, StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                glass = true;
                Console.WriteLine("    OK  " + dd.DeviceName + "  " + name + "  [" + id + "]");
                _glassDevice = dd.DeviceName;
            }
        }
        if (!glass) { Console.WriteLine("    未发现 VR Glass 显示器（" + GlassMonitorTag + "）。请检查 USB-C 线是否插好。"); _errors++; }

        if (mode == MODE_6DOF)
        {
            // 摄像头可能是"幽灵设备"（CM_PROB_PHANTOM=CMP：曾插过但现在没连），
            // Win32_PnPEntity 仍能查到，但驱动拿不到画面 → 秒报 108。
            int kitState = PnpState("%VID_12D1&PID_3A09%"); // 0=缺失 1=正常 2=幽灵/异常
            if (kitState == 1)
                Console.WriteLine("    6DoF 套件 (VID_12D1&PID_3A09 Par-CG012): OK");
            else if (kitState == 2)
            {
                Console.WriteLine("    6DoF 套件 (VID_12D1&PID_3A09 Par-CG012): 幽灵设备（曾连接，当前未就绪）");
                Console.WriteLine("    处置：重新插紧 6DoF 双目摄像头的 USB；设备管理器里若带灰色箭头需先卸载再重插");
            }
            else
            {
                Console.WriteLine("    6DoF 套件 (VID_12D1&PID_3A09 Par-CG012): 缺失");
                Console.WriteLine("    提示：6DoF 需要双目摄像头追踪套件；缺失时 SLAM 无法定位，必报 108。");
            }
        }
        else if (mode == MODE_3DOF)
        {
            bool hid = PnpExists("%VID_12D1&PID_1092%");
            Console.WriteLine("    HID IMU (VID_12D1&PID_1092): " + (hid ? "OK" : "缺失"));
            if (!hid) _errors++;
        }
        return glass;
    }

    static bool PnpExists(string like) { return PnpState(like) == 1; }

    // 返回设备状态：0=不存在 1=正常(OK) 2=存在但异常（幽灵/未连接/驱动异常）
    static int PnpState(string like)
    {
        try
        {
            using (var s = new ManagementObjectSearcher(
                "SELECT DeviceID,Status,ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE '" + like.Replace("'", "''") + "'"))
            using (var r = s.Get())
                foreach (ManagementObject o in r)
                {
                    // ConfigManagerErrorCode=0 表示设备正常工作；22=CM_PROB_PHANTOM 等异常
                    uint err = 0;
                    try { object v = o["ConfigManagerErrorCode"]; if (v != null) err = Convert.ToUInt32(v); } catch { }
                    string st = o["Status"] as string ?? "";
                    if (err == 0 && st.Equals("OK", StringComparison.OrdinalIgnoreCase)) return 1;
                    return 2;
                }
        }
        catch (Exception e) { Console.WriteLine("    WMI 查询失败: " + e.Message); }
        return 0;
    }

    // ---------------- 步骤 2：NVIDIA 白名单 ----------------

    static void EnsureNvidiaWhitelist(bool dry)
    {
        Console.WriteLine("[2] NVIDIA 直连白名单");
        if (!IsNvidia()) { Console.WriteLine("    非 NVIDIA 显卡，跳过。"); return; }
        const string key = @"SYSTEM\CurrentControlSet\Services\nvlddmkm";
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(key, true))
            {
                if (k == null) { Console.WriteLine("    打不开 nvlddmkm 服务键，跳过。"); _errors++; return; }
                object v = k.GetValue("1641970VRWhiteList");
                if (v != null && v.ToString().IndexOf("HWV", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Console.WriteLine("    已存在: 1641970VRWhiteList=" + v);
                    return;
                }
                if (dry) { Console.WriteLine("    [演练] 将写入 1641970VRWhiteList=HWV,*;"); return; }
                k.SetValue("1641970VRWhiteList", "HWV,*;", RegistryValueKind.String);
                Console.WriteLine("    已写入 1641970VRWhiteList=HWV,*;  (重启后由显卡驱动读取)");
            }
        }
        catch (Exception e) { Console.WriteLine("    写入失败(需要管理员): " + e.Message); _errors++; }
    }

    static bool IsNvidia()
    {
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
            using (var r = s.Get())
                foreach (ManagementObject o in r)
                    if ((o["Name"] + "").IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        catch { }
        return false;
    }

    // ---------------- 步骤 3：显示模式 ----------------

    static void ApplyDisplayMode(bool dry, bool move)
    {
        Console.WriteLine("[3] 设置 VR Glass 显示模式 " + TargetWidth + "x" + TargetHeight + "@" + TargetHz +
                          "  位置 " + TargetX + "," + TargetY);
        string dev = _glassDevice;
        if (dev == null) { Console.WriteLine("    无 VR Glass 设备，跳过。"); return; }

        // 3a. 在可用模式里找 3200x1600 且刷新率最接近 90
        var modes = new List<DEVMODE>();
        for (int i = 0; ; i++)
        {
            var m = new DEVMODE();
            m.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (!EnumDisplaySettings(dev, i, ref m)) break;
            if (m.dmPelsWidth == TargetWidth && m.dmPelsHeight == TargetHeight)
                modes.Add(m);
        }
        if (modes.Count == 0)
        {
            Console.WriteLine("    该显示器未提供 " + TargetWidth + "x" + TargetHeight + " 模式，保持现状。");
            _errors++;
            return;
        }
        DEVMODE best = modes[0];
        foreach (var m in modes)
            if (Math.Abs(m.dmDisplayFrequency - TargetHz) < Math.Abs(best.dmDisplayFrequency - TargetHz))
                best = m;

        // 3b. 当前模式是否已正确
        var cur = new DEVMODE();
        cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref cur);
        bool modeOk = cur.dmPelsWidth == best.dmPelsWidth && cur.dmPelsHeight == best.dmPelsHeight &&
                      cur.dmDisplayFrequency == best.dmDisplayFrequency;
        bool posOk = cur.dmPositionX == TargetX && cur.dmPositionY == TargetY;
        Console.WriteLine("    当前: " + cur.dmPelsWidth + "x" + cur.dmPelsHeight + "@" + cur.dmDisplayFrequency +
                          "  位置 " + cur.dmPositionX + "," + cur.dmPositionY);

        if (modeOk && (!move || posOk)) { Console.WriteLine("    模式已符合，无需改动。"); return; }
        if (dry)
        {
            if (!modeOk)
                Console.WriteLine("    [演练] 将切换到 " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency);
            if (move && !posOk)
                Console.WriteLine("    [演练] 将把显示器移到 " + TargetX + "," + TargetY);
            return;
        }

        if (!modeOk)
        {
            best.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY | DM_BITSPERPEL;
            long rc = ChangeDisplaySettingsEx(dev, ref best, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (rc != DISP_CHANGE_SUCCESSFUL)
                Console.WriteLine("    切换分辨率失败，返回码 " + rc);
            else
                Console.WriteLine("    分辨率已设置为 " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency);
        }

        if (move && !posOk)
        {
            // 3c. 单独设置位置（DM_POSITION 必须独立一次调用）
            var pos = new DEVMODE();
            pos.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref pos);
            pos.dmPositionX = TargetX;
            pos.dmPositionY = TargetY;
            pos.dmFields = DM_POSITION;
            long rc2 = ChangeDisplaySettingsEx(dev, ref pos, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            Console.WriteLine(rc2 == DISP_CHANGE_SUCCESSFUL
                ? "    已移动到 " + TargetX + "," + TargetY
                : "    设置位置失败，返回码 " + rc2 + "（可手动在显示设置里拖动）");
        }
    }

    // ---------------- 步骤 4：SteamVR 驱动登记 ----------------

    static void CheckDrivers(int mode)
    {
        string reg = FindVrPathReg();
        if (reg == null) { Console.WriteLine("    未找到 SteamVR（vrpathreg.exe）。"); _errors++; return; }
        Console.WriteLine("    " + reg);
        string dir = DriverDirForMode(mode);
        if (dir == null) { Console.WriteLine("    " + ModeName(mode) + " 模式无需外部驱动登记。"); return; }
        bool ok = IsDriverListed(dir);
        Console.WriteLine("    " + Path.GetFileName(dir) + " 已登记: " + (ok ? "是" : "否"));
    }

    static void RegisterDriverForMode(int mode, bool dry, bool unregister)
    {
        string dir = DriverDirForMode(mode);
        if (dir == null) return;
        RegisterDriver(dir, dry, unregister);
    }

    static void RegisterDriver(string dir, bool dry, bool unregister)
    {
        string reg = FindVrPathReg();
        if (reg == null) { Console.WriteLine("    跳过：未找到 SteamVR。"); return; }
        if (!Directory.Exists(dir)) { Console.WriteLine("    跳过：未找到 " + dir); _errors++; return; }

        bool registered = IsDriverListed(dir);
        if (unregister)
        {
            if (!registered) { Console.WriteLine("    未登记，无需移除。"); return; }
        }
        else if (registered)
        {
            Console.WriteLine("    已登记，跳过。");
            return;
        }

        string arg = (unregister ? "removedriver " : "adddriver ") + "\"" + dir.TrimEnd('\\') + "\"";
        if (dry) { Console.WriteLine("    [演练] vrpathreg " + arg); return; }
        var psi = new ProcessStartInfo(reg, arg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        try
        {
            var p = Process.Start(psi);
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            Console.WriteLine("    vrpathreg " + (unregister ? "removedriver" : "adddriver") + " 退出码 " + p.ExitCode +
                              (outp.Trim().Length > 0 ? "  " + outp.Trim() : ""));
        }
        catch (Exception e) { Console.WriteLine("    vrpathreg 调用失败: " + e.Message); _errors++; }
    }

    static string FindCf20DriverDir()
    {
        try
        {
            string cfg = Path.Combine(ExeDir, "VrGlassLauncher.config.json");
            if (File.Exists(cfg))
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                object v;
                if (d != null && d.TryGetValue("Cf20", out v))
                {
                    string dir = Path.Combine((v as string ?? "").Trim(), @"driver\cf20vive");
                    if (Directory.Exists(dir)) return dir;
                }
            }
        }
        catch { }
        string local = Path.Combine(ExeDir, @"driver\cf20vive");
        return Directory.Exists(local) ? local : null;
    }

    // 只保留当前模式需要的外部驱动：ALVR / 6DoF 驱动会抢同一个 HMD 和共享内存，
    // 残留时 huaweicv1pro 的 Init 会一直等不到设备，最后被 SteamVR 报 108。
    static void PruneStaleDrivers(int mode, bool dry)
    {
        string keep = DriverDirForMode(mode);
        string keepCf = mode == MODE_3DOF ? FindCf20DriverDir() : null;
        var drop = new List<string>();
        foreach (string d in ReadPathArray("external_drivers"))
        {
            if (string.IsNullOrEmpty(d)) continue;
            if (!string.IsNullOrEmpty(keep) && NormalizePath(d) == NormalizePath(keep)) continue;
            if (!string.IsNullOrEmpty(keepCf) && NormalizePath(d) == NormalizePath(keepCf)) continue;
            drop.Add(d);
        }
        if (drop.Count == 0) { Console.WriteLine("    外部驱动列表干净"); return; }
        if (dry)
        {
            Console.WriteLine("    [演练] 将移除外部驱动: " + string.Join(", ", drop.ToArray()));
            return;
        }
        string reg = FindVrPathReg();
        foreach (string d in drop)
        {
            if (reg == null) continue;
            try
            {
                var psi = new ProcessStartInfo(reg, "removedriver \"" + d.TrimEnd('\\') + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true
                };
                Process.Start(psi).WaitForExit(10000);
            }
            catch { }
        }
        int n = RemoveDriversFromVrPathFile(drop);
        Console.WriteLine("    已移除 " + drop.Count + " 个无关外部驱动" + (n > 0 ? "（直接改写 vrpath " + n + " 条）" : ""));
    }

    static int RemoveDriversFromVrPathFile(List<string> drop)
    {
        try
        {
            string f = FindOpenVrPaths();
            if (f == null || !File.Exists(f)) return 0;
            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            object v;
            if (root == null || !root.TryGetValue("external_drivers", out v) || v == null) return 0;
            var arr = v as System.Collections.IEnumerable;
            if (arr == null || v is string) return 0;
            var bad = new List<string>();
            foreach (string d in drop) bad.Add(NormalizePath(d));
            var keep = new List<object>();
            int removed = 0;
            foreach (object o in arr)
            {
                string s = o as string;
                if (s != null && bad.Contains(NormalizePath(s))) { removed++; continue; }
                keep.Add(o);
            }
            if (removed == 0) return 0;
            root["external_drivers"] = keep.ToArray();
            File.WriteAllText(f, ser.Serialize(root), new UTF8Encoding(false));
            return removed;
        }
        catch { return 0; }
    }

    // SteamVR 上次异常退出会留下 crash timestamp，存在即强制进安全模式。
    static void ClearCrashTimestamp()
    {
        var cands = new List<string>();
        foreach (string rt in ReadPathArray("runtime"))
        {
            cands.Add(Path.Combine(rt, @"config\vrserver_crash_timestamp.txt"));
            cands.Add(Path.Combine(rt, @"bin\win64\vrserver_crash_timestamp.txt"));
        }
        foreach (string c in ReadPathArray("config"))
            cands.Add(Path.Combine(c, "vrserver_crash_timestamp.txt"));
        try
        {
            string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (!string.IsNullOrEmpty(steam)) cands.Add(Path.Combine(steam, @"config\vrserver_crash_timestamp.txt"));
            steam = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            if (!string.IsNullOrEmpty(steam)) cands.Add(Path.Combine(steam, @"config\vrserver_crash_timestamp.txt"));
        }
        catch { }
        int n = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in cands)
        {
            if (!seen.Add(p)) continue;
            try
            {
                if (!File.Exists(p)) continue;
                File.Delete(p);
                n++;
                Console.WriteLine("    已删除崩溃标记: " + p);
            }
            catch { }
        }
        if (n == 0) Console.WriteLine("    无崩溃标记");
    }

    // openvrpaths.vrpath 里是否已有该路径（忽略大小写与结尾反斜杠）
    static bool IsDriverListed(string dir)
    {
        string cfg = FindOpenVrPaths();
        if (cfg == null) return false;
        string target = NormalizePath(dir);
        try
        {
            foreach (var line in File.ReadAllLines(cfg))
            {
                int q1 = line.IndexOf('"');
                int q2 = line.LastIndexOf('"');
                if (q1 < 0 || q2 <= q1) continue;
                string v = line.Substring(q1 + 1, q2 - q1 - 1).Replace(@"\\", @"\");
                if (v.IndexOf(":\\", StringComparison.Ordinal) < 0) continue; // 只比较路径型字符串
                if (NormalizePath(v) == target) return true;
            }
        }
        catch { }
        return false;
    }

    static string NormalizePath(string p)
    {
        return p.Trim().TrimEnd('\\', '/').Replace('/', '\\').ToLowerInvariant();
    }

    static string FindOpenVrPaths()
    {
        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"openvr\openvrpaths.vrpath");
        return File.Exists(p) ? p : null;
    }

    static string FindVrPathReg()
    {
        // 0) 命令行 --steamvr-dir 指定目录优先（6DoF 自定义 SteamVR）
        if (!string.IsNullOrEmpty(_steamVrDir))
        {
            string exe = Path.Combine(_steamVrDir, @"bin\win32\vrpathreg.exe");
            if (File.Exists(exe)) return exe;
            exe = Path.Combine(_steamVrDir, @"bin\win64\vrpathreg.exe");
            if (File.Exists(exe)) return exe;
        }
        // 1) openvrpaths.vrpath 里的 runtime[0]
        string cfg = FindOpenVrPaths();
        if (cfg != null)
        {
            try
            {
                string txt = File.ReadAllText(cfg);
                int i = txt.IndexOf("\"runtime\"", StringComparison.Ordinal);
                if (i > 0)
                {
                    int q1 = txt.IndexOf('"', txt.IndexOf('[', i) + 1);
                    if (q1 > 0)
                    {
                        int q2 = txt.IndexOf('"', q1 + 1);
                        string rt = txt.Substring(q1 + 1, q2 - q1 - 1).Replace(@"\\", @"\");
                        string exe = Path.Combine(rt, @"bin\win32\vrpathreg.exe");
                        if (File.Exists(exe)) return exe;
                        exe = Path.Combine(rt, @"bin\win64\vrpathreg.exe");
                        if (File.Exists(exe)) return exe;
                    }
                }
            }
            catch { }
        }
        // 2) 常见安装位置
        foreach (var root in new[] { @"C:\Program Files (x86)\Steam\steamapps\common\SteamVR",
                                     @"C:\Program Files\Steam\steamapps\common\SteamVR",
                                     @"D:\Steam\steamapps\common\SteamVR",
                                     @"C:\Users\555\Downloads\VR\Game\Steam\steamapps\common\SteamVR" })
        {
            string exe = Path.Combine(root, @"bin\win32\vrpathreg.exe");
            if (File.Exists(exe)) return exe;
            exe = Path.Combine(root, @"bin\win64\vrpathreg.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    // ---------------- 步骤 5：SteamVR 加载项（Add-on）随模式同步 ----------------

    // 按模式计算每个加载项应处的状态
    static bool AddonWanted(int mode, string addon)
    {
        if (mode == MODE_6DOF) return addon == "driver_huaweiVR";
        if (mode == MODE_CAST) return false;
        // 3DoF：头显驱动必开；手柄驱动（CF20）默认开
        if (addon == "driver_huaweicv1pro") return true;
        if (addon == "driver_cf20vive") return true;
        return false;
    }

    static void SetAddonsForMode(int mode, bool dry)
    {
        string settings = FindSteamVrSettings();
        if (settings == null) { Console.WriteLine("    未找到 steamvr.vrsettings，跳过加载项同步。"); return; }
        // SteamVR 运行中写文件会被其退出时的写回覆盖；跳过并提示。
        // 崩溃后的 0 线程空壳 vrserver 不算“正在运行”，否则加载项永远写不进去。
        if (SteamVrActuallyRunning())
        {
            Console.WriteLine("    SteamVR 正在运行，跳过加载项同步（退出 SteamVR 后再生效）。");
            return;
        }
        try
        {
            var ser = new JavaScriptSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(settings));
            if (d == null) d = new Dictionary<string, object>();
            var changed = new List<string>();
            foreach (string g in ManagedAddons)
            {
                object groupObj;
                var sub = d.TryGetValue(g, out groupObj) ? groupObj as Dictionary<string, object> : null;
                if (sub == null) { sub = new Dictionary<string, object>(); d[g] = sub; }
                object cur;
                bool isOn = sub.TryGetValue("enable", out cur) && cur is bool && (bool)cur;
                bool want = AddonWanted(mode, g);
                if (isOn != want)
                {
                    sub["enable"] = want;
                    changed.Add(g + "=" + (want ? "开" : "关"));
                }
            }
            if (changed.Count == 0)
            {
                Console.WriteLine("    加载项[" + ModeName(mode) + "]已符合（无需改动）。");
                return;
            }
            if (dry)
            {
                Console.WriteLine("    [演练] 将同步加载项[" + ModeName(mode) + "]: " + string.Join(", ", changed.ToArray()));
                return;
            }
            // 首次改写前备份一份原始配置，便于回滚。
            string bak = settings + ".vrglass.bak";
            try { if (!File.Exists(bak)) File.Copy(settings, bak, true); } catch { }
            File.WriteAllText(settings, ser.Serialize(d), new UTF8Encoding(false));
            Console.WriteLine("    加载项[" + ModeName(mode) + "]: " + string.Join(", ", changed.ToArray()));
        }
        catch (Exception e) { Console.WriteLine("    加载项同步失败: " + e.Message); }
    }

    static string FindSteamVrSettings()
    {
        // openvrpaths.vrpath 登记的 config 才是 SteamVR 真正读取的配置；
        // <SteamVR>\config\steamvr.vrsettings 可能只是不生效的残留副本。
        foreach (string dir in ReadPathArray("config"))
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string p = Path.Combine(dir, "steamvr.vrsettings");
            if (File.Exists(p)) return p;
        }
        if (!string.IsNullOrEmpty(_steamVrDir))
        {
            string p0 = Path.Combine(_steamVrDir, @"config\steamvr.vrsettings");
            if (File.Exists(p0)) return p0;
            p0 = Path.Combine(_steamVrDir, @"..\..\config\steamvr.vrsettings");
            if (File.Exists(p0)) return p0;
        }
        string p2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"openvr\steamvr.vrsettings");
        return File.Exists(p2) ? p2 : null;
    }

    static List<string> ReadPathArray(string key)
    {
        var list = new List<string>();
        string f = FindOpenVrPaths();
        if (f == null) return list;
        try
        {
            var ser = new JavaScriptSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return list;
            // JavaScriptSerializer 把 JSON 数组反序列化成 ArrayList，不是 object[]。
            // 以前判断 object[] 导致路径数组永远为空：找不到 config/log/runtime/driver。
            var arr = v as System.Collections.IEnumerable;
            if (arr != null && !(v is string))
                foreach (object o in arr)
                {
                    string s = o as string;
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
        }
        catch { }
        return list;
    }

    // ---------------- 投屏模块：启动 HwVRDesktop ----------------

    static int StartCast(bool dry)
    {
        string exe = CastExePath;
        if (exe == null) { Console.WriteLine("    未找到 HwVRDesktop.exe（应与启动器同目录）。"); return 1; }
        if (Process.GetProcessesByName("HwVRDesktop").Length > 0)
        {
            Console.WriteLine("    HwVRDesktop 已在运行，不重复启动。");
            return 0;
        }
        if (dry) { Console.WriteLine("    [演练] 将启动 " + exe); return 0; }
        try
        {
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false });
            Console.WriteLine("    已启动桌面投屏 HwVRDesktop.exe（眼镜屏 3200x1600 直出）。");
            Console.WriteLine("    快捷键：Ctrl+Alt+Home 回中 / Ctrl+Alt+方向键 平移 / Ctrl+Alt+Q 退出。");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("    启动失败: " + e.Message); return 1; }
    }

    // ---------------- 步骤 6：启动进程 ----------------

    static void StartNoloHome()
    {
        Console.WriteLine("[6] NOLO HOME（追踪 + IMU 使能）");
        var running = Process.GetProcessesByName("NOLO_HOME");
        if (running.Length > 0) { Console.WriteLine("    已在运行，复用。"); return; }
        string exe = Path.Combine(NoloRoot, "NOLO_HOME.exe");
        if (!File.Exists(exe)) { Console.WriteLine("    未找到 " + exe + "（VR Glass 头显姿态由驱动内置 Hmd.dll 直接读 IMU，可忽略）"); return; }
        try
        {
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = NoloRoot, UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
            Console.WriteLine("    已启动。");
            System.Threading.Thread.Sleep(2500);
        }
        catch (Exception e) { Console.WriteLine("    启动失败: " + e.Message); _errors++; }
    }

    // 崩溃后残留的 0 线程 vrserver 空壳不算“运行中”（Kill/WMI 都清不掉，重启前会一直挂着）。
    static bool SteamVrActuallyRunning()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("vrserver"))
            {
                bool alive = false;
                try { alive = p.Threads.Count > 0; } catch { }
                p.Dispose();
                if (alive) return true;
            }
        }
        catch { }
        return false;
    }

    static void AddCandidatePath(List<string> list, string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string full = Path.GetFullPath(path);
            foreach (string s in list)
                if (string.Equals(s, full, StringComparison.OrdinalIgnoreCase)) return;
            list.Add(full);
        }
        catch { }
    }

    static List<string> SteamVrConfigFiles()
    {
        var list = new List<string>();
        foreach (string d in ReadPathArray("config")) AddCandidatePath(list, Path.Combine(d, "steamvr.vrsettings"));
        if (!string.IsNullOrEmpty(_steamVrDir))
        {
            AddCandidatePath(list, Path.Combine(_steamVrDir, @"config\steamvr.vrsettings"));
            AddCandidatePath(list, Path.Combine(_steamVrDir, @"..\..\config\steamvr.vrsettings"));
        }
        AddCandidatePath(list, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                            @"openvr\config\steamvr.vrsettings"));
        return list;
    }

    // SteamVR 崩溃过的驱动会被标记 blocked_by_safe_mode，即使 enable=true 也跳过加载。
    // 启动前清掉这三个受管驱动的封锁；enable 状态仍由 SetAddonsForMode 按模式决定。
    static void ClearSafeModeBlocks()
    {
        if (SteamVrActuallyRunning())
        {
            Console.WriteLine("    SteamVR 正在运行，跳过安全模式清理（退出后再处理）");
            return;
        }
        var ser = new JavaScriptSerializer();
        bool any = false;
        foreach (string f in SteamVrConfigFiles())
        {
            try
            {
                if (!File.Exists(f)) continue;
                var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                if (d == null) continue;
                var fixedKeys = new List<string>();
                foreach (string g in ManagedAddons)
                {
                    object sec;
                    var sub = d.TryGetValue(g, out sec) ? sec as Dictionary<string, object> : null;
                    if (sub != null && sub.Remove("blocked_by_safe_mode")) fixedKeys.Add(g);
                }
                if (fixedKeys.Count == 0) continue;
                string bak = f + ".vrglass.bak";
                try { if (!File.Exists(bak)) File.Copy(f, bak, true); } catch { }
                File.WriteAllText(f, ser.Serialize(d), new UTF8Encoding(false));
                Console.WriteLine("    已解除安全模式封锁: " + string.Join(", ", fixedKeys.ToArray()));
                any = true;
            }
            catch (Exception e) { Console.WriteLine("    安全模式清理失败(" + f + "): " + e.Message); }
        }
        if (!any) Console.WriteLine("    无安全模式封锁残留");
    }

    // 命令行版也要用配置文件里选中的 SteamVR 目录，否则总是退回 steam:// 协议，
    // 用户选的自定义 2.18.4 绿色版根本没被启动。
    static string DetectSteamVrDir(int mode)
    {
        if (!string.IsNullOrEmpty(_steamVrDir)) return _steamVrDir;

        var cands = new List<string>();
        string cfg = Path.Combine(ExeDir, "VrGlassLauncher.config.json");
        try
        {
            if (File.Exists(cfg))
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                object use6, pref;
                bool custom6 = d != null && d.TryGetValue("UseCustomVr6Dof", out use6) &&
                               use6 is bool && (bool)use6;
                string key = (mode == MODE_6DOF && custom6) ? "SteamVr6Dof" : "SteamVr";
                if (d != null && d.TryGetValue(key, out pref)) cands.Add(pref as string);
                if (mode == MODE_3DOF && d != null && d.TryGetValue("SteamVr6Dof", out pref)) cands.Add(pref as string);
            }
        }
        catch { }
        var rts = ReadPathArray("runtime");
        for (int i = rts.Count - 1; i >= 0; i--) cands.Add(rts[i]);
        cands.Add(@"D:\Program Files\Steam\steamapps\common\SteamVR");
        cands.Add(@"C:\Program Files (x86)\Steam\steamapps\common\SteamVR");
        cands.Add(@"C:\Program Files\Steam\steamapps\common\SteamVR");
        foreach (string raw in cands)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            string dir = raw.Trim().TrimEnd('\\', '/');
            if (dir.Length > 0 && File.Exists(Path.Combine(dir, @"bin\win64\vrmonitor.exe"))) return dir;
        }
        return "";
    }

    static string NoloPayload()
    {
        try
        {
            string f = Path.Combine(ExeDir, "nolo_sharedmemory.json");
            if (File.Exists(f))
            {
                string s = File.ReadAllText(f, Encoding.UTF8).Trim();
                if (s.Length > 0) return s;
            }
        }
        catch { }
        return @"{""serialNumber"":""NOLOVR-001"",""modelNumber"":""NOLOVR driver server""," +
               @"""adapterIndex"":0,""IPD"":0.064,""secondsFromVsyncToPhotons"":0.005," +
               @"""displayFrequency"":72,""listenPort"":9944,""listenHost"":""0.0.0.0""," +
               @"""controlListenPort"":9944,""controlListenHost"":""127.0.0.1""," +
               @"""useKeyedMutex"":true,""renderWidth"":0,""renderHeight"":0," +
               @"""enableSound"":true,""soundDevice"":"""",""debugLog"":false," +
               @"""FovUp"":45,""FovDown"":45,""FovLeft"":45,""FovRight"":45," +
               @"""enableController"":false,""numberChannel"":2,""supportGpuEncoder"":true," +
               @"""lowVersionDriver"":true}";
    }

    static void WriteNoloMapping(MemoryMappedFile map)
    {
        byte[] json = Encoding.UTF8.GetBytes(NoloPayload());
        using (var view = map.CreateViewAccessor(0, NoloMapSize, MemoryMappedFileAccess.ReadWrite))
        {
            view.Write(0, json.Length);             // 4 字节小端长度
            view.WriteArray(4, json, 0, json.Length);
            view.Flush();
        }
    }

    // 隐藏子进程：CLI 主进程退出后仍持有映射，直到驱动完成 Init。
    static void HoldNoloMapping()
    {
        try
        {
            MemoryMappedFile map;
            try { map = MemoryMappedFile.CreateNew(NoloSharedMemoryName, NoloMapSize); }
            catch (IOException) { map = MemoryMappedFile.OpenExisting(NoloSharedMemoryName); }
            WriteNoloMapping(map);
            System.Threading.Thread.Sleep(180000);
            map.Dispose();
        }
        catch { }
    }

    static bool EnsureNoloSharedMemory()
    {
        try
        {
            try { _noloMap = MemoryMappedFile.OpenExisting(NoloSharedMemoryName); }
            catch (IOException)
            {
                // GUI 启动器没开时，拉起一个隐藏持有者；映射随进程存活。
                // 用临时副本运行，避免持有者把正式 exe 锁住导致无法重新编译/替换。
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                try
                {
                    string tmp = Path.GetTempPath();
                    string holderExe = Path.Combine(tmp, "VrGlassOneClick-nolo-holder.exe");
                    string payloadSrc = Path.Combine(ExeDir, "nolo_sharedmemory.json");
                    string payloadTmp = Path.Combine(tmp, "nolo_sharedmemory.json");
                    File.Copy(exe, holderExe, true);
                    if (File.Exists(payloadSrc)) File.Copy(payloadSrc, payloadTmp, true);
                    Process.Start(new ProcessStartInfo(holderExe, "--hold-nolo")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    for (int i = 0; i < 20 && _noloMap == null; i++)
                    {
                        System.Threading.Thread.Sleep(100);
                        try { _noloMap = MemoryMappedFile.OpenExisting(NoloSharedMemoryName); } catch { }
                    }
                }
                catch { }
            }
            if (_noloMap == null)
            {
                Console.WriteLine("    NOLO 共享内存创建失败：huaweicv1pro 驱动可能卡在 Init");
                return false;
            }
            WriteNoloMapping(_noloMap);
            Console.WriteLine("    已伪造 NOLO 共享内存（4 字节长度 + NOLO 原版 JSON，驱动 Init 必需）");
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine("    NOLO 共享内存失败: " + e.Message);
            return false;
        }
    }

    static void StopSteamVrProcesses()
    {
        string[] names = { "vrserver", "vrmonitor", "vrcompositor", "vrdashboard", "vrwebhelper",
                           "VRGlassCompositor", "virtual_display" };
        foreach (string n in names)
            foreach (Process p in Process.GetProcessesByName(n))
            {
                try { p.Kill(); } catch { }
                p.Dispose();
            }
    }

    static void StartSteamVr(int mode)
    {
        Console.WriteLine("[6] SteamVR");
        // 不因 vrserver 存在就跳过：残留/空壳 vrserver 会让 SteamVR 一直处于“未启动”，
        // 直接拉起 vrmonitor，SteamVR 自己会复用已在运行的 vrserver。
        string dir = DetectSteamVrDir(mode);
        if (dir.Length > 0) Console.WriteLine("    SteamVR 目录: " + dir);

        int result = LaunchAndVerify(dir);
        if (result == 2)
        {
            // SteamVR 退出/重启的瞬间会把 safe mode 标记写回，刚好抵消启动前的清理。
            // 这种竞态只重试一次：停干净 → 再清 → 再启动。
            Console.WriteLine("    检测到 SteamVR 回写安全模式标记，清理后重启一次...");
            StopSteamVrProcesses();
            System.Threading.Thread.Sleep(2000);
            ClearSafeModeBlocks();
            result = LaunchAndVerify(dir);
        }
        if (result == 1) _errors++;
    }

    static int LaunchAndVerify(string dir)
    {
        string logFile = FindNewestVrServerLog(dir);
        long logStart = 0;
        try { if (logFile.Length > 0) logStart = new FileInfo(logFile).Length; } catch { }

        string[] cands = { @"bin\win64\vrmonitor.exe", @"bin\win64\vrstartup.exe",
                           @"bin\win32\vrmonitor.exe" };
        bool launched = false;
        if (!string.IsNullOrEmpty(dir))
        {
            foreach (string rel in cands)
            {
                string exe = Path.Combine(dir, rel);
                if (!File.Exists(exe)) continue;
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        UseShellExecute = true
                    });
                    Console.WriteLine("    已启动 " + exe);
                    launched = true;
                    break;
                }
                catch (Exception e) { Console.WriteLine("    启动 " + exe + " 失败: " + e.Message); }
            }
        }
        if (!launched)
        {
            try
            {
                // 回落：走 steam:// 协议，交给 Steam 拉起 vrmonitor
                Process.Start(new ProcessStartInfo("steam://rungameid/250820") { UseShellExecute = true });
                Console.WriteLine("    已请求 Steam 启动 SteamVR（steam://rungameid/250820）。");
            }
            catch (Exception e) { Console.WriteLine("    启动失败: " + e.Message + "（可手动在 Steam 里启动 SteamVR）"); _errors++; return 0; }
        }
        return VerifySteamVr(logFile, logStart);
    }

    static string FindNewestVrServerLog(string dir)
    {
        var logs = new List<string>();
        foreach (string d in ReadPathArray("log")) AddCandidatePath(logs, Path.Combine(d, "vrserver.txt"));
        if (!string.IsNullOrEmpty(dir))
        {
            AddCandidatePath(logs, Path.Combine(dir, @"..\..\logs\vrserver.txt"));
            AddCandidatePath(logs, Path.Combine(dir, @"logs\vrserver.txt"));
        }
        AddCandidatePath(logs, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                            @"openvr\logs\vrserver.txt"));
        string best = "";
        DateTime newest = DateTime.MinValue;
        foreach (string c in logs)
        {
            try
            {
                if (!File.Exists(c)) continue;
                DateTime t = File.GetLastWriteTime(c);
                if (t > newest) { newest = t; best = c; }
            }
            catch { }
        }
        return best;
    }

    static string ReadRange(string path, long start, int maxBytes)
    {
        try
        {
            if (!File.Exists(path) || start < 0) return "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (start >= fs.Length) return "";
                long from = Math.Max(start, fs.Length - maxBytes);
                fs.Seek(from, SeekOrigin.Begin);
                using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096))
                    return sr.ReadToEnd();
            }
        }
        catch { return ""; }
    }

    static string ReadTail(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long start = fs.Length > maxBytes ? fs.Length - maxBytes : 0;
                fs.Seek(start, SeekOrigin.Begin);
                using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096))
                    return sr.ReadToEnd();
            }
        }
        catch { return ""; }
    }

    // 进程起来不等于 SteamVR 生效：驱动可能秒报 HmdNotFound(108) 后退出。
    // 只看本次启动之后新写入的日志，避免复用了旧 vrmonitor 实例时误报上次的结果。
    // 返回：0=暂无定论/已生效，1=确认 108，2=安全模式标记回写（可重试一次）
    static int VerifySteamVr(string f, long startOffset)
    {
        if (f.Length == 0) { Console.WriteLine("    未找到 vrserver.txt，无法校验 SteamVR 状态"); return 0; }
        Console.WriteLine("    校验 SteamVR 实际状态（最多等 30 秒）...");
        long nowLen = 0;
        string seg = "";
        for (int i = 0; i < 60; i++)
        {
            System.Threading.Thread.Sleep(500);
            try { nowLen = new FileInfo(f).Length; } catch { break; }
            if (nowLen > startOffset)
            {
                seg = ReadRange(f, Math.Max(startOffset, nowLen - 160 * 1024), 160 * 1024);
                if (seg.IndexOf("HmdNotFound", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("blocked by a previous safe mode", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("HwSlamApi", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("No connected devices found", StringComparison.OrdinalIgnoreCase) >= 0) break;
            }
        }
        if (seg.Length == 0)
        {
            Console.WriteLine("    vrserver.txt 未产生新内容：SteamVR 可能复用了已有实例，请完全退出 SteamVR 后重试");
            return 0;
        }
        int cut = seg.LastIndexOf("SetCurrentBinDirectory", StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) seg = seg.Substring(cut);
        if (seg.IndexOf("blocked by a previous safe mode", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Console.WriteLine("    驱动被 SteamVR 刚回写的安全模式标记跳过（启动竞态）");
            return 2;
        }
        if (seg.IndexOf("HmdNotFound", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Console.WriteLine("    SteamVR 未生效：驱动报 VRInitError_Init_HmdNotFound(108)");
            Console.WriteLine("    处置：拔插眼镜 USB-C（尽量插回原来的口）或重启电脑后重试");
            return 1;
        }
        if (seg.IndexOf("HwSlamApi", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Console.WriteLine("    SteamVR 已生效：huaweiVR 完成 SLAM 初始化");
            return 0;
        }
        if (seg.IndexOf("No connected devices found", StringComparison.OrdinalIgnoreCase) >= 0)
            Console.WriteLine("    SteamVR 未找到已连接设备，检查眼镜 USB-C / 驱动登记");
        else if (seg.IndexOf("huaweicv1pro: ===============CServerDriver Init", StringComparison.OrdinalIgnoreCase) >= 0)
            Console.WriteLine("    huaweicv1pro 已进入 Init 但 30 秒未完成：检查眼镜 USB-C 握手 / NOLO 共享内存服务（稍后查看 " + f + "）");
        else
            Console.WriteLine("    SteamVR 已拉起，日志暂无最终驱动结果（稍后查看 " + f + "）");
        return 0;
    }

    // ---------------- 杂项 ----------------

    static bool IsAdmin()
    {
        using (var id = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static void Elevate(string[] argv)
    {
        var psi = new ProcessStartInfo(Environment.GetCommandLineArgs()[0])
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        psi.Arguments = string.Join(" ", argv) + " --elevated";
        try { Process.Start(psi); }
        catch { Console.WriteLine("提权被取消。"); }
    }

    static int Pause(Options o, int code)
    {
        if (o.NoPause || Console.IsInputRedirected) return code;
        Console.WriteLine("按任意键退出……");
        Console.ReadKey(true);
        return code;
    }

    static void PrintUsage()
    {
        Console.WriteLine(@"VrGlassOneClick.exe  —— HUAWEI VR Glass 三模式一键启动（命令行）

用法: VrGlassOneClick.exe [--mode 3dof|6dof|cast] [选项]
  --mode 3dof        3DoF：NOLO huaweicv1pro 头显 + CF20 手柄（默认）
  --mode 6dof        6DoF：华为官方 huaweiVR 驱动（SLAM + 原生左右手柄）
  --mode cast        投屏：HwVRDesktop 桌面镜像直出眼镜屏（不启动 SteamVR）

选项:
  --check            只体检，不改任何东西
  --dry-run          演练：打印将要执行的改动
  --no-display       不修改分辨率
  --move             额外把 VR Glass 显示器移到 0,-1600
  --no-nolo          不启动 NOLO_HOME.exe（仅 3DoF 相关）
  --no-steamvr       不启动 SteamVR
  --steamvr-dir DIR  指定 SteamVR 目录（6DoF 自定义版本用；含 bin\win64\vrmonitor.exe）
  --unregister       从 SteamVR 移除当前模式的驱动登记
  --no-pause         结束不等待按键
  -h, --help         显示本帮助
");
    }

    sealed class Options
    {
        public bool Check, DryRun, NoDisplay, Move, NoNolo, NoSteamVr, Unregister, NoPause, Help, NoElevate;
        // 内部用：由主进程拉起的共享内存持有者，主进程退出后仍维持驱动所需映射
        public bool HoldNolo;
        public string SteamVrDir = "";
        public int Mode = MODE_3DOF;
        public Options(string[] a)
        {
            for (int i = 0; i < a.Length; i++)
            {
                string s = a[i];
                switch (s)
                {
                    case "--check": Check = true; break;
                    case "--dry-run": DryRun = true; break;
                    case "--no-display": NoDisplay = true; break;
                    case "--move": Move = true; break;
                    case "--no-nolo": NoNolo = true; break;
                    case "--no-steamvr": NoSteamVr = true; break;
                    case "--steamvr-dir":
                        if (i + 1 < a.Length) SteamVrDir = a[++i];
                        break;
                    case "--unregister": Unregister = true; break;
                    case "--no-pause": NoPause = true; break;
                    case "--elevated": NoElevate = true; break;
                    case "--hold-nolo": HoldNolo = true; break;
                    case "-h": case "--help": Help = true; break;
                    case "--mode":
                        if (i + 1 < a.Length) Mode = ParseMode(a[++i]);
                        break;
                    default:
                        if (s.StartsWith("--mode=", StringComparison.OrdinalIgnoreCase))
                            Mode = ParseMode(s.Substring("--mode=".Length));
                        break;
                }
            }
        }

        static int ParseMode(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v == "6dof" || v == "6") return MODE_6DOF;
            if (v == "cast" || v == "投屏" || v == "2") return MODE_CAST;
            return MODE_3DOF;
        }
    }

    // ---------------- Win32 ----------------

    const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;
    const int ENUM_CURRENT_SETTINGS = -1;
    const int DM_POSITION = 0x20;
    const int DM_BITSPERPEL = 0x40000;
    const int DM_PELSWIDTH = 0x80000;
    const int DM_PELSHEIGHT = 0x100000;
    const int DM_DISPLAYFREQUENCY = 0x400000;
    const int CDS_UPDATEREGISTRY = 0x1;
    const long DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern long ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode, IntPtr hwnd, uint dwflags, IntPtr lParam);
}
