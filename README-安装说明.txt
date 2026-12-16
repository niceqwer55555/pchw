VrGlassLite 启动器（3DoF / 6DoF / 投屏 三模块，可随时切换）
Tag: v3.4.15
编译工具链: .NET Framework csc (启动器, x86) / Zig 0.15.2 (驱动, x64 msvc) / MinGW-w64 (投屏, x64)

── 三个运行模块（启动器顶部「运行模式」切换，SteamVR 加载项随模式自动切换）──
[3DoF] NOLO huaweicv1pro 头显 + CF20 内置蓝牙手柄；加载=huaweicv1pro+cf20vive
[6DoF] 华为官方 huaweiVR 驱动（SLAM 空间定位 + 原生左右手柄）；加载=huaweiVR
[投屏] HwVRDesktop 桌面镜像直出眼镜屏，不启动 SteamVR；加载=全部禁用

── 包内文件 ──
VrGlassLauncher.exe        主图形启动器（内置 C# 蓝牙配对 + 三模式切换）
VrGlassOneClick.exe        命令行一键启动器
VrGlassLauncher.config.json 启动器配置（新增 Mode 字段记住上次模式）
trackConfig.json           手柄轨道配置
driver\cf20vive\          CF20 双手柄 OpenVR 驱动（bin\win64\driver_cf20vive.dll + manifest，hand=0 右手 / hand=1 左手）
driver\huaweicv1pro\      3DoF 头显驱动（免装 NOLO，自动登记）
driver\huaweiVR\          6DoF 官方驱动（SLAM + 原生左右手柄，自动登记）
steamVRDriver\huaweiVR\   6DoF 官方驱动的固定资源布局（注册表 Path 指向包根，驱动按此路径找 VR6DOF.dll/地图）
HwVRDesktop.exe           投屏程序-自研（桌面镜像直出，随包编译）
pcCastScreen\             投屏程序-官方（华为原生 PCCastScreen + VR Glass 驱动安装器 + resources UI 资源）
config\                   官方投屏参数配置（setting.xml/ParamState.xml 等，PCCastScreen 必需）
HwPCVRAssistant.exe       6DoF 头部追踪助手（包根即官方助手安装根，启动器自动识别并拉起）
firstUse\ / resources\    6DoF 助手首次使用引导与 UI 资源（助手启动必需）
desktop_mode.ini          投屏配置（默认开启头动跟随）
投屏模式-使用说明.md        投屏热键与配置说明
pose.ini                  6DoF 手柄姿态偏移模板（左右手旋转/平移）
ViGEmClient.dll            Xbox 模式所需的虚拟手柄客户端库
README-双手柄整合说明.md     完整使用与构建文档

── 模式专属设置窗口（切换模式时自动只显示该模式的设置区）──
[3DoF] CF20 手柄配对面板：扫描/选手别/连接/模拟模式/回正/双手柄
[6DoF] 手柄姿态微调（左右手旋转/平移，写 pose.ini + 基准重算渲染模型 JSON）
       + 6DoF 专用 SteamVR 目录（该模式隐藏通用目录，只在此处指定），为逆向 huaweiVR 驱动指定特定版本 SteamVR
[投屏] 投屏设置：投影屏幕多选管理、距离/大小/曲面/透明度/亮度、背景(含双目透视)、3D、跟随
       + 投屏引擎切换（自研 HwVRDesktop / 官方 PCCastScreen）+「初始化安装 VR Glass 驱动」按钮

── 使用方法 ──
0. 命令行一键启动（可选）：VrGlassOneClick.exe --mode 3dof|6dof|cast （--help 查看全部选项）
1. 把本包全部文件解压到任意目录（例如 VrGlassLite），无需另外安装 CF20-Controller。
1a. 顶部红色「VR Glass 驱动」横幅会提示驱动状态。驱动（虚拟显示 + IMU USB）是所有模式的
    地基，未装会导致无画面/无法定位；若提示未安装，点横幅「安装 VR Glass 驱动」（管理员权限）。
    这只是醒目提醒、不阻断启动，但强烈建议先装好再用。
2. 启动器顶部先选模式；模式切换会即时同步 SteamVR 加载项组合，无需手动改 vrsettings。
3. [3DoF] CF20 配对：按一下手柄唤醒 → 「扫描手柄」→ 选中 → 选映射手 → 「连接」；
   连过即记住，勾「连接时自动连接已配对手柄」可自动重连；双手柄各配一次。
   选好 SteamVR 目录（或留空自动探测），点「连接 VR Glass」。
4. [6DoF] 确保 6DoF 套件（双目摄像头）已连；手柄用华为自带的原生左右手柄（非 CF20）；
   选好 SteamVR 目录，点「启动 6DoF VR」。
5. [投屏] 无需 SteamVR / 手柄。默认自研 HwVRDesktop：点「启动投屏」即可把桌面画进眼镜；
   热键 Ctrl+Alt+Home 回中、方向键平移、+/- 缩放、Ctrl+Alt+N 换屏、Ctrl+Alt+Q 退出。
   官方投屏：面板「投屏引擎」选「官方 PCCastScreen」→ 先点「初始化安装 VR Glass 驱动」
   （管理员权限、装虚拟显示 + IMU USB 驱动）→ 再点「启动投屏」。
   命令行：--mode cast --cast-engine official 用官方投屏。
   两种投屏互斥：启动一个会自动结束另一个；切到 3DoF/6DoF 也会清理已启动的投屏 exe。
6. 显示选项可选「自适应」/ 强制 3200x1600@90 / 1920x1080@60，并可把眼镜屏移到主屏右侧。
7. 加载项随模式 + 启动器生命周期：进入模式启用对应驱动，退出启动器全部禁用。
8. 3DoF 游戏中准星漂移时按「回正」复位（两只手各自独立回正）。
