# pchw · CF20 双手柄 / HUAWEI VR Glass 整合包

本仓库整合了 HUAWEI VR Glass 启动器（VrGlassLite）与 [CF20-Controller](https://github.com/AntennaBaobao/CF20-Controller) 源码，并改造为**支持两只实体 CF20 各模拟一只手**（左手 + 右手）供自定义 SteamVR 使用。

## 目录结构

| 路径 | 说明 |
|------|------|
| `VrGlassLauncher.exe` / `1/` | C# 图形启动器（含双手柄开关改造，源码在 `1/`） |
| `cf20-controller/` | CF20-Controller 源码（协议/输出/BLE/原生驱动均已改造支持双手柄） |
| `CF20-Controller-v0.1.2-windows-x64/` | 原版预编译程序包 |
| `driver/huaweicv1pro/` | OpenVR 头显驱动 |
| `README-双手柄整合说明.md` | 双手柄方案、构建步骤与验证情况 |
| `.github/workflows/build-driver.yml` | **自动编译并发布双手柄驱动的 GitHub Actions 工作流** |

## 自动编译驱动

在 Actions 页面运行 **「编译并发布双手柄驱动」** 工作流（手动触发），它会：

1. 用 Zig 0.15.2 交叉编译 `cf20-controller/driver/native/cf20_driver.cpp`；
2. 打包成 `cf20vive-<时间戳>.zip`（含新驱动 DLL + manifest + 安装说明）；
3. 以 UTC 时间戳命名 tag（如 `cf20-driver-20261214-085000`）创建 Release 并上传。

下载 Release 里的 zip，按说明覆盖到 SteamVR 驱动目录即可获得左右两个控制器。

## 手柄模式

- 单手柄：沿用原始右手（`CF20-VIVE-RIGHT`）。
- 双手柄：启动两个 CF20 实例，一只默认右手、一只带 `--hand left` 参数为左手；或在 C# 启动器勾选「双手柄」自动拉起。

详见 [README-双手柄整合说明.md](README-双手柄整合说明.md)。
