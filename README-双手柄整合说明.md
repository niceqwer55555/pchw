# VrGlassLite + CF20 双手柄整合说明

本文档说明把 [`AntennaBaobao/CF20-Controller`](https://github.com/AntennaBaobao/CF20-Controller) 源码整合进 VrGlassLite 启动器，并扩展为「多只实体 CF20 各模拟一只手」的方案。

> **v3 起启动器提供三个可随时切换的运行模块（SteamVR 加载项随模式自动切换）**：
>
> | 模式 | 头显 / 追踪 | 手柄 | SteamVR 加载项 | 说明 |
> | --- | --- | --- | --- | --- |
> | **3DoF** | NOLO `huaweicv1pro` | CF20（内置蓝牙配对） | `driver_huaweicv1pro` + `driver_cf20vive` | HUAWEI VR Glass 作扩展显示器直出，头显 3DoF |
> | **6DoF** | 华为官方 `huaweiVR`（SLAM，头显双摄空间定位） | 华为原生左右手柄 | 仅 `driver_huaweiVR` | 逆向华为 PC VR 助手 v11 随包分发的官方驱动，CF20 不参与 |
> | **投屏** | `HwVRDesktop` 桌面镜像直出眼镜屏 | 无需手柄 | 全部禁用 | 不启动 SteamVR，桌面跟随头动（3DoF），参考 `fkun1754/HwVRGlassLite` |
>
> 在启动器顶部「运行模式」单选切换；切换即刻同步加载项组合，连接时按对应流程启动。
> 投屏模块源码在 `desktop-mode/`，6DoF 驱动在 `driver/huaweiVR/`，均由 CI 自动编译/打包。
> 6DoF 头部追踪助手 `HwPCVRAssistant.exe`（含 `firstUse/`、`resources/`）随包分发在发布包根目录，
> 包根即官方助手安装根布局（`config/`、`pcCastScreen/`、`steamVRDriver/` 同级），启动器会自动识别并拉起。

## 一、整合后的目录结构

```
VrGlassLite/
├── VrGlassLauncher.exe          # C# 图形启动器（主体入口，已改造支持双手柄开关）
├── VrGlassOneClick.exe          # 命令行一键启动器
├── VrGlassLauncher.config.json  # 配置（新增 Cf20Dual 字段）
├── 1/                            # C# 源码（VrGlassLauncher.cs 已改造）
├── driver/huaweicv1pro/          # NOLO 头显驱动（原样保留）
├── nolo_sharedmemory.json        # 头显共享内存配置（原样保留）
├── CF20-Controller-v0.1.2-windows-x64/   # 原版编译包（保留，供回退）
└── cf20-controller/              # ★ 合并进来的 CF20 源码（已改造支持双手柄）
    ├── src/cf20/                 # 蓝牙 / 协议 / 输出 / 设置 / 驱动登记
    ├── src/main.py               # 入口，新增 --hand right|left
    ├── driver/native/cf20_driver.cpp     # ★ 原生 SteamVR 驱动（改造为注册左右两个控制器）
    ├── driver/cf20vive/          # 可登记的驱动目录（含编译好的 dll）
    ├── tests/                    # 新增 test_hands.py
    └── tools/                    # Build-Driver.ps1 / Build-App.ps1
```

## 二、双手柄方案原理

原始 CF20-Controller 只能连接 **一只** CF20，在 SteamVR 里注册 **一个右手** Vive 控制器。要支持「两只实体 CF20 各模拟一只手」，改造了四层：

| 层次 | 改动 | 说明 |
| --- | --- | --- |
| 协议层 `protocol.py` | Frame/ACK 复用原 `reserved` 字节作为 `hand`（0=右/1=左） | 帧仍是 **48 字节**、ACK 仍是 **16 字节**，与旧单手柄驱动二进制兼容 |
| 输出层 `outputs.py` | 新增 `ViveRouter`，为每只手维护独立的 `ViveOutput`（独立 session/sequence/校准/ACK） | 左右手的姿态和按键互不干扰 |
| 蓝牙层 `ble.py` | `BluetoothWorker` 带 `hand` 标识；`hands.json` 保存「设备地址→手别」映射；report 打上手别戳 | 每个实例只自动连接属于自己的手柄 |
| 原生驱动 `cf20_driver.cpp` | 注册两个控制器（`CF20-VIVE-RIGHT` 右手 / `CF20-VIVE-LEFT` 左手），按帧的 `hand` 分发；左手位置做横向镜像 | SteamVR 里呈现左右两个 Vive Wand |

**运行模型**：启动 **两个** CF20 控制器进程，一个默认右手（无参数），一个左手（`--hand left`）。两者各自连接一只物理 CF20，都向 `127.0.0.1:47620` 发帧，原生驱动按 `hand` 字段把它们分发到左右两个 SteamVR 控制器。C# 启动器的「双手柄」勾选会自动这样启动两个实例。

## 三、使用方法（Windows x64）

### 3.1 单手柄（沿用原行为）
1. 在启动器里勾选「连接时自动启动 CF20 控制器」，**不要**勾「双手柄」。
2. 点「连接」，在 CF20 窗口里扫描并连接手柄，选择「模拟 Vive」。
3. SteamVR 里出现一个右手 Vive 控制器（序列号 `CF20-VIVE-RIGHT`）。

### 3.2 双手柄（两只 CF20）
1. 先确认已用新驱动替换旧驱动（见 3.3）。
2. 在启动器里勾选「连接时自动启动 CF20 控制器」和「双手柄（两只 CF20 分别映射左/右手）」。
3. 点「连接」或「立即启动」，会打开两个 CF20 控制器窗口：
   - 标题为「CF20 控制器 · 右手」的窗口 → 连接第一只 CF20；
   - 标题为「CF20 控制器 · 左手」的窗口 → 连接第二只 CF20。
4. 两个窗口都选「模拟 Vive」。SteamVR 里出现 `CF20-VIVE-RIGHT` 和 `CF20-VIVE-LEFT` 两个控制器。
5. 手柄与左右手的对应关系记录在 `%LOCALAPPDATA%\CF20Controller\hands.json`；如需对调，交换两只手柄的蓝牙地址映射即可。

> 也可手动运行：
> ```
> CF20-Controller.exe                  :: 右手实例
> CF20-Controller.exe --hand left      :: 左手实例
> ```

### 3.3 重建原生驱动（关键）

改造后的驱动源码在 `cf20-controller/driver/native/cf20_driver.cpp`，**必须重新编译并替换** `driver/cf20vive/bin/win64/driver_cf20vive.dll` 才能让双手柄生效。仓库里现存的 dll 是**旧版单手柄**驱动（右手仍可用，但不会注册左手）。

在 Windows 上准备 Python 3.11 + Zig 0.15.2，然后：

```powershell
cd cf20-controller
py -3 -m venv .venv
$python = Join-Path $PWD '.venv\Scripts\python.exe'
& $python -m pip install -r requirements.txt
& $python tools/fetch_deps.py openvr
.\tools\Build-Driver.ps1 -Zig (Get-Command zig.exe).Source -Python $python
```

编译产物会覆盖 `driver/cf20vive/bin/win64/driver_cf20vive.dll`。随后在 CF20 窗口点「登记驱动」（若已登记过旧驱动，先「移除登记」再重新登记），必要时「修复并重启 SteamVR」。

> 说明：本环境为 Linux 沙箱，无 Zig / Windows SDK，无法产出Windows DLL。已用 clang 18 对改造后的驱动做 `-fsyntax-only` 检查，**0 error**；实际编译需在 Windows 上按上述步骤完成。

### 3.4 重建 CF20 程序（可选）

如需让 `CF20-Controller.exe` 支持 `--hand` 参数（仓库里的现成 exe 是旧版，不认该参数），用 PyInstaller 重建：

```powershell
& $python -m pip install -r requirements-build.txt
.\tools\Build-App.ps1 -Python $python
```

打包产物在 `.build\app\dist\CF20-Controller`。

## 四、验证情况

| 项目 | 结果 |
| --- | --- |
| Python 单元测试（协议/输出/设置/自动连接/双手柄，共 39 项） | ✅ 全部通过 |
| 原生驱动 clang 语法检查 | ✅ 0 error |
| C# 启动器 Roslyn 语法检查 | ✅ 0 error |
| C# 启动器语义类型检查 | ✅ 改动部分无误（仅环境引用差异） |
| C# 启动器 wine 冒烟测试（`--check`/`--clean`） | ✅ 正常运行 |
| Windows 实机蓝牙 / SteamVR / 双手柄联机 | ⏳ 需在 Windows 上完成 |

## 五、兼容性

- 单手柄场景完全向后兼容：`hand=0`（右手）就是原来的行为，旧驱动、旧配置、旧测试均不受影响。
- 双手柄仅在同一台电脑同时连接两只 CF20 时才有意义；驱动会在收到左手帧时才注册左控制器。
- 帧格式未改变长度（48/16 字节），只是把原来必须为 0 的 `reserved` 低字节用作 `hand`，因此旧驱动收到 `hand=1` 的帧会忽略（不会误注册）。
