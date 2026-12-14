# CF20 控制器 v0.1.2

Windows x64 程序。华为 CF20 通过电脑蓝牙直连，连接后可切换四种输出模式。同一时间使用一种输出。

[下载 Windows x64 便携版](https://github.com/AntennaBaobao/CF20-Controller/releases/latest) · [查看更新报告](CHANGELOG.md)

## 启动

1. 双击 `CF20-Controller.exe`，保留它旁边的 `_internal`、`driver` 和 `third_party` 文件夹。
2. 首次连接时，先退出其他使用 CF20 的工具。按手柄任意键唤醒，在程序内点「扫描」，选中手柄并点「连接」。个别固件广播名称为空，可勾选「显示其他 BLE 设备」并确认地址。
3. 看到「收到有效数据」后选择模式。下方会显示姿态、触摸和按键。可用「暂停输出」暂时停止操控。

## 自动连接

首次连接并收到有效数据后，程序会记住手柄。保持「自动连接」开启，下次只需唤醒手柄。意外断线后程序会重新等待，手动点击「断开」会暂停重连。要恢复，可重新勾选「自动连接」或重开程序。

设备记录和开关保存在 `%LOCALAPPDATA%\CF20Controller\controllers.json`。从旧版升级后如没有记录，请先手动连接一次。若手柄广播地址发生变化，请重新扫描并连接。

## 四种输出模式

| 模式 | 按键 | 使用条件 |
| --- | --- | --- |
| 模拟 Vive | 扳机点选，Home 打开 SteamVR 主面板，返回键打开应用菜单，触摸板坐标和按压映射到 Vive 触控板，音量＋回正，音量－握把 | 首次点「登记驱动」。已打开 SteamVR 时，点「修复并重启 SteamVR」。使用右手角色 |
| 模拟 Xbox 手柄 | 扳机 RT，按触摸板 A，滑触摸板右摇杆，返回 B，Home 为 View，音量键为方向上／下 | Windows 需安装 ViGEmBus。程序右下角打开官方发行页 |
| 飞鼠 | 转手柄移动光标，扳机左键，按触摸板右键，返回键后退，音量键滚动，Home 回正 | 蓝牙连接后即可使用 |
| 触摸板鼠标 | 滑动触摸板移动光标，扳机左键，按触摸板右键，返回键后退，音量键滚动，Home 将光标移到主屏中央 | 蓝牙连接后即可使用 |

### 设置

点主窗口的「设置」，选择要修改的模式。每个模式各自保存左右翻转、上下翻转、灵敏度和六个物理按键的映射。

- 模拟 Vive 和飞鼠调节体感方向。Xbox 和触摸板鼠标调节触摸板输出方向。
- 模拟 Vive 默认开启左右翻转。当前设定可在「设置」里随时改回。
- 点「应用并保存」立即生效。模式和设置切换均保留原蓝牙连接。主界面的「最近按下」保留最近的按键和映射，短按也能看到记录。
- 自定义按键和方向保存在 Windows 本地应用数据的 CF20Controller 目录，可用「恢复本模式默认」还原。

### Vive

驱动按 Vive Wand 提供 SteamVR 输入。握稳手柄并面向想设为正前方的方向，按音量＋或者点程序的「回正」。方向来自 CF20 的姿态。位置按头显右前下方的偏移估算，握住手柄平移时位置不会随真实手移动。适合用射线点菜单以及支持这种输入的应用。

建议先打开 CF20 控制器，保持「自动修复登记」勾选，再连接 NOLO HOME 或启动 SteamVR。首次打开新版时，已登记本目录的用户会自动启用修复。新安装时点「登记驱动」或勾选「自动修复登记」即可。关闭主窗口后，自动检查也随之结束。

- 「已登记」表示 SteamVR 的驱动列表里有本目录。「已加载」表示 SteamVR 服务已经监听手柄端口。「控制器姿态有效」表示已收到真实的姿态确认。
- 如果其他程序重写了驱动列表，控制器会等待写入完成，再补回当前目录的 cf20vive，保留其他驱动。它不会擅自重启 SteamVR。若本次启动已错过加载时机，点「修复并重启 SteamVR」。若尚未运行，可点「修复并启动 SteamVR」。
- 如果 SteamVR 在安全模式中停用了 cf20vive，先在「设置 → 启动/关闭 → 管理加载项」中核对。控制器不会自行解除禁用。
- 取消勾选「自动修复登记」会停止补登记，仍保留原登记。「移除登记」会先关闭自动修复并保存，再从列表中移除本目录。移动程序前请先移除登记，移动后再登记。
- 自动修复开关和程序路径单独保存在本地应用数据 CF20Controller 目录的 vive-repair.json，不改动按键、反转或灵敏度。

### Xbox

安装 [ViGEmBus 官方驱动](https://github.com/nefarius/ViGEmBus/releases/latest) 后重新选择 Xbox 模式。使用 SteamVR 的 Gamepad Support 时，长按 CF20 的 Home 呼出主面板，转头瞄准，用扳机点选。可在 Windows 的「设置 USB 游戏控制器」看到 `Xbox 360 Controller for Windows` 并检查按键。

## 源码和验证

- `src/cf20` 包含 BLE 通信、报文解析、四种模式和 Windows 输入。
- `driver/native` 包含原生 SteamVR 驱动源码。`driver/cf20vive` 是可登记的驱动目录。
- `python tests/test_driver_watch.py` 在独立配置中验证登记恢复、手动停用、并发写入、端口占用与重启保护。
- `python tests/test_modes.py` 检查报文解析、模式切换、暂停和 Xbox 映射。
- `python tests/test_settings.py` 检查配置保存、体感翻转、灵敏度、自定义按键和模式间的设置隔离。
- `python tests/check_vive_driver.py` 用本机回环和模拟 OpenVR 主机验证驱动 ABI、按键、姿态和断开。需在普通 Windows 会话运行，且该端口未被运行中的 CF20 Vive 驱动占用。

从源码运行需要 Windows x64 和 Python 3.11 以上。建议在虚拟环境安装 `requirements.txt`，再运行 `python src/main.py`。预编译包自带运行时。

重编译 Vive 驱动使用 Zig 0.15.2。把便携 Zig 路径传给 `tools/Build-Driver.ps1 -Zig <zig.exe 路径>`。修改主程序后可用 `tools/Build-App.ps1 -Python <虚拟环境 python.exe 路径>` 打包。先在虚拟环境安装 `requirements-build.txt`。

## 从 GitHub 源码构建

便携版用户可以直接下载 [Windows x64 分发包](https://github.com/AntennaBaobao/CF20-Controller/releases/latest)。下面的步骤供开发者使用。请准备 Python 3.11 以上的 Windows x64 版本和 Zig 0.15.2，并确保 `zig.exe` 在 PATH 中。

```powershell
git clone https://github.com/AntennaBaobao/CF20-Controller.git
Set-Location CF20-Controller
py -3 -m venv .venv
$python = Join-Path $PWD '.venv\Scripts\python.exe'
& $python -m pip install -r requirements.txt
& $python .\tools\fetch_deps.py openvr
& $python .\tools\fetch_deps.py vigem
.\tools\Build-Driver.ps1 -Zig (Get-Command zig.exe).Source -Python $python
& $python -m unittest discover -s tests -v
& $python .\src\main.py
```

如需构建 Windows 便携包，关闭程序并继续执行以下命令。输出目录为 `.build\app\dist\CF20-Controller`。

```powershell
& $python -m pip install -r requirements-build.txt
.\tools\Build-App.ps1 -Python $python
```

项目代码采用 [MIT 许可证](LICENSE)。第三方组件遵循各自的许可证。


## 第三方依赖

- Valve OpenVR 2.15.6 提供驱动接口定义，许可证在 `third_party/openvr`。
- Xbox 用户态库取自 vgamepad 0.1.0 发布包内的 ViGEmClient x64，相关许可位于 `third_party/vigem` 和 `third_party/runtime_licenses`。
- `third_party/runtime_licenses` 随附 Python、Bleak、PyWinRT 和打包运行时的许可。

## 参考项目

- **CF20 飞鼠。** 参考用 CF20 的姿态控制光标、手柄回正，以及用触摸板控制鼠标的交互方式。 [stardust324/hwvr-cf20-mouse](https://gitee.com/stardust324/hwvr-cf20-mouse)
- **Google Daydream 手柄模拟 Vive。** 参考把蓝牙 3DoF 手柄接入 OpenVR，并在 SteamVR 中呈现为 Vive Wand 的驱动设计。这个项目的手柄是 Google Daydream。CF20 Controller 使用自己的 CF20 蓝牙输入和输出映射。 [krnelpan1c/Daydream-Controller-SteamVR](https://github.com/krnelpan1c/Daydream-Controller-SteamVR)
