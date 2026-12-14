using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

    static readonly string NoloRoot = @"C:\Program Files (x86)\NOLO HOME";

    // SteamVR 加载项（各组名与 driver.vrdrivermanifest 的 name 对应）
    static readonly string[] ManagedAddons = { "driver_huaweicv1pro", "driver_cf20vive", "driver_huaweiVR" };

    static bool _admin;
    static int _errors;
    static string _glassDevice;
    // --steamvr-dir 指定的 SteamVR 目录（6DoF 自定义版本用）；为空则自动探测
    static string _steamVrDir = "";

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
            string local = Path.Combine(ExeDir, @"driver\huaweiVR");
            return Directory.Exists(local) ? local : null;
        }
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
            string local = Path.Combine(ExeDir, "HwVRDesktop.exe");
            return File.Exists(local) ? local : null;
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

        // 6DoF 自定义 SteamVR 目录：仅该选项生效时用于驱动登记 / 加载项 / 启动
        _steamVrDir = string.IsNullOrEmpty(opt.SteamVrDir) ? "" : opt.SteamVrDir.TrimEnd('\\');
        if (_steamVrDir.Length > 0) Console.WriteLine("SteamVR 目录(自定义): " + _steamVrDir);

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
        CheckDrivers(opt.Mode);
        RegisterDriverForMode(opt.Mode, opt.DryRun, opt.Unregister);

        if (opt.Unregister)
        {
            Console.WriteLine("已请求解除驱动登记。");
            return Pause(opt, 0);
        }

        Console.WriteLine("[5] SteamVR 加载项随模式同步");
        SetAddonsForMode(opt.Mode, opt.DryRun);

        Console.WriteLine("[6] 外设与追踪服务");
        if (opt.Mode == MODE_6DOF)
            Console.WriteLine("    6DoF：姿态由 huaweiVR 内置 SLAM（头显双摄 + 原生手柄）提供，跳过 CF20 / NOLO。");
        else if (!opt.NoNolo)
            StartNoloHome();

        if (!opt.NoSteamVr)
            StartSteamVr();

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
            bool kit = PnpExists("%VID_12D1&PID_3A09%");
            Console.WriteLine("    6DoF 套件 (VID_12D1&PID_3A09 Par-CG012): " + (kit ? "OK" : "缺失"));
            if (!kit) Console.WriteLine("    提示：6DoF 需要双目摄像头追踪套件；缺失时 SLAM 无法定位。");
        }
        else if (mode == MODE_3DOF)
        {
            bool hid = PnpExists("%VID_12D1&PID_1092%");
            Console.WriteLine("    HID IMU (VID_12D1&PID_1092): " + (hid ? "OK" : "缺失"));
            if (!hid) _errors++;
        }
        return glass;
    }

    static bool PnpExists(string like)
    {
        try
        {
            using (var s = new ManagementObjectSearcher(
                "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE '" + like.Replace("'", "''") + "'"))
            using (var r = s.Get())
                foreach (ManagementObject o in r) return true;
        }
        catch (Exception e) { Console.WriteLine("    WMI 查询失败: " + e.Message); }
        return false;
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
        if (Process.GetProcessesByName("vrserver").Length > 0)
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
        // 自定义目录下自带的 config\steamvr.vrsettings 优先
        if (!string.IsNullOrEmpty(_steamVrDir))
        {
            string p0 = Path.Combine(_steamVrDir, @"config\steamvr.vrsettings");
            if (File.Exists(p0)) return p0;
        }
        foreach (string dir in ReadPathArray("config"))
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string p = Path.Combine(dir, "steamvr.vrsettings");
            if (File.Exists(p)) return p;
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
            object arr;
            if (d != null && d.TryGetValue(key, out arr) && arr is object[])
                foreach (object o in (object[])arr)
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

    static void StartSteamVr()
    {
        Console.WriteLine("[6] SteamVR");
        if (Process.GetProcessesByName("vrserver").Length > 0)
        {
            Console.WriteLine("    vrserver 已在运行，不重复启动。");
            return;
        }
        // 优先从指定目录（6DoF 自定义）直接启动 vrmonitor
        if (!string.IsNullOrEmpty(_steamVrDir))
        {
            string[] cands = { @"bin\win64\vrmonitor.exe", @"bin\win64\vrstartup.exe",
                               @"bin\win32\vrmonitor.exe" };
            foreach (string rel in cands)
            {
                string exe = Path.Combine(_steamVrDir, rel);
                if (!File.Exists(exe)) continue;
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        UseShellExecute = true
                    });
                    Console.WriteLine("    已启动 " + exe);
                    return;
                }
                catch (Exception e) { Console.WriteLine("    启动 " + exe + " 失败: " + e.Message); }
            }
        }
        try
        {
            // 回落：走 steam:// 协议，交给 Steam 拉起 vrmonitor
            Process.Start(new ProcessStartInfo("steam://rungameid/250820") { UseShellExecute = true });
            Console.WriteLine("    已请求启动 SteamVR（steam://rungameid/250820）。");
        }
        catch (Exception e) { Console.WriteLine("    启动失败: " + e.Message + "（可手动在 Steam 里启动 SteamVR）"); _errors++; }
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
