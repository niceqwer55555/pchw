using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

// HUAWEI VR Glass + NOLO 一键启动器
// 复刻 NOLO HOME (Nolo_Device.dll / driver_huaweicv1pro.dll) 的启动链路：
//   1. 检测 VR Glass（显示器 HWV0003 / USB HID VID_12D1&PID_1092）
//   2. NVIDIA 驱动白名单 nvlddmkm\1641970VRWhiteList = "HWV,*;"（一次性，需重启生效）
//   3. 把 VR Glass 显示器分辨率固定为 3200x1600@90，并移到 0,-1600（NOLO 的 MoveMonitor）
//   4. 用 vrpathreg 登记 SteamVR 外部驱动 huaweicv1pro
//   5. 启动 NOLO_HOME.exe（NOLO 追踪/IMU 使能服务）
//   6. 拉起 SteamVR
internal static class Program
{
    const string GlassMonitorTag = "HWV0003";
    const string GlassHidId = "HID\\VID_12D1&PID_1092";
    const int TargetWidth = 3200;
    const int TargetHeight = 1600;
    const int TargetHz = 90;
    const int TargetX = 0;
    const int TargetY = -1600;

    static readonly string NoloRoot = @"C:\Program Files (x86)\NOLO HOME";
    static readonly string NoloDriverDir = Path.Combine(NoloRoot, @"NoloAllDrivers\huaweicv1pro");

    static bool _admin;
    static int _errors;

    static int Main(string[] argv)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var opt = new Options(argv);
        if (opt.Help) { PrintUsage(); return 0; }

        _admin = IsAdmin();
        Console.WriteLine("=== HUAWEI VR Glass 一键启动 (NOLO 方案) ===");
        Console.WriteLine("管理员权限: " + (_admin ? "是" : "否"));

        if (opt.Check)
        {
            CheckHardware();
            CheckDrivers();
            return _errors == 0 ? 0 : 1;
        }

        if (!_admin && !opt.NoElevate)
        {
            Console.WriteLine("需要管理员权限，正在提升……");
            Elevate(argv);
            return 0;
        }

        bool glassOk = CheckHardware();
        EnsureNvidiaWhitelist(opt.DryRun);

        if (glassOk && !opt.NoDisplay)
            ApplyDisplayMode(opt.DryRun, opt.Move);

        CheckDrivers();
        RegisterDriver(opt.DryRun, opt.Unregister);

        if (opt.Unregister)
        {
            Console.WriteLine("已请求解除驱动登记。");
            return Pause(opt, 0);
        }

        if (!opt.NoNolo)
            StartNoloHome();

        if (!opt.NoSteamVr)
            StartSteamVr();

        Console.WriteLine();
        Console.WriteLine(_errors == 0 ? "完成。" : "完成，但有 " + _errors + " 个警告（见上）。");
        return Pause(opt, _errors == 0 ? 0 : 1);
    }

    // ---------------- 步骤 1：硬件检测 ----------------

    static bool CheckHardware()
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

        bool hid = PnpExists("%VID_12D1&PID_1092%");
        Console.WriteLine("    HID IMU (VID_12D1&PID_1092): " + (hid ? "OK" : "缺失"));
        if (!hid) _errors++;
        return glass;
    }

    static string _glassDevice;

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

    static void CheckDrivers()
    {
        Console.WriteLine("[4] SteamVR 外部驱动");
        string reg = FindVrPathReg();
        if (reg == null) { Console.WriteLine("    未找到 SteamVR（vrpathreg.exe）。"); _errors++; return; }
        Console.WriteLine("    " + reg);
        string cfgPath = FindOpenVrPaths();
        bool ok = cfgPath != null && File.ReadAllText(cfgPath).IndexOf("huaweicv1pro", StringComparison.OrdinalIgnoreCase) >= 0;
        Console.WriteLine("    huaweicv1pro 已登记: " + (ok ? "是" : "否"));
    }

    static void RegisterDriver(bool dry, bool unregister)
    {
        string reg = FindVrPathReg();
        if (reg == null) { Console.WriteLine("[4] 跳过：未找到 SteamVR。"); return; }
        if (!Directory.Exists(NoloDriverDir)) { Console.WriteLine("[4] 跳过：未找到 " + NoloDriverDir); return; }

        bool registered = IsDriverListed(NoloDriverDir);
        if (unregister)
        {
            if (!registered) { Console.WriteLine("    未登记，无需移除。"); return; }
        }
        else if (registered)
        {
            Console.WriteLine("    已登记，跳过。");
            return;
        }

        string arg = (unregister ? "removedriver " : "adddriver ") + "\"" + NoloDriverDir.TrimEnd('\\') + "\"";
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

    // ---------------- 步骤 5/6：启动进程 ----------------

    static void StartNoloHome()
    {
        Console.WriteLine("[5] NOLO HOME（追踪 + IMU 使能）");
        var running = Process.GetProcessesByName("NOLO_HOME");
        if (running.Length > 0) { Console.WriteLine("    已在运行，复用。"); return; }
        string exe = Path.Combine(NoloRoot, "NOLO_HOME.exe");
        if (!File.Exists(exe)) { Console.WriteLine("    未找到 " + exe); _errors++; return; }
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
        try
        {
            // 与 NOLO 一致：走 steam:// 协议，交给 Steam 拉起 vrmonitor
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
        Console.WriteLine(@"VrGlassOneClick.exe  —— HUAWEI VR Glass (NOLO 方案) 一键启动

用法: VrGlassOneClick.exe [选项]
  --check            只体检，不改任何东西
  --dry-run          演练：打印将要执行的改动
  --no-display       不修改分辨率
  --move             额外把 VR Glass 显示器移到 0,-1600（NOLO 默认布局）
  --no-nolo          不启动 NOLO_HOME.exe
  --no-steamvr       不启动 SteamVR
  --unregister       从 SteamVR 移除 huaweicv1pro 驱动登记
  --no-pause         结束不等待按键
  -h, --help         显示本帮助
");
    }

    sealed class Options
    {
        public bool Check, DryRun, NoDisplay, Move, NoNolo, NoSteamVr, Unregister, NoPause, Help, NoElevate;
        public Options(string[] a)
        {
            foreach (var s in a)
            {
                switch (s)
                {
                    case "--check": Check = true; break;
                    case "--dry-run": DryRun = true; break;
                    case "--no-display": NoDisplay = true; break;
                    case "--move": Move = true; break;
                    case "--no-nolo": NoNolo = true; break;
                    case "--no-steamvr": NoSteamVr = true; break;
                    case "--unregister": Unregister = true; break;
                    case "--no-pause": NoPause = true; break;
                    case "--elevated": NoElevate = true; break;
                    case "-h": case "--help": Help = true; break;
                }
            }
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
