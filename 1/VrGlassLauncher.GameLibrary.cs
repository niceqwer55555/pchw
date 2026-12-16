// VrGlassLauncher.GameLibrary.cs
// 「添加游戏 / 游戏库」功能：服务于 3DoF 与 6DoF 两个模式的自定义 SteamVR。
// 参考 niceqwer55555/HuaweiVRGlass-ALVR 的 game_library.rs / openvrpaths.rs（对齐其最新修复）：
//   · 选定 SteamVR 路径且该路径存在时，自动读取已有游戏：<SteamVR>\apps、启动器 exe 同目录 vrapps\、
//     以及 openvrpaths.vrpath 的 apps 数组里登记的 local.* 清单
//   · 添加游戏 = 在启动器 exe 同目录 vrapps\ 写官方布局 local.<slug>.vrmanifest（随启动器走，
//     不随 SteamVR 目录切换丢失），保证 openvrpaths.vrpath 的 runtime[0] 指向所选 SteamVR 并清理
//     失效/重复条目、保证 apps 数组存在，再把清单登记进 apps；SteamVR 运行时用该 SteamVR 自带的
//     vrcmd.exe --appmanifest 实时注册
//   · 路径规范化去掉 Windows \\?\ 长路径前缀（写进 manifest 会让游戏手柄输入全部失效）
//   · 游戏在该 SteamVR 的头显库里出现，从头显侧启动
// 边界：不启动游戏进程、不清理其他模式启动的 exe、不切换模式。
// 语法保持 C# 5（与 .NET Framework 4.0 csc 兼容）。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed partial class MainForm
{
    sealed class LocalGame
    {
        internal string Name;
        internal string Exe;
        internal string Args;
        internal string Manifest;   // 清单完整路径，删除时用
        internal LocalGame(string name, string exe, string args, string manifest)
        { Name = name; Exe = exe; Args = args; Manifest = manifest; }
    }

    readonly List<LocalGame> _gameGames = new List<LocalGame>();
    bool _gamePathSyncing;

    // ---- 共享游戏库面板控件（3DoF / 6DoF 均显示）----
    GroupBox grpGameLibrary;
    ComboBox cboGameVrPath;          // 当前模式生效的 SteamVR 路径（可改，改后自动读取）
    ListBox lstGames;                // 该 SteamVR 已有的游戏
    TextBox txtGameName, txtGameExe, txtGameArgs;
    Button btnGameBrowseVr, btnGameRefresh, btnGameBrowseExe, btnGameAdd, btnGameRemove;
    Label lblGameStatus;

    // ================= SteamVR 路径读取 / 同步 =================

    // 按当前模式取 SteamVR 路径：6DoF 用面板内专用目录，3DoF 用通用目录
    string CurrentGameVrPath()
    {
        return PickSteamVrForMode(CurrentMode(), cboSteamVr != null ? cboSteamVr.Text.Trim() : "");
    }

    // 模式切换时：把当前模式的 SteamVR 路径同步到游戏面板，并自动读取
    void SyncGameVrPathFromMode()
    {
        if (cboGameVrPath == null) return;
        string vr = CurrentGameVrPath() ?? "";
        _gamePathSyncing = true;
        cboGameVrPath.Text = vr;
        _gamePathSyncing = false;
        RefreshGameLibrary();
    }

    // 用户在游戏面板里直接改了路径：写回当前模式的路径控件，并自动读取
    void OnGameVrPathEdited()
    {
        if (_gamePathSyncing) return;
        string p = cboGameVrPath != null ? cboGameVrPath.Text.Trim() : "";
        _gamePathSyncing = true;
        if (CurrentMode() == MODE_6DOF && cboSteamVr6Dof != null) cboSteamVr6Dof.Text = p;
        else if (cboSteamVr != null) cboSteamVr.Text = p;
        _gamePathSyncing = false;
        RefreshGameLibrary();
    }

    void BrowseGameVrPath()
    {
        BrowseFolderInto(cboGameVrPath, "选择 SteamVR 目录（包含 bin\\win64\\vrmonitor.exe；apps\\ 内存放游戏清单）");
        OnGameVrPathEdited();
    }

    static string SteamVrAppsDir(string runtimeRoot)
    {
        if (string.IsNullOrEmpty(runtimeRoot)) return "";
        return Path.Combine(runtimeRoot.Trim().TrimEnd('\\', '/'), "apps");
    }

    // 去掉 Windows verbatim 长路径前缀（\\?\ 设备路径），如 \\?\C:\Games\a.exe -> C:\Games\a.exe，
    // UNC 形式还原为 \\server\share。与 ALVR strip_verbatim_prefix 一致：这类前缀写进
    // vrmanifest 后，Unity/SteamVR 会拼出畸形的 action manifest 路径，SetActionManifestPath
    // 返回 4 → 手柄动作全部失效。
    static string StripVerbatimPrefix(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path.Substring(8);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path.Substring(4);
        return path;
    }

    static string AbsolutePathNoVerbatim(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string p = StripVerbatimPrefix(path.Trim().Trim('"'));
        try { p = Path.GetFullPath(p); } catch { }
        return StripVerbatimPrefix(p);
    }

    // 新清单目录：启动器 exe 同目录 vrapps\（对齐 ALVR，清单随启动器走、不随 SteamVR 目录变化丢失）；
    // exe 目录不可写时退回 LOCALAPPDATA\VrGlassLauncher\vrapps。
    static string GameManifestDir(bool create)
    {
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath) ?? "";
        if (!string.IsNullOrEmpty(exeDir))
        {
            string dir = Path.Combine(exeDir, "vrapps");
            if (create)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, ".wrtest");
                    File.WriteAllText(probe, "1");
                    File.Delete(probe);
                    return dir;
                }
                catch { }
            }
            else if (Directory.Exists(dir)) return dir;
        }
        string fb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                 @"VrGlassLauncher\vrapps");
        if (create) Directory.CreateDirectory(fb);
        return fb;
    }

    // ================= 扫描该 SteamVR 已有的游戏 =================

    // 解析单个 vrmanifest：只认 source=external + app_key 以 local. 开头的是我们/ALVR 加的游戏
    static LocalGame GameFromManifest(string text, string manifestPath)
    {
        try
        {
            var ser = new JavaScriptSerializer();
            var root = ser.DeserializeObject(text) as Dictionary<string, object>;
            if (root == null) return null;
            object appsObj;
            if (!root.TryGetValue("applications", out appsObj) || appsObj == null) return null;
            IEnumerable apps = appsObj as IEnumerable;
            if (appsObj is string || apps == null) return null;
            foreach (object ao in apps)
            {
                var app = ao as Dictionary<string, object>;
                if (app == null) continue;
                object keyObj;
                if (!app.TryGetValue("app_key", out keyObj) || keyObj == null) continue;
                string appKey = keyObj as string ?? keyObj.ToString();
                if (!appKey.StartsWith("local.", StringComparison.OrdinalIgnoreCase)) continue;

                object exeObj;
                if (!app.TryGetValue("binary_path_windows", out exeObj) || exeObj == null) continue;
                string exe = exeObj as string ?? exeObj.ToString();
                string name = appKey, args = "";

                object stringsObj;
                if (app.TryGetValue("strings", out stringsObj))
                {
                    var strings = stringsObj as Dictionary<string, object>;
                    if (strings != null)
                    {
                        object enObj;
                        if (strings.TryGetValue("en_us", out enObj))
                        {
                            var en = enObj as Dictionary<string, object>;
                            object nameObj;
                            if (en != null && en.TryGetValue("name", out nameObj) && nameObj != null)
                                name = nameObj as string ?? nameObj.ToString();
                        }
                    }
                }
                object argsObj;
                if (app.TryGetValue("arguments", out argsObj) && argsObj != null)
                    args = argsObj as string ?? argsObj.ToString();

                return new LocalGame(name, exe, args, manifestPath);
            }
        }
        catch { }
        return null;
    }

    void AddGameManifestFile(string f, HashSet<string> seen)
    {
        try
        {
            string full = Path.GetFullPath(f);
            if (!seen.Add(full)) return;
            string text = File.ReadAllText(full);
            LocalGame g = GameFromManifest(text, full);
            if (g != null) _gameGames.Add(g);
        }
        catch { }
    }

    void ScanGameManifestDir(string dir, HashSet<string> seen)
    {
        try
        {
            foreach (string f in Directory.GetFiles(dir, "*.vrmanifest"))
                AddGameManifestFile(f, seen);
        }
        catch { }
    }

    // 只要路径存在就直接读取；路径无效则清空并给出提示。
    // 来源：① 该 SteamVR\apps；② 启动器 vrapps\（新版写入位置，切换 SteamVR 目录也不丢）；
    // ③ openvrpaths.vrpath apps 数组登记的清单（兼容旧版 / ALVR dashboard 注册的游戏）。
    void RefreshGameLibrary()
    {
        _gameGames.Clear();
        if (lstGames != null) lstGames.Items.Clear();

        string vr = cboGameVrPath != null ? cboGameVrPath.Text.Trim().Trim('"') : "";
        if (vr.Length == 0 || !Directory.Exists(vr))
        {
            SetGameStatus("SteamVR 路径不存在或为空，未读取游戏。请在上方选择有效的自定义 SteamVR 目录。", false);
            return;
        }

        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string appsDir = SteamVrAppsDir(vr);
            if (Directory.Exists(appsDir)) ScanGameManifestDir(appsDir, seen);

            string ownDir = GameManifestDir(false);
            if (!string.IsNullOrEmpty(ownDir) && Directory.Exists(ownDir)) ScanGameManifestDir(ownDir, seen);

            foreach (string mf in ReadRegisteredApps(LoadOpenVrPaths()))
            {
                string p = mf.Trim().Trim('"');
                if (p.Length == 0 || !p.EndsWith(".vrmanifest", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(p)) AddGameManifestFile(p, seen);
            }

            _gameGames.Sort(delegate(LocalGame a, LocalGame b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            foreach (LocalGame g in _gameGames)
                lstGames.Items.Add(g.Name + "   —   " + g.Exe);
            SetGameStatus("已读取 " + _gameGames.Count + " 个游戏（来源：该 SteamVR 的 apps\\、启动器 vrapps\\ 及 openvrpaths 登记）。", false);
        }
        catch (Exception e)
        {
            SetGameStatus("读取游戏失败：" + e.Message, true);
        }
    }

    // ================= vrmanifest 写入 / 注册 =================

    static string GameSlug(string name)
    {
        var sb = new StringBuilder();
        bool lastDash = false;
        foreach (char c in (name ?? "").Trim())
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            { sb.Append(char.ToLowerInvariant(c)); lastDash = false; }
            else if (sb.Length > 0 && !lastDash) { sb.Append('-'); lastDash = true; }
        }
        while (sb.Length > 0 && sb[sb.Length - 1] == '-') sb.Length--;
        bool ascii = true;
        foreach (char c in (name ?? "")) if (c > 0x7F) { ascii = false; break; }
        if (sb.Length == 0 || !ascii)
        {
            uint h = 2166136261u;   // FNV-1a，跨进程稳定
            foreach (char c in (name ?? "")) { h ^= c; h *= 16777619u; }
            return "game-" + h.ToString("x8");
        }
        return sb.ToString();
    }

    // 清单写到启动器 exe 同目录 vrapps\（对齐 ALVR），路径全部绝对化并去掉 \\?\ 前缀。
    static string WriteGameManifest(string name, string exe, string args)
    {
        string appsDir = GameManifestDir(true);
        Directory.CreateDirectory(appsDir);

        string exeFull = AbsolutePathNoVerbatim(exe);
        if (exeFull.Length == 0) throw new Exception("游戏程序路径为空");
        string workDir = StripVerbatimPrefix(Path.GetDirectoryName(exeFull) ?? "");
        if (string.IsNullOrEmpty(workDir)) workDir = exeFull;

        string appKey = "local." + GameSlug(name);
        var app = new Dictionary<string, object>();
        app["app_key"] = appKey;
        app["launch_type"] = "binary";
        app["binary_path_windows"] = exeFull;
        app["arguments"] = args ?? "";
        app["working_directory"] = workDir;
        app["image_path"] = "";
        var en = new Dictionary<string, object>();
        en["name"] = name;
        var strings = new Dictionary<string, object>();
        strings["en_us"] = en;
        app["strings"] = strings;
        var root = new Dictionary<string, object>();
        root["source"] = "external";
        root["applications"] = new object[] { app };

        string manifest = Path.Combine(appsDir, appKey + ".vrmanifest");
        File.WriteAllText(manifest, new JavaScriptSerializer().Serialize(root), new UTF8Encoding(false));
        return manifest;
    }

    static string OpenVrPathsFile()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            @"openvr\openvrpaths.vrpath");
    }

    static List<string> ReadRegisteredApps(Dictionary<string, object> doc)
    {
        var result = new List<string>();
        object appsObj;
        if (doc == null || !doc.TryGetValue("apps", out appsObj) || appsObj == null || appsObj is string) return result;
        IEnumerable arr = appsObj as IEnumerable;
        if (arr == null) return result;
        foreach (object o in arr)
        {
            if (o == null) continue;
            string s = o as string ?? o.ToString();
            if (!string.IsNullOrEmpty(s)) result.Add(s);
        }
        return result;
    }

    static Dictionary<string, object> LoadOpenVrPaths()
    {
        string file = OpenVrPathsFile();
        try
        {
            if (File.Exists(file))
            {
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                if (d != null) return d;
            }
        }
        catch { }
        var fresh = new Dictionary<string, object>();
        fresh["jsonid"] = "vrpathreg";
        fresh["version"] = 1;
        fresh["apps"] = new string[0];
        return fresh;
    }

    static void SaveOpenVrPaths(Dictionary<string, object> doc)
    {
        string file = OpenVrPathsFile();
        string dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(file, new JavaScriptSerializer().Serialize(doc), new UTF8Encoding(false));
    }

    static List<string> ReadPathList(Dictionary<string, object> doc, string key)
    {
        var result = new List<string>();
        object obj;
        if (doc == null || !doc.TryGetValue(key, out obj) || obj == null || obj is string) return result;
        IEnumerable arr = obj as IEnumerable;
        if (arr == null) return result;
        foreach (object o in arr)
        {
            if (o == null) continue;
            string s = StripVerbatimPrefix((o as string ?? o.ToString()).Trim().Trim('"'));
            if (s.Length > 0) result.Add(s);
        }
        return result;
    }

    // 过滤磁盘上已不存在的条目（卸载/复制残留会令 SteamVR 回退到坏配置）并按大小写不敏感去重
    static List<string> RetainExistingUnique(List<string> paths, string exclude)
    {
        var kept = new List<string>();
        foreach (string raw in paths)
        {
            string p = StripVerbatimPrefix(raw);
            if (p.Length == 0) continue;
            bool exists = false;
            try { exists = Directory.Exists(p) || File.Exists(p); } catch { }
            if (!exists) continue;
            if (!string.IsNullOrEmpty(exclude) &&
                string.Equals(p.TrimEnd('\\', '/'), exclude.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) continue;
            bool dup = false;
            foreach (string k in kept)
                if (string.Equals(k, p, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
            if (!dup) kept.Add(p);
        }
        return kept;
    }

    // 对齐 ALVR ensure_openvr_paths_file：
    //  · 文件缺失：创建独立运行骨架（config/log 指向该 SteamVR 目录并建目录）
    //  · 已存在：runtime[0] 设为所选 SteamVR，清理失效/重复的 runtime 与 external_drivers，保留其它字段
    //  · 始终保证 apps 数组存在（Steam 重写 openvrpaths 时可能丢掉 apps）
    static void EnsureOpenVrPaths(string runtimeRoot)
    {
        string root = AbsolutePathNoVerbatim(runtimeRoot).TrimEnd('\\', '/');
        if (root.Length == 0) return;
        string file = OpenVrPathsFile();
        Dictionary<string, object> doc = null;
        bool fresh = false;
        try
        {
            if (File.Exists(file))
                doc = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
        }
        catch { doc = null; }
        if (doc == null)
        {
            fresh = true;
            doc = new Dictionary<string, object>();
            doc["jsonid"] = "vrpathreg";
            doc["version"] = 1;
        }

        var runtimes = RetainExistingUnique(ReadPathList(doc, "runtime"), root);
        runtimes.Insert(0, root);
        doc["runtime"] = runtimes.ToArray();

        var drivers = RetainExistingUnique(ReadPathList(doc, "external_drivers"), null);
        doc["external_drivers"] = drivers.ToArray();

        if (fresh)
        {
            string cfg = Path.Combine(root, "config");
            string logDir = Path.Combine(root, "logs");
            try { Directory.CreateDirectory(cfg); Directory.CreateDirectory(logDir); } catch { }
            doc["config"] = new string[] { cfg };
            doc["log"] = new string[] { logDir };
        }

        object appsObj;
        if (!doc.TryGetValue("apps", out appsObj) || appsObj == null || appsObj is string || !(appsObj is IEnumerable))
            doc["apps"] = new string[0];

        SaveOpenVrPaths(doc);
    }

    static bool RegisterAppInOpenVrPaths(string manifest)
    {
        var doc = LoadOpenVrPaths();
        var apps = ReadRegisteredApps(doc);
        string key = manifest.Trim().Trim('"');
        foreach (string a in apps)
            if (string.Equals(a.Trim().Trim('"'), key, StringComparison.OrdinalIgnoreCase)) return true;
        apps.Insert(0, manifest);
        doc["apps"] = apps.ToArray();
        SaveOpenVrPaths(doc);
        return true;
    }

    static void UnregisterAppInOpenVrPaths(string manifest)
    {
        var doc = LoadOpenVrPaths();
        var apps = ReadRegisteredApps(doc);
        string key = manifest == null ? "" : manifest.Trim().Trim('"');
        var kept = new List<string>();
        foreach (string a in apps)
            if (!string.Equals(a.Trim().Trim('"'), key, StringComparison.OrdinalIgnoreCase)) kept.Add(a);
        doc["apps"] = kept.ToArray();
        SaveOpenVrPaths(doc);
    }

    static string FindVrCmd(string runtimeRoot)
    {
        if (string.IsNullOrEmpty(runtimeRoot)) return "";
        string r = runtimeRoot.Trim().TrimEnd('\\', '/');
        foreach (string rel in new[] { @"bin\win64\vrcmd.exe", @"bin\win32\vrcmd.exe" })
        {
            string p = Path.Combine(r, rel);
            if (File.Exists(p)) return p;
        }
        return "";
    }

    static bool SteamVrRunning()
    {
        try
        {
            if (Process.GetProcessesByName("vrmonitor").Length > 0) return true;
            if (Process.GetProcessesByName("vrserver").Length > 0) return true;
        }
        catch { }
        return false;
    }

    static bool LiveRegisterWithVrCmd(string runtimeRoot, string manifest)
    {
        string vrcmd = FindVrCmd(runtimeRoot);
        if (vrcmd.Length == 0) return false;
        try
        {
            var psi = new ProcessStartInfo(vrcmd, "--appmanifest \"" + manifest + "\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            // 不重定向输出：顺序 ReadToEnd 在子进程挂起时会死锁，且 vrcmd 输出对用户无意义
            using (var p = Process.Start(psi))
            {
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return false; }
                return p.ExitCode == 0;
            }
        }
        catch { return false; }
    }

    void SetGameStatus(string text, bool error)
    {
        if (lblGameStatus == null) return;
        lblGameStatus.Text = text;
        lblGameStatus.ForeColor = error ? Color.Firebrick : Color.DimGray;
    }

    // ================= 用户操作 =================

    void AddGameToSteamVr()
    {
        const string title = "VR Glass 启动器 · 添加游戏";
        try
        {
            string name = txtGameName != null ? txtGameName.Text.Trim() : "";
            string exe = txtGameExe != null ? txtGameExe.Text.Trim().Trim('"') : "";
            string args = txtGameArgs != null ? txtGameArgs.Text.Trim() : "";
            if (name.Length == 0) { SetGameStatus("请先填写游戏名称。", true); return; }
            if (exe.Length == 0) { SetGameStatus("请先选择游戏可执行文件（.exe）。", true); return; }
            if (!File.Exists(exe))
            {
                SetGameStatus("找不到游戏程序：" + exe, true);
                MessageBox.Show("找不到游戏程序：\n" + exe, title);
                return;
            }
            string vr = cboGameVrPath != null ? cboGameVrPath.Text.Trim().Trim('"') : "";
            if (vr.Length == 0 || !Directory.Exists(vr))
            {
                SetGameStatus("请先选择有效的自定义 SteamVR 目录。", true);
                MessageBox.Show("请先选择有效的 SteamVR 目录。", title);
                return;
            }

            // 对齐 ALVR register_game：先修好 openvrpaths（runtime[0]=所选 SteamVR、apps 数组存在），
            // 再写清单并登记，最后在 SteamVR 运行时用它自己的 vrcmd 实时注册。
            EnsureOpenVrPaths(vr);
            string manifest = WriteGameManifest(name, exe, args);
            RegisterAppInOpenVrPaths(manifest);
            bool running = SteamVrRunning();
            bool live = running && LiveRegisterWithVrCmd(vr, manifest);

            if (txtGameName != null) txtGameName.Text = "";
            if (txtGameExe != null) txtGameExe.Text = "";
            if (txtGameArgs != null) txtGameArgs.Text = "";
            // 重新读取，新加的游戏立即出现在列表里
            RefreshGameLibrary();
            string note;
            if (live) note = "（已实时注册，头显 SteamVR 库可见）";
            else if (running) note = "（已写入清单并登记，实时注册失败，重启 SteamVR 后可见）";
            else note = "（已写入清单并登记，重启 SteamVR 后可见）";
            SetGameStatus("已添加「" + name + "」" + note + " 清单：" + manifest, false);
            Log("[添加游戏] 已添加「" + name + "」到 " + vr + "，清单 " + manifest + (live ? "（实时注册成功）" : running ? "（实时注册失败，重启生效）" : "（重启 SteamVR 生效）"));
        }
        catch (Exception e)
        {
            SetGameStatus("添加失败：" + e.Message, true);
            MessageBox.Show("添加游戏失败：\n" + e.Message, title);
            Log("[添加游戏] 失败：" + e.Message);
        }
    }

    void RemoveSelectedGame()
    {
        int i = lstGames != null ? lstGames.SelectedIndex : -1;
        if (i < 0 || i >= _gameGames.Count)
        { SetGameStatus("请先在列表里选中一个游戏。", true); return; }
        LocalGame g = _gameGames[i];
        try
        {
            if (!string.IsNullOrEmpty(g.Manifest) && File.Exists(g.Manifest)) File.Delete(g.Manifest);
            UnregisterAppInOpenVrPaths(g.Manifest);
            RefreshGameLibrary();
            SetGameStatus("已删除「" + g.Name + "」，并取消 SteamVR 登记。", false);
            Log("[游戏库] 已删除「" + g.Name + "」");
        }
        catch (Exception e)
        {
            SetGameStatus("删除失败：" + e.Message, true);
        }
    }

    void BrowseGameExe()
    {
        var dlg = new OpenFileDialog();
        dlg.Title = "选择游戏可执行文件（VR 游戏主程序 .exe）";
        dlg.Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
        dlg.CheckFileExists = true;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (txtGameExe != null) txtGameExe.Text = dlg.FileName;
        if (txtGameName != null && txtGameName.Text.Trim().Length == 0)
            txtGameName.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    // ================= 构建共享游戏库面板 =================

    void BuildGameLibraryPanel()
    {
        const int X = 12, W = 856, Y = 1232, H = 210;
        grpGameLibrary = new GroupBox();
        grpGameLibrary.Text = "游戏库（3DoF / 6DoF 共用 · 读取当前模式自定义 SteamVR 下已有的游戏）";
        grpGameLibrary.SetBounds(X, Y, W, H);
        Controls.Add(grpGameLibrary);

        int y = 20;
        AddLabel(grpGameLibrary, "SteamVR 路径：", 12, y + 3, 92, 20);
        cboGameVrPath = new ComboBox();
        cboGameVrPath.DropDownStyle = ComboBoxStyle.DropDown;
        cboGameVrPath.SetBounds(108, y, 556, 24);
        cboGameVrPath.TextChanged += delegate { OnGameVrPathEdited(); };
        // 主模式面板里改了 SteamVR 路径，也同步到游戏库并自动读取（3DoF 用通用目录，6DoF 用专用目录）
        if (cboSteamVr != null) cboSteamVr.TextChanged += delegate { if (!_gamePathSyncing) SyncGameVrPathFromMode(); };
        if (cboSteamVr6Dof != null) cboSteamVr6Dof.TextChanged += delegate { if (!_gamePathSyncing) SyncGameVrPathFromMode(); };
        grpGameLibrary.Controls.Add(cboGameVrPath);
        btnGameBrowseVr = new Button();
        btnGameBrowseVr.Text = "浏览…";
        btnGameBrowseVr.SetBounds(672, y - 1, 76, 26);
        btnGameBrowseVr.Click += delegate { BrowseGameVrPath(); };
        grpGameLibrary.Controls.Add(btnGameBrowseVr);
        btnGameRefresh = new Button();
        btnGameRefresh.Text = "重新读取";
        btnGameRefresh.SetBounds(754, y - 1, 90, 26);
        btnGameRefresh.Click += delegate { RefreshGameLibrary(); };
        grpGameLibrary.Controls.Add(btnGameRefresh);
        y += 32;

        // 左：游戏列表；右：添加输入
        AddLabel(grpGameLibrary, "该 SteamVR 已有的游戏：", 12, y, 300, 20);
        lstGames = new ListBox();
        lstGames.SetBounds(12, y + 22, 500, 118);
        grpGameLibrary.Controls.Add(lstGames);

        int rx = 528;
        AddLabel(grpGameLibrary, "游戏名称：", rx, y + 2, 78, 20);
        txtGameName = new TextBox();
        txtGameName.SetBounds(rx + 82, y, 236, 24);
        grpGameLibrary.Controls.Add(txtGameName);
        AddLabel(grpGameLibrary, "游戏程序：", rx, y + 30, 78, 20);
        txtGameExe = new TextBox();
        txtGameExe.SetBounds(rx + 82, y + 28, 174, 24);
        grpGameLibrary.Controls.Add(txtGameExe);
        btnGameBrowseExe = new Button();
        btnGameBrowseExe.Text = "浏览…";
        btnGameBrowseExe.SetBounds(rx + 260, y + 27, 58, 26);
        btnGameBrowseExe.Click += delegate { BrowseGameExe(); };
        grpGameLibrary.Controls.Add(btnGameBrowseExe);
        AddLabel(grpGameLibrary, "启动参数：", rx, y + 58, 78, 20);
        txtGameArgs = new TextBox();
        txtGameArgs.SetBounds(rx + 82, y + 56, 236, 24);
        grpGameLibrary.Controls.Add(txtGameArgs);

        btnGameAdd = new Button();
        btnGameAdd.Text = "添加游戏到该 SteamVR";
        btnGameAdd.SetBounds(rx, y + 90, 168, 28);
        btnGameAdd.Click += delegate { AddGameToSteamVr(); };
        grpGameLibrary.Controls.Add(btnGameAdd);
        btnGameRemove = new Button();
        btnGameRemove.Text = "删除选中";
        btnGameRemove.SetBounds(rx + 174, y + 90, 96, 28);
        btnGameRemove.Click += delegate { RemoveSelectedGame(); };
        grpGameLibrary.Controls.Add(btnGameRemove);

        lblGameStatus = new Label();
        lblGameStatus.Text = "";
        lblGameStatus.ForeColor = Color.DimGray;
        lblGameStatus.SetBounds(12, y + 144, 832, 20);
        grpGameLibrary.Controls.Add(lblGameStatus);
    }
}
