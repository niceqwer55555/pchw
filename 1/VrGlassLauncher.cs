using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

// HUAWEI VR Glass 图形化启动器
// 流程与 NOLO HOME 一致：显示模式 -> NVIDIA 白名单 -> SteamVR 驱动登记 -> NOLO_HOME -> 自选 SteamVR
// 额外支持：连接前先启动 CF20 控制器（飞鼠/触摸板/Xbox/Vive 四模式）
internal static class Program
{
    // 让 WinForms 拿到真实物理像素，避免高 DPI 下被系统虚拟化成 125%/150% 的假分辨率。
    // PER_MONITOR_AWARE_V2 = -4；老系统不支持时退回 SetProcessDPIAware。
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    static void EnableDpiAwareness()
    {
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
        catch (EntryPointNotFoundException) { }   // Win8.1 及更早
        catch (DllNotFoundException) { }
        catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        EnableDpiAwareness();

        if (args.Length > 0 && args[0] == "--clean")
        {
            var lines = new List<string>();
            int left = MainForm.CleanupSteamVrProcesses(delegate(string s) { lines.Add(s); });
            string f = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "vrglass_clean.txt");
            File.WriteAllText(f, string.Join("\r\n", lines.ToArray()) + "\r\n残留: " + left, new UTF8Encoding(false));
            return;
        }

        if (args.Length > 0 && (args[0] == "--check" || args[0] == "-c"))
        {
            var lines = new List<string>();
            int e = MainForm.CheckAll(delegate(string s) { lines.Add(s); });
            lines.Add("错误数: " + e);
            string outFile = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "vrglass_check.txt");
            File.WriteAllText(outFile, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));
            return;
        }

        if (args.Length > 0 && (args[0] == "--connect" || args[0] == "-x"))
        {
            string outFile = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "vrglass_connect.txt");
            MainForm.RunConnectCli(outFile);
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (!MainForm.IsAdmin())
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" };
            try { Process.Start(psi); }
            catch
            {
                MessageBox.Show("需要管理员权限才能修改显示模式与显卡白名单。", "VR Glass 启动器",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return;
        }

        Application.Run(new MainForm());
    }
}

internal sealed partial class MainForm : Form
{
    // ---------------- 常量 ----------------
    const string GlassMonitorTag = "HWV0003";
    const int TargetWidth = 3200;
    const int TargetHeight = 1600;
    const int TargetHz = 90;

    // 界面布局按这套逻辑尺寸定义（96 DPI）。运行时按屏幕可用区 + 实际 DPI 等比缩放，
    // 保证 1280x720/1080p 小屏和 125%/150% 高 DPI 下按钮不被裁掉。
    const int DesignClientWidth = 880;
    // 加高以容纳底部「游戏库」面板（y=1232..1442，3DoF/6DoF 共用）
    const int DesignClientHeight = 1462;

    // 运行模式（三模块，可随意切换；SteamVR 加载项随模式切换）：
    //   0 = 3DoF：NOLO huaweicv1pro 头显 + CF20 手柄 + SteamVR
    //   1 = 6DoF：华为官方 huaweiVR 头显 + 华为原生光学手柄 + SteamVR（CF20 不参与）
    //   2 = 投屏：HwVRDesktop 桌面镜像直出眼镜屏，不启动 SteamVR、禁用全部驱动
    const int MODE_3DOF = 0, MODE_6DOF = 1, MODE_CAST = 2;

    // ==== CF20 驱动加载检测：查询 UDP 端口监听者 PID（判断 cf20vive 是否被 SteamVR 加载）====
    // 移植自上游 AntennaBaobao/CF20-Controller 的 steamvr.py::_listener_pid。
    // 驱动加载成功后会 bind 127.0.0.1:47620；若该端口的监听者正是 vrserver，则驱动已生效。
    [StructLayout(LayoutKind.Sequential)]
    struct MIB_UDPROW_OWNER_PID
    {
        public uint dwLocalAddr;   // 网络字节序
        public uint dwLocalPort;   // 网络字节序（低 16 位为端口）
        public uint dwOwningPid;
    }
    const int UDP_TABLE_OWNER_PID = 1;
    const int AF_INET = 2;
    const int VIVE_PORT = 47620;
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref uint pdwSize,
        bool bOrder, uint ulAf, uint TableClass, uint Reserved);

    // 华为官方 6DoF 驱动目录（随包分发 driver\huaweiVR，含头显 + 原生左右手柄的 SLAM 驱动）
    static string HuaweiVrDriverDir
    {
        get
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(exeDir)) return "";
            // 驱动登记用 steamVRDriver\huaweiVR（与注册表 Path 拼出的路径一致）；
            // 老版本只有 driver\huaweiVR 时回退到它。优先选真正带驱动 DLL 的那份，
            // 避免源码包里空目录抢先命中。
            string s = Path.Combine(exeDir, @"steamVRDriver\huaweiVR");
            string d = Path.Combine(exeDir, @"driver\huaweiVR");
            string dll = @"bin\win64\driver_huaweiVR.dll";
            if (File.Exists(Path.Combine(s, dll))) return s;
            if (File.Exists(Path.Combine(d, dll))) return d;
            if (Directory.Exists(s)) return s;
            return Directory.Exists(d) ? d : "";
        }
    }

    // driver_huaweiVR.dll 固定按 <注册表Path>\steamVRDriver\huaweiVR\bin\win64 找
    // VR6DOF.dll 和 SLAM 地图。历史发布包只带了 driver\huaweiVR，注册表 Path 指向包根后
    // 该路径不存在 → Init 卡 21 秒 → watchdog → 108。这里在包根补齐目录布局（只补一次）。
    static string EnsureHwDriverLayout(Action<string> log)
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.IsNullOrEmpty(exeDir)) return "";
        string dll = @"bin\win64\driver_huaweiVR.dll";
        string target = Path.Combine(exeDir, @"steamVRDriver\huaweiVR");
        string fallback = Path.Combine(exeDir, @"driver\huaweiVR");
        if (File.Exists(Path.Combine(target, dll))) return target;
        if (!File.Exists(Path.Combine(fallback, dll)))
            return Directory.Exists(target) ? target : (Directory.Exists(fallback) ? fallback : "");
        try
        {
            CopyDirectory(fallback, target);
            if (File.Exists(Path.Combine(target, dll)))
            {
                log("    [6DoF] 已补齐 steamVRDriver\\huaweiVR 布局（驱动按注册表 Path 固定查找该目录）");
                return target;
            }
            return fallback;
        }
        catch (Exception e)
        {
            log("    [6DoF] 补齐 steamVRDriver\\huaweiVR 失败: " + e.Message);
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

    // 同一个 huaweiVR 驱动可能同时存在 driver\ 与 steamVRDriver\ 两份；
    // 升级用户可能登记过旧路径。切换布局后要把另一份注销，避免驱动被加载两次。
    static string AlternateHwDriverDir(string dir)
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.IsNullOrEmpty(exeDir) || string.IsNullOrEmpty(dir)) return "";
        string s = Path.Combine(exeDir, @"steamVRDriver\huaweiVR");
        string d = Path.Combine(exeDir, @"driver\huaweiVR");
        if (Normalize(dir) == Normalize(s)) return d;
        if (Normalize(dir) == Normalize(d)) return s;
        return "";
    }

    // 6DoF 关键：driver_huaweiVR.dll 从注册表读安装根目录，而不是从自身路径推断。
    // 参考版逆向结论：HKCU\SOFTWARE\HuaweiPCVRAssistant\Path 指向驱动包根（含 steamVRDriver\huaweiVR）。
    // 不写这个键，驱动 Init 会去找助手自己的目录，找不到 data\map\Map_*.bin（SLAM 地图），卡死到 watchdog 超时。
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

    static void WriteHwInstallPath(string packRoot, string steamVrDir, Action<string> log)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(HwPcvrRegKey))
            {
                k.SetValue("Path", packRoot, RegistryValueKind.String);
                if (!string.IsNullOrEmpty(steamVrDir))
                    k.SetValue("SteamVRInstalledPath", steamVrDir, RegistryValueKind.String);
                // 参考 HwPcvrGreen：driver_huaweiVR.dll 首启时要读 XmlStatus 决定
                // 是否按 vrglass-handler.xml（相机/手柄标定）初始化 SLAM。缺这个键
                // 时即使 Path 正确也可能停在 HwSlamApi 之前。缺失才写，不覆盖用户值。
                if (k.GetValue("XmlStatus") == null)
                    k.SetValue("XmlStatus", "true", RegistryValueKind.String);
            }
            log("    [6DoF] 驱动根路径已写入注册表: " + packRoot + "（XmlStatus 已就绪）");
        }
        catch (Exception e) { log("    [6DoF] 写注册表失败: " + e.Message); }
    }

    // 6DoF 启动失败的头号原因：openvrpaths.vrpath 里残留了「别的版本/旧包」的 huaweiVR 登记。
    // SteamVR 按驱动名去重，先找到哪份就加载哪份——即使注册表 Path 指向本包，被加载的仍是
    // 旧目录里的 driver_huaweiVR.dll，它的 bin\win64 与本包资源不匹配 → LoadLibrary VR6DOF.dll
    // error 126 → HmdNotFound(108)。参考 HwPcvrGreen 的 EnsureDriverRegistered：凡目录内有
    // driver_huaweiVR.dll，或目录名以 huaweivr 结尾（已消失的登记），一律移除，只留本包这一条。
    static void PruneOtherHuaweiVrDrivers(string vrpathreg, string keepDir, Action<string> log)
    {
        if (string.IsNullOrEmpty(vrpathreg)) return;
        string keep = Normalize(keepDir);
        var drop = new List<string>();
        foreach (string d in ReadPathArray("external_drivers"))
        {
            if (string.IsNullOrEmpty(d)) continue;
            if (Normalize(d) == keep) continue;                 // 本包驱动，保留
            string n = Normalize(d);
            bool isHwVr = File.Exists(Path.Combine(d, @"bin\win64\driver_huaweiVR.dll")) ||
                          (!Directory.Exists(d) && n.EndsWith("\\huaweivr"));
            if (isHwVr) drop.Add(d);
        }
        if (drop.Count == 0) { log("    6DoF：无其它残留的 huaweiVR 登记"); return; }
        foreach (string d in drop)
        {
            log("    6DoF 移除旧 huaweiVR 登记: " + ShortDir(d));
            RunVrPathReg(vrpathreg, "removedriver", d, log);
        }
        // vrpathreg 对已消失目录会静默跳过，直接改写 vrpath 兜底
        RemoveDriversFromVrPathFile(drop);
    }

    // 6DoF 助手（HwPCVRAssistant.exe）提供头部 6DoF 追踪；它启动后会把注册表 Path
    // 改回自己的安装目录，所以启动后必须再写回驱动包根路径（参考版同样处理）。
    static string FindHwAssistant()
    {
        try
        {
            string cfg = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "VrGlassLauncher.config.json");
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
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!string.IsNullOrEmpty(exeDir))
        {
            string[] bundled = {
                Path.Combine(exeDir, "HwPCVRAssistant.exe"),
                Path.Combine(exeDir, "HwPCVR Assistant", "HwPCVRAssistant.exe")
            };
            foreach (string c in bundled) if (File.Exists(c)) return c;
        }
        string[] cands = {
            @"D:\Program Files (x86)\HwPCVR Assistant\HwPCVRAssistant.exe",
            @"C:\Program Files\HwPCVR Assistant\HwPCVRAssistant.exe",
            @"C:\Program Files (x86)\HwPCVR Assistant\HwPCVRAssistant.exe"
        };
        foreach (string c in cands) if (File.Exists(c)) return c;
        return "";
    }

    static bool StartHwAssistant(string packRoot, string vr, Action<string> log)
    {
        string asst = FindHwAssistant();
        if (asst.Length == 0)
        {
            log("    未找到 PCVR 助手（6DoF 追踪需要）；驱动仍会启动，但头显可能无法定位");
            return false;
        }
        try
        {
            if (ProcAlive("HwPCVRAssistant")) log("    PCVR 助手已在运行，复用");
            else
            {
                Process.Start(new ProcessStartInfo(asst)
                {
                    WorkingDirectory = Path.GetDirectoryName(asst),
                    UseShellExecute = true
                });
                log("    已启动 PCVR 助手（6DoF 追踪）: " + asst);
                Thread.Sleep(2000);
            }
            // 助手启动会改写注册表 Path，这里写回驱动包根路径
            WriteHwInstallPath(packRoot, vr, log);
            return true;
        }
        catch (Exception e) { log("    启动 PCVR 助手失败: " + e.Message); return false; }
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

    // 启动模式时 plug 出虚拟扩展屏 HWI0000（与 CLI 版 CliPlugVirtualDisplay 对称）。
    // 已枚举则复用；否则打开总线驱动接口发 plug IOCTL，成功后轮询等待 PnP 枚举。
    // 失败只记日志不阻断主流程；退出/切换/连接前的清理名单与逻辑完全不变。
    static void PlugVirtualDisplay(Action<string> log)
    {
        if (VirtualDisplayPresent())
        {
            log("    [扩展屏] 虚拟屏 HWI0000 已枚举，复用");
            return;
        }
        try
        {
            Guid g = VirtualDisplayIfaceGuid;
            uint size = 0;
            int cr = CmGetDeviceInterfaceListSizeW(out size, ref g, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr != CR_SUCCESS || size <= 1)
            {
                log("    [扩展屏] 未找到虚拟显示总线驱动接口（请确认已安装 VR Glass 驱动）");
                return;
            }
            var sb = new StringBuilder((int)size);
            cr = CmGetDeviceInterfaceListW(ref g, null, sb, size, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr != CR_SUCCESS || sb.Length == 0)
            {
                log("    [扩展屏] 枚举虚拟显示接口失败 (CR=" + cr + ")");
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
                log("    [扩展屏] 打开虚拟显示接口失败 (err=" + Marshal.GetLastWin32Error() + ")");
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
                        log("    [扩展屏] plug 成功 (IOCTL 0x" + code.ToString("X8") + ", serial=42)");
                        ok = true;
                        break;
                    }
                    log("    [扩展屏] plug 尝试 IOCTL 0x" + code.ToString("X8") + " 失败 (err=" + Marshal.GetLastWin32Error() + ")");
                }
                if (ok)
                {
                    for (int i = 0; i < 20 && !VirtualDisplayPresent(); i++)
                        Thread.Sleep(500);
                    log("    [扩展屏] 虚拟屏 HWI0000: " + (VirtualDisplayPresent() ? "已枚举 ✓" : "plug 已发，等待系统枚举"));
                }
            }
            finally { CloseHandle(h); }
        }
        catch (Exception e) { log("    [扩展屏] plug 虚拟屏异常（不影响主流程）: " + e.Message); }
    }

    // 投屏程序：打包版与启动器同目录；源码版在 desktop-mode\ 子目录。
    // 两种布局都要能找到，否则投屏模式一启动就报“程序缺失”。
    static string CastExe
    {
        get
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(exeDir)) return "";
            string cwd = Environment.CurrentDirectory;
            // 用 Path.Combine 逐段拼接，让框架按当前平台选分隔符（Windows 为 \、mono/Linux 为 /），
            // 避免硬编码 @"desktop-mode\..." 在非 Windows 下被当成一个带反斜杠的文件名而找不到。
            string[] cands = {
                Path.Combine(exeDir, "HwVRDesktop.exe"),
                Path.Combine(exeDir, "desktop-mode", "HwVRDesktop.exe"),
                Path.Combine(cwd, "HwVRDesktop.exe"),
                Path.Combine(cwd, "desktop-mode", "HwVRDesktop.exe")
            };
            foreach (string p in cands) if (File.Exists(p)) return p;
            return "";
        }
    }

    // 眼镜屏位置改由 ComputeGlassPosition 动态计算（官方助手布局：虚拟屏正下方 / 最右侧显示器右边）。
    // 之前写死“主屏右侧/正上方”时，与虚拟屏重叠还会让 Windows 把眼镜屏挤到别处，SteamVR 的
    // Headset Window 也就不在眼镜屏上。

    // NOLO 安装目录：由配置或自动探测决定，换机器无需改 exe
    static string NoloRoot = "";

    // NOLO_HOME 与驱动约定的命名共享内存：驱动 Init 必读，缺失会抛异常导致加载失败。
    // 由启动器伪造（4 字节小端长度前缀 + UTF-8 JSON），实现真正免装 NOLO。
    const string NoloSharedMemoryName = "ALVR_DRIVER_FILEMAPPING_0B124897-7730-4B84-AA32-088E9B92851F";
    static MemoryMappedFile _noloMap;
    static MemoryMappedViewAccessor _noloView;

    // 三种模式各自拉起、且会互相干扰的进程，统一在此登记。
    // 3DoF: SteamVR 全套 + NOLO_HOME + CF20-Controller + GameVideoFilter/videoDirect
    // 6DoF: SteamVR 全套 + HwPCVRAssistant（改写注册表 Path、占摄像头）
    // 投屏: HwVRDesktop（独占眼镜屏）+ VRGlassCompositor/virtual_display
    // 切换模式 / 连接前必须一次清干净，否则上一模式残留会抢占眼镜屏、端口或驱动槽位，
    // 表现为新模式的 huaweicv1pro/huaweiVR 卡在 Init → watchdog → HmdNotFound(108)。
    static readonly string[] ManagedProcessNames = {
        "vrserver", "vrmonitor", "vrcompositor", "vrdashboard", "vrwebhelper", "vrstartup",
        "VRGlassCompositor", "virtual_display",
        "NOLO_HOME", "GameVideoFilter", "videoDirect", "CF20-Controller",
        "HwPCVRAssistant", "HwVRDesktop", "PCCastScreen", "VrGlassOneClick-nolo-holder"
    };

    // VR Glass 驱动目录：优先用 exe 同目录随包分发的 driver\huaweicv1pro（约 4MB，免装 NOLO）
    static string NoloDriverDir
    {
        get
        {
            var list = new List<string>();
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                list.Add(Path.Combine(exeDir, @"driver\huaweicv1pro"));
                list.Add(Path.Combine(exeDir, @"nolo\NoloAllDrivers\huaweicv1pro"));
                list.Add(Path.Combine(exeDir, @"NOLO HOME\NoloAllDrivers\huaweicv1pro"));
            }
            if (NoloRoot.Length > 0) list.Add(Path.Combine(NoloRoot, @"NoloAllDrivers\huaweicv1pro"));
            foreach (string p in ProgramDirs()) list.Add(Path.Combine(p, @"NOLO HOME\NoloAllDrivers\huaweicv1pro"));
            foreach (string p in list)
                if (p.Length > 0 && Directory.Exists(p)) return p;
            return "";
        }
    }

    // ---------------- 控件 ----------------
    ListView lvDevices;
    ComboBox cboSteamVr, cboResMode;
    RadioButton rbMode3Dof, rbMode6Dof, rbModeCast;   // 三模块切换
    GroupBox grpModePanel;
    GroupBox _grpPeri;   // 3DoF CF20 面板引用，用于按模式切换显示/禁用
    GroupBox grpVrRef;   // SteamVR 面板引用，投屏模式置灰
    Label _lblModeDesc;
    static string _cf20Exe = "";
    CheckBox chkStartCf20, chkCf20Dual, chkStartSteamVr, chkAutoAddons, chkSetDisplay, chkMove;
    CheckBox chkCf20AutoReconnect; // 手柄断线后自动重连总开关（持久化到 controllers.json.enabled）
    Button btnConnect, btnCheck, btnExitMode, btnRefresh, btnBrowseVr, btnCf20Now;
    // 内置 CF20 配对面板（纯 C# 蓝牙，已脱离 Python 工具）
    ComboBox cboCf20Devices, cboCf20Hand, cboCf20Mode;
    Button btnCf20Scan, btnCf20Connect, btnCf20Recenter;
    Label lblCfPairStatus;
    Label lblBindLeft, lblBindRight;   // 左右手绑定状态显示
    static readonly string[] _cf20LinkState = { "未连接", "未连接" }; // 0=右手 1=左手
    static Cf20Controller _cf20;
    static MainForm _ui;
    TextBox txtLog;
    Label lblStatus;
    // 全局驱动横幅（三模式共用，顶部醒目）：VR Glass 驱动是所有模式的地基，未装则高亮提醒
    Label lblDriverBanner;
    Button btnDriverBannerInstall, btnDriverBannerRecheck;

    string _glassDevice;
    string _glassName;
    bool _busy;
    volatile bool _exiting;   // 退出模式进行中：防止重复点击，且不受 _busy（投屏驻留）影响
    // 模式切换清理：记录上一次应用的模式，避免 LoadConfig 初始化时误清理进程
    int _lastAppliedMode = -1;
    bool _formReady;

    // ================= 初始化 =================
    public MainForm()
    {
        Text = "HUAWEI VR Glass 启动器 (三模式)";
        // 加高以容纳三模式专属设置区（3DoF CF20 / 6DoF 手柄姿态 / 投屏设置，y=452..922）。
        // 实际显示尺寸在 OnLoad 里按屏幕分辨率/DPI 重算，这里只保存设计基准。
        AutoScaleMode = AutoScaleMode.None;   // DPI 缩放由 AdaptUiToScreen 统一处理，避免双重缩放
        ClientSize = new Size(DesignClientWidth, DesignClientHeight);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F);

        var lblTitle = new Label();
        lblTitle.Text = "HUAWEI VR Glass 启动器  ·  3DoF / 6DoF / 投屏 三模式";
        lblTitle.Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold);
        lblTitle.SetBounds(12, 10, 856, 26);
        Controls.Add(lblTitle);

        // --- 运行模式（三模块） ---
        grpModePanel = new GroupBox();
        grpModePanel.Text = "0. 运行模式（三模块切换，SteamVR 加载项随模式自动切换）";
        grpModePanel.SetBounds(12, 40, 856, 72);
        Controls.Add(grpModePanel);

        rbMode3Dof = new RadioButton();
        rbMode3Dof.Text = "3DoF · NOLO 头显 + CF20 手柄";
        rbMode3Dof.Checked = true;
        rbMode3Dof.SetBounds(20, 24, 250, 22);
        rbMode3Dof.CheckedChanged += delegate { if (rbMode3Dof.Checked) OnModeChanged(); };
        grpModePanel.Controls.Add(rbMode3Dof);

        rbMode6Dof = new RadioButton();
        rbMode6Dof.Text = "6DoF · 华为官方驱动 + 原生手柄";
        rbMode6Dof.SetBounds(286, 24, 260, 22);
        rbMode6Dof.CheckedChanged += delegate { if (rbMode6Dof.Checked) OnModeChanged(); };
        grpModePanel.Controls.Add(rbMode6Dof);

        rbModeCast = new RadioButton();
        rbModeCast.Text = "投屏 · 桌面镜像直出眼镜屏";
        rbModeCast.SetBounds(560, 24, 250, 22);
        rbModeCast.CheckedChanged += delegate { if (rbModeCast.Checked) OnModeChanged(); };
        grpModePanel.Controls.Add(rbModeCast);

        _lblModeDesc = new Label();
        _lblModeDesc.ForeColor = Color.DimGray;
        _lblModeDesc.SetBounds(20, 48, 820, 18);
        grpModePanel.Controls.Add(_lblModeDesc);

        // --- 设备 ---
        var grpDev = new GroupBox();
        grpDev.Text = "1. 选择设备";
        grpDev.SetBounds(12, 118, 856, 214);
        Controls.Add(grpDev);

        lvDevices = new ListView();
        lvDevices.View = View.Details;
        lvDevices.FullRowSelect = true;
        lvDevices.MultiSelect = false;
        lvDevices.GridLines = true;
        lvDevices.SetBounds(10, 22, 740, 182);
        lvDevices.Columns.Add("状态", 70);
        lvDevices.Columns.Add("设备", 220);
        lvDevices.Columns.Add("标识", 440);
        grpDev.Controls.Add(lvDevices);

        btnRefresh = new Button();
        btnRefresh.Text = "刷新设备";
        btnRefresh.SetBounds(758, 22, 88, 28);
        btnRefresh.Click += delegate { RefreshDevices(); };
        grpDev.Controls.Add(btnRefresh);

        // --- SteamVR ---
        var grpVr = new GroupBox();
        grpVr.Text = "2. SteamVR / 加载项";
        grpVr.SetBounds(12, 340, 856, 104);
        Controls.Add(grpVr);
        grpVrRef = grpVr;

        var lblVr = new Label();
        lblVr.Text = "SteamVR 目录:";
        lblVr.SetBounds(10, 26, 90, 20);
        grpVr.Controls.Add(lblVr);

        cboSteamVr = new ComboBox();
        cboSteamVr.DropDownStyle = ComboBoxStyle.DropDown;
        cboSteamVr.SetBounds(104, 23, 610, 24);
        grpVr.Controls.Add(cboSteamVr);

        btnBrowseVr = new Button();
        btnBrowseVr.Text = "浏览…";
        btnBrowseVr.SetBounds(722, 22, 124, 26);
        btnBrowseVr.Click += delegate { BrowseFolderInto(cboSteamVr, "选择 SteamVR 安装目录（包含 bin\\win64\\vrmonitor.exe）"); };
        grpVr.Controls.Add(btnBrowseVr);

        chkStartSteamVr = new CheckBox();
        chkStartSteamVr.Text = "连接完成后启动该 SteamVR";
        chkStartSteamVr.Checked = true;
        chkStartSteamVr.SetBounds(104, 54, 340, 22);
        grpVr.Controls.Add(chkStartSteamVr);

        chkAutoAddons = new CheckBox();
        chkAutoAddons.Text = "自动管理加载项（连接时启用驱动，退出时禁用）";
        chkAutoAddons.Checked = true;
        chkAutoAddons.SetBounds(456, 54, 390, 22);
        grpVr.Controls.Add(chkAutoAddons);

        var lblVrHint = new Label();
        lblVrHint.Text = "启动方式：直接运行所选目录下的 bin\\win64\\vrmonitor.exe，找不到时回落到 steam://rungameid/250820";
        lblVrHint.ForeColor = Color.DimGray;
        lblVrHint.SetBounds(104, 78, 740, 18);
        grpVr.Controls.Add(lblVrHint);

        // --- CF20 控制器（纯 C# 蓝牙，配对面板内嵌，已脱离 Python 工具） ---
        var grpPeri = new GroupBox();
        grpPeri.Text = "3. CF20 手柄（内置蓝牙配对，无需外部工具；6DoF 模式一律使用华为原生手柄，本组不参与）";
        grpPeri.SetBounds(12, 452, 856, 285);
        Controls.Add(grpPeri);
        _grpPeri = grpPeri;

        chkStartCf20 = new CheckBox();
        chkStartCf20.Text = "连接时自动连接已配对的 CF20 手柄";
        chkStartCf20.Checked = false;
        chkStartCf20.SetBounds(22, 26, 400, 22);
        grpPeri.Controls.Add(chkStartCf20);

        chkCf20Dual = new CheckBox();
        chkCf20Dual.Text = "双手柄（两只 CF20 分别映射左/右手）";
        chkCf20Dual.Checked = false;
        chkCf20Dual.SetBounds(430, 26, 260, 22);
        chkCf20Dual.CheckedChanged += delegate
        {
            if (chkCf20Dual.Checked) chkStartCf20.Checked = true;
        };
        grpPeri.Controls.Add(chkCf20Dual);

        // 配对操作行：扫描 → 选设备 → 选手别 → 连接
        btnCf20Scan = new Button();
        btnCf20Scan.Text = "扫描手柄";
        btnCf20Scan.SetBounds(22, 58, 96, 26);
        btnCf20Scan.Click += delegate { Cf20Scan(); };
        grpPeri.Controls.Add(btnCf20Scan);

        cboCf20Devices = new ComboBox();
        cboCf20Devices.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCf20Devices.SetBounds(126, 58, 470, 26);
        grpPeri.Controls.Add(cboCf20Devices);

        var lblHand = new Label();
        lblHand.Text = "映射到:";
        lblHand.SetBounds(604, 62, 60, 20);
        grpPeri.Controls.Add(lblHand);

        cboCf20Hand = new ComboBox();
        cboCf20Hand.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCf20Hand.Items.AddRange(new object[] { "右手", "左手" });
        cboCf20Hand.SelectedIndex = 0;
        cboCf20Hand.SetBounds(664, 58, 80, 26);
        grpPeri.Controls.Add(cboCf20Hand);

        btnCf20Connect = new Button();
        btnCf20Connect.Text = "连接";
        btnCf20Connect.SetBounds(752, 58, 82, 26);
        btnCf20Connect.Click += delegate { Cf20Connect(); };
        grpPeri.Controls.Add(btnCf20Connect);

        // 模式 / 回正行
        var lblMode = new Label();
        lblMode.Text = "模拟模式:";
        lblMode.SetBounds(22, 98, 76, 20);
        grpPeri.Controls.Add(lblMode);

        cboCf20Mode = new ComboBox();
        cboCf20Mode.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCf20Mode.Items.AddRange(Cf20Settings.MODE_NAMES);
        cboCf20Mode.SelectedIndex = 0;
        cboCf20Mode.SetBounds(100, 94, 180, 26);
        cboCf20Mode.SelectedIndexChanged += delegate
        {
            if (_cf20 != null) _cf20.SetMode((Cf20Settings.Mode)cboCf20Mode.SelectedIndex);
        };
        grpPeri.Controls.Add(cboCf20Mode);

        btnCf20Recenter = new Button();
        btnCf20Recenter.Text = "回正(全部手柄)";
        btnCf20Recenter.SetBounds(286, 94, 130, 26);
        btnCf20Recenter.Click += delegate
        {
            // 双手柄时同时回正左右手（旧版只回正「映射到」下拉框当前选中的手，默认右手 → 左手不回正）
            if (_cf20 != null) _cf20.RecenterAll();
        };
        grpPeri.Controls.Add(btnCf20Recenter);

        btnCf20Now = new Button();
        btnCf20Now.Text = "连接已配对";
        btnCf20Now.SetBounds(752, 94, 82, 26);
        btnCf20Now.Click += delegate { StartCf20Now(); };
        grpPeri.Controls.Add(btnCf20Now);

        // 左右手绑定状态（一眼看清哪只手柄映射到左手/右手、是否连接）
        var lblBindTitle = new Label();
        lblBindTitle.Text = "当前绑定状态：";
        lblBindTitle.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        lblBindTitle.SetBounds(22, 126, 120, 20);
        grpPeri.Controls.Add(lblBindTitle);
        lblBindLeft = new Label();
        lblBindLeft.Text = "左手：未绑定";
        lblBindLeft.ForeColor = Color.DimGray;
        lblBindLeft.SetBounds(140, 126, 694, 20);
        grpPeri.Controls.Add(lblBindLeft);
        lblBindRight = new Label();
        lblBindRight.Text = "右手：未绑定";
        lblBindRight.ForeColor = Color.DimGray;
        lblBindRight.SetBounds(140, 148, 694, 20);
        grpPeri.Controls.Add(lblBindRight);
        RefreshCf20BindingStatus();

        lblCfPairStatus = new Label();
        lblCfPairStatus.Text = "未扫描。首次使用：按一下手柄唤醒 → 扫描 → 选设备 → 选映射手 → 连接。";
        lblCfPairStatus.ForeColor = Color.DimGray;
        lblCfPairStatus.SetBounds(22, 174, 812, 22);
        grpPeri.Controls.Add(lblCfPairStatus);

        chkCf20AutoReconnect = new CheckBox();
        chkCf20AutoReconnect.Text = "手柄休眠/断线后自动重连（需手柄按键唤醒）";
        chkCf20AutoReconnect.Checked = Cf20Settings.ReadAutoConnect();
        chkCf20AutoReconnect.SetBounds(22, 232, 480, 22);
        chkCf20AutoReconnect.CheckedChanged += delegate
        {
            bool on = chkCf20AutoReconnect.Checked;
            Cf20Settings.SaveAutoConnect(on);
            // 修复3：重新勾选时立即通知运行中的手柄连接实例恢复自动重连/守候，
            // 不必等重启程序（对齐上游 dispatch("auto", True) 清 suspended）。
            if (on && _cf20 != null) _cf20.ResumeAutoWatch();
        };
        grpPeri.Controls.Add(chkCf20AutoReconnect);

        var lblCfHint2 = new Label();
        lblCfHint2.Text = "连接一次后手柄会被记住，下次勾「连接时自动连接」即可自动重连；休眠后按一下手柄唤醒即可续连。Vive 模式供 SteamVR 双手柄；Xbox/飞鼠/触摸板为附加键鼠模式。漂移时按「回正」复位。";
        lblCfHint2.ForeColor = Color.DimGray;
        lblCfHint2.SetBounds(22, 198, 812, 32);
        grpPeri.Controls.Add(lblCfHint2);

        // --- 选项 ---
        var grpOpt = new GroupBox();
        grpOpt.Text = "4. 显示选项";
        grpOpt.SetBounds(12, 930, 856, 90);
        Controls.Add(grpOpt);

        chkSetDisplay = new CheckBox();
        chkSetDisplay.Text = "调整眼镜屏分辨率：";
        chkSetDisplay.Checked = true;
        chkSetDisplay.SetBounds(10, 24, 200, 22);
        grpOpt.Controls.Add(chkSetDisplay);

        cboResMode = new ComboBox();
        cboResMode.DropDownStyle = ComboBoxStyle.DropDownList;
        cboResMode.Items.Add("自适应（自动挑最优模式）");
        cboResMode.Items.Add("强制 3200x1600@90");
        cboResMode.Items.Add("强制 1920x1080@60");
        cboResMode.SelectedIndex = 1; // 默认强制 3200x1600@90（原生面板最佳模式）
        cboResMode.SetBounds(212, 21, 300, 24);
        grpOpt.Controls.Add(cboResMode);

        chkMove = new CheckBox();
        chkMove.Text = "并把眼镜屏放到主屏右侧（避免鼠标移进 VR 画面后“消失”）";
        chkMove.Checked = true;
        chkMove.SetBounds(10, 56, 640, 22);
        grpOpt.Controls.Add(chkMove);

        // --- 按钮 ---
        btnConnect = new Button();
        btnConnect.Text = "连接 VR Glass";
        btnConnect.Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold);
        btnConnect.SetBounds(12, 1028, 300, 48);
        btnConnect.Click += delegate { Connect(); };
        Controls.Add(btnConnect);

        btnCheck = new Button();
        btnCheck.Text = "仅体检";
        btnCheck.SetBounds(324, 1028, 120, 48);
        btnCheck.Click += delegate { RunCheck(); };
        Controls.Add(btnCheck);

        // 退出当前模式（三模式通用）：结束该模式拉起的所有进程/服务、禁用加载项、
        // 释放共享内存，但不关闭启动器窗口，方便反复连接/切换。
        btnExitMode = new Button();
        btnExitMode.Text = "退出模式";
        btnExitMode.SetBounds(452, 1028, 130, 48);
        btnExitMode.Click += delegate { ExitCurrentMode(); };
        Controls.Add(btnExitMode);

        lblStatus = new Label();
        lblStatus.Text = "就绪";
        lblStatus.SetBounds(592, 1044, 276, 22);
        Controls.Add(lblStatus);

        // --- 日志 ---
        var grpLog = new GroupBox();
        grpLog.Text = "日志";
        grpLog.SetBounds(12, 1084, 856, 138);
        // 不使用 Anchor：界面整体按分辨率等比缩放，Anchor 会在缩放时把日志区拉变形
        Controls.Add(grpLog);

        txtLog = new TextBox();
        txtLog.Multiline = true;
        txtLog.ReadOnly = true;
        txtLog.ScrollBars = ScrollBars.Vertical;
        txtLog.BackColor = Color.White;
        txtLog.Font = new Font("Consolas", 9F);
        txtLog.SetBounds(10, 20, 836, 110);
        grpLog.Controls.Add(txtLog);

        // 三模式专属设置面板（投屏设置 / 6DoF 手柄姿态）：在模式面板下方按模式互斥显示
        BuildModeSettingsPanels();
        // 游戏库（3DoF / 6DoF 共用）：读取当前模式自定义 SteamVR 下已有的游戏
        BuildGameLibraryPanel();

        // --- 全局驱动横幅（所有模式共用）---
        // VR Glass 驱动是所有模式的地基：未装虚拟显示/IMU USB 驱动，3DoF/6DoF/投屏都无法用。
        // 把所有已建顶层控件整体下移，腾出顶部空间放醒目横幅；缩放时会被 ScaleControlTree 一并处理。
        const int bannerShift = 50;
        foreach (Control c in Controls) c.Top = c.Top + bannerShift;
        var grpBanner = new GroupBox();
        grpBanner.Text = "0. VR Glass 驱动（所有模式共用；未装会导致无画面/无法定位，请点击安装）";
        grpBanner.SetBounds(12, 4, 856, 44);
        grpBanner.ForeColor = Color.Firebrick;
        Controls.Add(grpBanner);
        lblDriverBanner = new Label();
        lblDriverBanner.Text = "正在检测驱动…";
        lblDriverBanner.SetBounds(12, 18, 470, 22);
        grpBanner.Controls.Add(lblDriverBanner);
        btnDriverBannerInstall = new Button();
        btnDriverBannerInstall.Text = "安装 VR Glass 驱动";
        btnDriverBannerInstall.SetBounds(500, 14, 170, 26);
        btnDriverBannerInstall.Click += delegate { InstallOfficialCastDriver(); };
        grpBanner.Controls.Add(btnDriverBannerInstall);
        btnDriverBannerRecheck = new Button();
        btnDriverBannerRecheck.Text = "重新检测";
        btnDriverBannerRecheck.SetBounds(680, 14, 100, 26);
        btnDriverBannerRecheck.Click += delegate { UpdateCastDriverStatus(); };
        grpBanner.Controls.Add(btnDriverBannerRecheck);

        // 内置 CF20 控制器：日志进主日志，设备/链接回调封送到 UI 线程
        _ui = this;
        _cf20 = new Cf20Controller(
            delegate(string s) { UiLog(s); },
            delegate(List<BleDeviceInfo> list) { UiDevices(list); },
            delegate(int hand, string state, string text) { UiLink(hand, state, text); });

        LoadConfig();
        RefreshDevices();
        _formReady = true;   // 初始化完成后才允许 OnModeChanged 触发跨模式清理
        _lastAppliedMode = CurrentMode();

        FormClosing += delegate
        {
            // 停止内置 CF20 控制器（断开手柄、释放 UDP/Xbox）
            if (_cf20 != null) _cf20.Stop();
            // 记住本次连接是否启用了自动管理，供退出时对称禁用
            bool autoAddons = ReadConfig().AutoManageAddons;
            SaveConfig();
            // 关闭启动器时一并收尾：先停 SteamVR 再禁用加载项（否则 SteamVR 退出会写回覆盖），
            // 然后结束追踪 / 手柄服务，释放伪造的共享内存。
            StopRelatedServices();
            if (autoAddons)
            {
                var lines = new List<string>();
                SetAddonsEnabled(false, delegate(string s) { lines.Add(s); });
                try
                {
                    string f = Path.Combine(Path.GetTempPath(), "vrglass_addons.log");
                    File.WriteAllText(f, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));
                }
                catch { }
            }
            ReleaseNoloSharedMemory();
        };
    }

    // ================= 分辨率 / DPI 适配 =================
    bool _uiScaled;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_uiScaled)
        {
            _uiScaled = true;
            AdaptUiToScreen();
        }
    }

    // 把 96 DPI 下定义的设计尺寸，等比映射到当前显示器可用工作区。
    // 控件位置/尺寸按 kx/ky 缩放；字体点数只按 fit 缩放（GDI+ 已按 DPI 放大点数对应的物理像素），
    // 避免在高 DPI 下重复放大。空间实在放不下时保留最小可读比例并启用滚动。
    void AdaptUiToScreen()
    {
        Rectangle work;
        try { work = Screen.FromControl(this).WorkingArea; }
        catch { work = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : Rectangle.Empty; }
        if (work.Width < 400 || work.Height < 300) work = new Rectangle(0, 0, 1024, 768);

        float dpiX = 96f, dpiY = 96f;
        try
        {
            using (Graphics g = CreateGraphics()) { dpiX = g.DpiX; dpiY = g.DpiY; }
        }
        catch { }
        if (dpiX <= 0) dpiX = 96f;
        if (dpiY <= 0) dpiY = 96f;
        float sx = dpiX / 96f, sy = dpiY / 96f;

        // 先算「相对 96 DPI 的显示比例」fit，再换算成控件的像素缩放系数。
        float fit = Math.Min((float)(work.Width - 24) / (DesignClientWidth * sx),
                             (float)(work.Height - 24) / (DesignClientHeight * sy));
        if (fit > 1f) fit = 1f;          // 大屏不强行放大
        // 低分辨率下不再把整窗压得过小（字会难读），而是保留可读比例，
        // 让超出的高度交给垂直滚动条：拖动滑块 / 滚轮即可看到底部功能。
        // 从 0.78 下调到 0.70：整体缩小一档，配合下方"视口封顶到主按钮行"，
        // 窗口不再占据大半屏幕；字号约 6.3pt，仍清晰可读。
        const float MinFit = 0.70f;
        if (fit < MinFit) fit = MinFit;

        float kx = fit * sx, ky = fit * sy;
        Font = ScaleFont(Font, fit);
        ScaleControlTree(Controls, kx, ky, fit);

        int contentW = Math.Max(320, (int)Math.Ceiling(DesignClientWidth * kx));
        int contentH = Math.Max(240, (int)Math.Ceiling(DesignClientHeight * ky));
        int availW = Math.Max(320, work.Width - 8);
        int availH = Math.Max(240, work.Height - 8);

        // 低分辨率下内容通常只超高不超宽：保留完整内容尺寸作为滚动范围，视口限制在可用区内。
        // 关键：垂直滚动条会占用视口宽度，这里预先把它的宽度加回视口，避免因此误出现水平滚动条。
        // 这样用户看到的就只有一条干净的垂直滑动块，拖动/滚轮即可看到最底部的游戏库等功能。
        bool overW = contentW > availW;
        // 视口高度不再撑满整个可用区。设计坐标里"连接/体检/退出"主按钮行位于
        // y≈1078..1126，日志(1134..1272)和游戏库(1282..1492)属于次要信息。
        // 把视口封顶到主按钮行下方一点（设计 y≈1140，按 ky 缩放），窗口就不会
        // 占据大半屏幕，同时主操作按钮始终可见；日志/游戏库留给垂直滚动。
        const int PrimaryBottomDesign = 1140;
        int primaryH = Math.Max(240, (int)Math.Ceiling(PrimaryBottomDesign * ky));
        bool overH = contentH > Math.Min(availH, primaryH);
        int viewW = contentW, viewH = contentH;
        if (overW || overH)
        {
            AutoScroll = true;
            AutoScrollMinSize = new Size(contentW, contentH);
            if (overH && !overW)
                viewW = Math.Min(contentW + SystemInformation.VerticalScrollBarWidth + 2, availW);
            else if (overW)
                viewW = availW;
            if (overH) viewH = Math.Min(availH, primaryH);
            else if (overW) viewH = Math.Min(contentH + SystemInformation.HorizontalScrollBarHeight + 2, availH);
        }
        ClientSize = new Size(viewW, viewH);

        // 窗口边框/标题栏尺寸在 ClientSize 赋值后已确定，用它设置合理的最小尺寸。
        int frameW = Width - ClientSize.Width;
        int frameH = Height - ClientSize.Height;
        MinimumSize = new Size(Math.Min(viewW + frameW, work.Width), Math.Min(viewH + frameH, work.Height));
        StartPosition = FormStartPosition.Manual;
        Left = Math.Max(work.Left, work.Left + (work.Width - Width) / 2);
        Top = Math.Max(work.Top, work.Top + (work.Height - Height) / 2);
    }

    static int ScaleInt(int v, float k)
    {
        return (int)Math.Round(v * k);
    }

    static Font ScaleFont(Font f, float factor)
    {
        if (f == null || Math.Abs(factor - 1f) < 0.005f) return f;
        float pt = f.SizeInPoints * factor;
        if (pt < 5f) pt = 5f;
        return new Font(f.FontFamily, pt, f.Style, f.Unit, f.GdiCharSet, f.GdiVerticalFont);
    }

    static void ScaleControlTree(Control.ControlCollection controls, float kx, float ky, float fontFactor)
    {
        foreach (Control c in controls)
        {
            c.SetBounds(ScaleInt(c.Left, kx), ScaleInt(c.Top, ky),
                        Math.Max(1, ScaleInt(c.Width, kx)), Math.Max(1, ScaleInt(c.Height, ky)));
            if (c.Font != null) c.Font = ScaleFont(c.Font, fontFactor);

            ListView lv = c as ListView;
            if (lv != null)
                foreach (ColumnHeader col in lv.Columns)
                    if (col.Width > 0) col.Width = Math.Max(24, ScaleInt(col.Width, kx));

            if (c.Controls.Count > 0) ScaleControlTree(c.Controls, kx, ky, fontFactor);
        }
    }

    // ================= 三模式切换 =================
    int CurrentMode()
    {
        if (rbMode6Dof != null && rbMode6Dof.Checked) return MODE_6DOF;
        if (rbModeCast != null && rbModeCast.Checked) return MODE_CAST;
        return MODE_3DOF;
    }

    void SetModeRadio(int mode)
    {
        if (rbMode3Dof == null) return;
        if (mode == MODE_6DOF) rbMode6Dof.Checked = true;
        else if (mode == MODE_CAST) rbModeCast.Checked = true;
        else rbMode3Dof.Checked = true;
    }

    // 模式变更后：更新说明文案 / 控件可用性；清理上一模式残留；SteamVR 加载项随模式即时切换（未运行时）。
    void OnModeChanged()
    {
        int mode = CurrentMode();
        ApplyModeUi();

        // 6DoF 自定义目录：同步当前模式实际选用的 SteamVR 运行目录，确保改对 steamvr.vrsettings。
        _activeVrRuntime = PickSteamVrForMode(mode, cboSteamVr != null ? cboSteamVr.Text.Trim() : "");
        bool autoAddons = ReadConfig().AutoManageAddons;
        bool doCf = chkStartCf20.Checked;

        // 真正发生模式切换时，先清掉上一模式拉起的进程/服务/共享内存，避免跨模式干扰：
        // 投屏残留的 HwVRDesktop 占着眼镜屏、6DoF 助手改写了注册表 Path、3DoF 残留的
        // NOLO_HOME/CF20 占着端口和驱动槽位，都会让新模式的 huaweicv1pro/huaweiVR 卡 Init → 108。
        // 加载项必须在进程清干净之后再写（SteamVR 运行中写会被退出时写回覆盖），故放进清理线程尾部。
        // 初始化（SetModeRadio from LoadConfig）与连接流程进行中都不触发，避免自清或竞态。
        bool switched = _formReady && _lastAppliedMode >= 0 && _lastAppliedMode != mode;
        if (switched)
        {
            Log("=== 模式切换：" + ModeName(_lastAppliedMode) + " → " + ModeName(mode) + " ===");
            if (_busy)
                Log("    连接流程进行中，跳过自动清理；请等待完成或按提示手动退出旧模式。");
            else
                CleanupForModeSwitch(_lastAppliedMode, mode, autoAddons, doCf);
        }
        _lastAppliedMode = mode;

        // 未切换（含初始化）：SteamVR 未运行时即时同步加载项。
        if (!switched && autoAddons) SetAddonsForMode(mode, doCf, Log);
        SaveConfig();
    }

    // 切换模式时结束上一个模式遗留的全部 exe/服务，释放伪造的 NOLO 共享内存，再按新模式写加载项。
    // 放到后台线程执行：CleanupSteamVrProcesses 最多重试 4 轮 ×2 秒，不能卡住 UI。
    void CleanupForModeSwitch(int oldMode, int newMode, bool autoAddons, bool doCf)
    {
        Log("    清理【" + ModeName(oldMode) + "】残留进程（SteamVR / NOLO / CF20 / 助手 / 投屏）…");
        SetBusy(true);
        var t = new Thread(delegate()
        {
            try
            {
                // 先停内置 CF20 控制器（断开手柄、释放 UDP/Xbox），再结束外部 exe
                try { if (_cf20 != null) _cf20.Stop(); } catch { }
                int left = CleanupSteamVrProcesses(Log);
                ReleaseNoloSharedMemory();
                // 清残留崩溃标记：避免新模式启动被强制拉进安全模式
                ClearCrashTimestamp(Log);
                EnsureDriverInSafeModeWhitelist(newMode, Log);
                // 进程已停，写新模式加载项不会被 SteamVR 退出时写回覆盖
                if (autoAddons) SetAddonsForMode(newMode, doCf, Log);
                Log(left == 0
                    ? "    上一模式残留已清理干净，可以启动【" + ModeName(newMode) + "】。"
                    : "    仍有 " + left + " 个进程无法结束（可能需重启系统）。");
            }
            catch (Exception e) { Log("    清理异常: " + e.Message); }
            finally { SetBusy(false); }
        });
        t.IsBackground = true;
        t.Start();
    }

    // 退出当前模式（3DoF / 6DoF / 投屏三模式通用）：
    // 与关闭窗口时的收尾对称——停内置 CF20、结束本模式拉起的全部进程与服务、
    // 禁用加载项、释放伪造共享内存、清崩溃标记；但不关闭启动器，也不改变模式选择，
    // 方便用户看完画面后直接退出、再重新连接或切换到别的模式。
    void ExitCurrentMode()
    {
        if (_exiting) { Log("    正在退出中，请稍候…"); return; }
        int mode = CurrentMode();
        string modeName = ModeName(mode);
        _exiting = true;
        Log("=== 退出【" + modeName + "】模式 ===");
        SetStatus("正在退出【" + modeName + "】…");
        var t = new Thread(delegate()
        {
            try
            {
                // 先停内置 CF20（断开手柄、释放 UDP/Xbox），再结束外部 exe
                try { if (_cf20 != null) _cf20.Stop(); } catch { }
                bool autoAddons = ReadConfig().AutoManageAddons;
                int killed = StopRelatedServices();
                ReleaseNoloSharedMemory();
                ClearCrashTimestamp(Log);
                // SteamVR 已停，禁用加载项不会被退出写回覆盖
                if (autoAddons) SetAddonsEnabled(false, Log);
                SetStatus("已退出【" + modeName + "】模式");
                Log(killed == 0
                    ? "    【" + modeName + "】已退出（无残留进程）；加载项已禁用，可重新连接。"
                    : "    【" + modeName + "】已退出：结束 " + killed + " 个进程；加载项已禁用，可重新连接。");
            }
            catch (Exception e) { Log("    退出模式异常: " + e.Message); SetStatus("退出模式出错"); }
            finally { _exiting = false; SetBusy(false); }
        });
        t.IsBackground = true;
        t.Start();
    }

    // 按当前模式调整界面提示与相关控件状态
    void ApplyModeUi()
    {
        if (_lblModeDesc == null) return;
        int mode = CurrentMode();

        // 显示独属于当前模式的设置窗口（投屏设置 / 6DoF 手柄姿态 / 3DoF CF20 手柄）
        UpdateModePanels(mode);
        if (mode == MODE_6DOF)
        {
            _lblModeDesc.Text = "6DoF：华为官方 huaweiVR 驱动（SLAM 空间定位，头显双摄 + 原生左右手柄）；CF20 面板不参与。";
            btnConnect.Text = "启动 6DoF VR";
        }
        else if (mode == MODE_CAST)
        {
            _lblModeDesc.Text = "投屏：自研 HwVRDesktop 或官方 PCCastScreen（在下方选择），直出眼镜屏，不启动 SteamVR、禁用全部 VR 驱动。";
            btnConnect.Text = "启动投屏";
        }
        else
        {
            _lblModeDesc.Text = "3DoF：NOLO huaweicv1pro 头显 + CF20 手柄（内置蓝牙配对）；HUAWEI VR Glass 作为扩展显示器直出。";
            btnConnect.Text = "连接 VR Glass";
        }
        // 只有 3DoF 模式用 CF20；其它模式把该面板置灰，避免误操作
        bool cfActive = (mode == MODE_3DOF);
        if (_grpPeri != null)
        {
            _grpPeri.Enabled = cfActive;
            foreach (Control c in _grpPeri.Controls) c.Enabled = cfActive;
        }
        if (grpVrRef != null)
        {
            // 投屏模式不启动 SteamVR，把 SteamVR 组也置灰
            bool vrActive = (mode != MODE_CAST);
            grpVrRef.Enabled = vrActive;
            foreach (Control c in grpVrRef.Controls) c.Enabled = vrActive;
        }
    }

    // ================= 配置 =================
    sealed class Config
    {
        public Config()
        {
            StartCf20 = false;
            // 3DoF 默认开启双手柄：随包配置里没有 Cf20Dual 字段时走这里 (=true)，
            // 即首次使用默认勾选；用户手动改过并存盘后配置里会有该字段，下次读取尊重用户选择。
            Cf20Dual = true;
            StartSteamVr = true;
            AutoManageAddons = true;
            SetDisplay = true;
            MoveDisplay = true;
            // 默认强制 3200x1600@90（原生面板）；旧配置未显式选择过时按默认升级，见 ReadConfig
            ResMode = 1;
            StandingHeight = 1.70;
        }
        public string SteamVr { get; set; }
        // 6DoF 自定义 SteamVR 目录：逆向 huaweiVR 驱动可能需要与 3DoF 不同的 SteamVR 版本。
        // UseCustomVr6Dof=true 时，6DoF 连接改用 SteamVr6Dof 指定的目录（驱动登记 + 启动都走它）。
        public string SteamVr6Dof { get; set; }
        public bool UseCustomVr6Dof { get; set; }
        public string Nolo { get; set; }
        // 默认不启动 NOLO_HOME：驱动所需共享内存由启动器伪造，驱动登记也由启动器接管。
        // 仅当旧环境确实依赖它的追踪服务时，才在配置里显式打开。
        public bool StartNolo { get; set; }
        public string Cf20 { get; set; }
        public bool StartCf20 { get; set; }
        // 双手柄模式：启动两个 CF20 控制器实例，一只映射左手、一只映射右手。
        // 需要两名物理 CF20 手柄；原生 cf20vive 驱动会据此注册左右两个 Vive 控制器。
        public bool Cf20Dual { get; set; }
        public bool StartSteamVr { get; set; }
        // 自动管理 SteamVR 加载项：连接时把 huaweicv1pro/cf20vive 的 enable 置 true，
        // 退出启动器时置 false，避免驱动常驻占用（SteamVR 加进程里始终加载）。
        public bool AutoManageAddons { get; set; }
        public bool SetDisplay { get; set; }
        public bool MoveDisplay { get; set; }
        // 分辨率策略：0=自适应(自动挑最优)、1=强制 3200x1600@90(默认)、2=强制 1920x1080@60
        public int ResMode { get; set; }
        // 配置版本：2 起区分「旧的默认 ResMode=0」与「用户显式选择自适应」
        public int ConfigVersion { get; set; }
        // 运行模式（三模块）：0=3DoF(NOLO头显+CF20) 1=6DoF(华为官方驱动+原生手柄) 2=投屏(桌面镜像)
        public int Mode { get; set; }
        // 投屏引擎：0=自研 HwVRDesktop（默认），1=官方 PCCastScreen（华为原生投屏，需先装驱动）
        public int CastEngine { get; set; }
        // 站立视线高度（米）：驱动上报的原始原点大致在头显处，地板要放到原点下方这个距离
        public double StandingHeight { get; set; }
    }

    static string _configPath;
    static Config _cfg;

    // 配置优先放在 exe 同目录（可随 exe 一起拷走），目录不可写时退回 LOCALAPPDATA
    static string ConfigPath
    {
        get
        {
            if (_configPath != null) return _configPath;
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                try
                {
                    string probe = Path.Combine(exeDir, ".wrtest");
                    File.WriteAllText(probe, "1");
                    File.Delete(probe);
                    _configPath = Path.Combine(exeDir, "VrGlassLauncher.config.json");
                    return _configPath;
                }
                catch { }
            }
            _configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                       @"VrGlassLauncher\config.json");
            return _configPath;
        }
    }

    static Config ReadConfig()
    {
        if (_cfg != null) return _cfg;
        _cfg = new Config();
        try
        {
            if (File.Exists(ConfigPath))
            {
                var ser = new JavaScriptSerializer();
                var c = ser.Deserialize<Config>(File.ReadAllText(ConfigPath));
                if (c != null)
                {
                    // 旧版默认 ResMode=0(自适应) 会随存盘写进配置；升级到 v2 时改为新默认
                    // 「强制 3200x1600@90」，用户之后显式选自适应会带 ConfigVersion=2 保留。
                    if (c.ConfigVersion < 2)
                    {
                        if (c.ResMode == 0) c.ResMode = 1;
                        c.ConfigVersion = 2;
                    }
                    _cfg = c;
                }
            }
        }
        catch { }
        return _cfg;
    }

    void LoadConfig()
    {
        var c = ReadConfig();

        // NOLO：配置有效就用，否则自动探测（界面不再提供路径选择）
        NoloRoot = ValidNolo(c.Nolo) ? c.Nolo.TrimEnd('\\') : DetectNoloRoot();

        // CF20 工具已随包集成：配置有效就用，否则自动探测，不再让用户手选路径
        _cf20Exe = (!string.IsNullOrEmpty(c.Cf20) && File.Exists(c.Cf20)) ? c.Cf20 : DetectCf20();

        FillSteamVrCombo(c.SteamVr);
        FillSteamVr6DofCombo(c.SteamVr6Dof);
        chkStartCf20.Checked = c.StartCf20;
        chkCf20Dual.Checked = c.Cf20Dual;
        chkStartSteamVr.Checked = c.StartSteamVr;
        chkAutoAddons.Checked = c.AutoManageAddons;
        chkSetDisplay.Checked = c.SetDisplay;
        chkMove.Checked = c.MoveDisplay;
        cboResMode.SelectedIndex = (c.ResMode >= 0 && c.ResMode < cboResMode.Items.Count) ? c.ResMode : 1;
        if (rbCastOfficial != null)
        {
            rbCastOfficial.Checked = c.CastEngine == 1;
            rbCastSelf.Checked = c.CastEngine != 1;
        }
        SetModeRadio(c.Mode);
        ApplyModeUi();
        UpdateCastDriverStatus();
    }

    void SaveConfig()
    {
        try
        {
            var c = new Config();
            c.SteamVr = cboSteamVr.Text.Trim();
            c.SteamVr6Dof = cboSteamVr6Dof != null ? cboSteamVr6Dof.Text.Trim() : "";
            c.UseCustomVr6Dof = true; // 6DoF 始终使用专用目录（通用组在该模式已隐藏）
            c.Nolo = NoloRoot;
            c.Cf20 = _cf20Exe;
            c.StartCf20 = chkStartCf20.Checked;
            c.Cf20Dual = chkCf20Dual.Checked;
            c.StartSteamVr = chkStartSteamVr.Checked;
            c.AutoManageAddons = chkAutoAddons.Checked;
            c.SetDisplay = chkSetDisplay.Checked;
            c.MoveDisplay = chkMove.Checked;
            c.ResMode = cboResMode.SelectedIndex >= 0 ? cboResMode.SelectedIndex : 1;
            c.ConfigVersion = 2;
            c.Mode = CurrentMode();
            c.CastEngine = (rbCastOfficial != null && rbCastOfficial.Checked) ? 1 : 0;

            var ser = new JavaScriptSerializer();
            string dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, ser.Serialize(c), new UTF8Encoding(false));
            _cfg = c;
        }
        catch { }
    }

    void FillSteamVrCombo(string prefer)
    {
        cboSteamVr.Items.Clear();
        var list = FindSteamVrRuntimes();
        foreach (string p in list) cboSteamVr.Items.Add(p);
        // 配置里的旧路径可能来自另一台机器，目录不存在就丢弃，避免首屏显示无效路径
        bool preferValid = !string.IsNullOrEmpty(prefer) && Directory.Exists(prefer);
        if (preferValid)
        {
            bool found = false;
            foreach (string p in list)
                if (string.Equals(Normalize(p), Normalize(prefer), StringComparison.Ordinal)) { found = true; break; }
            if (!found) cboSteamVr.Items.Add(prefer);
            cboSteamVr.Text = prefer;
        }
        else if (list.Count > 0)
            cboSteamVr.SelectedIndex = 0;
    }

    // ================= 设备枚举 =================
    void RefreshDevices()
    {
        lvDevices.BeginUpdate();
        lvDevices.Items.Clear();
        _glassDevice = null;
        _glassName = null;

        // 显示器
        ListViewItem glassItem = null;
        foreach (var d in GetDisplays())
        {
            bool glass = d.Id.IndexOf(GlassMonitorTag, StringComparison.OrdinalIgnoreCase) >= 0 ||
                         d.Name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0;
            var row = AddRow(glass ? "可用" : "其他", glass ? "HUAWEI VR Glass（显示器）" : "显示器 " + d.Name,
                   d.DeviceName + "  " + d.Id);
            if (glass)
            {
                glassItem = row;
                _glassDevice = d.DeviceName;
                _glassName = d.Name;

                // 顺便显示当前分辨率
                var cur = new DEVMODE();
                cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(d.DeviceName, ENUM_CURRENT_SETTINGS, ref cur))
                    AddRow("当前", "分辨率 / 位置",
                           cur.dmPelsWidth + "x" + cur.dmPelsHeight + "@" + cur.dmDisplayFrequency +
                           "   位置 " + cur.dmPositionX + "," + cur.dmPositionY);
            }
        }
        if (_glassDevice == null)
            AddRow("缺失", "HUAWEI VR Glass（显示器）", "未发现 " + GlassMonitorTag + "，请检查 USB-C 线");

        // HID / 6DoF
        AddRow(PnpExists("%VID_12D1&PID_1092%") ? "可用" : "缺失",
               "VR Glass IMU (HID)", "VID_12D1&PID_1092");
        AddRow(PnpExists("%VID_12D1&PID_3A09%") ? "可用" : "无",
               "Huawei 6DoF 套件", "VID_12D1&PID_3A09 (Par-CG012，可选)");

        // 进程
        AddRow(ProcAlive("NOLO_HOME") ? "运行中" : "未运行", "NOLO_HOME 追踪服务",
               NoloRoot.Length > 0 ? NoloRoot : "未安装（可选）");
        int handsOn = 0;
        if (_cf20 != null && _cf20._vive != null)
            for (int i = 0; i < 2; i++) if (_cf20._vive[i] != null) handsOn++;
        AddRow(handsOn > 0 ? (handsOn + " 只已连接") : "未连接", "CF20 手柄（内置蓝牙）",
               "在第 3 组扫描配对，无需外部工具");

        lvDevices.EndUpdate();
        if (glassItem != null) { glassItem.Selected = true; glassItem.Focused = true; glassItem.EnsureVisible(); }

        btnConnect.Enabled = !_busy;
        SetStatus(_glassDevice != null
            ? "已发现 VR Glass：" + _glassDevice + "（已选中，可连接）"
            : "未发现 VR Glass（仍可直接点“启动”，用于点亮扩展屏/调试；插好线缆后可刷新设备）");
    }

    ListViewItem AddRow(string state, string name, string id)
    {
        var it = new ListViewItem(state);
        it.SubItems.Add(name);
        it.SubItems.Add(id);
        if (state == "缺失") it.ForeColor = Color.Firebrick;
        else if (state == "可用" || state == "运行中" || state == "当前") it.ForeColor = Color.ForestGreen;
        lvDevices.Items.Add(it);
        return it;
    }

    // ================= 连接流程 =================
    void Connect()
    {
        if (_busy) return;
        // 初始化检测：VR Glass 虚拟显示驱动未装时主动弹窗引导一键安装（提权运行 DriverSetUp.exe），
        // 仍不阻断——用户选「否」或安装失败都照常继续，装好后后台自动刷新横幅状态。
        EnsureDriverPromptInstall(delegate(string s) { Log(s); });
        // 放宽：未检测到 VR Glass 也允许启动（便于先点亮扩展屏 / 无眼镜调试），
        // 仅记一条日志提醒；连接流程 [1/6] 与 ApplyDisplayMode 对无眼镜均安全跳过，不阻断。
        if (_glassDevice == null) Log("    未检测到 VR Glass 显示器，仍继续启动（显示调整会自动跳过）");

        int mode = CurrentMode();
        // 6DoF 可指定独立 SteamVR 目录（逆向 huaweiVR 驱动常需特定版本），其余模式用通用目录
        string vr = PickSteamVrForMode(mode, cboSteamVr.Text.Trim());
        string cf = _cf20Exe;
        if (cf.Length == 0) cf = DetectCf20();
        bool doCf = chkStartCf20.Checked;
        bool doVr = chkStartSteamVr.Checked;
        bool doDisp = chkSetDisplay.Checked;
        bool doMove = chkMove.Checked;
        int resMode = chkSetDisplay.Checked ? (cboResMode.SelectedIndex >= 0 ? cboResMode.SelectedIndex : 1) : -1;

        SaveConfig();
        SetBusy(true);
        Log("=== 开始【" + ModeName(mode) + "】模式 ===");
        Log("管理员权限: " + (IsAdmin() ? "是" : "否"));

        var t = new Thread(delegate()
        {
            int err = RunConnectFlow(vr, cf, doCf, chkCf20Dual.Checked, doVr, doDisp, doMove, resMode, mode, Log);
            Log(err == 0 ? "=== 连接流程完成 ===" : "=== 连接完成，有 " + err + " 个警告（见上） ===");
            SetStatus(err == 0 ? "连接完成" : "连接完成，有 " + err + " 个警告");
            SetBusy(false);
        });
        t.IsBackground = true;
        t.Start();
    }

    // 命令行 --connect：按配置文件直接跑完整连接流程（便于做“一键启动”快捷方式）
    internal static void RunConnectCli(string outFile)
    {
        var lines = new List<string>();
        Action<string> log = delegate(string s) { lines.Add(s); };
        try
        {
            var c = ReadConfig();
            NoloRoot = ValidNolo(c.Nolo) ? c.Nolo.TrimEnd('\\') : DetectNoloRoot();

            int mode = c.Mode;
            // 6DoF 始终用其专用 SteamVR 目录（该模式无通用目录入口），否则用通用目录
            bool use6 = mode == MODE_6DOF &&
                        !string.IsNullOrEmpty(c.SteamVr6Dof) && Directory.Exists(c.SteamVr6Dof);
            string vrSel = use6 ? c.SteamVr6Dof : c.SteamVr;
            string vr = (!string.IsNullOrEmpty(vrSel) && Directory.Exists(vrSel)) ? vrSel.TrimEnd('\\') : "";
            if (vr.Length == 0)
            {
                var rts = FindSteamVrRuntimes();
                if (rts.Count > 0) vr = rts[0];
            }
            if (use6) log("SteamVR(6DoF 自定义): " + vr);
            string cf = (!string.IsNullOrEmpty(c.Cf20) && File.Exists(c.Cf20)) ? c.Cf20 : DetectCf20();

            log("=== 命令行【" + ModeName(mode) + "】模式 ===");
            log("管理员权限: " + (IsAdmin() ? "是" : "否"));
            log("SteamVR: " + (vr.Length > 0 ? vr : "(未找到，回落到 steam://)"));
            log("CF20: " + (cf.Length > 0 ? cf : "(未找到)"));

            // 醒目提醒（不阻断）：未装驱动在日志高亮提示，流程照常继续。
            WarnDriverIfMissing(log);

            int resMode = c.SetDisplay ? c.ResMode : -1;
            int err = RunConnectFlow(vr, cf, c.StartCf20, c.Cf20Dual, c.StartSteamVr, c.SetDisplay, c.MoveDisplay, resMode, mode, log);
            log(err == 0 ? "=== 连接流程完成 ===" : "=== 连接完成，有 " + err + " 个警告（见上） ===");
            log("错误数: " + err);
            File.WriteAllText(outFile, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));

            // 投屏模式：HwVRDesktop 是独立进程，运行期间保持本进程以维持加载项禁用状态
            if (mode == MODE_CAST)
            {
                int guard = 0;
                while (ProcAlive("HwVRDesktop") && guard++ < 1440) Thread.Sleep(5000);
            }
            // 共享内存靠进程存活维持：命令行模式在 SteamVR 运行期间驻留后台
            else if (c.StartSteamVr)
            {
                for (int i = 0; i < 60 && !ProcAlive("vrserver"); i++) Thread.Sleep(1000);
                int guard = 0;
                while (ProcAlive("vrserver") && guard++ < 720) Thread.Sleep(5000);
            }
            // SteamVR 已退出，对称禁用本方案加载项
            if (c.AutoManageAddons)
            {
                SetAddonsEnabled(false, log);
                File.WriteAllText(outFile, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));
            }
            return;
        }
        catch (Exception e) { lines.Add("异常: " + e.Message); }
        File.WriteAllText(outFile, string.Join("\r\n", lines.ToArray()), new UTF8Encoding(false));
    }

    // 连接流程本体：GUI 与命令行 --connect 共用。mode 决定走哪条模块路径。
    internal static int RunConnectFlow(string vr, string cf, bool doCf, bool dual, bool doVr, bool doDisp, bool doMove, int resMode, int mode, Action<string> log)
    {
        int err = 0;
        try
        {
            // 让 vrpathreg / steamvr.vrsettings 定位跟随本次选用的 SteamVR 目录（6DoF 自定义目录生效关键）
            _activeVrRuntime = vr != null ? vr.TrimEnd('\\') : "";
            string glass = null, glassName = null;
            foreach (var d in GetDisplays())
            {
                if (d.Id.IndexOf(GlassMonitorTag, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.Name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0)
                { glass = d.DeviceName; glassName = d.Name; }
            }

            log("[0/6] 清理残留 SteamVR 进程与安全模式痕迹");
            CleanupSteamVrProcesses(log);
            ClearCrashTimestamp(log);
            // 本模式驱动加入 safe mode 白名单，打破「卡一次→永久 safe mode→108」死循环
            EnsureDriverInSafeModeWhitelist(mode, log);

            log("[1/6] 检测设备");
            if (glass == null) { log("    未发现 VR Glass 显示器"); err++; }
            else log("    VR Glass: " + glass + "  " + glassName);
            log("    IMU HID: " + (PnpExists("%VID_12D1&PID_1092%") ? "OK" : "缺失"));

            log("[2/6] NVIDIA 直连白名单");
            EnsureNvidiaWhitelist(log);

            log("[3/6] VR Glass 显示模式");
            if (doDisp) ApplyDisplayMode(log, doMove, resMode);
            else log("    已跳过（未勾选调整分辨率）");

            // ===== 投屏模式：桌面镜像直出眼镜屏，完全不碰 SteamVR / 驱动 / CF20 =====
            if (mode == MODE_CAST)
            {
                log("[4/6] 投屏模式：禁用全部 SteamVR 驱动加载项");
                if (ReadConfig().AutoManageAddons) SetAddonsForMode(MODE_CAST, false, log);
                else log("    自动管理加载项已关闭（投屏模式仍建议禁用 VR 驱动避免占用眼镜屏）");

                log("[5/6] 启动桌面投屏 HwVRDesktop");
                int cErr = StartCast(log);
                err += cErr;

                log("[6/6] 完成（投屏不走 SteamVR）");
                return err;
            }

            // ===== 6DoF 模式：华为官方 huaweiVR 驱动（头显 + 原生左右手柄）=====
            bool is6 = (mode == MODE_6DOF);
            // 6DoF 官方驱动只认 <包根>\steamVRDriver\huaweiVR；旧包只有 driver\huaweiVR 时先补齐布局
            string hwDir = is6 ? EnsureHwDriverLayout(log) : "";
            if (!is6) EnsureDriverPatched(log);   // 3DoF：修补 huaweicv1pro 的 NVAPI 无限重试（必须在 SteamVR 加载驱动前）
            log("[4/6] SteamVR 外部驱动登记" + (is6 ? "（6DoF：huaweiVR）" : "（3DoF：huaweicv1pro + cf20vive）"));
            if (is6 && hwDir.Length > 0)
            {
                // driver_huaweiVR.dll 硬编码按 <注册表Path>\steamVRDriver\huaweiVR\bin\win64\ 找
                // VR6DOF.dll 和 data\map\Map_*.bin；不写就找不到地图，Init 卡死 21 秒 →
                // watchdog 杀掉 → safe mode 拉黑 → HmdNotFound(108)。注册表 Path 必须指向包根。
                string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(hwDir));
                log("    [6DoF] 原注册表 Path: " + (ReadHwInstallPath().Length > 0 ? ReadHwInstallPath() : "(无)"));
                WriteHwInstallPath(packRoot, vr, log);
            }
            CleanSafeModeBlocks(log);
            string reg = FindVrPathRegFor(vr);
            if (reg == null) { log("    未找到 vrpathreg.exe，跳过驱动登记"); err++; }
            else
            {
                log("    vrpathreg: " + reg);
                if (is6)
                {
                    if (Directory.Exists(hwDir))
                    {
                        RegisterDriver(reg, hwDir, false, log);
                        // 关键：清掉其它版本/旧包残留的 huaweiVR 登记，只留本包这一条，
                        // 否则 SteamVR 会按驱动名加载先找到的旧 DLL → VR6DOF.dll error 126 → 108。
                        PruneOtherHuaweiVrDrivers(reg, hwDir, log);
                        string altHw = AlternateHwDriverDir(hwDir);
                        if (altHw.Length > 0 && Directory.Exists(altHw)) RegisterDriver(reg, altHw, true, log);
                    }
                    else { log("    华为 6DoF 驱动缺失：exe 同目录需要 driver\\huaweiVR"); err++; }
                    PruneStaleExternalDrivers(reg, hwDir, null, log);
                }
                else
                {
                    if (Directory.Exists(NoloDriverDir)) RegisterDriver(reg, NoloDriverDir, false, log);
                    else { log("    VR Glass 驱动目录缺失：exe 同目录需要 driver\\huaweicv1pro"); err++; }

                    if (doCf)
                    {
                        string cfDriver = Cf20DriverDir(cf);
                        if (cfDriver != null)
                        {
                            RegisterDriver(reg, cfDriver, false, log);
                            if (!Cf20DriverSupportsDualHand(cfDriver))
                                log("    [警告] " + cfDriver + " 内是旧版单手柄 driver_cf20vive.dll（无左手注册）"
                                    + "→ SteamVR 只会出现右手图标。请换成含 CF20-VIVE-LEFT 的双柄版 dll。");
                        }
                        else log("    未找到 CF20 的 driver\\cf20vive（不影响 Xbox/飞鼠模式）");
                    }
                    PruneStaleExternalDrivers(reg, NoloDriverDir, Cf20DriverDir(cf), log);
                }
            }

            // 加载项自动管理：按模式写入驱动组合（驱动登记后、SteamVR 启动前）
            if (ReadConfig().AutoManageAddons) SetAddonsForMode(mode, doCf, log);
            else log("    自动管理加载项已关闭，跳过");

            log("[5/6] 外设与追踪服务");
            if (is6)
            {
                log("    6DoF：华为官方驱动 + PCVR 助手（提供 6DoF 头部追踪），跳过 CF20 / NOLO 共享内存。");
                if (hwDir.Length > 0)
                {
                    string packRoot = Path.GetDirectoryName(Path.GetDirectoryName(hwDir));
                    StartHwAssistant(packRoot, vr, log); // 助手会改写注册表 Path，内部已复位
                }
            }
            else
            {
                if (doCf) StartCf20(cf, log, dual); else log("    已跳过 CF20 启动");
                if (ReadConfig().StartNolo) StartNoloHome(log);
                else log("    已跳过 NOLO_HOME：共享内存由启动器伪造，驱动登记由启动器接管");
                // NOLO_HOME 启动时会改写 openvrpaths.vrpath 的 external_drivers，
                // 把上面登记的 huaweicv1pro/cf20vive 挤掉、换回它自己的 NoloAllDrivers 驱动，
                // 导致 SteamVR 只加载 NOLO 官方驱动（还会被 block）→ 找不到头显 → 108。
                // 必须在 NOLO_HOME 之后重新登记本模式驱动并剔除 NOLO 官方驱动。
                if (reg != null)
                {
                    if (Directory.Exists(NoloDriverDir)) RegisterDriver(reg, NoloDriverDir, false, log);
                    if (doCf)
                    {
                        string cfDriverAfter = Cf20DriverDir(cf);
                        if (cfDriverAfter != null) RegisterDriver(reg, cfDriverAfter, false, log);
                    }
                    PruneStaleExternalDrivers(reg, NoloDriverDir, doCf ? Cf20DriverDir(cf) : null, log);
                }
                EnsureNoloSharedMemory(log);
                EnsureStandingHeight(ReadConfig().StandingHeight, log);
            }
            Thread.Sleep(2000);

            // 最后一道保险：助手（若启动）可能延迟改写注册表 Path。启动 SteamVR 前
            // 再写回本包根路径，确保 driver_huaweiVR.dll 按 <Path>\steamVRDriver\huaweiVR 找到资源。
            if (is6 && hwDir.Length > 0)
                WriteHwInstallPath(Path.GetDirectoryName(Path.GetDirectoryName(hwDir)), vr, log);

            log("[6/6] 启动 SteamVR");
            if (doVr)
            {
                long logStart = NewestVrServerLogLength(vr);
                string launched = StartSteamVr(vr, log);
                if (launched.Length > 0) err += VerifySteamVr(vr, logStart, log);
                // 3DoF + CF20：确认 cf20vive 真正被 SteamVR 加载（补登记 / 重启加载），
                // 否则手柄在 SteamVR 里看不到。移植自上游 driver_watch 自愈机制。
                if (!is6 && doCf) EnsureCf20DriverLive(reg, cf, vr, log);
            }
            else log("    已跳过 SteamVR 启动");

            // 启动模式时 plug 出虚拟扩展屏 HWI0000（退出/切换/连接前的清理名单不变，仍全清）。
            PlugVirtualDisplay(log);
        }
        catch (Exception e)
        {
            log("异常: " + e.Message);
            err++;
        }
        return err;
    }

    void RunCheck()
    {
        if (_busy) return;
        SetBusy(true);
        txtLog.Clear();
        Log("=== 体检（只读，不改任何设置） ===");
        var t = new Thread(delegate()
        {
            int e = CheckAll(Log);
            Log("错误数: " + e);
            SetStatus(e == 0 ? "体检通过" : "体检发现 " + e + " 个问题");
            SetBusy(false);
        });
        t.IsBackground = true;
        t.Start();
    }

    // ================= 体检（静态，可命令行调用） =================
    public static int CheckAll(Action<string> log)
    {
        int err = 0;
        log("=== HUAWEI VR Glass 体检 ===");
        log("管理员权限: " + (IsAdmin() ? "是" : "否"));
        log("配置: " + ConfigPath);

        // --check 直达时不经过窗体，这里自行补上路径探测
        if (string.IsNullOrEmpty(NoloRoot))
        {
            var c = ReadConfig();
            NoloRoot = ValidNolo(c.Nolo) ? c.Nolo.TrimEnd('\\') : DetectNoloRoot();
        }

        string glass = null, glassName = null;
        foreach (var d in GetDisplays())
        {
            bool isGlass = d.Id.IndexOf(GlassMonitorTag, StringComparison.OrdinalIgnoreCase) >= 0 ||
                           d.Name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isGlass) { glass = d.DeviceName; glassName = d.Name; }
        }
        if (glass == null) { log("[设备] VR Glass 显示器: 缺失（" + GlassMonitorTag + "）"); err++; }
        else
        {
            log("[设备] VR Glass 显示器: " + glass + "  " + glassName);
            var cur = new DEVMODE();
            cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (EnumDisplaySettings(glass, ENUM_CURRENT_SETTINGS, ref cur))
                log("       当前: " + cur.dmPelsWidth + "x" + cur.dmPelsHeight + "@" + cur.dmDisplayFrequency +
                    "  位置 " + cur.dmPositionX + "," + cur.dmPositionY);
        }

        bool imu = PnpExists("%VID_12D1&PID_1092%");
        log("[设备] IMU HID VID_12D1&PID_1092: " + (imu ? "OK" : "缺失"));
        if (!imu) err++;
        log("[设备] 6DoF 套件 VID_12D1&PID_3A09: " + PnpStateText("%VID_12D1&PID_3A09%"));
        log("[驱动] VR Glass 虚拟显示驱动: " + (OfficialDriverInstalled() ? "已安装" : "未安装")
            + "  虚拟屏 HWI0000: " + (VirtualDisplayPresent() ? "已枚举" : "未枚举")
            + (OfficialDriverInstalled() ? "" : "（可在顶部红色横幅点「安装 VR Glass 驱动」）"));

        string gpu = GpuName();
        log("[显卡] " + gpu);
        if (gpu.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            string wl = ReadNvidiaWhiteList();
            log("[显卡] 1641970VRWhiteList = " + (wl == null ? "(未设置)" : wl));
            if (wl == null || wl.IndexOf("HWV", StringComparison.OrdinalIgnoreCase) < 0)
            { log("       建议由启动器写入 HWV,*; （需管理员，重启后生效）"); err++; }
        }

        var runtimes = FindSteamVrRuntimes();
        if (runtimes.Count == 0) { log("[SteamVR] 未找到可用运行时"); err++; }
        else foreach (string r in runtimes)
            log("[SteamVR] " + r + (File.Exists(Path.Combine(r, @"bin\win64\vrmonitor.exe")) ? "  (vrmonitor OK)" : "  (缺少 vrmonitor)"));

        if (Directory.Exists(NoloDriverDir))
            log("[驱动] huaweicv1pro 登记: " + (IsDriverRegistered(NoloDriverDir) ? "已登记" : "未登记") + "  " + NoloDriverDir);
        else
        {
            log("[驱动] huaweicv1pro: 驱动目录缺失（exe 同目录需有 driver\\huaweicv1pro）");
            err++;
        }

        string noloExe = NoloRoot.Length > 0 ? Path.Combine(NoloRoot, "NOLO_HOME.exe") : "";
        if (noloExe.Length > 0 && File.Exists(noloExe)) log("[NOLO] 可选，已找到: " + NoloRoot);
        else log("[NOLO] 可选，未安装（VR Glass 3DoF 不需要；仅 NOLO 手柄 6DoF 需要）");

        var cfgNow = ReadConfig();
        string cf = (!string.IsNullOrEmpty(cfgNow.Cf20) && File.Exists(cfgNow.Cf20)) ? cfgNow.Cf20 : DetectCf20();
        log("[CF20] CF20-Controller.exe: " + (cf.Length > 0 ? cf : "未找到（可浏览指定，不影响键盘鼠标）"));
        if (cf.Length > 0)
        {
            string d = Cf20DriverDir(cf);
            log("[CF20] cf20vive 驱动: " + (d == null ? "无" : (IsDriverRegistered(d) ? "已登记" : "未登记")));
        }

        log("[进程] NOLO_HOME: " + (ProcAlive("NOLO_HOME") ? "运行中" : "未运行") +
            "   CF20: " + (ProcAlive("CF20-Controller") ? "运行中" : "未运行"));
        return err;
    }

    // ================= 步骤实现 =================
    static void EnsureNvidiaWhitelist(Action<string> log)
    {
        string gpu = GpuName();
        if (gpu.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) < 0)
        { log("    非 NVIDIA 显卡（" + gpu + "），跳过。"); return; }

        const string key = @"SYSTEM\CurrentControlSet\Services\nvlddmkm";
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(key, true))
            {
                if (k == null) { log("    打不开 nvlddmkm 服务键，跳过。"); return; }
                object v = k.GetValue("1641970VRWhiteList");
                if (v != null && v.ToString().IndexOf("HWV", StringComparison.OrdinalIgnoreCase) >= 0)
                { log("    已存在: 1641970VRWhiteList=" + v); return; }
                k.SetValue("1641970VRWhiteList", "HWV,*;", RegistryValueKind.String);
                log("    已写入 1641970VRWhiteList=HWV,*;（重启后由显卡驱动读取）");
            }
        }
        catch (Exception e) { log("    写入失败: " + e.Message); }
    }

    static string ReadNvidiaWhiteList()
    {
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\nvlddmkm", false))
            {
                if (k == null) return null;
                object v = k.GetValue("1641970VRWhiteList");
                return v == null ? null : v.ToString();
            }
        }
        catch { return null; }
    }

    // 官方 HwPCVRAssistant 的显示器布局（CheckDisplaySettings 实测）：
    //   虚拟屏 HWI0000 在 (vx,vy) 1920x1080 时，把眼镜屏 HWV0003 摆到 (vx, vy-1080) —— 紧贴虚拟屏正下方；
    //   没有虚拟屏时把眼镜屏放到最右侧显示器右边。SteamVR 扩展桌面模式的 "Headset Window"
    //   会完整铺在眼镜屏上（实测 1920x1080 下窗口 rect 与眼镜屏 rect 完全一致），无需 3200x1600 也点亮。
    static void ComputeGlassPosition(string glassDev, int glassH, out int tx, out int ty, Action<string> log)
    {
        int maxRight = 0;
        string virtDev = null;
        int virtX = 0, virtY = 0;
        foreach (var d in GetDisplays())
        {
            if (string.Equals(d.DeviceName, glassDev, StringComparison.OrdinalIgnoreCase)) continue;
            var cur = new DEVMODE();
            cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (!EnumDisplaySettings(d.DeviceName, ENUM_CURRENT_SETTINGS, ref cur)) continue;
            if (cur.dmPelsWidth <= 0 || cur.dmPelsHeight <= 0) continue;
            int right = cur.dmPositionX + cur.dmPelsWidth;
            if (right > maxRight) maxRight = right;
            if ((d.Id ?? "").IndexOf("HWI0000", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                virtDev = d.DeviceName; virtX = cur.dmPositionX; virtY = cur.dmPositionY;
            }
        }
        if (virtDev != null) { tx = virtX; ty = virtY - glassH; }
        else { tx = maxRight > 0 ? maxRight : (Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds.Right : 1920); ty = 0; }
        if (log != null) log("    眼镜屏目标位置: " + tx + "," + ty + (virtDev != null ? "（虚拟屏 HWI0000 正下方，官方助手布局）" : "（最右侧显示器右边）"));
    }

    static void ApplyDisplayMode(Action<string> log, bool move, int resMode)
    {
        // resMode: 0=自适应(自动挑最优)，1=强制 3200x1600@90，2=强制 1920x1080@60
        int wantW = TargetWidth, wantH = TargetHeight, wantHz = TargetHz;
        if (resMode == 2) { wantW = 1920; wantH = 1080; wantHz = 60; }
        log("    策略: " + (resMode == 0 ? "自适应" : ("强制 " + wantW + "x" + wantH + "@" + wantHz)));

        string dev = null;
        foreach (var d in GetDisplays())
            if (d.Id.IndexOf(GlassMonitorTag, StringComparison.OrdinalIgnoreCase) >= 0 ||
                d.Name.IndexOf("HUAWEI", StringComparison.OrdinalIgnoreCase) >= 0)
            { dev = d.DeviceName; break; }
        if (dev == null) { log("    无 VR Glass 设备，跳过。"); return; }

        // 枚举显示器提供的全部可用模式
        var all = new List<DEVMODE>();
        for (int i = 0; ; i++)
        {
            var m = new DEVMODE();
            m.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (!EnumDisplaySettings(dev, i, ref m)) break;
            if (m.dmPelsWidth > 0 && m.dmPelsHeight > 0) all.Add(m);
        }
        if (all.Count == 0) { log("    该显示器未报告任何可用模式，保持现状。"); return; }

        DEVMODE best;
        if (resMode == 0)
        {
            // 自适应：优先 2:1 宽高比(VR 眼镜原生 3200x1600)，在其中选分辨率最高、其次刷新率最高。
            // 没有 2:1 模式时退回全部模式里分辨率最高的。
            var cands = new List<DEVMODE>();
            foreach (var m in all)
            {
                double ratio = (double)m.dmPelsWidth / m.dmPelsHeight;
                if (ratio >= 1.9 && ratio <= 2.1) cands.Add(m);
            }
            if (cands.Count == 0)
            {
                log("    未发现 2:1 比例的原生模式，按最高分辨率自动选择");
                cands = all;
            }
            best = cands[0];
            foreach (var m in cands)
            {
                long areaM = (long)m.dmPelsWidth * m.dmPelsHeight;
                long areaB = (long)best.dmPelsWidth * best.dmPelsHeight;
                if (areaM > areaB || (areaM == areaB && m.dmDisplayFrequency > best.dmDisplayFrequency))
                    best = m;
            }
            log("    自适应选定: " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency);
        }
        else
        {
            var modes = new List<DEVMODE>();
            foreach (var m in all)
                if (m.dmPelsWidth == wantW && m.dmPelsHeight == wantH) modes.Add(m);
            if (modes.Count == 0)
            {
                // 本机 AMD 驱动模式表里没有 EDID 的 3200x1600@90/@70（ChangeDisplaySettingsEx 必返 -2，
                // 官方助手同样失败）。回退到最高分辨率（1920x1080@60 优先），不算错误。
                var fb = new List<DEVMODE>();
                foreach (var m in all)
                    if (m.dmPelsWidth == 1920 && m.dmPelsHeight == 1080) fb.Add(m);
                if (fb.Count > 0)
                {
                    best = fb[0];
                    foreach (var m in fb)
                        if (Math.Abs(m.dmDisplayFrequency - 60) < Math.Abs(best.dmDisplayFrequency - 60)) best = m;
                }
                else
                {
                    best = all[0];
                    foreach (var m in all)
                    {
                        long am = (long)m.dmPelsWidth * m.dmPelsHeight;
                        long ab = (long)best.dmPelsWidth * best.dmPelsHeight;
                        if (am > ab || (am == ab && m.dmDisplayFrequency > best.dmDisplayFrequency)) best = m;
                    }
                }
                log("    该显示器未提供 " + wantW + "x" + wantH + " 模式（AMD 驱动未把 EDID 时序放进模式表），回退 " +
                    best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency +
                    "（扩展桌面 + SteamVR Headset Window 点亮）");
            }
            else
            {
                best = modes[0];
                foreach (var m in modes)
                    if (Math.Abs(m.dmDisplayFrequency - wantHz) < Math.Abs(best.dmDisplayFrequency - wantHz)) best = m;
            }
        }

        var cur = new DEVMODE();
        cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref cur);
        bool modeOk = cur.dmPelsWidth == best.dmPelsWidth && cur.dmPelsHeight == best.dmPelsHeight &&
                      cur.dmDisplayFrequency == best.dmDisplayFrequency;
        int tx, ty;
        ComputeGlassPosition(dev, best.dmPelsHeight, out tx, out ty, log);
        bool posOk = cur.dmPositionX == tx && cur.dmPositionY == ty;
        log("    当前: " + cur.dmPelsWidth + "x" + cur.dmPelsHeight + "@" + cur.dmDisplayFrequency +
            "  位置 " + cur.dmPositionX + "," + cur.dmPositionY);

        if (modeOk && (!move || posOk)) { log("    已符合要求，无需改动。"); return; }

        if (!modeOk)
        {
            best.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY | DM_BITSPERPEL;
            long rc = ChangeDisplaySettingsEx(dev, ref best, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (rc != DISP_CHANGE_SUCCESSFUL) log("    切换分辨率失败，返回码 " + rc);
            else log("    已设为 " + best.dmPelsWidth + "x" + best.dmPelsHeight + "@" + best.dmDisplayFrequency);
        }

        if (move && !posOk)
        {
            var pos = new DEVMODE();
            pos.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref pos);
            pos.dmPositionX = tx;
            pos.dmPositionY = ty;
            pos.dmFields = DM_POSITION;
            long rc2 = ChangeDisplaySettingsEx(dev, ref pos, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            log(rc2 == DISP_CHANGE_SUCCESSFUL
                ? "    已移动到 " + tx + "," + ty
                : "    移动失败，返回码 " + rc2 + "（可在显示设置里手动拖动）");
        }
    }

    // 破解点（2026-12-15）：driver_huaweicv1pro.dll 的 CServerDriver 构造函数会调用 NVAPI
    // 枚举显示器（懒加载 nvapi64.dll）。本机是 AMD GPU、系统无 nvapi64.dll，查询必失败；
    // 而失败分支 `jne` 绕过了重试次数上限，每 1.5s 重试一次且永不退出，约 14 次后正好撞上
    // SteamVR 的 21s watchdog，触发 safe mode 把 huaweicv1pro/cf20vive 一起拉黑 → 108。
    // 补丁：把 `75 05`（jne +5）改成 `EB 22`（jmp 到循环出口），跳过 NVAPI 无限重试，
    // 初始化耗时从 21.33s 降到 ~1.5s，之后 HMD 可正常注册（实测 Active HMD set to huaweicv1pro.disco）。
    // 用特征码定位而非硬编码偏移，驱动升级后若匹配不到会安全跳过。
    static void EnsureDriverPatched(Action<string> log)
    {
        string dir = NoloDriverDir;
        if (string.IsNullOrEmpty(dir)) return;
        string dll = Path.Combine(dir, @"bin\win64\driver_huaweicv1pro.dll");
        if (!File.Exists(dll)) return;
        try
        {
            byte[] sig = { 0x75, 0x05, 0x83, 0xFB, 0x03, 0x7E, 0x1D };
            byte[] fix = { 0xEB, 0x22, 0x83, 0xFB, 0x03, 0x7E, 0x1D };
            byte[] data = File.ReadAllBytes(dll);
            int at = IndexOfBytes(data, fix, 0);
            if (at >= 0) { log("    [驱动补丁] NVAPI 无限重试已修补，跳过"); return; }
            at = IndexOfBytes(data, sig, 0);
            if (at < 0) { log("    [驱动补丁] 未匹配特征码（驱动可能已升级），跳过"); return; }
            string bak = dll + ".vrglass.bak";
            if (!File.Exists(bak)) File.Copy(dll, bak, false);
            Array.Copy(fix, 0, data, at, fix.Length);
            File.WriteAllBytes(dll, data);
            log("    [驱动补丁] 已修补 NVAPI 无限重试 @0x" + at.ToString("X") + "（21s→1.5s）");
        }
        catch (Exception e) { log("    [驱动补丁] 失败: " + e.Message); }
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

    static void RegisterDriver(string vrpathreg, string dir, bool remove, Action<string> log)
    {
        if (!Directory.Exists(dir)) { log("    驱动目录不存在: " + dir); return; }
        bool listed = IsDriverRegistered(dir);
        if (remove)
        {
            if (!listed) { log("    未登记，无需移除: " + ShortDir(dir)); return; }
        }
        else if (listed)
        {
            log("    已登记，跳过: " + ShortDir(dir));
            return;
        }
        RunVrPathReg(vrpathreg, remove ? "removedriver" : "adddriver", dir, log);
    }

    static int RunVrPathReg(string vrpathreg, string verb, string dir, Action<string> log)
    {
        string arg = verb + " \"" + dir.TrimEnd('\\') + "\"";
        try
        {
            var psi = new ProcessStartInfo(vrpathreg, arg);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            var p = Process.Start(psi);
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            log("    " + verb + " " + ShortDir(dir) +
                "  退出码 " + p.ExitCode + (outp.Trim().Length > 0 ? "  " + outp.Trim() : ""));
            return p.ExitCode;
        }
        catch (Exception e) { log("    vrpathreg 调用失败: " + e.Message); return -1; }
    }

    // 精简包只保留随包的 huaweicv1pro：清掉指向失效目录的条目，
    // 以及没有真实 NOLO 环境时的 nolo 控制器驱动（否则 vrserver 会报驱动加载失败）
    static void PruneStaleExternalDrivers(string vrpathreg, string keepDriver, string keepCf, Action<string> log)
    {
        bool realNolo = ValidNolo(NoloRoot);
        var drop = new List<string>();
        foreach (string d in ReadPathArray("external_drivers"))
        {
            if (string.IsNullOrEmpty(d)) continue;
            if (Normalize(d) == Normalize(keepDriver)) continue;
            if (!string.IsNullOrEmpty(keepCf) && Normalize(d) == Normalize(keepCf)) continue;
            string nd = Normalize(d);
            // NOLO 官方老驱动（NoloAllDrivers\nolo=nolo 手柄、NoloAllDrivers\driver=nolo_vr）
            // 与本方案 3DoF（huaweicv1pro + cf20vive）冲突：nolo_vr Init 会卡 21 秒触发
            // watchdog → safe mode → 把 huaweicv1pro/cf20vive 一起拉黑 → 全部报 108。
            // 这两条无论 NOLO 是否安装都必须剔除；我们只要 NOLO_HOME.exe 的 ZMQ 服务，不用它的驱动。
            bool noloCtl = nd.IndexOf(@"\noloalldrivers\nolo", StringComparison.Ordinal) >= 0 ||
                           nd.IndexOf(@"\noloalldrivers\driver", StringComparison.Ordinal) >= 0;
            if (!Directory.Exists(d)) drop.Add(d);
            else if (noloCtl) drop.Add(d);
        }
        if (drop.Count == 0) { log("    外部驱动列表干净（只保留精简包驱动）"); return; }
        foreach (string d in drop) RunVrPathReg(vrpathreg, "removedriver", d, log);
        // vrpathreg 对“目录已不存在”的条目会静默跳过，这里直接改写 openvrpaths.vrpath 兜底
        int cleaned = RemoveDriversFromVrPathFile(drop);
        if (cleaned > 0) log("    已从 openvrpaths.vrpath 直接清除 " + cleaned + " 个失效条目");
    }

    // 直接从 openvrpaths.vrpath 删除指定 external_drivers 条目（与 vrpathreg 的写法无关）
    static int RemoveDriversFromVrPathFile(List<string> drop)
    {
        try
        {
            string f = FindOpenVrPaths();
            if (f == null || !File.Exists(f)) return 0;
            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            if (root == null) return 0;
            object v;
            if (!root.TryGetValue("external_drivers", out v) || v == null) return 0;
            var arr = v as System.Collections.IEnumerable;
            if (arr == null || v is string) return 0;
            var bad = new List<string>();
            foreach (string s in drop) bad.Add(Normalize(s));
            var keep = new List<object>();
            int removed = 0;
            foreach (object o in arr)
            {
                string s = o as string;
                if (s != null && bad.Contains(Normalize(s))) { removed++; continue; }
                keep.Add(o);
            }
            if (removed == 0) return 0;
            root["external_drivers"] = keep.ToArray();
            File.WriteAllText(f, ser.Serialize(root), new UTF8Encoding(false));
            return removed;
        }
        catch { return 0; }
    }

    // SteamVR 驱动 Init 会读 NOLO_HOME 的命名共享内存（4 字节长度 + UTF-8 JSON），
    // 没有映射会抛 nlohmann::type_error 导致驱动加载失败。这里由启动器伪造并全程持有。
    // 必须用 NOLO_HOME 原版完整 JSON（exe 同目录 nolo_sharedmemory.json，1498 字节）：
    // 只写精简字段时驱动虽能加载，但初始化会跳过显示枚举（vrserver 日志无 find HWV），
    // vrcompositor 随即报 Invalid adapter output (-1) 导致眼镜黑屏。
    static bool EnsureNoloSharedMemory(Action<string> log)
    {
        if (_noloMap != null)
        {
            log("    NOLO 共享内存已就绪（启动器保持运行以维持映射）");
            return true;
        }
        try
        {
            const int size = 4096;
            // 优先使用随包的 NOLO_HOME 原版 JSON（1498 字节，逐字节复刻），确保驱动走完整初始化路径
            string payloadFile = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? "", "nolo_sharedmemory.json");
            string noloJson = File.Exists(payloadFile) ? File.ReadAllText(payloadFile, Encoding.UTF8).Trim() : "";
            if (noloJson.Length == 0)
                noloJson =
                    @"{""serialNumber"":""NOLOVR-001"",""modelNumber"":""NOLOVR driver server""," +
                    @"""adapterIndex"":0,""IPD"":0.064,""secondsFromVsyncToPhotons"":0.005," +
                    @"""displayFrequency"":72,""listenPort"":9944,""listenHost"":""0.0.0.0""," +
                    @"""controlListenPort"":9944,""controlListenHost"":""127.0.0.1""," +
                    @"""useKeyedMutex"":true,""renderWidth"":0,""renderHeight"":0," +
                    @"""enableSound"":true,""soundDevice"":"""",""debugLog"":false," +
                    @"""FovUp"":45,""FovDown"":45,""FovLeft"":45,""FovRight"":45," +
                    @"""enableController"":false,""numberChannel"":2,""supportGpuEncoder"":true," +
                    @"""lowVersionDriver"":true}";
            try { _noloMap = MemoryMappedFile.CreateNew(NoloSharedMemoryName, size); }
            catch (IOException) { _noloMap = MemoryMappedFile.OpenExisting(NoloSharedMemoryName); }
            _noloView = _noloMap.CreateViewAccessor(0, size, MemoryMappedFileAccess.ReadWrite);
            byte[] json = Encoding.UTF8.GetBytes(noloJson);
            _noloView.Write(0, json.Length);
            _noloView.WriteArray(4, json, 0, json.Length);
            _noloView.Flush();
            log("    已伪造 NOLO_HOME 共享内存（4 字节长度 + " + json.Length + " 字节原版 JSON），无需安装 NOLO");
            return true;
        }
        catch (Exception e)
        {
            log("    共享内存创建失败: " + e.Message + "（驱动可能加载失败）");
            return false;
        }
    }

    // SteamVR 的玩家身高/地板（站立零点）存在 chaperone_info.vrchap 的 standing.translation 里。
    // 注意：真实文件由 openvrpaths.vrpath 的 config 登记（本机为 D:\Program Files\Steam\config），
    // 旧代码只写 %LOCALAPPDATA%\openvr\config\（该目录不存在），导致身高设置从未生效。
    // 本驱动的原始原点大致落在头显处，地板等于原点就会浮在眼睛高度（看起来“地板在天上”）；
    // 实测该文件里 standing 的 Y 取正值才会把地板压到脚下，故写入 0,+StandingHeight,0。
    static void EnsureStandingHeight(double meters, Action<string> log)
    {
        if (meters <= 0) { log("    玩家身高设置为 0，跳过"); return; }
        try
        {
            // 优先写 openvrpaths 登记的 config 目录里真实存在的 chaperone，兜底旧路径。
            var cands = new List<string>();
            foreach (string dir in ReadPathArray("config"))
                if (!string.IsNullOrEmpty(dir)) cands.Add(Path.Combine(dir, "chaperone_info.vrchap"));
            cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                   @"openvr\config\chaperone_info.vrchap"));
            string f = null;
            foreach (string p in cands) { if (File.Exists(p)) { f = p; break; } }
            if (f == null) { log("    chaperone_info.vrchap 未生成，跳过玩家身高（先跑一次 SteamVR 再连）"); return; }
            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            object uObj;
            if (root == null || !root.TryGetValue("universes", out uObj) || uObj == null)
            { log("    chaperone 解析失败，跳过地板高度"); return; }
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
            if (n == 0) { log("    chaperone 无 standing 段，跳过玩家身高"); return; }
            File.WriteAllText(f, ser.Serialize(root), new UTF8Encoding(false));
            log("    玩家身高已设为 " + (meters * 100).ToString("0") + "cm（standing 零点 0,+" + meters.ToString("0.00") + ",0）");
            log("    写入: " + f);
        }
        catch (Exception e) { log("    设置地板高度失败: " + e.Message); }
    }

    // SteamVR 上次异常退出会留下崩溃标记，存在即强制安全模式，必须在启动前删除
    static void ClearCrashTimestamp(Action<string> log)
    {
        var cands = new List<string>();
        foreach (string s in SteamRoots())
            if (!string.IsNullOrEmpty(s)) cands.Add(Path.Combine(s, @"config\vrserver_crash_timestamp.txt"));
        foreach (string rt in ReadPathArray("runtime"))
        {
            cands.Add(Path.Combine(rt, @"config\vrserver_crash_timestamp.txt"));
            cands.Add(Path.Combine(rt, @"bin\win64\vrserver_crash_timestamp.txt"));
        }
        foreach (string c in ReadPathArray("config"))
            cands.Add(Path.Combine(c, "vrserver_crash_timestamp.txt"));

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
                log("    已删除崩溃标记: " + p);
            }
            catch (Exception e) { log("    删除失败 " + p + ": " + e.Message); }
        }
        if (n == 0) log("    无崩溃标记（不会强制进安全模式）");
    }

    // 把本模式驱动加入 SteamVR safe mode 白名单（resources/safe_mode_driver_whitelist.json）。
    // huaweicv1pro/huaweiVR/cf20vive 默认不在名单，一旦上次 watchdog abort 留下 crash 记录，
    // SteamVR 进 safe mode 就只加载白名单驱动，本方案驱动必被 block → 108。
    static void EnsureDriverInSafeModeWhitelist(int mode, Action<string> log)
    {
        var names = new List<string>();
        if (mode == MODE_6DOF) names.Add("huaweiVR");
        else { names.Add("huaweicv1pro"); names.Add("cf20vive"); }
        var ser = new JavaScriptSerializer();
        var dirs = new List<string>();
        foreach (string rt in ReadPathArray("runtime")) if (!string.IsNullOrEmpty(rt)) dirs.Add(rt);
        foreach (string s in SteamRoots())
            if (!string.IsNullOrEmpty(s))
                dirs.Add(Path.Combine(s, @"steamapps\common\SteamVR"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rt in dirs)
        {
            if (!seen.Add(rt)) continue;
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
                    list.Add(o); have.Add(s);
                }
                bool changed = false;
                foreach (string nm in names)
                    if (!have.Contains(nm)) { list.Add(nm); changed = true; }
                if (!changed) continue;
                d["drivers"] = list.ToArray();
                string bak = f + ".vrglass.bak";
                try { if (!File.Exists(bak)) File.Copy(f, bak, true); } catch { }
                File.WriteAllText(f, ser.Serialize(d), new UTF8Encoding(false));
                log("    已将本模式驱动加入 safe mode 白名单: " + string.Join(", ", names.ToArray()));
            }
            catch (Exception e) { log("    白名单更新失败(" + ShortDir(f) + "): " + e.Message); }
        }
    }

    static string ShortDir(string d)
    {
        int i = d.LastIndexOf('\\');
        return i > 0 ? "…\\" + d.Substring(i + 1) : d;
    }

    static void StartCf20(string exe, Action<string> log, bool dual = false)
    {
        log("    CF20 手柄（内置蓝牙）" + (dual ? "（双手柄：左 + 右）" : ""));
        try
        {
            if (_cf20 == null)
            {
                // 命令行模式可能没有 GUI 实例：这里补建一个无 UI 的控制器。
                _cf20 = new Cf20Controller(
                    delegate(string s) { log("        " + s); },
                    delegate(List<BleDeviceInfo> list) { },
                    delegate(int hand, string state, string text) { log("        " + (hand == 1 ? "左手" : "右手") + ": " + text); });
            }
            _cf20.SetMode(Cf20Settings.Mode.Vive);
            _cf20.AutoConnect(dual);
        }
        catch (Exception e) { log("        CF20 启动失败: " + e.Message); }
    }

    static int ProcCount(string name)
    {
        try { return Process.GetProcessesByName(name).Length; }
        catch { return 0; }
    }

    // 启动器退出时收尾：结束连接时拉起的 SteamVR 全套、NOLO 追踪、CF20 服务，
    // 否则残留进程会让下次连接被判为安全模式或抢占端口。
    static int StopRelatedServices()
    {
        int killed = 0;
        for (int round = 0; round < 3; round++)
        {
            int n = 0;
            foreach (string name in ManagedProcessNames)
            {
                Process[] ps;
                try { ps = Process.GetProcessesByName(name); } catch { continue; }
                foreach (Process p in ps)
                {
                    if (IsGhost(p)) { p.Dispose(); continue; }
                    int pid = p.Id;
                    try { p.Kill(); n++; }
                    catch { if (WmiTerminate(pid)) n++; }
                    p.Dispose();
                }
            }
            killed += n;
            if (n == 0) break;
            Thread.Sleep(800);
        }
        return killed;
    }

    // 释放伪造的 NOLO_HOME 命名共享内存（进程退出本会自动释放，这里显式收尾，便于下次 CreateNew）
    static void ReleaseNoloSharedMemory()
    {
        try { if (_noloView != null) { _noloView.Dispose(); _noloView = null; } } catch { }
        try { if (_noloMap != null) { _noloMap.Dispose(); _noloMap = null; } } catch { }
    }

    // 结束残留 SteamVR 进程：卡死的 vrserver 会让 SteamVR 一直判为安全模式、报 Hmd Not Found
    internal static int CleanupSteamVrProcesses(Action<string> log)
    {
        int found = 0;
        int ghosts = 0;
        for (int round = 0; round < 4; round++)
        {
            int n = 0;
            foreach (string name in ManagedProcessNames)
            {
                Process[] ps;
                try { ps = Process.GetProcessesByName(name); } catch { continue; }
                foreach (Process p in ps)
                {
                    if (IsGhost(p)) { ghosts++; p.Dispose(); continue; }
                    int pid = p.Id;
                    n++;
                    if (round > 0) log("    重试结束 " + name + " (PID " + pid + ")");
                    try { p.Kill(); }
                    catch { WmiTerminate(pid); }
                    p.Dispose();
                }
            }
            if (round == 0)
            {
                if (n == 0)
                {
                    if (ghosts > 0) log("    没有可结束的残留进程（" + ghosts + " 个已退出的空壳进程已忽略）");
                    else log("    没有残留进程");
                    return 0;
                }
                found = n;
                log("    发现 " + n + " 个进程，正在结束…");
            }
            if (n == 0) break;
            Thread.Sleep(2000);
        }
        if (ghosts > 0) log("    另发现 " + ghosts + " 个已退出的空壳进程，已忽略（重启后自动消失）");

        int left = 0;
        foreach (string name in ManagedProcessNames)
        {
            Process[] ps;
            try { ps = Process.GetProcessesByName(name); } catch { continue; }
            foreach (Process p in ps)
            {
                if (IsGhost(p)) { p.Dispose(); continue; }
                left++;
                log("    无法结束 " + name + " (PID " + p.Id + ")");
                p.Dispose();
            }
        }
        if (left == 0) log("    已结束 " + found + " 个残留进程");
        else log("    " + left + " 个进程卡在内核里，SteamVR 会继续进安全模式，需重启系统");
        return left;
    }

    static bool WmiTerminate(int pid)
    {
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT * FROM Win32_Process WHERE ProcessId=" + pid))
            {
                foreach (ManagementObject mo in s.Get())
                {
                    object r = mo.InvokeMethod("Terminate", null);
                    if (r != null && Convert.ToInt32(r) == 0) return true;
                }
            }
        }
        catch { }
        return false;
    }

    // 投屏模式：按投屏引擎选择启动。返回错误计数。
    //   CastEngine=1 → 官方 PCCastScreen（华为原生投屏）；
    //   其余 → 自研 HwVRDesktop（桌面镜像直出眼镜屏）。
    static int StartCast(Action<string> log)
    {
        if (ReadConfig().CastEngine == 1)
        {
            log("[5/6] 投屏引擎：官方 PCCastScreen");
            return StartOfficialCast(log);
        }
        // 两种投屏互斥：启动自研前先结束官方投屏，避免两个程序同时占用眼镜屏。
        StopProcessByName("PCCastScreen", log);
        string exe = CastExe;
        if (exe.Length == 0)
        {
            log("    未找到 HwVRDesktop.exe（应与启动器同目录）；投屏程序缺失。");
            return 1;
        }
        if (ProcAlive("HwVRDesktop"))
        {
            log("    HwVRDesktop 已在运行，不重复启动。");
            return 0;
        }
        try
        {
            var psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            psi.UseShellExecute = false;
            Process.Start(psi);
            log("    已启动桌面投屏 HwVRDesktop.exe（眼镜屏 3200x1600 直出）。");
            log("    快捷键：Ctrl+Alt+Home 回中 / Ctrl+Alt+方向键 平移 / Ctrl+Alt+Q 退出（需先在 ini 绑定 exit）。");
            return 0;
        }
        catch (Exception e)
        {
            log("    启动 HwVRDesktop 失败: " + e.Message);
            return 1;
        }
    }

    static void StartNoloHome(Action<string> log)
    {
        if (ProcAlive("NOLO_HOME")) { log("    NOLO HOME 已在运行，复用。"); return; }
        if (!ValidNolo(NoloRoot))
        {
            log("    未装 NOLO，跳过追踪服务（VR Glass 头显姿态由驱动内置 Hmd.dll 直接读 IMU，不需要 NOLO）");
            return;
        }
        log("    NOLO HOME（NOLO 手柄 6DoF 追踪）");
        string exe = Path.Combine(NoloRoot, "NOLO_HOME.exe");
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = NoloRoot,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized
            };
            Process.Start(psi);
            log("        已启动。");
        }
        catch (Exception e) { log("        启动失败: " + e.Message); }
    }

    // 返回实际拉起的 exe 路径（空串表示只请求了 steam:// 或启动失败），供启动后校验使用。
    static string StartSteamVr(string dir, Action<string> log)
    {
        // 不再因为 vrserver 存在就跳过：残留/空壳 vrserver 会让 SteamVR 永远停在“未启动”，
        // 直接拉起 vrmonitor 更可靠，SteamVR 自己会复用已在运行的 vrserver。
        if (!string.IsNullOrEmpty(dir))
        {
            string[] cands = { @"bin\win64\vrmonitor.exe", @"bin\win64\vrstartup.exe", @"bin\win32\vrmonitor.exe" };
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
                    log("    已启动 " + exe);
                    return exe;
                }
                catch (Exception e) { log("    启动 " + exe + " 失败: " + e.Message + "，尝试下一个入口 / 回落到 Steam"); }
            }
            log("    所选目录下没有 vrmonitor.exe / vrstartup.exe");
        }

        try
        {
            Process.Start(new ProcessStartInfo("steam://rungameid/250820") { UseShellExecute = true });
            log("    已请求 Steam 启动 SteamVR（steam://rungameid/250820）");
        }
        catch (Exception e) { log("    启动失败: " + e.Message + "（可手动在 Steam 里启动 SteamVR）"); }
        return "";
    }

    // ==== CF20 驱动加载自愈（移植上游 AntennaBaobao/CF20-Controller v0.1.1）====
    // 上游专门修「模拟 Vive 手柄消失」：NOLO_HOME / 其它程序会重写 SteamVR 外部驱动列表，
    // 把 cf20vive 挤掉；或 SteamVR 已运行时才登记驱动 → vrserver 不会重新枚举 → 手柄看不到。
    // 闭环：①登记丢失就补回 ②等 SteamVR 加载（查 47620 监听者==vrserver）
    //      ③登记在但未加载→修复并重启 SteamVR ④再验证。只动 cf20vive 自身，不动其它驱动。
    static void EnsureCf20DriverLive(string reg, string cf, string vr, Action<string> log)
    {
        string cfDir = Cf20DriverDir(cf);
        if (cfDir == null || !Directory.Exists(cfDir))
        {
            log("    [CF20自愈] 未找到包内 driver\\cf20vive，跳过加载校验");
            return;
        }

        // ① 登记检查：NOLO_HOME 启动后可能把 cf20vive 从 external_drivers 挤掉，补回。
        if (reg != null && !IsDriverRegistered(cfDir))
        {
            log("    [CF20自愈] cf20vive 登记丢失，正在补回…");
            RegisterDriver(reg, cfDir, false, log);
        }

        // ② 等 SteamVR 加载驱动：轮询 47620 监听者是否变成 vrserver（最多 ~12 秒）。
        //    3DoF 下 SteamVR 要先初始化 huaweicv1pro 头显（共享内存 / NVAPI / 显示模式），
        //    再加载 cf20vive，整体比 6DoF 慢，等待太短会误判成「未加载」。
        string detail;
        if (Cf20DriverLive(out detail)) { log("    [CF20自愈] " + detail); return; }
        for (int i = 0; i < 12; i++)
        {
            Thread.Sleep(1000);
            if (Cf20DriverLive(out detail)) { log("    [CF20自愈] " + detail); return; }
        }

        // ③ 仍未加载：只复查一次登记 + 给出提示，绝不自动重启 SteamVR。
        //    v3.4.2 曾在此自动 Kill 并重启 SteamVR，会掐断刚启动的 huaweicv1pro 头显初始化，
        //    导致头显图标消失、pose 无效，手柄即便登记也在场景里看不到（回归，已移除）。
        //    上游的「修复并重启」是用户在面板手动触发，不能放进连接流程自动执行。
        if (reg != null && !IsDriverRegistered(cfDir)) RegisterDriver(reg, cfDir, false, log);
        log("    [CF20自愈] " + detail + "。若手柄仍未出现：在 CF20 面板确认已选「模拟 Vive」并连上手柄，"
            + "待头显图标显示后再点面板的「修复并重启 SteamVR」。");
    }

    // 重启 SteamVR 让 vrserver 重新枚举 external_drivers（上游 launch_steamvr(restart=True) 等价）。
    // 先优雅结束 vrserver/vrmonitor，再重新拉起；不解除安全模式、不改其它驱动。
    static void RestartSteamVrForCf20(string vr, Action<string> log)
    {
        try
        {
            foreach (string name in new string[] { "vrmonitor", "vrserver", "vrstartup" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); } catch { }
                    p.Dispose();
                }
            }
            Thread.Sleep(2000);
        }
        catch (Exception e) { log("    [CF20自愈] 结束 SteamVR 进程异常: " + e.Message); }
        string launched = StartSteamVr(vr, log);
        if (launched.Length == 0) log("    [CF20自愈] 未能重新拉起 SteamVR，请手动启动");
    }

    // 进程起来 ≠ SteamVR 生效：huaweiVR 可能在毫秒级报 HmdNotFound(108) 后退出。
    // 读 vrserver.txt 尾部做结果校验；日志路径取自 openvrpaths.vrpath，不写死 LocalAppData。
    static long NewestVrServerLogLength(string vr)
    {
        string best = "";
        DateTime newest = DateTime.MinValue;
        foreach (string c in SteamVrLogFiles(vr))
        {
            try
            {
                if (!File.Exists(c)) continue;
                DateTime t = File.GetLastWriteTime(c);
                if (t > newest) { newest = t; best = c; }
            }
            catch { }
        }
        if (best.Length == 0) return 0;
        try { return new FileInfo(best).Length; } catch { return 0; }
    }

    static int VerifySteamVr(string vr, long startOffset, Action<string> log)
    {
        string f = "";
        DateTime newest = DateTime.MinValue;
        foreach (string c in SteamVrLogFiles(vr))
        {
            try
            {
                if (!File.Exists(c)) continue;
                DateTime t = File.GetLastWriteTime(c);
                if (t > newest) { newest = t; f = c; }
            }
            catch { }
        }
        log("    校验 SteamVR 实际状态（等待 vrserver 出结果）...");
        if (f.Length == 0)
        {
            log("    未找到 vrserver.txt，无法校验 SteamVR 状态");
            return 0;
        }
        // 只读本次启动之后新增的日志，避免复用旧 vrmonitor 实例时误报上次结果。
        long nowLen = 0;
        string seg = "";
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(500);
            try { nowLen = new FileInfo(f).Length; } catch { break; }
            if (nowLen > startOffset)
            {
                long from = Math.Max(startOffset, nowLen - 160 * 1024);
                seg = ReadRange(f, from, 160 * 1024);
                if (seg.IndexOf("HmdNotFound", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("HwSlamApi", StringComparison.OrdinalIgnoreCase) >= 0) break;
                if (seg.IndexOf("No connected devices found", StringComparison.OrdinalIgnoreCase) >= 0) break;
            }
        }
        if (seg.Length == 0)
        {
            log("    vrserver.txt 未产生新内容：SteamVR 可能复用了已有实例，请完全退出 SteamVR 后重试");
            return 0;
        }
        // 只看本次运行那一段，避免误读上一次的残留
        int cut = seg.LastIndexOf("SetCurrentBinDirectory", StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) seg = seg.Substring(cut);
        if (seg.IndexOf("HmdNotFound", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            log("    SteamVR 未生效：huaweiVR 驱动报 VRInitError_Init_HmdNotFound(108)");
            log("    处置：拔插眼镜 USB-C（尽量插回原来的口）或重启电脑后重试");
            log("          眼镜屏在线也照样报 108，属硬件握手层，软件侧清残留已无用");
            return 1;
        }
        if (seg.IndexOf("HwSlamApi", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            log("    SteamVR 已生效：huaweiVR 驱动完成 SLAM 初始化");
            return 0;
        }
        log("    SteamVR 进程在运行，但日志里还没有驱动初始化结果（稍等页面提示）");
        return 0;
    }

    static string ReadRange(string path, long start, int maxBytes)
    {
        try
        {
            if (!File.Exists(path) || start < 0) return "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (start >= fs.Length) return "";
                fs.Seek(Math.Max(start, fs.Length - maxBytes), SeekOrigin.Begin);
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

    static List<string> SteamVrLogFiles(string vr)
    {
        var list = new List<string>();
        foreach (string d in ReadPathArray("log")) AddCandidatePath(list, Path.Combine(d, "vrserver.txt"));
        if (!string.IsNullOrEmpty(vr))
        {
            AddCandidatePath(list, Path.Combine(vr, @"..\..\logs\vrserver.txt"));
            AddCandidatePath(list, Path.Combine(vr, @"logs\vrserver.txt"));
        }
        AddCandidatePath(list, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                            @"openvr\logs\vrserver.txt"));
        return list;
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

    // ================= UI 辅助 =================
    void StartCf20Now()
    {
        bool dual = chkCf20Dual.Checked;
        if (_cf20 == null) { Log("CF20 控制器未初始化。"); return; }
        _cf20.SetMode((Cf20Settings.Mode)cboCf20Mode.SelectedIndex);
        _cf20.AutoConnect(dual);
        RefreshDevices();
        RefreshCf20BindingStatus();
    }

    void SetBusy(bool busy)
    {
        if (InvokeRequired) { BeginInvoke(new Action<bool>(SetBusy), busy); return; }
        _busy = busy;
        btnConnect.Enabled = !busy;
        btnCheck.Enabled = !busy;
        // btnExitMode 始终可用：投屏模式下连接线程会驻留(_busy=true)直到投屏进程退出，
        // 若随 _busy 禁用就永远无法点"退出"来结束投屏；重入由 _exiting 单独守卫。
        btnRefresh.Enabled = !busy;
        btnCf20Now.Enabled = !busy;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
    }

    void SetStatus(string s)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), s); return; }
        lblStatus.Text = s;
    }

    void Log(string s)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string>(Log), s); return; }
        txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + "\r\n");
    }

    // ===== 内置 CF20 配对面板的 UI 回调（可被调用线程/后台线程触发，统一封送到 UI） =====
    static void UiLog(string s)
    {
        var f = _ui;
        if (f == null || !f.IsHandleCreated) return;
        try { f.BeginInvoke(new Action<string>(f.Log), s); } catch { }
    }

    static void UiDevices(List<BleDeviceInfo> list)
    {
        var f = _ui;
        if (f == null || !f.IsHandleCreated) return;
        try
        {
            f.BeginInvoke(new Action(delegate
            {
                f.cboCf20Devices.Items.Clear();
                foreach (var d in list)
                    f.cboCf20Devices.Items.Add(new Cf20DeviceItem(d));
                if (f.cboCf20Devices.Items.Count > 0) f.cboCf20Devices.SelectedIndex = 0;
            }));
        }
        catch { }
    }

    static void UiLink(int hand, string state, string text)
    {
        var f = _ui;
        if (f == null || !f.IsHandleCreated) return;
        try
        {
            f.BeginInvoke(new Action(delegate
            {
                if (hand == 0 || hand == 1)
                    _cf20LinkState[hand] = (state == "connected") ? "已连接" : "未连接";
                f.lblCfPairStatus.Text = (hand == 1 ? "左手" : "右手") + "：" + text;
                f.RefreshCf20BindingStatus();
            }));
        }
        catch { }
    }

    // 刷新「左手/右手绑定状态」：从 hands.json 读手别映射、names.json 读名称，结合连接状态显示
    void RefreshCf20BindingStatus()
    {
        if (lblBindLeft == null || lblBindRight == null) return;
        try
        {
            var hands = Cf20Settings.ReadHands();   // 地址 -> 手别(0右 1左)
            var names = Cf20Settings.ReadNames();   // 地址 -> 显示名
            string left = "未绑定", right = "未绑定";
            foreach (var kv in hands)
            {
                string nm;
                string addr = kv.Key;
                string shortAddr = addr.Length > 8 ? addr.Substring(addr.Length - 8) : addr;
                nm = names.ContainsKey(addr) && names[addr].Length > 0 ? names[addr] : "CF20";
                string entry = nm + " [" + shortAddr + "]";
                if (kv.Value == 1) left = entry; else right = entry;
            }
            lblBindLeft.Text = "左手：" + left + "（" + _cf20LinkState[1] + "）";
            lblBindRight.Text = "右手：" + right + "（" + _cf20LinkState[0] + "）";
        }
        catch
        {
            lblBindLeft.Text = "左手：读取失败";
            lblBindRight.Text = "右手：读取失败";
        }
    }

    sealed class Cf20DeviceItem
    {
        internal readonly BleDeviceInfo Device;
        internal Cf20DeviceItem(BleDeviceInfo d) { Device = d; }
        public override string ToString()
        {
            return (Device.Recognized ? "★ " : "   ") + Device.Name + "  [" + Device.Address + "]  " + Device.Rssi + "dBm";
        }
    }

    void Cf20Scan()
    {
        if (_cf20 == null) return;
        lblCfPairStatus.Text = "正在扫描…请按一下手柄任意键唤醒。";
        _cf20.Scan();
    }

    void Cf20Connect()
    {
        if (_cf20 == null) return;
        var item = cboCf20Devices.SelectedItem as Cf20DeviceItem;
        if (item == null) { MessageBox.Show("请先扫描并选择一只手柄。", Text); return; }
        int hand = cboCf20Hand.SelectedIndex; // 0=右手 1=左手
        hand = _cf20.Connect(item.Device, hand); // 目标手已占用时自动避让到空闲手，返回真实手别
        if (cboCf20Hand.SelectedIndex != hand) cboCf20Hand.SelectedIndex = hand;
        _cf20.SaveHandAssignment(item.Device.Address, hand);
        Cf20Settings.SaveName(item.Device.Address, item.Device.Name);
        lblCfPairStatus.Text = "正在连接 " + item.Device.Name + " → " + (hand == 1 ? "左手" : "右手") + "…";
        RefreshCf20BindingStatus();
    }

    void BrowseFolderInto(ComboBox target, string desc)
    {
        using (var d = new FolderBrowserDialog())
        {
            d.Description = desc;
            if (Directory.Exists(target.Text)) d.SelectedPath = target.Text;
            if (d.ShowDialog(this) == DialogResult.OK) target.Text = d.SelectedPath;
        }
    }

    void BrowseFileInto(TextBox target, string title, string filter)
    {
        using (var d = new OpenFileDialog())
        {
            d.Title = title;
            d.Filter = filter;
            string cur = target.Text.Trim();
            if (cur.Length > 0 && Directory.Exists(Path.GetDirectoryName(cur))) d.InitialDirectory = Path.GetDirectoryName(cur);
            if (d.ShowDialog(this) == DialogResult.OK) target.Text = d.FileName;
        }
    }

    // ================= 枚举与解析 =================
    sealed class DisplayInfo
    {
        public string DeviceName, Name, Id;
    }

    static List<DisplayInfo> GetDisplays()
    {
        var list = new List<DisplayInfo>();
        for (int i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;
            if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
            var dd2 = new DISPLAY_DEVICE();
            dd2.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevices(dd.DeviceName, 0, ref dd2, 0)) continue;
            var di = new DisplayInfo();
            di.DeviceName = dd.DeviceName;
            di.Name = dd2.DeviceString ?? "";
            di.Id = dd2.DeviceID ?? "";
            list.Add(di);
        }
        return list;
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
        catch { }
        return false;
    }

    // 6DoF 摄像头可能是"幽灵设备"（CM_PROB_PHANTOM：曾插过但现在没连），
    // PnpExists 仍返回 true，但驱动拿不到画面 → 秒报 108。这里区分状态。
    static string PnpStateText(string like)
    {
        try
        {
            using (var s = new ManagementObjectSearcher(
                "SELECT DeviceID,Status,ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE '" + like.Replace("'", "''") + "'"))
            using (var r = s.Get())
                foreach (ManagementObject o in r)
                {
                    uint err = 0;
                    try { object v = o["ConfigManagerErrorCode"]; if (v != null) err = Convert.ToUInt32(v); } catch { }
                    string st = o["Status"] as string ?? "";
                    return (err == 0 && st.Equals("OK", StringComparison.OrdinalIgnoreCase))
                        ? "OK" : "幽灵/未就绪（重插 6DoF 摄像头 USB）";
                }
        }
        catch { }
        return "无";
    }

    static string GpuName()
    {
        var names = new List<string>();
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
            using (var r = s.Get())
                foreach (ManagementObject o in r) names.Add((o["Name"] + "").Trim());
        }
        catch { }
        return names.Count == 0 ? "未知" : string.Join(" / ", names.ToArray());
    }

    static bool ProcAlive(string name)
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                bool alive = !IsGhost(p);
                p.Dispose();
                if (alive) return true;
            }
        }
        catch { }
        return false;
    }

    // 返回当前 vrserver 的 PID（跳过 0 线程空壳）；没有返回 0。
    static int VrServerPid()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("vrserver"))
            {
                bool alive = false;
                try { alive = p.Threads.Count > 0; } catch { }
                int pid = p.Id;
                p.Dispose();
                if (alive) return pid;
            }
        }
        catch { }
        return 0;
    }

    // 查询监听 127.0.0.1:47620 的进程 PID；没有监听者返回 0。
    // 用 iphlpapi!GetExtendedUdpTable（UDP_TABLE_OWNER_PID），只读不 bind，不会占用驱动端口。
    static int UdpListenerPid(int port)
    {
        try
        {
            uint size = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
            if (size == 0) return 0;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                uint ret = GetExtendedUdpTable(buf, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
                if (ret != 0) return 0;
                uint count = (uint)Marshal.ReadInt32(buf, 0);
                int rowSize = Marshal.SizeOf(typeof(MIB_UDPROW_OWNER_PID));
                // 端口在网络字节序：把本机端口转成网络序的 16 位值再比对。
                ushort want = (ushort)System.Net.IPAddress.HostToNetworkOrder((short)port);
                for (uint i = 0; i < count; i++)
                {
                    IntPtr row = new IntPtr(buf.ToInt64() + 4 + i * rowSize);
                    uint addr = (uint)Marshal.ReadInt32(row, 0);
                    ushort p = (ushort)Marshal.ReadInt32(row, 4);
                    uint pid = (uint)Marshal.ReadInt32(row, 8);
                    // 127.0.0.1 的 DWORD 网络序为 0x0100007F（小端读到）；0 = 0.0.0.0 也接受。
                    if (p == want && (addr == 0 || addr == 0x0100007F)) return (int)pid;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
        return 0;
    }

    // CF20 (cf20vive) 驱动是否已被 SteamVR 真正加载：端口监听者 == vrserver。
    // 返回 true 表示已加载；detail 给出可读状态，供日志输出（对齐上游三态：已登记/已加载/姿态有效）。
    static bool Cf20DriverLive(out string detail)
    {
        int server = VrServerPid();
        int listener = UdpListenerPid(VIVE_PORT);
        if (server == 0) { detail = "SteamVR 服务未运行"; return false; }
        if (listener == 0) { detail = "vrserver 在跑但 47620 无监听（cf20vive 未被加载）"; return false; }
        if (listener != server) { detail = "47620 被其它进程占用(PID " + listener + ")，非 vrserver"; return false; }
        detail = "cf20vive 已加载（vrserver PID " + server + " 正在监听 47620）";
        return true;
    }

    // 按名结束单个进程（投屏引擎互斥用）：多轮重试 + WMI 兜底，返回实际结束的数量。
    // 与 CleanupSteamVrProcesses 的区别：只针对一个名字，不改变全局加载项/共享内存。
    static int StopProcessByName(string name, Action<string> log)
    {
        int killed = 0;
        for (int round = 0; round < 3; round++)
        {
            int n = 0;
            Process[] ps;
            try { ps = Process.GetProcessesByName(name); } catch { break; }
            foreach (Process p in ps)
            {
                if (IsGhost(p)) { p.Dispose(); continue; }
                int pid = p.Id;
                n++;
                if (round > 0 && log != null) log("    重试结束 " + name + " (PID " + pid + ")");
                try { p.Kill(); }
                catch { WmiTerminate(pid); }
                p.Dispose();
            }
            killed += n;
            if (n == 0) break;
            Thread.Sleep(600);
        }
        if (killed > 0 && log != null) log("    已结束互斥投屏进程 " + name + "（" + killed + " 个）");
        return killed;
    }

    // 崩溃后残留的“空壳”进程：0 线程 0 句柄，Kill 和 WMI 都无效，重启前会一直挂在任务管理器里。
    // 它们不占用端口，也不阻止新实例启动，应当直接忽略而不是当成“SteamVR 正在运行”。
    static bool IsGhost(Process p)
    {
        try { return p.Threads.Count == 0; }
        catch { return true; }
    }

    static bool ValidNolo(string dir)
    {
        return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "NOLO_HOME.exe"));
    }

    // 换机器也能跑：注册表卸载项 + 各盘 Program Files + exe 同目录
    static string DetectNoloRoot()
    {
        var cands = new List<string>();

        // 绿色包优先：exe 同目录的 nolo\ 或 NOLO HOME\（免安装）
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!string.IsNullOrEmpty(exeDir))
        {
            cands.Add(Path.Combine(exeDir, "nolo"));
            cands.Add(Path.Combine(exeDir, "NOLO HOME"));
            cands.Add(exeDir);
        }

        try
        {
            string[] uninstallRoots =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (string root in uninstallRoots)
            {
                using (var baseKey = Registry.LocalMachine.OpenSubKey(root))
                {
                    if (baseKey == null) continue;
                    foreach (string name in baseKey.GetSubKeyNames())
                    {
                        using (var k = baseKey.OpenSubKey(name))
                        {
                            if (k == null) continue;
                            string disp = k.GetValue("DisplayName") + "";
                            if (disp.IndexOf("NOLO", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            string loc = (k.GetValue("InstallLocation") + "").Trim().Trim('"');
                            if (loc.Length > 0) cands.Add(loc);
                        }
                    }
                }
            }
        }
        catch { }

        foreach (string pf in ProgramDirs())
            cands.Add(Path.Combine(pf, "NOLO HOME"));

        foreach (string c in cands)
            if (ValidNolo(c)) return c.TrimEnd('\\');
        return "";
    }

    static List<string> ProgramDirs()
    {
        var list = new List<string>();
        string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        string pf64 = Environment.GetEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrEmpty(pf86)) list.Add(pf86);
        if (!string.IsNullOrEmpty(pf64)) list.Add(pf64);
        foreach (string d in FixedDrives())
        {
            list.Add(Path.Combine(d, @"Program Files (x86)"));
            list.Add(Path.Combine(d, "Program Files"));
        }
        return list;
    }

    static List<string> FixedDrives()
    {
        var list = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
                if (d.DriveType == DriveType.Fixed && d.IsReady)
                    list.Add(d.RootDirectory.FullName.TrimEnd('\\'));
        }
        catch { }
        return list;
    }

    // CF20：exe 同目录、下载/桌面/文档、各盘根下的 CF20* 目录（两层）
    static string DetectCf20()
    {
        var roots = new List<string>();
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!string.IsNullOrEmpty(exeDir)) roots.Add(exeDir);
        string up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.Add(Path.Combine(up, "Downloads"));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        roots.AddRange(FixedDrives());

        foreach (string r in roots)
        {
            if (string.IsNullOrEmpty(r) || !Directory.Exists(r)) continue;
            try
            {
                string direct = Path.Combine(r, "CF20-Controller.exe");
                if (File.Exists(direct)) return direct;

                foreach (string sub in Directory.GetDirectories(r, "CF20*"))
                {
                    string exe = Path.Combine(sub, "CF20-Controller.exe");
                    if (File.Exists(exe)) return exe;
                    try
                    {
                        foreach (string sub2 in Directory.GetDirectories(sub, "CF20*"))
                        {
                            exe = Path.Combine(sub2, "CF20-Controller.exe");
                            if (File.Exists(exe)) return exe;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return "";
    }

    static string Cf20DriverDir(string cf20Exe)
    {
        // 候选顺序：①启动器自身目录下的 driver\cf20vive（发布包自带的新编译双柄驱动）
        // ②配置指向的外部 CF20 包里的 driver\cf20vive（兼容用户既有安装）。
        // 关键：光是「目录存在」不够 —— 老安装里那份目录放的是旧版单手柄 dll，
        // 它会吞掉左手帧（不回 ACK）→ SteamVR 只显示右手图标。所以按 dll 内容
        // 判定是否双柄版，优先选双柄版；都不支持时才退回第一个存在的目录（并告警）。
        var candidates = new List<string>();
        try
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (!string.IsNullOrEmpty(exeDir)) candidates.Add(Path.Combine(exeDir, @"driver\cf20vive"));
        }
        catch { }
        if (!string.IsNullOrEmpty(cf20Exe))
        {
            try
            {
                string baseDir = Path.GetDirectoryName(cf20Exe);
                if (baseDir != null) candidates.Add(Path.Combine(baseDir, @"driver\cf20vive"));
            }
            catch { }
        }
        string fallback = null;
        foreach (string dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;
            if (Cf20DriverSupportsDualHand(dir)) return dir;
            if (fallback == null) fallback = dir;
        }
        return fallback;
    }

    // 判定 driver\cf20vive 里的是不是双柄版驱动：双柄 dll 含左手序列号 "CF20-VIVE-LEFT"，
    // 旧版单手柄 dll 只有 "CF20-VIVE-RIGHT"，对 hand=1 的帧直接丢弃（不回 ACK），
    // 表现就是「右手图标正常、左手永远显示等待驱动」。
    static bool Cf20DriverSupportsDualHand(string driverDir)
    {
        try
        {
            string dll = Path.Combine(driverDir, @"bin\win64\driver_cf20vive.dll");
            if (!File.Exists(dll)) return false;
            return ContainsAscii(File.ReadAllBytes(dll), "CF20-VIVE-LEFT");
        }
        catch { return false; }
    }

    static bool ContainsAscii(byte[] data, string text)
    {
        if (data == null || data.Length < text.Length || text.Length == 0) return false;
        for (int i = 0; i <= data.Length - text.Length; i++)
        {
            int j = 0;
            while (j < text.Length && data[i + j] == (byte)text[j]) j++;
            if (j == text.Length) return true;
        }
        return false;
    }

    static string FindOpenVrPaths()
    {
        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                @"openvr\openvrpaths.vrpath");
        return File.Exists(p) ? p : null;
    }

    static List<string> ReadPathArray(string key)
    {
        var res = new List<string>();
        string cfg = FindOpenVrPaths();
        if (cfg == null) return res;
        try
        {
            var ser = new JavaScriptSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
            if (d == null) return res;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return res;
            var arr = v as System.Collections.IEnumerable;
            if (arr != null && !(v is string))
                foreach (object o in arr)
                    if (o is string) res.Add((string)o);
        }
        catch { }
        return res;
    }

    // Steam 安装根目录：注册表 + libraryfolders.vdf（多库）
    static List<string> SteamRoots()
    {
        var roots = new List<string>();
        try
        {
            string p = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (!string.IsNullOrEmpty(p)) roots.Add(p.Replace('/', '\\'));
            p = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            if (!string.IsNullOrEmpty(p)) roots.Add(p.Replace('/', '\\'));
            p = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string;
            if (!string.IsNullOrEmpty(p)) roots.Add(p.Replace('/', '\\'));
        }
        catch { }

        var all = new List<string>(roots);
        foreach (string r in roots)
        {
            string vdf = Path.Combine(r, @"steamapps\libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (string line in File.ReadAllLines(vdf))
                {
                    int i = line.IndexOf("\"path\"", StringComparison.OrdinalIgnoreCase);
                    if (i < 0) continue;
                    int q1 = line.IndexOf('"', i + 6);
                    int q2 = line.LastIndexOf('"');
                    if (q1 < 0 || q2 <= q1) continue;
                    string val = line.Substring(q1 + 1, q2 - q1 - 1).Replace(@"\\", @"\");
                    if (val.Length == 0) continue;
                    bool dup = false;
                    foreach (string a in all)
                        if (Normalize(a) == Normalize(val)) { dup = true; break; }
                    if (!dup) all.Add(val);
                }
            }
            catch { }
        }
        return all;
    }

    static List<string> FindSteamVrRuntimes()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cands = new List<string>(ReadPathArray("runtime"));

        foreach (string s in SteamRoots())
            cands.Add(Path.Combine(s, @"steamapps\common\SteamVR"));

        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!string.IsNullOrEmpty(exeDir))
        {
            cands.Add(Path.Combine(exeDir, "SteamVR"));
            cands.Add(Path.Combine(exeDir, @"SteamVR\SteamVR"));
        }

        foreach (string d in FixedDrives())
        {
            cands.Add(Path.Combine(d, @"SteamLibrary\steamapps\common\SteamVR"));
            cands.Add(Path.Combine(d, @"Steam\steamapps\common\SteamVR"));
            cands.Add(Path.Combine(d, @"Games\Steam\steamapps\common\SteamVR"));
            cands.Add(Path.Combine(d, @"Program Files (x86)\Steam\steamapps\common\SteamVR"));
            cands.Add(Path.Combine(d, @"Program Files\Steam\steamapps\common\SteamVR"));
        }

        foreach (string c in cands)
        {
            if (string.IsNullOrEmpty(c)) continue;
            bool ok = File.Exists(Path.Combine(c, @"bin\win64\vrmonitor.exe")) ||
                      File.Exists(Path.Combine(c, @"bin\win64\vrstartup.exe")) ||
                      File.Exists(Path.Combine(c, @"bin\win32\vrpathreg.exe"));
            if (!ok) continue;
            if (seen.Add(Normalize(c))) list.Add(c.TrimEnd('\\'));
        }
        return list;
    }

    static string FindVrPathRegFor(string runtimeDir)
    {
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            string[] rels = { @"bin\win64\vrpathreg.exe", @"bin\win32\vrpathreg.exe" };
            foreach (string rel in rels)
            {
                string exe = Path.Combine(runtimeDir, rel);
                if (File.Exists(exe)) return exe;
            }
        }
        foreach (string rt in ReadPathArray("runtime"))
            foreach (string rel in new[] { @"bin\win64\vrpathreg.exe", @"bin\win32\vrpathreg.exe" })
            {
                string exe = Path.Combine(rt, rel);
                if (File.Exists(exe)) return exe;
            }
        return null;
    }

    // 当前模式实际选用的 SteamVR 目录（GUI 选模式 / 连接流程都会更新）。
    // 6DoF 自定义目录会改变 vrpathreg 与 steamvr.vrsettings 的定位，必须让加载项管理跟随它。
    static string _activeVrRuntime = "";

    static string FindSteamVrSettings()
    {
        // 优先：openvrpaths.vrpath 登记的 config 目录，这才是 SteamVR 真正读取的那份。
        // 机器上可能同时存在 <SteamVR>\config\steamvr.vrsettings（备份/绿色版残留），
        // 先读它会让模式切换写进一个不生效的文件。
        foreach (string cfgDir in ReadPathArray("config"))
        {
            if (string.IsNullOrEmpty(cfgDir)) continue;
            string p = Path.Combine(cfgDir, "steamvr.vrsettings");
            if (File.Exists(p)) return p;
        }
        // 回退：所选 SteamVR 运行目录自带的 config（绿色版可能只登记 runtime）
        if (!string.IsNullOrEmpty(_activeVrRuntime))
        {
            string p = Path.Combine(_activeVrRuntime, @"config\steamvr.vrsettings");
            if (File.Exists(p)) return p;
            p = Path.Combine(_activeVrRuntime, @"..\..\config\steamvr.vrsettings");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // SteamVR 加载项（Add-on）自动管理：
    // 驱动是否加载由全局 steamvr.vrsettings 里的 "driver_<manifest名>".enable 决定，
    // 会覆盖驱动自带 default.vrsettings 的默认值。三模式各自需要不同的驱动组合：
    //   3DoF → huaweicv1pro + cf20vive
    //   6DoF → huaweiVR（自带华为原生左右手柄）
    //   投屏 → 全部禁用（不走 SteamVR）
    // 切换模式即按组合改写 enable，退出启动器时全部禁用，避免常驻占用。
    static readonly string[] ManagedAddons = { "driver_huaweicv1pro", "driver_cf20vive", "driver_huaweiVR" };

    // 按模式计算每个加载项应处的状态
    static bool AddonWanted(int mode, string addon, bool doCf)
    {
        if (mode == MODE_6DOF) return addon == "driver_huaweiVR";
        if (mode == MODE_CAST) return false;
        // 3DoF：头显驱动必开；手柄驱动仅在启用 CF20 时开
        if (addon == "driver_huaweicv1pro") return true;
        if (addon == "driver_cf20vive") return doCf;
        return false;
    }

    // 将当前模式的加载项组合写入 steamvr.vrsettings（doCf 表示 3DoF 下是否启用 CF20 手柄）
    static void SetAddonsForMode(int mode, bool doCf, Action<string> log)
    {
        WriteAddons(delegate(string g) { return AddonWanted(mode, g, doCf); },
                    "模式加载项[" + ModeName(mode) + "]", log);
    }

    // 兼容旧调用：全部启用 / 全部禁用
    static void SetAddonsEnabled(bool enable, Action<string> log)
    {
        WriteAddons(delegate(string g) { return enable; },
                    "加载项" + (enable ? "启用" : "禁用"), log);
    }

    static string ModeName(int mode)
    {
        return mode == MODE_6DOF ? "6DoF" : (mode == MODE_CAST ? "投屏" : "3DoF");
    }

    // 崩溃后残留的 0 线程 vrserver 空壳不算“正在运行”，否则加载项永远写不进去。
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

    static void WriteAddons(Func<string, bool> wanted, string what, Action<string> log)
    {
        string settings = FindSteamVrSettings();
        if (settings == null || !File.Exists(settings))
        {
            log("    未找到 steamvr.vrsettings，跳过" + what);
            return;
        }
        // SteamVR 运行中写文件会被其退出时的写回覆盖；跳过并提示。
        if (SteamVrActuallyRunning())
        {
            log("    SteamVR 正在运行，跳过" + what + "（退出 SteamVR 后再生效）");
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
                bool want = wanted(g);
                if (isOn != want)
                {
                    sub["enable"] = want;
                    changed.Add(g + "=" + (want ? "开" : "关"));
                }
            }
            if (changed.Count == 0)
            {
                log("    " + what + "已符合（无需改动）");
                return;
            }
            // 首次改写前备份一份原始配置，便于回滚。
            string bak = settings + ".vrglass.bak";
            try { if (!File.Exists(bak)) File.Copy(settings, bak, true); } catch { }
            File.WriteAllText(settings, ser.Serialize(d), new UTF8Encoding(false));
            log("    " + what + ": " + string.Join(", ", changed.ToArray()));
        }
        catch (Exception e) { log("    " + what + "失败: " + e.Message); }
    }

    // SteamVR 崩溃后会把驱动标记为 blocked_by_safe_mode，导致驱动不再加载
    static void CleanSafeModeBlocks(Action<string> log)
    {
        if (SteamVrActuallyRunning())
        {
            log("    SteamVR 正在运行，跳过安全模式清理（请先退出 SteamVR）");
            return;
        }
        string settings = FindSteamVrSettings();
        if (settings == null) { log("    未找到 steamvr.vrsettings，跳过"); return; }
        try
        {
            var ser = new JavaScriptSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(settings));
            if (d == null) return;
            var fixedGroups = new List<string>();
            foreach (var kv in d)
            {
                var sub = kv.Value as Dictionary<string, object>;
                if (sub == null) continue;
                if (sub.Remove("blocked_by_safe_mode")) fixedGroups.Add(kv.Key);
            }
            if (fixedGroups.Count == 0) { log("    无安全模式残留"); return; }
            foreach (string k in fixedGroups)
            {
                var sub = d[k] as Dictionary<string, object>;
                if (sub != null && sub.Count == 0 &&
                    k.StartsWith("driver_", StringComparison.OrdinalIgnoreCase)) d.Remove(k);
            }
            File.WriteAllText(settings, ser.Serialize(d), new UTF8Encoding(false));
            log("    已删除安全模式封锁键: " + string.Join(", ", fixedGroups.ToArray()));
        }
        catch (Exception e) { log("    清理安全模式失败: " + e.Message); }
    }

    static bool IsDriverRegistered(string dir)
    {
        string target = Normalize(dir);
        foreach (string d in ReadPathArray("external_drivers"))
            if (Normalize(d) == target) return true;
        return false;
    }

    static string Normalize(string p)
    {
        if (p == null) return "";
        return p.Trim().TrimEnd('\\', '/').Replace('/', '\\').ToLowerInvariant();
    }

    public static bool IsAdmin()
    {
        try
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ================= Win32 =================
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
