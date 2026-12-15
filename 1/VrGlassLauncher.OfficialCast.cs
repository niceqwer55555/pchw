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

    // 虚拟显示驱动是否已装：检查系统服务项（存在即认为已安装）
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
        return false;
    }

    void UpdateCastDriverStatus()
    {
        if (lblCastDriverStatus == null) return;
        string setup = OfficialCastDriverSetup();
        if (setup.Length == 0)
        {
            lblCastDriverStatus.Text = "未找到官方投屏组件（pcCastScreen 目录缺失）。";
            lblCastDriverStatus.ForeColor = Color.DarkRed;
            return;
        }
        if (OfficialDriverInstalled())
        {
            lblCastDriverStatus.Text = "VR Glass 驱动已安装，可直接用官方投屏。";
            lblCastDriverStatus.ForeColor = Color.DarkGreen;
        }
        else
        {
            lblCastDriverStatus.Text = "驱动未安装：点左侧按钮初始化安装（需管理员权限）。";
            lblCastDriverStatus.ForeColor = Color.DarkOrange;
        }
    }

    // 初始化安装 VR Glass 驱动。
    // DriverSetUp.exe 内部会调用 .\IMU\DriverSetup.exe 安装头显 USB/IMU 驱动，
    // 并安装虚拟显示驱动（virtual_display_device.sys）。必须管理员权限，工作目录设为其所在目录。
    void InstallOfficialCastDriver()
    {
        string setup = OfficialCastDriverSetup();
        if (setup.Length == 0)
        {
            MessageBox.Show("未找到驱动安装器 pcCastScreen\\DriverSetUp\\DriverSetUp.exe。", "安装驱动");
            return;
        }
        // 先写注册表 Path 指向包根，让安装过程/官方 DLL 能定位组件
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
            lblCastDriverStatus.Text = "已启动驱动安装器，请按系统弹窗完成安装后点此处刷新状态。";
            lblCastDriverStatus.ForeColor = Color.DarkOrange;
        }
        catch (Exception e)
        {
            lblCastDriverStatus.Text = "启动安装器失败: " + e.Message;
            lblCastDriverStatus.ForeColor = Color.DarkRed;
        }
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
