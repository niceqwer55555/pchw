// VrGlassLauncher.ModePanels.cs
// 模式专属设置面板（参考 fkun1754/HwVRGlassLite 的 deskpanel.h 与 pose.h）
//   · 投屏模式：多屏投影管理 + 距离/大小/曲面/透明度/背景/3D/跟随，直接写 desktop_mode.ini（渲染端 0.6s 热重载）
//   · 6DoF 模式：华为原生左右手柄姿态微调（旋转 + 平移），写 pose.ini 并以「基准 + 偏移」重写渲染模型 JSON；
//                并可指定独立的自定义 SteamVR 目录（逆向 huaweiVR 驱动常需特定版本）。
//   · 3DoF 模式：沿用主文件里的 CF20 手柄面板。
// 切换模式时三个面板互斥显示——每个模式只看到独属于它的设置窗口。
// 语法保持 C# 5（与 .NET Framework 4.0 csc 兼容）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal sealed partial class MainForm
{
    // ---------------- 模式专属设置面板容器 ----------------
    GroupBox grpCastSettings;   // 投屏模式专属设置
    GroupBox grp6DofSettings;   // 6DoF 模式专属设置

    // ---- 投屏设置控件 ----
    ComboBox cboCastMonitor;
    Button btnCastRefreshMonitor;
    NumericUpDown numCastDistance, numCastScale, numCastCurvature, numCastOpacity, numCastBrightness;
    ComboBox cboCastBackground, cboCastS3d;
    CheckBox chkCastFollow;
    Button btnCastApply, btnCastDefaults, btnCastOpenIni;
    Label lblCastStatus;

    // ---- 官方投屏（PCCastScreen.exe）相关控件 ----
    RadioButton rbCastSelf, rbCastOfficial;   // 投屏引擎：自研 HwVRDesktop / 官方 PCCastScreen
    Button btnCastInstallDriver;             // 初始化安装 VR Glass 驱动（虚拟显示驱动 + IMU USB 驱动）
    Button btnCastOpenPcDir;                 // 打开官方投屏目录
    Label lblCastDriverStatus;               // 驱动安装状态
    sealed class CastMonitorItem
    {
        internal readonly string Device;
        internal readonly int Width, Height;
        internal readonly bool Primary;
        internal CastMonitorItem(string device, int w, int h, bool primary)
        { Device = device; Width = w; Height = h; Primary = primary; }
        public override string ToString()
        {
            return "屏幕 " + Device + "  " + Width + "x" + Height + (Primary ? "  （主屏）" : "");
        }
    }
    readonly List<CastMonitorItem> _castMonitors = new List<CastMonitorItem>();

    // ---- 6DoF 手柄姿态控件 ----
    RadioButton rbPoseLeft, rbPoseRight;
    NumericUpDown numPoseRX, numPoseRY, numPoseRZ;   // 旋转（度，步长 0.5）
    NumericUpDown numPoseTX, numPoseTY, numPoseTZ;   // 平移（毫米）
    CheckBox chkPoseRestartVr;
    Button btnPoseApply, btnPoseZero, btnPoseOpenDir;
    Label lblPoseStatus;

    // ---- 6DoF 专用 SteamVR 控件（6DoF 模式下唯一 SteamVR 目录入口）----
    ComboBox cboSteamVr6Dof;
    Button btnBrowseVr6Dof;

    // ================= 构建三模式专属设置面板 =================
    // 位置：与原 CF20 面板同处 y=452 区域（三块完全重叠，互斥显示，同一时刻仅一块可见）。
    // 主文件已把窗体加高并把显示选项/按钮/日志下移，为这块专属区留出空间。
    void BuildModeSettingsPanels()
    {
        const int X = 12, W = 856, Y = 452, H = 470;

        // ---------- 投屏设置面板 ----------
        grpCastSettings = new GroupBox();
        grpCastSettings.Text = "投屏模式专属设置 · 桌面镜像（写入 desktop_mode.ini，实时生效）";
        grpCastSettings.SetBounds(X, Y, W, H);
        Controls.Add(grpCastSettings);

        int y = 24;
        AddLabel(grpCastSettings, "投影屏幕：", 22, y + 3, 84, 20);
        cboCastMonitor = new ComboBox();
        cboCastMonitor.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCastMonitor.SetBounds(108, y, 470, 24);
        grpCastSettings.Controls.Add(cboCastMonitor);
        btnCastRefreshMonitor = new Button();
        btnCastRefreshMonitor.Text = "刷新";
        btnCastRefreshMonitor.SetBounds(586, y, 70, 24);
        btnCastRefreshMonitor.Click += delegate { RefreshCastMonitors(); };
        grpCastSettings.Controls.Add(btnCastRefreshMonitor);
        var lblCastMonHint = new Label();
        lblCastMonHint.Text = "自动过滤眼镜屏；选择后点「应用」，投屏将镜像到该屏";
        lblCastMonHint.ForeColor = Color.DimGray;
        lblCastMonHint.SetBounds(664, y + 3, 180, 20);
        grpCastSettings.Controls.Add(lblCastMonHint);
        y += 34;

        // 数值参数：距离 / 大小 / 曲面 / 透明度 / 亮度
        numCastDistance = AddNumRow(grpCastSettings, "距离 (米)", 22, ref y, 0.6m, 10m, 0.1m, 2m);
        numCastScale = AddNumInline(grpCastSettings, "大小", 450, y - 30, 0.3m, 8m, 0.1m, 4.29m);
        numCastCurvature = AddNumRow(grpCastSettings, "曲面 (0平面~50贴脸)", 22, ref y, 0m, 50m, 1m, 0m);
        numCastOpacity = AddNumInline(grpCastSettings, "透明度", 450, y - 30, 0.1m, 1m, 0.05m, 1m);
        numCastBrightness = AddNumRow(grpCastSettings, "背景亮度", 22, ref y, 0.2m, 2m, 0.05m, 1m);

        // 背景 / 3D 模式 / 跟随 / 透视
        AddLabel(grpCastSettings, "背景：", 22, y + 2, 60, 20);
        cboCastBackground = new ComboBox();
        cboCastBackground.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCastBackground.Items.AddRange(new object[] {
            "0 全景/虚拟环境", "1 渐变天空", "2 纯黑", "3 双目摄像头透视（6DoF 套件）" });
        cboCastBackground.SetBounds(88, y - 1, 300, 24);
        grpCastSettings.Controls.Add(cboCastBackground);
        AddLabel(grpCastSettings, "3D：", 404, y + 2, 46, 20);
        cboCastS3d = new ComboBox();
        cboCastS3d.DropDownStyle = ComboBoxStyle.DropDownList;
        cboCastS3d.Items.AddRange(new object[] { "0 关闭(2D)", "1 左右半宽", "2 左右全宽", "3 上下并排" });
        cboCastS3d.SetBounds(452, y - 1, 200, 24);
        grpCastSettings.Controls.Add(cboCastS3d);
        chkCastFollow = new CheckBox();
        chkCastFollow.Text = "跟随头动（关=悬停世界锁定）";
        chkCastFollow.Checked = true;
        chkCastFollow.SetBounds(22, y + 30, 260, 22);
        grpCastSettings.Controls.Add(chkCastFollow);
        lblCastStatus = new Label();
        lblCastStatus.Text = "";
        lblCastStatus.ForeColor = Color.DimGray;
        lblCastStatus.SetBounds(300, y + 30, 540, 22);
        grpCastSettings.Controls.Add(lblCastStatus);
        y += 58;

        btnCastApply = new Button();
        btnCastApply.Text = "应用设置";
        btnCastApply.SetBounds(22, y, 120, 30);
        btnCastApply.Click += delegate { ApplyCastSettings(); };
        grpCastSettings.Controls.Add(btnCastApply);
        btnCastDefaults = new Button();
        btnCastDefaults.Text = "恢复默认";
        btnCastDefaults.SetBounds(152, y, 120, 30);
        btnCastDefaults.Click += delegate { ResetCastSettings(); };
        grpCastSettings.Controls.Add(btnCastDefaults);
        btnCastOpenIni = new Button();
        btnCastOpenIni.Text = "打开配置文件";
        btnCastOpenIni.SetBounds(282, y, 130, 30);
        btnCastOpenIni.Click += delegate { OpenTextFile(CastIniPath()); };
        grpCastSettings.Controls.Add(btnCastOpenIni);
        var lblCastKeys = new Label();
        lblCastKeys.Text = "热键：Ctrl+Alt+Home 回中 / 方向键平移 / +/- 缩放 / N 换屏 / P 透视 / F 跟随切换 / Q 退出";
        lblCastKeys.ForeColor = Color.DimGray;
        lblCastKeys.SetBounds(22, y + 38, 820, 20);
        grpCastSettings.Controls.Add(lblCastKeys);

        // ---------- 投屏引擎：自研 / 官方 ----------
        int oy = 282;
        var lblEngineTitle = new Label();
        lblEngineTitle.Text = "投屏引擎（点「启动投屏」时按此处选择执行）";
        lblEngineTitle.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        lblEngineTitle.SetBounds(22, oy, 400, 20);
        grpCastSettings.Controls.Add(lblEngineTitle);
        rbCastSelf = new RadioButton();
        rbCastSelf.Text = "自研 HwVRDesktop（桌面镜像直出，无需驱动）";
        rbCastSelf.Checked = true;
        rbCastSelf.SetBounds(22, oy + 26, 400, 22);
        grpCastSettings.Controls.Add(rbCastSelf);
        rbCastOfficial = new RadioButton();
        rbCastOfficial.Text = "官方 PCCastScreen（华为原生投屏，需先安装 VR Glass 驱动）";
        rbCastOfficial.SetBounds(22, oy + 50, 560, 22);
        grpCastSettings.Controls.Add(rbCastOfficial);

        btnCastInstallDriver = new Button();
        btnCastInstallDriver.Text = "初始化安装 VR Glass 驱动";
        btnCastInstallDriver.SetBounds(22, oy + 80, 190, 30);
        btnCastInstallDriver.Click += delegate { InstallOfficialCastDriver(); };
        grpCastSettings.Controls.Add(btnCastInstallDriver);
        btnCastOpenPcDir = new Button();
        btnCastOpenPcDir.Text = "打开官方投屏目录";
        btnCastOpenPcDir.SetBounds(222, oy + 80, 150, 30);
        btnCastOpenPcDir.Click += delegate { OpenOfficialCastDir(); };
        grpCastSettings.Controls.Add(btnCastOpenPcDir);
        lblCastDriverStatus = new Label();
        lblCastDriverStatus.Text = "";
        lblCastDriverStatus.ForeColor = Color.DimGray;
        lblCastDriverStatus.SetBounds(382, oy + 82, 460, 28);
        grpCastSettings.Controls.Add(lblCastDriverStatus);
        var lblCastOfficialHint = new Label();
        lblCastOfficialHint.Text = "官方投屏需先用上方按钮安装虚拟显示 + IMU USB 驱动；驱动安装需管理员权限并会弹出系统确认。";
        lblCastOfficialHint.ForeColor = Color.DimGray;
        lblCastOfficialHint.SetBounds(22, oy + 116, 820, 20);
        grpCastSettings.Controls.Add(lblCastOfficialHint);

        // ---------- 6DoF 模式专属设置面板 ----------
        grp6DofSettings = new GroupBox();
        grp6DofSettings.Text = "6DoF 模式专属设置 · 华为官方驱动（手柄姿态微调 + 自定义 SteamVR）";
        grp6DofSettings.SetBounds(X, Y, W, H);
        Controls.Add(grp6DofSettings);

        // — 6DoF 专用 SteamVR 目录（此模式下唯一入口，通用目录已隐藏）—
        var lblVr6Hint = new Label();
        lblVr6Hint.Text = "SteamVR 目录（6DoF 专用，逆向 huaweiVR 驱动常需特定版本）：";
        lblVr6Hint.SetBounds(22, 22, 800, 20);
        grp6DofSettings.Controls.Add(lblVr6Hint);
        cboSteamVr6Dof = new ComboBox();
        cboSteamVr6Dof.DropDownStyle = ComboBoxStyle.DropDown;
        cboSteamVr6Dof.SetBounds(22, 46, 714, 24);
        grp6DofSettings.Controls.Add(cboSteamVr6Dof);
        btnBrowseVr6Dof = new Button();
        btnBrowseVr6Dof.Text = "浏览…";
        btnBrowseVr6Dof.SetBounds(744, 45, 92, 26);
        btnBrowseVr6Dof.Click += delegate { BrowseFolderInto(cboSteamVr6Dof, "选择 6DoF 专用 SteamVR 目录（包含 bin\\win64\\vrmonitor.exe）"); };
        grp6DofSettings.Controls.Add(btnBrowseVr6Dof);

        // — 手柄姿态微调 —
        var lblPoseTitle = new Label();
        lblPoseTitle.Text = "手柄姿态微调（左右手各一套；用于透视下虚拟手模与真手柄对不齐时校准）";
        lblPoseTitle.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        lblPoseTitle.SetBounds(22, 88, 810, 20);
        grp6DofSettings.Controls.Add(lblPoseTitle);
        rbPoseLeft = new RadioButton();
        rbPoseLeft.Text = "左手";
        rbPoseLeft.SetBounds(22, 114, 80, 22);
        grp6DofSettings.Controls.Add(rbPoseLeft);
        rbPoseRight = new RadioButton();
        rbPoseRight.Text = "右手";
        rbPoseRight.Checked = true;
        rbPoseRight.SetBounds(104, 114, 80, 22);
        rbPoseRight.CheckedChanged += delegate { if (rbPoseRight.Checked) LoadPoseSettings(); };
        rbPoseLeft.CheckedChanged += delegate { if (rbPoseLeft.Checked) LoadPoseSettings(); };
        grp6DofSettings.Controls.Add(rbPoseRight);

        numPoseRX = AddPoseRow(grp6DofSettings, "俯仰 X (°)", 22, 144, -45m, 45m, 0.5m);
        numPoseRY = AddPoseRow(grp6DofSettings, "偏航 Y (°)", 300, 144, -45m, 45m, 0.5m);
        numPoseRZ = AddPoseRow(grp6DofSettings, "滚转 Z (°)", 578, 144, -45m, 45m, 0.5m);
        numPoseTX = AddPoseRow(grp6DofSettings, "平移 X (mm)", 22, 198, -150m, 150m, 1m);
        numPoseTY = AddPoseRow(grp6DofSettings, "平移 Y (mm)", 300, 198, -150m, 150m, 1m);
        numPoseTZ = AddPoseRow(grp6DofSettings, "平移 Z (mm)", 578, 198, -150m, 150m, 1m);

        chkPoseRestartVr = new CheckBox();
        chkPoseRestartVr.Text = "应用后自动重启 SteamVR（渲染模型仅在启动时读取）";
        chkPoseRestartVr.Checked = true;
        chkPoseRestartVr.SetBounds(22, 252, 500, 22);
        grp6DofSettings.Controls.Add(chkPoseRestartVr);
        lblPoseStatus = new Label();
        lblPoseStatus.Text = "";
        lblPoseStatus.ForeColor = Color.DimGray;
        lblPoseStatus.SetBounds(22, 278, 810, 20);
        grp6DofSettings.Controls.Add(lblPoseStatus);

        btnPoseApply = new Button();
        btnPoseApply.Text = "应用偏移";
        btnPoseApply.SetBounds(22, 306, 120, 30);
        btnPoseApply.Click += delegate { ApplyPoseSettings(); };
        grp6DofSettings.Controls.Add(btnPoseApply);
        btnPoseZero = new Button();
        btnPoseZero.Text = "当前手归零";
        btnPoseZero.SetBounds(152, 306, 120, 30);
        btnPoseZero.Click += delegate { ZeroPoseSettings(); };
        grp6DofSettings.Controls.Add(btnPoseZero);
        btnPoseOpenDir = new Button();
        btnPoseOpenDir.Text = "打开 pose.ini";
        btnPoseOpenDir.SetBounds(282, 306, 130, 30);
        btnPoseOpenDir.Click += delegate { OpenTextFile(PoseIniPath()); };
        grp6DofSettings.Controls.Add(btnPoseOpenDir);

        // 初始加载各面板设置（此时控件已建好）
        LoadCastSettings();
        LoadPoseSettings();
    }

    // ================= 按模式显示专属设置面板 =================
    void UpdateModePanels(int mode)
    {
        bool is3 = (mode == MODE_3DOF), is6 = (mode == MODE_6DOF), isCast = (mode == MODE_CAST);
        if (grpCastSettings != null) grpCastSettings.Visible = isCast;
        if (grp6DofSettings != null) grp6DofSettings.Visible = is6;
        if (_grpPeri != null) _grpPeri.Visible = is3;
        // 游戏库：仅 3DoF / 6DoF 显示（投屏不启动 SteamVR，隐藏）；按当前模式取对应路径并自动读取
        if (grpGameLibrary != null)
        {
            grpGameLibrary.Visible = !isCast;
            grpGameLibrary.Enabled = !isCast;
            if (!isCast) SyncGameVrPathFromMode();
        }
        // SteamVR 组：仅 3DoF 显示（用通用目录）；6DoF 用面板内专用目录、投屏不启动 SteamVR，均隐藏
        if (grpVrRef != null)
        {
            grpVrRef.Visible = is3;
            grpVrRef.Enabled = is3;
        }
        // 显示选项组：投屏模式可用（眼镜屏分辨率），保留
        if (isCast) RefreshCastMonitors();
        if (is6) LoadPoseSettings();
    }

    // ================= UI 辅助 =================
    static Label AddLabel(Control parent, string text, int x, int y, int w, int h)
    {
        var l = new Label();
        l.Text = text;
        l.SetBounds(x, y, w, h);
        parent.Controls.Add(l);
        return l;
    }

    // 独占一行：label + NumericUpDown，返回后 y 下移一行
    NumericUpDown AddNumRow(Control parent, string label, int x, ref int y, decimal min, decimal max, decimal step, decimal def)
    {
        AddLabel(parent, label + "：", x, y + 3, 150, 20);
        var n = NewNum(min, max, step, def);
        n.SetBounds(x + 156, y - 2, 120, 24);
        parent.Controls.Add(n);
        y += 30;
        return n;
    }

    // 同一行右侧追加：label + NumericUpDown
    NumericUpDown AddNumInline(Control parent, string label, int x, int y, decimal min, decimal max, decimal step, decimal def)
    {
        AddLabel(parent, label + "：", x, y + 3, 70, 20);
        var n = NewNum(min, max, step, def);
        n.SetBounds(x + 76, y - 2, 110, 24);
        parent.Controls.Add(n);
        return n;
    }

    static NumericUpDown NewNum(decimal min, decimal max, decimal step, decimal def)
    {
        var n = new NumericUpDown();
        n.Minimum = min; n.Maximum = max; n.Increment = step;
        n.DecimalPlaces = step < 1m ? 2 : 0;
        n.ThousandsSeparator = false;
        if (def < min) def = min; if (def > max) def = max;
        n.Value = def;
        return n;
    }

    NumericUpDown AddPoseRow(Control parent, string label, int x, int y, decimal min, decimal max, decimal step)
    {
        AddLabel(parent, label + "：", x, y + 3, 96, 20);
        var n = NewNum(min, max, step, 0m);
        n.SetBounds(x + 100, y, 150, 24);
        parent.Controls.Add(n);
        return n;
    }

    // ================= INI 读写（kernel32，兼容 HwVRDesktop / pose.ini 格式） =================
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetPrivateProfileString(string section, string key, string def, StringBuilder ret, uint nSize, string file);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool WritePrivateProfileString(string section, string key, string val, string file);

    static string IniGet(string section, string key, string def, string file)
    {
        var sb = new StringBuilder(512);
        GetPrivateProfileString(section, key, def, sb, (uint)sb.Capacity, file);
        return sb.ToString();
    }

    static double IniGetDouble(string section, string key, double def, string file)
    {
        string s = IniGet(section, key, def.ToString(CultureInfo.InvariantCulture), file);
        double v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
    }

    static int IniGetInt(string section, string key, int def, string file)
    {
        string s = IniGet(section, key, def.ToString(CultureInfo.InvariantCulture), file);
        int v;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
    }

    static void IniSet(string section, string key, string val, string file)
    {
        WritePrivateProfileString(section, key, val ?? "", file);
    }

    static void IniSetDouble(string section, string key, double val, string file)
    {
        IniSet(section, key, val.ToString("0.####", CultureInfo.InvariantCulture), file);
    }

    static void OpenTextFile(string path)
    {
        const string title = "VR Glass 启动器";
        try
        {
            if (!File.Exists(path)) { MessageBox.Show("文件不存在：" + path, title); return; }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e) { MessageBox.Show("打开失败：" + e.Message, title); }
    }

    // ================= 投屏设置（desktop_mode.ini） =================
    static string CastIniPath()
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!string.IsNullOrEmpty(exeDir))
        {
            string beside = Path.Combine(exeDir, "desktop_mode.ini");
            if (File.Exists(beside)) return beside;
            // 源码目录结构（未打包时）exe 同目录没有，回落 desktop-mode 子目录
            string dev = Path.Combine(exeDir, @"desktop-mode\desktop_mode.ini");
            if (File.Exists(dev)) return dev;
            return beside; // 允许新建
        }
        return Path.Combine(Path.GetTempPath(), "desktop_mode.ini");
    }

    // 枚举物理显示器，过滤眼镜屏（3200x1600 / 1600x3200），与主程序 NOLO/投屏约定一致
    void RefreshCastMonitors()
    {
        if (cboCastMonitor == null) return;
        string prev = cboCastMonitor.SelectedIndex >= 0 && cboCastMonitor.SelectedIndex < _castMonitors.Count
            ? _castMonitors[cboCastMonitor.SelectedIndex].Device : "";
        string curDev = IniGet("display", "monitor_device", "", CastIniPath());

        _castMonitors.Clear();
        cboCastMonitor.Items.Clear();
        foreach (Screen s in Screen.AllScreens)
        {
            int w = s.Bounds.Width, h = s.Bounds.Height;
            if ((w == 3200 && h == 1600) || (w == 1600 && h == 3200)) continue; // 眼镜屏自身
            _castMonitors.Add(new CastMonitorItem(s.DeviceName, w, h, s.Primary));
        }
        foreach (var m in _castMonitors) cboCastMonitor.Items.Add(m);

        int sel = -1;
        string wanted = !string.IsNullOrEmpty(curDev) ? curDev : prev;
        for (int i = 0; i < _castMonitors.Count; i++)
            if (string.Equals(_castMonitors[i].Device, wanted, StringComparison.OrdinalIgnoreCase)) { sel = i; break; }
        if (sel < 0) sel = 0;
        if (cboCastMonitor.Items.Count > 0) cboCastMonitor.SelectedIndex = sel;
    }

    void LoadCastSettings()
    {
        if (cboCastMonitor == null) return;
        string ini = CastIniPath();
        RefreshCastMonitors();

        SetNum(numCastDistance, IniGetDouble("display", "distance", 2.0, ini));
        SetNum(numCastScale, IniGetDouble("display", "scale", 4.29, ini));
        SetNum(numCastCurvature, IniGetDouble("display", "curvature", 0.0, ini));
        SetNum(numCastOpacity, IniGetDouble("display", "opacity", 1.0, ini));
        SetNum(numCastBrightness, IniGetDouble("background", "brightness", 1.0, ini));

        int bg = IniGetInt("background", "mode", 1, ini);
        if (bg >= 0 && bg < cboCastBackground.Items.Count) cboCastBackground.SelectedIndex = bg;
        int s3d = IniGetInt("s3d", "mode", 0, ini);
        if (s3d >= 0 && s3d < cboCastS3d.Items.Count) cboCastS3d.SelectedIndex = s3d;
        chkCastFollow.Checked = IniGetInt("mode", "follow", 1, ini) != 0;
    }

    static void SetNum(NumericUpDown n, double v)
    {
        if (n == null) return;
        decimal d = (decimal)v;
        if (d < n.Minimum) d = n.Minimum;
        if (d > n.Maximum) d = n.Maximum;
        n.Value = d;
    }

    void ApplyCastSettings()
    {
        try
        {
            string ini = CastIniPath();
            // 投影屏幕：同时写 monitor_device（设备名）与 monitor（索引），渲染端两种都认
            if (cboCastMonitor.SelectedIndex >= 0 && cboCastMonitor.SelectedIndex < _castMonitors.Count)
            {
                var m = _castMonitors[cboCastMonitor.SelectedIndex];
                IniSet("display", "monitor_device", m.Device, ini);
                IniSet("display", "monitor", cboCastMonitor.SelectedIndex.ToString(CultureInfo.InvariantCulture), ini);
            }
            IniSetDouble("display", "distance", (double)numCastDistance.Value, ini);
            IniSetDouble("display", "scale", (double)numCastScale.Value, ini);
            IniSetDouble("display", "curvature", (double)numCastCurvature.Value, ini);
            IniSetDouble("display", "opacity", (double)numCastOpacity.Value, ini);
            IniSetDouble("background", "brightness", (double)numCastBrightness.Value, ini);
            IniSet("background", "mode", cboCastBackground.SelectedIndex.ToString(CultureInfo.InvariantCulture), ini);
            IniSet("s3d", "mode", cboCastS3d.SelectedIndex.ToString(CultureInfo.InvariantCulture), ini);
            IniSet("mode", "follow", chkCastFollow.Checked ? "1" : "0", ini);
            IniSet("general", "enabled", "1", ini);
            lblCastStatus.Text = "已写入 " + Path.GetFileName(ini) + "，投屏程序 0.6s 内热重载。";
            Log("[投屏设置] 已应用：" + Path.GetFileName(ini));
        }
        catch (Exception e)
        {
            lblCastStatus.Text = "写入失败：" + e.Message;
            Log("[投屏设置] 写入失败: " + e.Message);
        }
    }

    void ResetCastSettings()
    {
        SetNum(numCastDistance, 2.0);
        SetNum(numCastScale, 4.29);
        SetNum(numCastCurvature, 0.0);
        SetNum(numCastOpacity, 1.0);
        SetNum(numCastBrightness, 1.0);
        if (cboCastBackground.Items.Count > 1) cboCastBackground.SelectedIndex = 1;
        if (cboCastS3d.Items.Count > 0) cboCastS3d.SelectedIndex = 0;
        chkCastFollow.Checked = true;
        lblCastStatus.Text = "已恢复默认值，点「应用设置」写入。";
    }

    // ================= 6DoF 手柄姿态微调（pose.ini + 渲染模型 JSON） =================
    // 原理（参考 pose.h）：左手/右手各存一份偏移到 pose.ini；把 <基准目录>\huawei_controller_{side}.json
    // 按「基准 + 偏移」重新生成 SteamVR 实际读取的渲染模型 JSON——永远从基准重算，不会越调越飘。
    static string PoseIniPath()
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.IsNullOrEmpty(exeDir)) exeDir = Path.GetTempPath();
        return Path.Combine(exeDir, "pose.ini");
    }

    static string PoseBaselineDir()
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.IsNullOrEmpty(exeDir)) exeDir = Path.GetTempPath();
        return Path.Combine(exeDir, "pose_baseline");
    }

    // SteamVR 实际读取的手柄渲染模型 JSON（随 6DoF 驱动分发）
    static string PoseJsonPath(bool left)
    {
        string side = left ? "left" : "right";
        string dir = HuaweiVrDriverDir;
        if (string.IsNullOrEmpty(dir))
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            dir = Path.Combine(exeDir, @"driver\huaweiVR\resources\rendermodels");
        }
        return Path.Combine(dir, @"huawei_controller_" + side, "huawei_controller_" + side + ".json");
    }

    struct PoseOff
    {
        internal int X, Y, Z;    // 平移，毫米
        internal int RX, RY, RZ; // 旋转，半度（写 JSON 时 /2）
    }

    static PoseOff ReadPoseOff(bool left)
    {
        string sec = left ? "left" : "right";
        string ini = PoseIniPath();
        var o = new PoseOff();
        o.X = IniGetInt(sec, "x", 0, ini); o.Y = IniGetInt(sec, "y", 0, ini); o.Z = IniGetInt(sec, "z", 0, ini);
        o.RX = IniGetInt(sec, "rx", 0, ini); o.RY = IniGetInt(sec, "ry", 0, ini); o.RZ = IniGetInt(sec, "rz", 0, ini);
        return o;
    }

    static void WritePoseOff(bool left, PoseOff o)
    {
        string sec = left ? "left" : "right";
        string ini = PoseIniPath();
        IniSet(sec, "x", o.X.ToString(CultureInfo.InvariantCulture), ini);
        IniSet(sec, "y", o.Y.ToString(CultureInfo.InvariantCulture), ini);
        IniSet(sec, "z", o.Z.ToString(CultureInfo.InvariantCulture), ini);
        IniSet(sec, "rx", o.RX.ToString(CultureInfo.InvariantCulture), ini);
        IniSet(sec, "ry", o.RY.ToString(CultureInfo.InvariantCulture), ini);
        IniSet(sec, "rz", o.RZ.ToString(CultureInfo.InvariantCulture), ini);
    }

    void LoadPoseSettings()
    {
        if (numPoseRX == null) return;
        bool left = rbPoseLeft != null && rbPoseLeft.Checked;
        PoseOff o = ReadPoseOff(left);
        numPoseRX.Value = ClampDec(o.RX / 2m, numPoseRX); // 半度 -> 度
        numPoseRY.Value = ClampDec(o.RY / 2m, numPoseRY);
        numPoseRZ.Value = ClampDec(o.RZ / 2m, numPoseRZ);
        numPoseTX.Value = ClampDec(o.X, numPoseTX);
        numPoseTY.Value = ClampDec(o.Y, numPoseTY);
        numPoseTZ.Value = ClampDec(o.Z, numPoseTZ);
        lblPoseStatus.Text = (left ? "左手" : "右手") + " 当前偏移已载入（旋转 /2=度，平移=mm）。";
    }

    static decimal ClampDec(decimal v, NumericUpDown n)
    {
        if (v < n.Minimum) v = n.Minimum;
        if (v > n.Maximum) v = n.Maximum;
        return v;
    }

    void ZeroPoseSettings()
    {
        numPoseRX.Value = 0; numPoseRY.Value = 0; numPoseRZ.Value = 0;
        numPoseTX.Value = 0; numPoseTY.Value = 0; numPoseTZ.Value = 0;
        lblPoseStatus.Text = "已归零（尚未写文件，点「应用偏移」才生效）。";
    }

    void ApplyPoseSettings()
    {
        try
        {
            bool left = rbPoseLeft != null && rbPoseLeft.Checked;
            var o = new PoseOff();
            o.RX = (int)decimal.Round(numPoseRX.Value * 2m); // 度 -> 半度
            o.RY = (int)decimal.Round(numPoseRY.Value * 2m);
            o.RZ = (int)decimal.Round(numPoseRZ.Value * 2m);
            o.X = (int)decimal.Round(numPoseTX.Value);
            o.Y = (int)decimal.Round(numPoseTY.Value);
            o.Z = (int)decimal.Round(numPoseTZ.Value);
            WritePoseOff(left, o);

            string err;
            bool okL = WriteHandJson(true, out err), okR = WriteHandJson(false, out err);
            if (!okL || !okR)
            {
                lblPoseStatus.Text = "写入失败：" + err;
                Log("[6DoF 手柄] 写入失败: " + err);
                return;
            }
            PoseOff L = ReadPoseOff(true), R = ReadPoseOff(false);
            lblPoseStatus.Text = string.Format(CultureInfo.InvariantCulture,
                "已写入 ✓ 左手 {0:+0.0;-0.0;0}/{1:+0.0;-0.0;0}/{2:+0.0;-0.0;0}° 右手 {3:+0.0;-0.0;0}/{4:+0.0;-0.0;0}/{5:+0.0;-0.0;0}°",
                L.RX / 2.0, L.RY / 2.0, L.RZ / 2.0, R.RX / 2.0, R.RY / 2.0, R.RZ / 2.0);
            Log("[6DoF 手柄] 姿态偏移已写入 pose.ini 与渲染模型 JSON。");

            if (chkPoseRestartVr != null && chkPoseRestartVr.Checked) RestartSteamVrForPose();
        }
        catch (Exception e)
        {
            lblPoseStatus.Text = "应用失败：" + e.Message;
            Log("[6DoF 手柄] 应用失败: " + e.Message);
        }
    }

    void RestartSteamVrForPose()
    {
        string vr = PickSteamVrForMode(MODE_6DOF, cboSteamVr != null ? cboSteamVr.Text.Trim() : "");
        try
        {
            foreach (var p in Process.GetProcessesByName("vrmonitor")) { try { p.Kill(); } catch { } }
            foreach (var p in Process.GetProcessesByName("vrserver")) { try { p.Kill(); } catch { } }
            System.Threading.Thread.Sleep(1200);
        }
        catch { }
        _activeVrRuntime = vr;
        StartSteamVr(vr, Log);
        lblPoseStatus.Text += "\nSteamVR 已请求重启，戴上即可看到效果。";
    }

    // 在 JSON 文本里找到 "comp" 对象后的 "field" 数组，把三个数整体平移；带引号匹配避免误伤 handgrip 等
    static bool ShiftFieldInJson(string s, string comp, string field, double d0, double d1, double d2, out string result)
    {
        result = s;
        string compKey = "\"" + comp + "\"";
        int k = s.IndexOf(compKey, StringComparison.Ordinal);
        if (k < 0) return false;
        string fieldKey = "\"" + field + "\"";
        int o = s.IndexOf(fieldKey, k + compKey.Length, StringComparison.Ordinal);
        if (o < 0) return false;
        int lb = s.IndexOf('[', o + fieldKey.Length);
        if (lb < 0) return false;
        int rb = FindCloseBracket(s, lb);
        if (rb < 0) return false;
        double[] v;
        if (!TryParseVec3(s.Substring(lb + 1, rb - lb - 1), out v)) return false;
        v[0] += d0; v[1] += d1; v[2] += d2;
        string repl = Vec3Text(v);
        result = s.Substring(0, lb) + repl + s.Substring(rb + 1);
        return true;
    }

    // 把 JSON 里【每一个】 "origin" 数组整体平移（毫米转米后传入）
    static int ShiftAllOrigins(string s, double dx, double dy, double dz, out string result)
    {
        result = s;
        if (dx == 0.0 && dy == 0.0 && dz == 0.0) return 0;
        int pos = 0, n = 0;
        var sb = new StringBuilder();
        string key = "\"origin\"";
        while (true)
        {
            int o = s.IndexOf(key, pos, StringComparison.Ordinal);
            if (o < 0) { sb.Append(s, pos, s.Length - pos); break; }
            int lb = s.IndexOf('[', o + key.Length);
            int rb = lb >= 0 ? FindCloseBracket(s, lb) : -1;
            if (lb < 0 || rb < 0) { sb.Append(s, pos, s.Length - pos); break; }
            double[] v;
            bool ok = TryParseVec3(s.Substring(lb + 1, rb - lb - 1), out v);
            // 追加到 lb（不含 '['），由 Vec3Text 输出完整的 [a, b, c]，避免多出一层方括号
            sb.Append(s, pos, lb - pos);
            if (ok)
            {
                v[0] += dx; v[1] += dy; v[2] += dz;
                sb.Append(Vec3Text(v)); n++;
            }
            else sb.Append(s, lb, rb - lb + 1); // 解析失败则原样保留 [..]
            pos = rb + 1;
        }
        result = sb.ToString();
        return n;
    }

    static int FindCloseBracket(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '[') depth++;
            else if (s[i] == ']') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    static bool TryParseVec3(string inner, out double[] v)
    {
        v = new double[3];
        string[] parts = inner.Split(',');
        if (parts.Length != 3) return false;
        for (int i = 0; i < 3; i++)
        {
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]))
                return false;
        }
        return true;
    }

    static string Vec3Text(double[] v)
    {
        return "[" + v[0].ToString("0.########", CultureInfo.InvariantCulture) + ", " +
                      v[1].ToString("0.########", CultureInfo.InvariantCulture) + ", " +
                      v[2].ToString("0.########", CultureInfo.InvariantCulture) + "]";
    }

    // 从基准 JSON + 偏移生成 SteamVR 实际读取的渲染模型 JSON
    static bool WriteHandJson(bool left, out string err)
    {
        err = "";
        string side = left ? "left" : "right";
        string dst = PoseJsonPath(left);
        if (!File.Exists(dst)) { err = "缺少渲染模型：" + dst; return false; }

        // 首次使用时把出厂渲染模型备份为基准（之后永远从基准重算）
        string baselineDir = PoseBaselineDir();
        try { Directory.CreateDirectory(baselineDir); }
        catch (Exception e) { err = "无法创建基准目录：" + e.Message; return false; }
        string baseFile = Path.Combine(baselineDir, "huawei_controller_" + side + ".json");
        try { if (!File.Exists(baseFile)) File.Copy(dst, baseFile, true); }
        catch (Exception e) { err = "无法备份基准文件：" + e.Message; return false; }

        byte[] raw;
        try { raw = File.ReadAllBytes(baseFile); }
        catch (Exception e) { err = "读取基准失败：" + e.Message; return false; }
        bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = bom
            ? Encoding.UTF8.GetString(raw, 3, raw.Length - 3)
            : Encoding.UTF8.GetString(raw);

        PoseOff o = ReadPoseOff(left);
        double ax = o.RX / 2.0, ay = o.RY / 2.0, az = o.RZ / 2.0; // 半度 -> 度
        string[] keys = { "grip", "openxr_grip", "openxr_aim" };
        int hitR = 0;
        foreach (string c in keys)
        {
            string t;
            if (ShiftFieldInJson(text, c, "rotate_xyz", ax, ay, az, out t)) { text = t; hitR++; }
        }
        if (hitR == 0) { err = "基准模型里找不到姿态零件（grip / openxr_grip / openxr_aim 的 rotate_xyz）"; return false; }

        string t2;
        int hitT = ShiftAllOrigins(text, o.X / 1000.0, o.Y / 1000.0, o.Z / 1000.0, out t2);
        text = t2;
        if ((o.X != 0 || o.Y != 0 || o.Z != 0) && hitT == 0)
        { err = "基准模型里找不到 origin 字段，平移未写入"; return false; }

        try
        {
            var outBytes = new List<byte>();
            if (bom) { outBytes.Add(0xEF); outBytes.Add(0xBB); outBytes.Add(0xBF); }
            outBytes.AddRange(Encoding.UTF8.GetBytes(text));
            File.WriteAllBytes(dst, outBytes.ToArray());
        }
        catch (Exception e) { err = "写入失败（SteamVR 运行中会占用文件，先关闭 VR 再试）：" + dst + " " + e.Message; return false; }
        return true;
    }

    // ================= 6DoF 自定义 SteamVR 目录 =================
    void FillSteamVr6DofCombo(string prefer)
    {
        if (cboSteamVr6Dof == null) return;
        cboSteamVr6Dof.Items.Clear();
        foreach (string p in FindSteamVrRuntimes()) cboSteamVr6Dof.Items.Add(p);
        bool preferValid = !string.IsNullOrEmpty(prefer) && Directory.Exists(prefer);
        if (preferValid)
        {
            bool found = false;
            foreach (string p in cboSteamVr6Dof.Items)
                if (string.Equals(Normalize((string)p), Normalize(prefer), StringComparison.Ordinal)) { found = true; break; }
            if (!found) cboSteamVr6Dof.Items.Add(prefer);
            cboSteamVr6Dof.Text = prefer;
        }
        else if (cboSteamVr6Dof.Items.Count > 0) cboSteamVr6Dof.SelectedIndex = 0;
    }

    // 按模式选出实际使用的 SteamVR 目录：6DoF 始终用面板里的专用目录（该模式已隐藏通用组）
    string PickSteamVrForMode(int mode, string generalVr)
    {
        if (mode == MODE_6DOF && cboSteamVr6Dof != null)
        {
            string dir = cboSteamVr6Dof.Text.Trim().TrimEnd('\\');
            if (dir.Length > 0)
            {
                Log("[SteamVR] 6DoF 使用专用目录：" + dir);
                return dir;
            }
            Log("[SteamVR] 6DoF 专用目录为空，回落到自动探测");
        }
        return generalVr;
    }
}   // partial class MainForm
