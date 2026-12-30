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

    // 运行模块
    const int MODE_3DOF = 0, MODE_6DOF = 1, MODE_CAST = 2;

    // 三种模式各自拉起、且会互相干扰的进程（与 GUI 版 ManagedProcessNames 保持一致）。
    // 命令行每次运行只走一种模式，但上一次（可能是 GUI 或另一 --mode）残留的 exe 仍会
    // 抢占眼镜屏 / 端口 / 驱动槽位，导致本次 huaweicv1pro / huaweiVR 卡 Init → 108。
    static readonly string[] ManagedProcessNames = {
        "vrserver", "vrmonitor", "vrcompositor", "vrdashboard", "vrwebhelper", "vrstartup",
        "VRGlassCompositor", "virtual_display",
        "NOLO_HOME", "GameVideoFilter", "videoDirect", "CF20-Controller",
        "HwPCVRAssistant", "HwVRDesktop", "PCCastScreen", "VrGlassOneClick-nolo-holder"
    };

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
            // 老版本只有 driver\huaweiVR 时回退到它。优先选真正带驱动 DLL 的那份，
            // 避免源码包里空目录抢先命中。
            string s = Path.Combine(ExeDir, @"steamVRDriver\huaweiVR");
            string d = Path.Combine(ExeDir, @"driver\huaweiVR");
            string dll = @"bin\win64\driver_huaweiVR.dll";
            if (File.Exists(Path.Combine(s, dll))) return s;
            if (File.Exists(Path.Combine(d, dll))) return d;
            return Directory.Exists(s) ? s : (Directory.Exists(d) ? d : null);
        }
    }

    // driver_huaweiVR.dll 固定按 <注册表Path>\steamVRDriver\huaweiVR\bin\win64 找
    // VR6DOF.dll 和 SLAM 地图。历史发布包只带 driver\huaweiVR，注册表 Path 指向包根后
    // 该路径不存在 → Init 卡 21 秒 → 108。这里在包根补齐目录布局（只补一次）。
    static string EnsureHwDriverLayout()
    {
        string dll = @"bin\win64\driver_huaweiVR.dll";
        string target = Path.Combine(ExeDir, @"steamVRDriver\huaweiVR");
        string fallback = Path.Combine(ExeDir, @"driver\huaweiVR");
        if (File.Exists(Path.Combine(target, dll))) return target;
        if (!File.Exists(Path.Combine(fallback, dll)))
            return Directory.Exists(target) ? target : (Directory.Exists(fallback) ? fallback : null);
        try
        {
            CopyDirectory(fallback, target);
            if (File.Exists(Path.Combine(target, dll)))
            {
                Console.WriteLine("    [6DoF] 已补齐 steamVRDriver\\huaweiVR 布局（驱动按注册表 Path 固定查找该目录）");
                return target;
            }
            return fallback;
        }
        catch (Exception e)
        {
            Console.WriteLine("    [6DoF] 补齐 steamVRDriver\\huaweiVR 失败: " + e.Message);
            return fallback;
        }
    }

    static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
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
                // 参考 HwPcvrGreen：driver_huaweiVR.dll 首启读 XmlStatus 决定是否按
                // vrglass-handler.xml 初始化相机/手柄标定。缺键可能停在 HwSlamApi 之前；
                // 缺失才写，不覆盖用户值。
                if (k.GetValue("XmlStatus") == null)
                    k.SetValue("XmlStatus", "true", RegistryValueKind.String);
            }
            Console.WriteLine("    [6DoF] 驱动根路径已写入注册表: " + packRoot + "（XmlStatus 已就绪）");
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
        // 随包分发的助手（发布包根 = 官方助手安装根布局：config/firstUse/resources/steamVRDriver）
        string[] bundled = {
            Path.Combine(ExeDir, "HwPCVRAssistant.exe"),
            Path.Combine(ExeDir, "HwPCVR Assistant", "HwPCVRAssistant.exe")
        };
        foreach (string c in bundled) if (File.Exists(c)) return c;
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

    // ============ 虚拟显示总线驱动 plug/unplug（逆向 virtual_display_device.sys）============
    // 真正把 HWI0000 虚拟显示器插进 Windows 显示器列表的是总线驱动的 plug IOCTL，
    // 不是 virtual_display.exe / VRGlassCompositor.exe（那两个是依赖 VR_Init 的画面合成器，
    // 没 SteamVR 会秒退、且要求虚拟屏已被 plug）。本实现纯驱动层，不需要 SteamVR。
    // 设备接口 GUID {B85B7C50-6A01-11D2-B841-FF2210915171}；
    // plug 输入 62 字节：DWORD 8 + DWORD SerialNo + UTF-16 "{HW}\VirtualDisplayDevice"\0；
    // IOCTL：Nolo 0x002A6EE3 / Huawei 0x002A4000（先试 Nolo，再试 Huawei，与逆向 auto 一致）。
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    static extern int CmGetDeviceInterfaceListSizeW(out uint len, ref Guid ifaceGuid, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_ListW")]
    static extern int CmGetDeviceInterfaceListW(ref Guid ifaceGuid, string deviceId, StringBuilder buffer, uint len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string fileName, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint code, byte[] inBuf, uint inLen, IntPtr outBuf, uint outLen, out uint ret, IntPtr overlapped);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    static readonly Guid VirtualDisplayIfaceGuid = new Guid("B85B7C50-6A01-11D2-B841-FF2210915171");
    const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 1;
    const uint CR_SUCCESS = 0;
    const uint IOCTL_NOLO_PLUG = 0x002A6EE3u;
    const uint IOCTL_HUAWEI_PLUG = 0x002A4000u;

    // 启动模式时 plug 出虚拟扩展屏 HWI0000（与 GUI 版 PlugVirtualDisplay 对称）。
    // 已枚举则复用；否则打开总线驱动接口发 plug IOCTL，成功后轮询等待 PnP 枚举。
    // 失败只记日志不阻断主流程；退出/切换/连接前的清理名单与逻辑完全不变。
    static void CliPlugVirtualDisplay()
    {
        if (CliVirtualDisplayPresent())
        {
            Console.WriteLine("    [扩展屏] 虚拟屏 HWI0000 已枚举，复用");
            return;
        }
        try
        {
            Guid g = VirtualDisplayIfaceGuid;
            uint size = 0;
            int cr = CmGetDeviceInterfaceListSizeW(out size, ref g, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr != CR_SUCCESS || size <= 1)
            {
                Console.WriteLine("    [扩展屏] 未找到虚拟显示总线驱动接口（请确认已安装 VR Glass 驱动）");
                return;
            }
            var sb = new StringBuilder((int)size);
            cr = CmGetDeviceInterfaceListW(ref g, null, sb, size, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr != CR_SUCCESS || sb.Length == 0)
            {
                Console.WriteLine("    [扩展屏] 枚举虚拟显示接口失败 (CR=" + cr + ")");
                return;
            }
            string path = sb.ToString();
            int nul = path.IndexOf('\0');
            if (nul > 0) path = path.Substring(0, nul);

            IntPtr h = CreateFileW(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero); // GENERIC_READ|WRITE, SHARE_R|W, OPEN_EXISTING
            if (h == new IntPtr(-1))
                h = CreateFileW(path, 0x80000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);      // GENERIC_READ fallback
            if (h == new IntPtr(-1))
            {
                Console.WriteLine("    [扩展屏] 打开虚拟显示接口失败 (err=" + Marshal.GetLastWin32Error() + ")");
                return;
            }
            try
            {
                byte[] buf = new byte[62];
                Buffer.BlockCopy(BitConverter.GetBytes((uint)8), 0, buf, 0, 4);   // +0 header=8
                Buffer.BlockCopy(BitConverter.GetBytes((uint)42), 0, buf, 4, 4);  // +4 SerialNo=42
                byte[] hwid = Encoding.Unicode.GetBytes("{HW}\\VirtualDisplayDevice\0");
                Buffer.BlockCopy(hwid, 0, buf, 8, hwid.Length);                   // +8 UTF-16 hardware id
                uint[] codes = { IOCTL_NOLO_PLUG, IOCTL_HUAWEI_PLUG };
                bool ok = false;
                foreach (uint code in codes)
                {
                    uint ret = 0;
                    if (DeviceIoControl(h, code, buf, (uint)buf.Length, IntPtr.Zero, 0, out ret, IntPtr.Zero))
                    {
                        Console.WriteLine("    [扩展屏] plug 成功 (IOCTL 0x" + code.ToString("X8") + ", serial=42)");
                        ok = true;
                        break;
                    }
                    Console.WriteLine("    [扩展屏] plug 尝试 IOCTL 0x" + code.ToString("X8") + " 失败 (err=" + Marshal.GetLastWin32Error() + ")");
                }
                if (ok)
                {
                    for (int i = 0; i < 20 && !CliVirtualDisplayPresent(); i++)
                        System.Threading.Thread.Sleep(500);
                    Console.WriteLine("    [扩展屏] 虚拟屏 HWI0000: " + (CliVirtualDisplayPresent() ? "已枚举 ✓" : "plug 已发，等待系统枚举"));
                }
            }
            finally { CloseHandle(h); }
        }
        catch (Exception e) { Console.WriteLine("    [扩展屏] plug 虚拟屏异常（不影响主流程）: " + e.Message); }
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
            // 打包版与启动器同目录；源码版在 desktop-mode 子目录。
            // 用 Path.Combine 逐段拼接，按平台自动选分隔符，避免硬编码反斜杠在 mono/Linux 下失效。
            string cwd = Environment.CurrentDirectory;
            string[] cands = {
                Path.Combine(ExeDir, "HwVRDesktop.exe"),
                Path.Combine(ExeDir, "desktop-mode", "HwVRDesktop.exe"),
                Path.Combine(cwd, "HwVRDesktop.exe"),
                Path.Combine(cwd, "desktop-mode", "HwVRDesktop.exe")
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

        // 醒目驱动提醒（不阻断）：未装在高亮提示后照常继续。
        WarnDriverIfMissing();

        // 与参考版 VrGlassLite 的 [0/6] 对齐：先清残留进程与强制安全模式的崩溃标记。
        // 不清这一步，SteamVR 会把刚写好的驱动再次标记 blocked_by_safe_mode。
        if (!opt.DryRun)
        {
            Console.WriteLine("[0] 清理残留进程（含其它模式 exe）与崩溃标记");
            // 不仅清 SteamVR：上一次（GUI 或另一 --mode）可能留下 HwVRDesktop/NOLO_HOME/
            // HwPCVRAssistant/CF20 等，抢占眼镜屏/端口/驱动槽位，导致本次驱动卡 Init → 108。
            StopManagedProcesses();
            ClearCrashTimestamp();
            // 本模式驱动加入 SteamVR safe mode 白名单：避免一次 watchdog abort 后
            // 永久进 safe mode 把 huaweicv1pro/cf20vive 拉黑 → 反复 108。
            EnsureDriverInSafeModeWhitelist(opt.Mode);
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
            Console.WriteLine("[5] 启动桌面投屏" + (opt.OfficialCast ? "（官方 PCCastScreen）" : "（自研 HwVRDesktop）"));
            _errors += StartCast(opt.DryRun, opt.OfficialCast);
            Console.WriteLine();
            Console.WriteLine(_errors == 0 ? "完成。" : "完成，但有 " + _errors + " 个警告（见上）。");
            return Pause(opt, _errors == 0 ? 0 : 1);
        }

        // ===== 3DoF / 6DoF：登记对应外部驱动并切换加载项 =====
        Console.WriteLine("[4] SteamVR 外部驱动（" + ModeName(opt.Mode) + "）");
        string hwDir = opt.Mode == MODE_6DOF ? EnsureHwDriverLayout() : null;
        if (opt.Mode == MODE_6DOF && hwDir != null)
        {
            // driver_huaweiVR.dll 硬编码按 <Path>\steamVRDriver\huaweiVR\bin\win64\ 找
            // VR6DOF.dll 和 data\map\Map_*.bin；不写注册表 Path 驱动 Init 会卡死。
            string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(hwDir));
            Console.WriteLine("    [6DoF] 原注册表 Path: " + (ReadHwInstallPath().Length > 0 ? ReadHwInstallPath() : "(无)"));
            WriteHwInstallPath(packRoot, DetectSteamVrDir(opt.Mode));
        }
        CheckDrivers(opt.Mode);
        if (opt.Mode == MODE_3DOF && !opt.Unregister && !opt.DryRun) EnsureDriverPatched();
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
            if (hwDir != null)
            {
                string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(hwDir));
                StartHwAssistant(packRoot, DetectSteamVrDir(opt.Mode)); // 助手改写 Path 后内部已复位
            }
        }
        else
        {
            if (!opt.NoNolo) StartNoloHome();
            // 关键：NOLO_HOME 启动时把 external_drivers 改写回它自己的驱动，挤掉本模式驱动。
            // 必须在它启动之后把 huaweicv1pro/cf20vive 重新登记回去，否则 SteamVR 找不到头显 → 108。
            RestoreDriverRegistration(opt.Mode, opt.DryRun);
            // huaweicv1pro 的 CServerDriver::Init 会读这个命名共享内存；
            // 没有它驱动会卡在 Init，最后 vrserver 报 HmdNotFound(108)。
            EnsureNoloSharedMemory();
            // 3DoF：把 SteamVR 玩家身高（chaperone standing 零点）设为 170cm，与 GUI 一致。
            if (!opt.DryRun) EnsureStandingHeight();
        }

        // 最后一道保险：PCVR 助手（若启动）可能延迟改写注册表 Path。启动 SteamVR 前
        // 写回本包根路径，确保 driver_huaweiVR.dll 按 <Path>\steamVRDriver\huaweiVR 找到
        // VR6DOF.dll 与 SLAM 地图。参考 HwPcvrGreen 同样在助手之后复位该键。
        if (opt.Mode == MODE_6DOF && hwDir != null && !opt.DryRun && !opt.Unregister)
            WriteHwInstallPath(Path.GetDirectoryName(Path.GetDirectoryName(hwDir)), DetectSteamVrDir(opt.Mode));

        if (!opt.NoSteamVr)
            StartSteamVr(opt.Mode);

        // 启动模式时 plug 出虚拟扩展屏 HWI0000（清理逻辑不变，退出/切换/连接前仍全清）
        if (!opt.DryRun && !opt.Unregister)
            CliPlugVirtualDisplay();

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

    // 虚拟显示设备 HWI0000 是否已枚举到（驱动装好且设备启用后会出现这块虚拟屏）
    static bool CliVirtualDisplayPresent()
    {
        try
        {
            for (int i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;
                if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
                var dd2 = new DISPLAY_DEVICE();
                dd2.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (EnumDisplayDevices(dd.DeviceName, 0, ref dd2, 0) &&
                    (dd2.DeviceID ?? "").IndexOf("HWI0000", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    // VR Glass 驱动是否已装（系统服务存在或虚拟屏 HWI0000 已枚举）：所有模式的地基。
    // 与 GUI 版 OfficialDriverInstalled 保持一致的判据。
    static bool CliDriverInstalled()
    {
        try
        {
            string[] names = { "virtual_display_device", "VirtualDisplayDriver" };
            foreach (string n in names)
                if (Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + n) != null)
                    return true;
        }
        catch { }
        return CliVirtualDisplayPresent();
    }

    // 醒目驱动提醒（不阻断）：未装时在控制台高亮提示，流程照常继续。
    // 命令行无 UI，不弹安装器；给出以管理员身份运行 DriverSetUp.exe 的一键安装命令。
    static void WarnDriverIfMissing()
    {
        if (CliDriverInstalled()) return;
        string setup = Path.Combine(ExeDir, "pcCastScreen", "DriverSetUp", "DriverSetUp.exe");
        Console.WriteLine("    ============================================================");
        Console.WriteLine("    【重要提醒】未安装 VR Glass 虚拟显示驱动（虚拟屏幕 + IMU USB）！");
        Console.WriteLine("    3DoF / 6DoF / 投屏 都依赖该驱动，未安装可能导致头显无画面或无法定位。");
        Console.WriteLine("    一键安装（需管理员权限）: \"" + setup + "\"");
        Console.WriteLine("    安装完成后重新运行本命令即可。");
        Console.WriteLine("    （本次仍按你的选择继续，不再阻断）");
        Console.WriteLine("    ============================================================");
    }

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

    // 官方 HwPCVRAssistant 的显示器布局（CheckDisplaySettings 实测）：
    //   虚拟屏 HWI0000 在 (vx,vy) 1920x1080 时，把眼镜屏 HWV0003 摆到 (vx, vy-1080) —— 紧贴虚拟屏正下方；
    //   没有虚拟屏时把眼镜屏放到最右侧显示器右边，避免与主屏/虚拟屏重叠，也避免鼠标滑进 VR 全屏区。
    // 这样 SteamVR 合成器在扩展桌面模式下创建的 "Headset Window" 恰好完整落在眼镜屏上（实测
    // 1920x1080 下窗口 rect = 眼镜屏 rect），不需要 3200x1600 也能点亮。
    static void ComputeGlassPosition(string glassDev, int glassH, out int tx, out int ty)
    {
        int maxRight = 0;
        string virtDev = null;
        int virtX = 0, virtY = 0;
        for (int i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;
            if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
            if (string.Equals(dd.DeviceName, glassDev, StringComparison.OrdinalIgnoreCase)) continue;
            var cur = new DEVMODE();
            cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (!EnumDisplaySettings(dd.DeviceName, ENUM_CURRENT_SETTINGS, ref cur)) continue;
            if (cur.dmPelsWidth <= 0 || cur.dmPelsHeight <= 0) continue;
            int right = cur.dmPositionX + cur.dmPelsWidth;
            if (right > maxRight) maxRight = right;
            var dd2 = new DISPLAY_DEVICE();
            dd2.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (EnumDisplayDevices(dd.DeviceName, 0, ref dd2, 0) &&
                (dd2.DeviceID ?? "").IndexOf("HWI0000", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                virtDev = dd.DeviceName; virtX = cur.dmPositionX; virtY = cur.dmPositionY;
            }
        }
        if (virtDev != null) { tx = virtX; ty = virtY - glassH; }
        else { tx = maxRight; ty = 0; }
    }

    static void ApplyDisplayMode(bool dry, bool move)
    {
        string dev = _glassDevice;
        if (dev == null) { Console.WriteLine("[3] 设置 VR Glass 显示模式：无 VR Glass 设备，跳过。"); return; }

        // 3a. 枚举驱动提供的全部模式；优先 3200x1600@90（原生面板），没有则回退 1920x1080@60。
        //     本机 AMD 驱动只暴露 1920x1080 及以下（EDID 里 3200x1600@90/@70 在，但未进模式表），
        //     官方助手 SetVRDisplayResolution 在这台机器上同样会失败，所以回退不是错误。
        var all = new List<DEVMODE>();
        for (int i = 0; ; i++)
        {
            var m = new DEVMODE();
            m.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (!EnumDisplaySettings(dev, i, ref m)) break;
            if (m.dmPelsWidth > 0 && m.dmPelsHeight > 0) all.Add(m);
        }
        if (all.Count == 0) { Console.WriteLine("[3] 设置 VR Glass 显示模式：该显示器未报告任何可用模式，保持现状。"); return; }

        var modes = new List<DEVMODE>();
        foreach (var m in all)
            if (m.dmPelsWidth == TargetWidth && m.dmPelsHeight == TargetHeight) modes.Add(m);
        DEVMODE best = new DEVMODE();
        if (modes.Count > 0)
        {
            best = modes[0];
            foreach (var m in modes)
                if (Math.Abs(m.dmDisplayFrequency - TargetHz) < Math.Abs(best.dmDisplayFrequency - TargetHz))
                    best = m;
        }
        else
        {
            var fb = new List<DEVMODE>();
            foreach (var m in all)
                if (m.dmPelsWidth == 1920 && m.dmPelsHeight == 1080) fb.Add(m);
            if (fb.Count == 0)
            {
                // 连 1920x1080 都没有：取面积最大的模式里刷新率最高的
                best = all[0];
                foreach (var m in all)
                {
                    long am = (long)m.dmPelsWidth * m.dmPelsHeight;
                    long ab = (long)best.dmPelsWidth * best.dmPelsHeight;
                    if (am > ab || (am == ab && m.dmDisplayFrequency > best.dmDisplayFrequency)) best = m;
                }
            }
            else
            {
                best = fb[0];
                foreach (var m in fb)
                    if (Math.Abs(m.dmDisplayFrequency - 60) < Math.Abs(best.dmDisplayFrequency - 60))
                        best = m;
            }
            Console.WriteLine("    该显示器未提供 " + TargetWidth + "x" + TargetHeight +
                              " 模式（AMD 驱动未把 EDID 时序放进模式表），回退 " +
                              best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency +
                              "（扩展桌面 + SteamVR Headset Window 点亮）");
        }

        int tx, ty;
        ComputeGlassPosition(dev, best.dmPelsHeight, out tx, out ty);
        Console.WriteLine("[3] 设置 VR Glass 显示模式 " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" +
                          best.dmDisplayFrequency + "  位置 " + tx + "," + ty);

        // 3b. 当前模式是否已正确
        var cur = new DEVMODE();
        cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref cur);
        bool modeOk = cur.dmPelsWidth == best.dmPelsWidth && cur.dmPelsHeight == best.dmPelsHeight &&
                      cur.dmDisplayFrequency == best.dmDisplayFrequency;
        bool posOk = cur.dmPositionX == tx && cur.dmPositionY == ty;
        Console.WriteLine("    当前: " + cur.dmPelsWidth + "x" + cur.dmPelsHeight + "@" + cur.dmDisplayFrequency +
                          "  位置 " + cur.dmPositionX + "," + cur.dmPositionY);

        if (modeOk && (!move || posOk)) { Console.WriteLine("    模式已符合，无需改动。"); return; }
        if (dry)
        {
            if (!modeOk)
                Console.WriteLine("    [演练] 将切换到 " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency);
            if (move && !posOk)
                Console.WriteLine("    [演练] 将把显示器移到 " + tx + "," + ty);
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
            pos.dmPositionX = tx;
            pos.dmPositionY = ty;
            pos.dmFields = DM_POSITION;
            long rc2 = ChangeDisplaySettingsEx(dev, ref pos, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            Console.WriteLine(rc2 == DISP_CHANGE_SUCCESSFUL
                ? "    已移动到 " + tx + "," + ty
                : "    设置位置失败，返回码 " + rc2 + "（可手动在显示设置里拖动）");
        }
    }

    // ---------------- 步骤 4：SteamVR 驱动登记 ----------------

    static void CheckDrivers(int mode)
    {
        Console.WriteLine("    VR Glass 系统驱动(虚拟显示/IMU): " + (CliDriverInstalled() ? "已安装" : "未安装（所有模式都无法使用，请先运行 pcCastScreen\\DriverSetUp\\DriverSetUp.exe）")
            + "  虚拟屏 HWI0000: " + (CliVirtualDisplayPresent() ? "已枚举" : "未枚举"));
        string reg = FindVrPathReg();
        if (reg == null) { Console.WriteLine("    未找到 SteamVR（vrpathreg.exe）。"); _errors++; return; }
        Console.WriteLine("    " + reg);
        string dir = DriverDirForMode(mode);
        if (dir == null) { Console.WriteLine("    " + ModeName(mode) + " 模式无需外部驱动登记。"); return; }
        bool ok = IsDriverListed(dir);
        Console.WriteLine("    " + Path.GetFileName(dir) + " 已登记: " + (ok ? "是" : "否"));
    }

    // 破解点（2026-12-15）：driver_huaweicv1pro.dll 的 CServerDriver 构造函数用 NVAPI 枚举显示器
    // （懒加载 nvapi64.dll）。AMD 机器无 nvapi64.dll → 查询必失败 → 失败分支绕过重试上限、
    // 每 1.5s 重试一次永不退出 → ~14 次后撞 SteamVR 21s watchdog → safe mode 拉黑 → 108。
    // 把 `75 05`（jne）改成 `EB 22`（jmp 循环出口），21.33s 降到 ~1.5s。
    static void EnsureDriverPatched()
    {
        string dir = DriverDirForMode(MODE_3DOF);
        if (dir == null) return;
        string dll = Path.Combine(dir, @"bin\win64\driver_huaweicv1pro.dll");
        if (!File.Exists(dll)) return;
        try
        {
            byte[] sig = { 0x75, 0x05, 0x83, 0xFB, 0x03, 0x7E, 0x1D };
            byte[] fix = { 0xEB, 0x22, 0x83, 0xFB, 0x03, 0x7E, 0x1D };
            byte[] data = File.ReadAllBytes(dll);
            int at = IndexOfBytes(data, fix, 0);
            if (at >= 0) { Console.WriteLine("    驱动补丁：NVAPI 无限重试已修补，跳过。"); return; }
            at = IndexOfBytes(data, sig, 0);
            if (at < 0) { Console.WriteLine("    驱动补丁：未匹配特征码（驱动可能已升级），跳过。"); return; }
            string bak = dll + ".vrglass.bak";
            if (!File.Exists(bak)) File.Copy(dll, bak, false);
            Array.Copy(fix, 0, data, at, fix.Length);
            File.WriteAllBytes(dll, data);
            Console.WriteLine("    驱动补丁：已修补 NVAPI 无限重试 @0x" + at.ToString("X") + "（21s→1.5s）。");
        }
        catch (Exception e) { Console.WriteLine("    驱动补丁失败: " + e.Message); }
    }

    static int IndexOfBytes(byte[] hay, byte[] needle, int start)
    {
        for (int i = Math.Max(0, start); i + needle.Length <= hay.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++)
                if (hay[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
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
        // 候选顺序：①启动器自身目录下的 driver\cf20vive（发布包自带的新编译双柄驱动）
        // ②配置指向的外部 CF20 包里的 driver\cf20vive（兼容用户既有安装）。
        // 只按「目录存在」判定会登记到老安装里的旧版单手柄 dll —— 它丢弃 hand=1 的帧，
        // SteamVR 就只有右手图标。这里按 dll 内容优先选含左手的双柄版。
        var candidates = new List<string>();
        string local = Path.Combine(ExeDir, @"driver\cf20vive");
        if (Directory.Exists(local)) candidates.Add(local);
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
                    if (Directory.Exists(dir) && !candidates.Contains(dir)) candidates.Add(dir);
                }
            }
        }
        catch { }
        string fallback = null;
        foreach (string dir in candidates)
        {
            if (Cf20DriverSupportsDualHand(dir)) return dir;
            if (fallback == null) fallback = dir;
        }
        return fallback;
    }

    // 双柄版 dll 含左手序列号 "CF20-VIVE-LEFT"；旧版单手柄 dll 没有，会丢弃左手帧不回 ACK。
    static bool Cf20DriverSupportsDualHand(string driverDir)
    {
        try
        {
            string dll = Path.Combine(driverDir, @"bin\win64\driver_cf20vive.dll");
            if (!File.Exists(dll)) return false;
            byte[] data = File.ReadAllBytes(dll);
            const string marker = "CF20-VIVE-LEFT";
            for (int i = 0; i <= data.Length - marker.Length; i++)
            {
                int j = 0;
                while (j < marker.Length && data[i + j] == (byte)marker[j]) j++;
                if (j == marker.Length) return true;
            }
            return false;
        }
        catch { return false; }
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

    // NOLO_HOME 启动时会直接改写 openvrpaths.vrpath 的 external_drivers，把启动器登记的
    // huaweicv1pro/cf20vive 挤掉，换成它自己的 NoloAllDrivers\driver\ 与 NoloAllDrivers\nolo\。
    // 结果 SteamVR 只加载 NOLO 官方驱动（还会被安全模式 block）→ 找不到头显 → 108。
    // 因此在 StartNoloHome() 之后必须把当前模式驱动重新写回，并移除 NOLO 官方两条登记。
    static void RestoreDriverRegistration(int mode, bool dry)
    {
        string keep = DriverDirForMode(mode);
        string keepCf = mode == MODE_3DOF ? FindCf20DriverDir() : null;
        if (dry) { Console.WriteLine("    [演练] NOLO_HOME 启动后恢复驱动登记"); return; }
        try
        {
            string f = FindOpenVrPaths();
            if (f == null || !File.Exists(f)) return;
            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            object v;
            if (root == null || !root.TryGetValue("external_drivers", out v)) return;
            var arr = v as System.Collections.IEnumerable;
            if (arr == null || v is string) return;
            var kept = new List<object>();
            bool hasKeep = false, hasCf = keepCf == null;
            foreach (object o in arr)
            {
                string s = o as string;
                if (s == null) continue;
                string n = NormalizePath(s);
                // 丢弃 NOLO_HOME 官方驱动登记（它们抢 HMD 且会被 block）
                if (n.IndexOf("NoloAllDrivers", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (!string.IsNullOrEmpty(keep) && n == NormalizePath(keep)) { hasKeep = true; kept.Add(o); continue; }
                if (!string.IsNullOrEmpty(keepCf) && n == NormalizePath(keepCf)) { hasCf = true; kept.Add(o); continue; }
            }
            if (!string.IsNullOrEmpty(keep) && !hasKeep) kept.Insert(0, keep);
            if (!string.IsNullOrEmpty(keepCf) && !hasCf) kept.Add(keepCf);
            root["external_drivers"] = kept.ToArray();
            File.WriteAllText(f, ser.Serialize(root), new UTF8Encoding(false));
            Console.WriteLine("    NOLO_HOME 启动后已恢复本模式驱动登记（移除 NOLO 官方驱动 " +
                              (kept.Count) + " 条保留）");
        }
        catch (Exception e) { Console.WriteLine("    恢复驱动登记失败: " + e.Message); }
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

    // ---------------- 投屏模块：启动 HwVRDesktop / 官方 PCCastScreen ----------------

    // 官方投屏目录与程序：<包根>\pcCastScreen\PCCastScreen.exe
    static string OfficialCastExePath()
    {
        string p = Path.Combine(ExeDir, "pcCastScreen", "PCCastScreen.exe");
        return File.Exists(p) ? p : null;
    }

    static int StartCast(bool dry, bool official)
    {
        if (official) return StartOfficialCast(dry);
        // 两种投屏互斥：启动自研前先结束官方投屏。
        if (!dry) StopProcessByName("PCCastScreen");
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

    // 官方投屏：写注册表 Path 指向包根（满足 HwPCVR.dll 的 \PCCastScreen\... 依赖），再启动
    static int StartOfficialCast(bool dry)
    {
        string exe = OfficialCastExePath();
        if (exe == null) { Console.WriteLine("    未找到官方投屏 pcCastScreen\\PCCastScreen.exe；请确认组件已随包解压。"); return 1; }
        // 两种投屏互斥：启动官方前先结束自研投屏。
        if (!dry) StopProcessByName("HwVRDesktop");
        if (Process.GetProcessesByName("PCCastScreen").Length > 0)
        {
            Console.WriteLine("    PCCastScreen 已在运行，不重复启动。");
            return 0;
        }
        if (dry) { Console.WriteLine("    [演练] 将启动 " + exe); return 0; }
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(HwPcvrRegKey))
                k.SetValue("Path", ExeDir, Microsoft.Win32.RegistryValueKind.String);
        }
        catch (Exception e) { Console.WriteLine("    写注册表 Path 失败: " + e.Message); }
        try
        {
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false });
            Console.WriteLine("    已启动官方投屏 PCCastScreen.exe（华为原生桌面投屏直出眼镜屏）。");
            string setup = Path.Combine(ExeDir, "pcCastScreen", "DriverSetUp", "DriverSetUp.exe");
            if (File.Exists(setup))
                Console.WriteLine("    若眼镜屏无画面，请先以管理员身份运行 pcCastScreen\\DriverSetUp\\DriverSetUp.exe 安装 VR Glass 驱动。");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("    启动官方投屏失败: " + e.Message); return 1; }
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

    // 递归删除字典树里所有 blocked_by_safe_mode 键，返回删除个数。
    static int RemoveSafeModeRecursive(Dictionary<string, object> d)
    {
        int n = 0;
        if (d == null) return 0;
        if (d.Remove("blocked_by_safe_mode")) n++;
        var vals = new List<object>(d.Values);
        foreach (object o in vals)
        {
            var sub = o as Dictionary<string, object>;
            if (sub != null) n += RemoveSafeModeRecursive(sub);
            else
            {
                var arr = o as System.Collections.IEnumerable;
                if (arr != null && !(o is string))
                    foreach (object item in arr)
                    {
                        var sd = item as Dictionary<string, object>;
                        if (sd != null) n += RemoveSafeModeRecursive(sd);
                    }
            }
        }
        return n;
    }

    // 把本模式驱动加入 SteamVR 的 safe mode 白名单。
    // vrserver 从 resources/safe_mode_driver_whitelist.json 读取白名单：一旦上次 watchdog
    // abort 留下 crash 记录，SteamVR 会进 safe mode，只加载白名单里的驱动。huaweicv1pro /
    // huaweiVR / cf20vive 默认都不在名单里，必被 block → 108。加入后即使误入 safe mode
    // 也能加载本模式驱动，打破「卡一次→永远 safe mode」的死循环。
    static void EnsureDriverInSafeModeWhitelist(int mode)
    {
        var names = new List<string>();
        if (mode == MODE_6DOF) names.Add("huaweiVR");
        else
        {
            names.Add("huaweicv1pro");
            names.Add("cf20vive"); // 3DoF 手柄驱动，safe mode 下也要能加载
        }
        var ser = new JavaScriptSerializer();
        var dirs = new List<string>(ReadPathArray("runtime"));
        if (!string.IsNullOrEmpty(_steamVrDir)) dirs.Add(_steamVrDir);
        // 常见 SteamVR 安装位置兜底（配置文件未登记时）
        string steam = null;
        try { steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string; } catch { }
        if (!string.IsNullOrEmpty(steam))
            dirs.Add(Path.Combine(steam, @"steamapps\common\SteamVR"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rt in dirs)
        {
            if (string.IsNullOrEmpty(rt) || !seen.Add(rt)) continue;
            string f = Path.Combine(rt, @"resources\safe_mode_driver_whitelist.json");
            try
            {
                if (!File.Exists(f)) continue;
                var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                if (d == null) continue;
                object v;
                if (!d.TryGetValue("drivers", out v)) continue;
                var arr = v as System.Collections.IEnumerable;
                if (arr == null || v is string) continue;
                var list = new List<object>();
                var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in arr)
                {
                    string s = o as string;
                    if (s == null) continue;
                    list.Add(o);
                    have.Add(s);
                }
                bool changed = false;
                foreach (string nm in names)
                    if (!have.Contains(nm)) { list.Add(nm); changed = true; }
                if (!changed) continue;
                d["drivers"] = list.ToArray();
                string bak = f + ".vrglass.bak";
                try { if (!File.Exists(bak)) File.Copy(f, bak, true); } catch { }
                File.WriteAllText(f, ser.Serialize(d), new UTF8Encoding(false));
                Console.WriteLine("    已将本模式驱动加入 safe mode 白名单: " + string.Join(", ", names.ToArray()));
            }
            catch (Exception e) { Console.WriteLine("    白名单更新失败(" + f + "): " + e.Message); }
        }
    }

    // SteamVR 崩溃过的驱动会被标记 blocked_by_safe_mode，即使 enable=true 也跳过加载。
    // 启动前清掉所有驱动的封锁（含 NOLO 官方驱动）；enable 状态由 SetAddonsForMode 按模式决定。
    static void ClearSafeModeBlocks() { ClearSafeModeBlocks(false); }

    static void ClearSafeModeBlocks(bool force)
    {
        if (!force && SteamVrActuallyRunning())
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
                // 递归清理所有层的 blocked_by_safe_mode：驱动键可能在任意顶层组下，
                // 且 NOLO_HOME 的 nolo/nolo_vr 也会被 block，不能只查 ManagedAddons 三个键。
                int removed = RemoveSafeModeRecursive(d);
                if (removed == 0) continue;
                fixedKeys.Add("共 " + removed + " 处");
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
            // 持有者比 SteamVR 先起：先等 vrserver 出现（最多 120 秒），再跟随它的生命周期。
            // 驱动首次 MapViewOfFile 之后自己也会挂住这段映射，但重启 SteamVR 时旧映射可能
            // 已被销毁，所以持有者不能写死一个短超时（原实现固定 180 秒，慢启动会失败）。
            int waited = 0;
            while (waited < 240 && Process.GetProcessesByName("vrserver").Length == 0)
            {
                System.Threading.Thread.Sleep(500);
                waited++;
            }
            for (int i = 0; i < 1800; i++)
            {
                System.Threading.Thread.Sleep(1000);
                if (Process.GetProcessesByName("vrserver").Length == 0) break;
            }
            map.Dispose();
        }
        catch { }
    }

    // 结束上一轮遗留的共享内存持有者（它活着会锁住临时副本，且旧副本可能是旧版本）。
    static void StopNoloHolder()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("VrGlassOneClick-nolo-holder"))
            {
                try { p.Kill(); p.WaitForExit(2000); } catch { }
                p.Dispose();
            }
        }
        catch { }
    }

    // 3DoF 玩家身高：写 openvrpaths 登记的 config 目录里真实存在的 chaperone_info.vrchap，
    // standing.translation = 0,+1.70,0（该驱动原点在头显处，Y 取正值才把地板压到脚下）。
    // 旧实现只写 %LOCALAPPDATA%\openvr\config\（不存在），身高从未生效。
    static void EnsureStandingHeight()
    {
        const double meters = 1.70;
        try
        {
            var cands = new List<string>();
            foreach (string dir in ReadPathArray("config"))
                if (!string.IsNullOrEmpty(dir)) cands.Add(Path.Combine(dir, "chaperone_info.vrchap"));
            cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                   @"openvr\config\chaperone_info.vrchap"));
            string f = null;
            foreach (string p in cands) { if (File.Exists(p)) { f = p; break; } }
            if (f == null) { Console.WriteLine("    玩家身高：chaperone_info.vrchap 未生成，跳过"); return; }

            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            object uObj;
            if (root == null || !root.TryGetValue("universes", out uObj) || uObj == null)
            { Console.WriteLine("    玩家身高：chaperone 解析失败，跳过"); return; }
            int n = 0;
            foreach (object u in (uObj as System.Collections.IEnumerable) ?? new object[0])
            {
                var uni = u as Dictionary<string, object>;
                if (uni == null) continue;
                object sObj;
                Dictionary<string, object> st = null;
                if (uni.TryGetValue("standing", out sObj)) st = sObj as Dictionary<string, object>;
                if (st == null) st = new Dictionary<string, object>();
                st["translation"] = new object[] { 0.0, meters, 0.0 };
                uni["standing"] = st;
                n++;
            }
            if (n == 0) { Console.WriteLine("    玩家身高：chaperone 无 standing 段，跳过"); return; }
            File.WriteAllText(f, ser.Serialize(root), new UTF8Encoding(false));
            Console.WriteLine("    玩家身高已设为 " + (meters * 100).ToString("0") + "cm（standing 零点 0,+1.70,0）");
            Console.WriteLine("    写入: " + f);
        }
        catch (Exception e) { Console.WriteLine("    玩家身高设置失败: " + e.Message); }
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
                    // 上一轮的持有者可能还活着并锁住临时副本：先结束它再覆盖，
                    // 否则 File.Copy 抛异常会退化成直接启动旧副本（旧版不支持 --hold-nolo，
                    // 会当成一次完整 3DoF 启动，等于重复拉起整套环境）。
                    StopNoloHolder();
                    string runExe = exe;
                    try { File.Copy(exe, holderExe, true); runExe = holderExe; }
                    catch { }
                    if (File.Exists(payloadSrc)) File.Copy(payloadSrc, payloadTmp, true);
                    Process.Start(new ProcessStartInfo(runExe, "--hold-nolo")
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

    // 按名结束单个进程（投屏引擎互斥用）：多轮重试，返回结束数量。
    static int StopProcessByName(string name)
    {
        int killed = 0;
        for (int round = 0; round < 3; round++)
        {
            int n = 0;
            Process[] ps;
            try { ps = Process.GetProcessesByName(name); } catch { break; }
            foreach (Process p in ps)
            {
                n++;
                try { p.Kill(); } catch { }
                p.Dispose();
            }
            killed += n;
            if (n == 0) break;
            System.Threading.Thread.Sleep(500);
        }
        if (killed > 0) Console.WriteLine("    已结束互斥投屏进程 " + name + "（" + killed + " 个）");
        return killed;
    }

    // 启动前的全量清理：三种模式拉起过的所有进程都结束，避免跨模式残留干扰。
    // 与 StartSteamVr 内安全模式重试用的 StopSteamVrProcesses 分开：那里只应停 SteamVR，
    // 不能误杀本次刚拉起的 NOLO_HOME / CF20 / 6DoF 助手。
    static void StopManagedProcesses()
    {
        foreach (string n in ManagedProcessNames)
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(n))
                {
                    try { p.Kill(); } catch { }
                    p.Dispose();
                }
            }
            catch { }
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
            // 强制清：残留的 0 线程 vrserver 空壳会让 SteamVrActuallyRunning() 误判为仍在运行。
            ClearSafeModeBlocks(true);
            // NOLO_HOME 可能在这 2 秒里又改写了 external_drivers，再恢复一次登记。
            RestoreDriverRegistration(mode, false);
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
                // 成功标志：驱动注册出头显即可提前结束等待（Init→Activate 打补丁后仅 ~1.5s）
                if (seg.IndexOf("Active HMD set to huaweicv1pro", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("Active HMD set to huaweiVR", StringComparison.OrdinalIgnoreCase) >= 0) break;
            }
        }
        if (seg.Length == 0)
        {
            Console.WriteLine("    vrserver.txt 未产生新内容：SteamVR 可能复用了已有实例，请完全退出 SteamVR 后重试");
            return 0;
        }
        int cut = seg.LastIndexOf("SetCurrentBinDirectory", StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) seg = seg.Substring(cut);
        // 成功优先判定：拿到 Active HMD 就不再按「Init 未完成」误报
        if (seg.IndexOf("Active HMD set to huaweicv1pro", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Console.WriteLine("    SteamVR 已生效：huaweicv1pro 已注册为当前头显");
            return 0;
        }
        if (seg.IndexOf("Active HMD set to huaweiVR", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Console.WriteLine("    SteamVR 已生效：huaweiVR 已注册为当前头显");
            return 0;
        }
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
  --mode cast        投屏：桌面镜像直出眼镜屏（不启动 SteamVR）
                      默认自研 HwVRDesktop；加 --cast-engine official 用官方 PCCastScreen

提醒：所有模式都依赖 VR Glass 系统驱动（虚拟显示 + IMU USB），未装会高亮提醒。
      若头显无画面/无法定位，请以管理员身份运行 pcCastScreen\DriverSetUp\DriverSetUp.exe 安装。

选项:
  --check            只体检，不改任何东西
  --dry-run          演练：打印将要执行的改动
  --no-display       不修改分辨率
  --move             额外把 VR Glass 显示器移到 0,-1600
  --no-nolo          不启动 NOLO_HOME.exe（默认行为，仅 3DoF 相关）
  --with-nolo        显式启动 NOLO_HOME.exe（兼容旧环境）
  --no-steamvr       不启动 SteamVR
  --steamvr-dir DIR  指定 SteamVR 目录（6DoF 自定义版本用；含 bin\win64\vrmonitor.exe）
  --cast-engine official  投屏用官方 PCCastScreen（需先用 DriverSetUp.exe 安装 VR Glass 驱动）
  --unregister       从 SteamVR 移除当前模式的驱动登记
  --no-pause         结束不等待按键
  -h, --help         显示本帮助
");
    }

    sealed class Options
    {
        public bool Check, DryRun, NoDisplay, Move, NoSteamVr, Unregister, NoPause, Help, NoElevate;
        // NOLO_HOME 已非必需：启动器自己伪造驱动所需的 ALVR 共享内存并接管驱动登记。
        // 默认不启动；只有显式 --with-nolo 才拉起（兼容需要它做追踪的旧环境）。
        public bool NoNolo = true;
        // 内部用：由主进程拉起的共享内存持有者，主进程退出后仍维持驱动所需映射
        public bool HoldNolo;
        public string SteamVrDir = "";
        public int Mode = MODE_3DOF;
        public bool OfficialCast;   // --cast-engine official：用官方 PCCastScreen 投屏（需先装驱动）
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
                    case "--with-nolo": NoNolo = false; break;
                    case "--no-steamvr": NoSteamVr = true; break;
                    case "--steamvr-dir":
                        if (i + 1 < a.Length) SteamVrDir = a[++i];
                        break;
                    case "--cast-engine":
                        if (i + 1 < a.Length) OfficialCast = IsOfficialCast(a[++i]);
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

        static bool IsOfficialCast(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == "official" || v == "官方" || v == "hw" || v == "1";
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
