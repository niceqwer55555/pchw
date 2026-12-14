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

## 目录结构

| 路径 | 说明 |
|------|------|
| `VrGlassLauncher.exe` / `1/` | C# 图形启动器（三模式切换 + 双手柄 + 内置 CF20 蓝牙配对，源码在 `1/`） |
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

## 手柄模式（3DoF）

- 单手柄：沿用原始右手（`CF20-VIVE-RIGHT`）。
- 双手柄：启动两个 CF20 实例，一只默认右手、一只带 `--hand left` 参数为左手；或在 C# 启动器勾选「双手柄」自动拉起。

详见 [README-双手柄整合说明.md](README-双手柄整合说明.md)。

## 已知构建说明

- 本仓库为 Windows 目标（WinForms / WinRT 蓝牙 / OpenVR / Direct3D），需在 Windows 上用 CI 或 `.NET Framework csc` 重新编译启动器。
- 仓库内提交的 `VrGlassLauncher.exe` 可能落后于源码；请以 Actions 产物或本地重新编译的 exe 为准。
