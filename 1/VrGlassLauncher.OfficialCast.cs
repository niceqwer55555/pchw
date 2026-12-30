// VrGlassLauncher.OfficialCast.cs
// 官方投屏（华为 PC VR 助手 v11 内置 PCCastScreen.exe）支持：
//   · 从随包 pcCastScreen\ 目录定位官方投屏程序与 VR Glass 驱动安装器
//   · 驱动初始化安装（虚拟显示驱动 + IMU USB 驱动，需管理员权限）
//   · 启动官方投屏（写注册表 Path 指向包根，满足 HwPCVR.dll 的 \PCCastScreen\... 路径依赖）
// 与自研 HwVRDesktop 投屏并列，由投屏面板的「投屏引擎」选择决定用哪个。
// 只做投屏，不启动游戏、不碰其他模式的进程、不切模式。语法保持 C# 5。

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed partial class MainForm
{
    // 官方投屏目录：<包根>\pcCastScreen。
    // 注意：HwPCVR.dll 内部硬编码 \PCCastScreen\hwvr_api.dll 等路径，
    // Windows 文件系统大小写不敏感，故目录名 pcCastScreen 与 PCCastScreen 等价。
    static string OfficialCastDir()
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.IsNullOrEmpty(exeDir)) return "";
        string d = Path.Combine(exeDir, "pcCastScreen");
        return Directory.Exists(d) ? d : "";
    }

    static string OfficialCastExe()
    {
        string d = OfficialCastDir();
        if (d.Length == 0) return "";
        string exe = Path.Combine(d, "PCCastScreen.exe");
        return File.Exists(exe) ? exe : "";
    }

    static string OfficialCastDriverSetup()
    {
        string d = OfficialCastDir();
        if (d.Length == 0) return "";
        string exe = Path.Combine(d, "DriverSetUp", "DriverSetUp.exe");
        return File.Exists(exe) ? exe : "";
    }

    // 打开官方投屏目录（方便用户查看/手动放置文件）
    void OpenOfficialCastDir()
    {
        string d = OfficialCastDir();
        if (d.Length == 0)
        {
            MessageBox.Show("未找到 pcCastScreen 目录，请确认官方投屏组件已随包解压。", "官方投屏");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(d) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            MessageBox.Show("打开目录失败: " + e.Message, "官方投屏");
        }
    }

    // 虚拟显示设备 HWI0000 是否已枚举到（驱动装好且设备启用后 Windows 会多出这块虚拟屏）
    static bool VirtualDisplayPresent()
    {
        try
        {
            foreach (var d in GetDisplays())
                if ((d.Id ?? "").IndexOf("HWI0000", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
        }
        catch { }
        return false;
    }

    // 虚拟显示驱动是否已装：检查系统服务项，或虚拟显示设备 HWI0000 已枚举。
    // 只查服务会漏掉「服务名不同但设备确实在」的情况；补 HWI0000 兜底避免误报未装。
    static bool OfficialDriverInstalled()
    {
        try
        {
            string[] names = { "virtual_display_device", "VirtualDisplayDriver" };
            foreach (string n in names)
                if (Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + n) != null)
                    return true;
        }
        catch { }
        return VirtualDisplayPresent();
    }

    // 驱动状态文字 + 颜色，供全局横幅与投屏面板标签共用。
    static void DriverStatusText(out string text, out Color color)
    {
        string setup = OfficialCastDriverSetup();
        if (setup.Length == 0)
        {
            text = "未找到官方投屏组件（pcCastScreen 目录缺失）。";
            color = Color.DarkRed;
            return;
        }
        if (OfficialDriverInstalled())
        {
            text = VirtualDisplayPresent()
                ? "VR Glass 驱动已安装 ✓ 虚拟屏 HWI0000 已就绪，可以启动 3DoF / 6DoF / 投屏。"
                : "VR Glass 驱动服务已装，但虚拟屏 HWI0000 未枚举（可能未启用/需重启）；可点「安装 VR Glass 驱动」重装。";
            color = VirtualDisplayPresent() ? Color.DarkGreen : Color.DarkOrange;
        }
        else
        {
            text = "驱动未安装 ✗ 所有模式都无法使用！请点右侧「安装 VR Glass 驱动」（需管理员权限）。";
            color = Color.Firebrick;
        }
    }

    void UpdateCastDriverStatus()
    {
        string text;
        Color color;
        DriverStatusText(out text, out color);
        // 全局横幅（三模式共用，顶部醒目）
        if (lblDriverBanner != null)
        {
            lblDriverBanner.Text = text;
            lblDriverBanner.ForeColor = color;
        }
        // 投屏面板内的状态标签（保留，方便投屏上下文查看）
        if (lblCastDriverStatus != null)
        {
            lblCastDriverStatus.Text = text;
            lblCastDriverStatus.ForeColor = color;
        }
    }

    // 初始化安装 VR Glass 驱动。
    // DriverSetUp.exe 内部会调用 .\IMU\DriverSetup.exe 安装头显 USB/IMU 驱动，
    // 并安装虚拟显示驱动（virtual_display_device.sys）。必须管理员权限，工作目录设为其所在目录。
    void InstallOfficialCastDriver()
    {
        bool ok = LaunchDriverInstaller();
        if (lblCastDriverStatus != null)
        {
            lblCastDriverStatus.Text = ok
                ? "已启动驱动安装器，请按系统弹窗完成安装后点「重新检测」刷新状态。"
                : "启动安装器失败，请确认 pcCastScreen\\DriverSetUp\\DriverSetUp.exe 存在。";
            lblCastDriverStatus.ForeColor = ok ? Color.DarkOrange : Color.DarkRed;
        }
        if (!ok) MessageBox.Show("未找到驱动安装器 pcCastScreen\\DriverSetUp\\DriverSetUp.exe。", "安装驱动");
        else WatchDriverInstallComplete();
    }

    // 安装器提权运行（Verb=runas），拿不到子进程句柄；改为后台轮询服务/虚拟屏，
    // 一旦检测到驱动装好即自动刷新横幅状态，省去用户手点「重新检测」。最多等 3 分钟。
    void WatchDriverInstallComplete()
    {
        var t = new Thread(delegate()
        {
            try
            {
                for (int i = 0; i < 90; i++)
                {
                    Thread.Sleep(2000);
                    if (OfficialDriverInstalled())
                    {
                        var f = _ui;
                        if (f != null)
                        {
                            try { f.BeginInvoke(new Action(delegate { UpdateCastDriverStatus(); })); } catch { }
                        }
                        UiLog("    [驱动] 检测到 VR Glass 虚拟显示驱动已安装，状态已刷新。");
                        return;
                    }
                }
            }
            catch { }
        });
        t.IsBackground = true;
        t.Start();
    }

    // 连接/启动初始化时调用：检测到驱动未装则主动弹窗引导一键安装（提权运行 DriverSetUp.exe），
    // 仍不阻断——用户选「否」照常继续；装好后由 WatchDriverInstallComplete 自动刷新状态。
    void EnsureDriverPromptInstall(Action<string> log)
    {
        if (OfficialDriverInstalled()) return;
        WarnDriverIfMissing(log);
        bool go = false;
        try
        {
            go = MessageBox.Show(
                "未检测到 VR Glass 虚拟显示驱动（虚拟屏幕 + IMU USB），3DoF / 6DoF / 投屏都可能无画面或无法定位。\n\n" +
                "是否现在启动驱动安装器？（需管理员权限，按系统弹窗完成安装；装好后会自动刷新状态）\n" +
                "选「否」将跳过安装并继续本次启动。",
                "安装 VR Glass 驱动", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }
        catch { }
        if (go)
        {
            log("    正在启动 VR Glass 驱动安装器（需管理员权限）…");
            InstallOfficialCastDriver();
        }
        else
            log("    已跳过驱动安装，继续本次启动（顶部红色横幅可随时安装）。");
    }

    // 启动驱动安装器的纯逻辑（static，供安装按钮等共用）。
    // 先写注册表 Path 指向包根，再以管理员权限运行 DriverSetUp.exe。
    static bool LaunchDriverInstaller()
    {
        string setup = OfficialCastDriverSetup();
        if (setup.Length == 0) return false;
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(HwPcvrRegKey))
                k.SetValue("Path", exeDir, RegistryValueKind.String);
        }
        catch { }
        try
        {
            var psi = new ProcessStartInfo(setup);
            psi.WorkingDirectory = Path.GetDirectoryName(setup);
            psi.UseShellExecute = true;
            psi.Verb = "runas"; // 请求管理员提权
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    // 连接/启动前的醒目驱动提醒：VR Glass 驱动是所有模式的地基，未装时给出显眼警告，
    // 但不阻断流程——用户可自行决定是否先装。顶部全局横幅会一直以红色显示该状态。
    static void WarnDriverIfMissing(Action<string> log)
    {
        if (OfficialDriverInstalled()) return;
        log("    ============================================================");
        log("    【重要提醒】未安装 VR Glass 驱动（虚拟显示 + IMU USB）！");
        log("    3DoF / 6DoF / 投屏 都依赖该驱动，未安装可能导致头显无画面或无法定位。");
        log("    请点窗口顶部红色横幅的「安装 VR Glass 驱动」按钮完成安装。");
        log("    （本次仍按你的选择继续，不再阻断）");
        log("    ============================================================");
    }

    // 启动官方投屏（供 StartCast 按引擎选择调用）。返回错误计数。
    static int StartOfficialCast(Action<string> log)
    {
        string exe = OfficialCastExe();
        if (exe.Length == 0)
        {
            log("    未找到官方投屏程序（pcCastScreen\\PCCastScreen.exe）；请确认组件已随包解压。");
            return 1;
        }
        // HwPCVR.dll 读 HKCU\SOFTWARE\HuaweiPCVRAssistant\Path 拼 \PCCastScreen\... 加载依赖，
        // 故启动前把 Path 指向包根（exe 同目录）。
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(HwPcvrRegKey))
                k.SetValue("Path", exeDir, RegistryValueKind.String);
        }
        catch (Exception e) { log("    [官方投屏] 写注册表 Path 失败: " + e.Message); }
        // 两种投屏互斥：启动官方前先结束自研投屏，避免两个程序同时占用眼镜屏。
        StopProcessByName("HwVRDesktop", log);
        if (ProcAlive("PCCastScreen"))
        {
            log("    官方投屏 PCCastScreen 已在运行，不重复启动。");
            return 0;
        }
        try
        {
            var psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            psi.UseShellExecute = false;
            Process.Start(psi);
            log("    已启动官方投屏 PCCastScreen.exe（华为原生桌面投屏直出眼镜屏）。");
            if (!OfficialDriverInstalled())
                log("    注意：未检测到 VR Glass 驱动，请先在投屏面板点「初始化安装 VR Glass 驱动」。");
            return 0;
        }
        catch (Exception e)
        {
            log("    启动官方投屏失败: " + e.Message);
            return 1;
        }
    }
}
