# pchw · HUAWEI VR Glass 三模式启动器（3DoF / 6DoF / 投屏）

本仓库整合 HUAWEI VR Glass 启动器（VrGlassLite）、[CF20-Controller](https://github.com/AntennaBaobao/CF20-Controller) 源码，
并参考 [fkun1754/HwVRGlassLite](https://github.com/fkun1754/HwVRGlassLite) 加入桌面投屏、逆向华为 PC VR 助手随包驱动加入 6DoF，
为用户提供 **3DoF / 6DoF / 投屏** 三个可随时切换的运行模块。启动器顶部单选切换模块，**SteamVR 加载项（Add-on）随模块自动切换**。

## 三个运行模块

| 模式 | 头显 / 追踪 | 手柄 | SteamVR 加载项 | 说明 |
| --- | --- | --- | --- | --- |
| **3DoF** | NOLO `huaweicv1pro` 头显 | CF20（内置蓝牙配对，可双手柄） | `driver_huaweicv1pro` + `driver_cf20vive` | HUAWEI VR Glass 作扩展显示器直出，头显 3DoF |
| **6DoF** | 华为官方 `huaweiVR`（SLAM，头显双摄空间定位） | 华为原生左右手柄 | 仅 `driver_huaweiVR` | 逆向华为 PC VR 助手 v11 随包分发的官方驱动，CF20 不参与 |
| **投屏** | `HwVRDesktop` 桌面镜像直出眼镜屏 | 无需手柄 | 全部禁用 | 不启动 SteamVR，桌面跟随头动（3DoF），参考 `fkun1754/HwVRGlassLite` |

- 切换模块即刻改写 `steamvr.vrsettings` 里对应驱动的 `enable` 与外部驱动登记组合（SteamVR 运行中会跳过，退出后生效）。
- 退出启动器时对称禁用全部加载项，避免常驻占用；配置项 `AutoManageAddons` 可关闭自动管理。
- 命令行版 `VrGlassOneClick.exe` 同样支持 `--mode 3dof|6dof|cast`：按模块登记驱动、切换加载项、启动投屏（`--help` 查看全部选项）。
- SteamVR 启动不再因残留/空壳 `vrserver` 而跳过；启动后读取 `vrserver.txt` **本次新增内容**校验是真正初始化成功还是报 `HmdNotFound(108)`，结果写进日志。
- 启动前会按 `openvrpaths.vrpath` 定位真实 `steamvr.vrsettings`，优先于 `<SteamVR>\config` 下可能不生效的副本；同时清掉驱动被 SteamVR 写回的 `blocked_by_safe_mode` 标记。若检测到启动竞态（SteamVR 退出瞬间回写黑名单），命令行版会清理后再自动重启一次。
- 命令行版不传 `--steamvr-dir` 时也会读取 `VrGlassLauncher.config.json` 选中的 SteamVR 目录，直接启动 `vrmonitor.exe`，不再总是退回 `steam://` 协议。
- 命令行版补齐了 GUI 才有的 `[0/6]` 清理：先结束残留 SteamVR 进程、删除 `vrserver_crash_timestamp.txt`，登记当前模式驱动后剔除 ALVR / 6DoF 等无关外部驱动；3DoF 下还会伪造 `huaweicv1pro` 驱动 Init 必需的 NOLO 命名共享内存（隐藏子进程持有，临时副本运行不锁 exe）。

## 模式专属设置窗口（切换模式即切换设置区）

启动器顶部单选切换模块时，**只显示独属于当前模式的设置窗口**，避免无关选项干扰：

| 模式 | 专属设置窗口 |
| --- | --- |
| **3DoF** | CF20 手柄面板：蓝牙扫描 / 映射左右手 / 连接 / 模拟模式 / 回正 / 双手柄 / **左右手绑定状态显示**（名称 + 地址 + 连接状态，一眼看清哪只手柄绑到哪只手） |
| **6DoF** | ① 手柄姿态微调：左右手各一套旋转（±45°）+ 平移（±150mm），写入 `pose.ini`，以 `pose_baseline\` 基准重算渲染模型 JSON（参考 HwVRGlassLite 的 `pose.h`），可勾选应用后自动重启 SteamVR；② **6DoF 专用 SteamVR 目录**：逆向 huaweiVR 驱动常需特定版本 SteamVR，6DoF 模式隐藏通用目录、只在此处指定（驱动登记、`steamvr.vrsettings` 加载项、启动均走该目录） |
| **投屏** | 投屏设置：投影屏幕多屏管理（自动过滤眼镜屏）、距离 / 大小 / 曲面 / 透明度 / 背景亮度、背景模式（含双目摄像头透视）、3D 模式、跟随头动；写入 `desktop_mode.ini`，投屏程序 0.6s 内热重载（参考 HwVRGlassLite 的 `deskpanel.h`） |

- 6DoF 自定义 SteamVR 在配置文件里对应 `SteamVr6Dof` 与 `UseCustomVr6Dof` 字段；命令行版用 `--steamvr-dir DIR` 指定。
- 6DoF 启动前会自动把 `HKCU\SOFTWARE\HuaweiPCVRAssistant\Path` 指向包根（驱动按此路径找 `steamVRDriver\huaweiVR\bin\win64` 的 SLAM 地图），并启动 PCVR 助手做头部追踪；助手改写 Path 后会自动复位。随包已含 `steamVRDriver\huaweiVR\bin\win64\data\map\Map_*.bin`。若 6DoF 摄像头（VID_12D1&PID_3A09）显示「幽灵/未就绪」，重新插紧其 USB 再启动。
- 手柄姿态首次应用时，会把出厂渲染模型自动备份到 `pose_baseline\`，之后每次都从基准重算，不会越调越飘。

## 界面分辨率 / DPI 适配

启动器界面按 96 DPI 下的 `880x1236` 逻辑尺寸定义，启动时按当前屏幕的**可用工作区**和**实际 DPI**统一等比缩放：

- 进程启用 Per-Monitor DPI Awareness（V2，老系统回退到 `SetProcessDPIAware`），避免高 DPI 下被系统虚拟化；
- 控件位置/尺寸、ListView 列宽、字体点数同步缩放，大屏不强行放大；
- 屏幕太小（低于最小可读比例 0.62）时启用滚动条，按钮不会被裁掉；
- 日志区不再使用四向 Anchor，避免缩放时被拉变形。

投屏程序 `HwVRDesktop.exe` 的面板渲染分辨率本来就跟眼镜屏实际分辨率走（每眼半宽 × 超采样倍数），无头调试才回退 `3200x1600`；眼镜屏识别优先看设备名 `HWV/HUAWEI`，不依赖固定分辨率。

启动器（GUI / CLI）查找投屏程序时兼容两种布局：打包版与启动器同目录，源码版在 `desktop-mode\` 子目录。投屏端会按「exe 同目录 → 随包 `driver\huaweicv1pro\bin\win64` → `steamVRDriver\huaweiVR\bin\win64` → 华为助手注册表 Path」加载官方 `Hmd.dll` 做头动跟随，找不到才回退自研 HID 陀螺。

本地构建投屏程序：

```powershell
# 自动发现 MinGW-w64：优先 $env:DM_CXX / $env:TOOLS_ROOT，其次 D:\Tools、F:\Tools、PATH
.\desktop-mode\build.ps1
```

## 目录结构

| 路径 | 说明 |
|------|------|
| `VrGlassLauncher.exe` / `1/` | C# 图形启动器（三模式切换 + 双手柄 + 内置 CF20 蓝牙配对，源码在 `1/`）；`VrGlassLauncher.ModePanels.cs` 为三模式专属设置面板（投屏设置 / 6DoF 手柄姿态 + 自定义 SteamVR） |
| `pose.ini` | 6DoF 手柄姿态偏移模板（左右手旋转/平移），首次应用时自动备份渲染模型到 `pose_baseline\` |
| `cf20-controller/` | CF20-Controller 源码（协议/输出/BLE/原生驱动均改造支持双手柄） |
| `CF20-Controller-v0.1.2-windows-x64/` | 原版预编译程序包 |
| `driver/huaweicv1pro/` | 3DoF 头显驱动（NOLO huaweicv1pro，免装 NOLO） |
| `driver/huaweiVR/` | 6DoF 官方驱动（SLAM + 原生左右手柄，逆向自华为 PC VR 助手） |
| `desktop-mode/` | 投屏模块源码，CI 用 MinGW-w64 编译为 `HwVRDesktop.exe` |
| `README-双手柄整合说明.md` | 双手柄方案、三模式说明、构建步骤与验证情况 |
| `.github/workflows/build-driver.yml` | 自动编译并发布三模式整合包（启动器 + 驱动器 + 投屏）的 GitHub Actions 工作流 |

## 自动编译发布

在 Actions 页面运行 **「编译并发布 VrGlassLite 启动器 + 双手柄驱动」** 工作流（或推送 `v*` / `cf20-*` tag），它会：

1. 用 .NET Framework `csc` 编译 32 位启动器 `VrGlassLauncher.exe` / `VrGlassOneClick.exe`；
2. 用 Zig 0.15.2 交叉编译 `cf20-controller/driver/native/cf20_driver.cpp`（双手柄驱动）；
3. 用 MinGW-w64 编译 `desktop-mode/` 为 `HwVRDesktop.exe`（投屏程序）；
4. 打包 `driver/huaweicv1pro`、`driver/huaweiVR`、投屏程序与配置，打成 `VrGlassLite-<tag>.zip` 并发布 Release。

下载 Release 里的 zip 解压即可使用，无需另装 CF20-Controller。

另有两个独立工作流：
- **「压缩上传当前源代码」**（`.github/workflows/upload-source.yml`）：手动运行或推 `src-*` tag，把当前源码压缩成 `pchw-source-<tag>.zip`（排除 `.git` 与二进制产物），上传为 Actions Artifact（保留 90 天），并可附加到同名 Release；附带 `.sha256` 校验文件。
- **「Download & Package SteamVR」**：下载并分卷发布多架构 SteamVR 离线包。

## 手柄模式（3DoF）

- 单手柄：沿用原始右手（`CF20-VIVE-RIGHT`）。
- 双手柄：启动两个 CF20 实例，一只默认右手、一只带 `--hand left` 参数为左手；或在 C# 启动器勾选「双手柄」自动拉起。

详见 [README-双手柄整合说明.md](README-双手柄整合说明.md)。

## 已知构建说明

- 本仓库为 Windows 目标（WinForms / WinRT 蓝牙 / OpenVR / Direct3D），需在 Windows 上用 CI 或 `.NET Framework csc` 重新编译启动器。
- 仓库内提交的 `VrGlassLauncher.exe` 可能落后于源码；请以 Actions 产物或本地重新编译的 exe 为准。
