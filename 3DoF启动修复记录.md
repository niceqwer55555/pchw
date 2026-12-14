# 3DoF 启动卡 21 秒 —— NVAPI 死循环逆向与修复记录

> 记录时间：2026-12-15 00:47
> 环境：Windows，AMD Custom GPU 0405X（无 NVIDIA 驱动），SteamVR 2.18.4，驱动 `driver/huaweicv1pro/bin/win64/driver_huaweicv1pro.dll`
> 结论：21.33 秒卡点来自驱动内部一条 **NVAPI 显示器枚举的无限重试循环**，已在二进制层打补丁修复并实测通过。

---

## 一、症状

3DoF 模式启动 SteamVR 时，`vrserver.txt` 出现：

```
huaweicv1pro: ===============CServerDriver Init=========
（卡 21 秒左右）
Driver 'huaweicv1pro' failed to load / load_drivers in huaweicv1pro after 21.33s
```

随后触发 SteamVR watchdog → 进入 safe mode → 驱动被拉黑 → 客户端报 `Hmd Not Found (108)`。

## 二、此前被排除的假设

排查过程中先后验证并**证伪**了以下方向，记录在此避免重复试错：

| 假设 | 结论 | 依据 |
| --- | --- | --- |
| 9944 视频流端口无人监听，驱动在等 Listener | 否 | `driver_huaweicv1pro.dll` 导入表**无 WS2_32**，无 `socket/connect/recv`，DLL 内不存在字符串 `9944`；视频流走共享内存而非 TCP 直连 |
| `lowVersionDriver` 开关可跳过初始化 | 否 | 该字段读入后存于对象 `+0x354`，全 DLL 仅三处引用，全部落在 IMU 使能与 pose 输出分支，与网络/超时无关；且线上值本来就是 `true` |
| 共享内存 / ZMQ 1314-1316 阻塞 | 否 | 共享内存缺失时会在 0.26 秒内抛 C++ 异常（`0x180008318`），不是 21 秒超时 |
| `nolo_vr` 驱动本身卡 `load_drivers` | 部分成立但非本因 | 剔除它会丢失视频流服务；保留它会叠加耗时，但 21.33 秒的整数倍特征指向 1.5 秒轮询 |

把 21.33 秒除以 1.5 得到约 14 次，这个整数倍特征是最终突破口。

## 三、定位过程

工具：`llvm-objdump` 反汇编 + 手写 PE 解析脚本（导入表 / 节表 / RVA→文件偏移 / 字符串交叉引用）。

### 1. `CServerDriver::Init`（RVA 0x8690 起）

打印 `===============CServerDriver Init=========` 后依次执行：

- `0x8060`：`CreateFileMappingA` / `MapViewOfFile` 映射 `ALVR_DRIVER_FILEMAPPING_0B124897-7730-4B84-AA32-088E9B92851F`，`WaitForSingleObject(mutex, INFINITE)` 后拷贝 0x1000 字节；
- `0x8695`：从共享内存 JSON 读取 `lowVersionDriver` → `this+0x354`；
- `0x8794`：`Hmd.dll!createHmdDriver`；
- `0x881e`–`0x884a`：**无限重试循环**。

### 2. 死循环反汇编

```asm
18000881e: mov  edi, -1              ; edi = 上次查询结果
180008823: mov  ebx, 0               ; ebx = 重试计数
180008826: test edi, edi
180008828: jne  0x18000882f          ; ← 失败直接重试，绕过次数上限
18000882a: cmp  ebx, 3
18000882d: jle  0x18000884c          ; 成功且 ≤3 次才退出
18000882f: call 0x1800012c0          ; NVAPI 查询 displayIds（懒加载 nvapi64.dll）
18000883b: mov  edi, eax
18000883d: inc  ebx
18000883f: mov  ecx, 0x5dc           ; Sleep(1500ms)
180008844: call Sleep
18000884a: jmp  0x180008826
```

失败分支的 `jne` 跳过了 `cmp ebx, 3` 的次数上限，因此**只要查询一直失败就永不退出**。

### 3. 为什么本机必然失败

`0x1800012c0` / `0x1200` / `0x1380` 三个显示查询函数都经懒加载器 `0x1800010e0` 取 `nvapi64.dll` 导出。本机是 AMD GPU，`C:\Windows\System32\nvapi64.dll` 不存在，懒加载返回空，查询恒失败 → 每 1.5 秒重试一次 → `21.33 ÷ 1.5 ≈ 14` 次后撞上 SteamVR watchdog 超时。

## 四、根因

**驱动把 NVAPI 当作必需依赖，且失败重试没有次数上限。** 在 NVIDIA 机器上首次查询即成功，永远不会进入该分支，所以原厂测试无法暴露此问题；AMD / 核显 / 无 NVIDIA 驱动的机器上必定卡到 watchdog 超时。

## 五、补丁

### 补丁点

文件偏移 `0x7C28`（RVA `0x8828`）：

```
原始：75 05   →  jne 0x18000882f   （失败重试）
修改：EB 22   →  jmp 0x18000884c   （直接跳出循环）
```

改写后即使 NVAPI 查询失败，也不再重试，Init 立即继续往下走。

### 定位方式

用特征码 `75 05 83 FB 03 7E 1D` 定位，而不是硬编码偏移：

- 驱动升级后特征码不匹配 → 安全跳过，不会把文件改坏；
- 首次修改时自动备份为 `driver_huaweicv1pro.dll.vrglass.bak`；
- 重复执行幂等（已打过补丁的文件匹配不到原始特征码）。

### 代码落点

- `1/VrGlassLauncher.cs` → `EnsureDriverPatched()`，在 `[4/6] SteamVR 外部驱动登记` 之前调用；
- `1/VrGlassOneClick.cs` → `EnsureDriverPatched()`，3DoF 模式驱动登记之前调用。

## 六、实测验证（2026-12-15 00:44）

`vrserver.txt` 关键时间线：

```
00:44:29.505  huaweicv1pro: ===============CServerDriver Init=========
00:44:31.037  Driver 'huaweicv1pro' started activation        ← 1.53 秒（原 21.33 秒 abort）
00:44:31.061  Active HMD set to huaweicv1pro.disco
```

其他观测点：

- `vrmonitor: Transition from 'SteamVRSystemState_Connecting' to 'SteamVRSystemState_Ready'`
- `vrcompositor: Startup Complete (1.94s)`
- 无 watchdog、无 `blocked_by_safe_mode`、无 `Hmd Not Found (108)`、无 `Failed to query for displayIds`
- `vrserver` / `vrmonitor` / `vrcompositor` / `vrdashboard` 全部 Responding

## 七、回归方法

1. 还原原始 DLL：把 `.vrglass.bak` 覆盖回 `driver_huaweicv1pro.dll`；
2. 启动器跑 3DoF，`vrserver.txt` 应重新出现 ~21 秒 abort；
3. 让启动器（或手工）重新打补丁，再跑一次应回到 ~1.5 秒激活。

若要在无 NVIDIA 机器上验证补丁是否生效，只需看 `Init` 到 `started activation` 的时间差：**< 3 秒即成功，> 20 秒说明补丁未应用。**

## 八、附带结论

- 「剔除 `nolo_vr` 导致 9944 无监听」不再是阻塞点：`huaweicv1pro` 不连 9944，视频流走共享内存。
- `lowVersionDriver:true` 是现状且无效，不要再当作开关尝试。
- 驱动 Init 依赖 `ALVR_DRIVER_FILEMAPPING_*` 共享内存存在；缺失时会快速抛 C++ 异常（`0x180008318`），这也是判断共享内存是否就位的可靠信号。

## 九、启动器端实测（v3.2.2 CLI，2026-12-15 00:53）

命令：`VrGlassOneClick.exe --mode 3dof`（先把驱动还原成未打补丁版本，验证自动补丁）

启动器输出关键行：

```
[4] SteamVR 外部驱动（3DoF）
    驱动补丁：已修补 NVAPI 无限重试 @0x7C28（21s→1.5s）。     ← 自动打补丁生效
[6] NOLO_HOME（追踪 + IMU 使能）
    NOLO_HOME 启动后已恢复本模式驱动登记（移除 NOLO 官方驱动 1 条保留）
    已伪造 NOLO 共享内存（4 字节长度 + NOLO 原版 JSON，驱动 Init 必需）
```

`vrserver.txt` 时间线：

```
00:53:52.081  huaweicv1pro: ===============CServerDriver Init=========
00:53:53.626  huaweicv1pro: ===============Activate ...（1.55 秒）
00:53:53.627  Active HMD set to huaweicv1pro.disco
00:53:58.314  vrmonitor: Transition from 'Connecting' to 'Ready'
```

结论：自动补丁、驱动登记恢复、共享内存伪造三条链路都通了，21 秒卡点不再出现。

### NOLO_HOME 已非必需（v3.2.3 实测）

之前「脱离 NOLO_HOME 不可行」的结论来自早期阶段（当时还没伪造共享内存）。
现在用 `VrGlassOneClick.exe --mode 3dof --no-nolo` 实测：

- 启动器自行伪造 `ALVR_DRIVER_FILEMAPPING_*` 并接管 `external_drivers`；
- `01:11:07.322` `vrmonitor: Transition from 'Connecting' to 'Ready'`；
- vrserver / vrmonitor / vrcompositor / vrdashboard 全部运行，全程没有 NOLO_HOME 进程。

因此默认策略已改为**不启动 NOLO_HOME**：

- CLI：默认等价 `--no-nolo`，需要时显式 `--with-nolo`；
- GUI：配置新增 `StartNolo`（默认 `false`），只有显式打开才拉起。

### 实测中发现的报告误判（已修）

CLI 的状态校验 `VerifySteamVr()` 只识别失败标志（`HmdNotFound` / safe mode / `HwSlamApi` 等），
没有识别成功标志，所以在驱动其实已经成功的情况下仍打印：

```
huaweicv1pro 已进入 Init 但 30 秒未完成：检查眼镜 USB-C 握手 / NOLO 共享内存服务
```

修正：把 `Active HMD set to huaweicv1pro` / `Active HMD set to huaweiVR` 作为成功标志，
命中即结束等待并输出「SteamVR 已生效」。这只是报告层问题，不影响实际启动。

## 十、共享内存保活是否需要单独集成

**不需要再加一层，它已经在两条启动路径里了**，但要理解各自的持有方式：

| 路径 | 谁在持有 | 生命周期 |
| --- | --- | --- |
| GUI `VrGlassLauncher.exe` | 进程内静态字段 `_noloMap` | 界面开着就一直持有；关闭时 `StopRelatedServices()` 停 SteamVR 后一并 `ReleaseNoloSharedMemory()` |
| CLI `VrGlassOneClick.exe` | 派生隐藏子进程 `VrGlassOneClick-nolo-holder.exe --hold-nolo` | 主进程退出后继续持有 |
| 驱动自己 | `MapViewOfFile` 的视图 | Init 成功后驱动自己的视图也会挂住这段 section，所以映射不会因为持有者退出而立刻消失 |

因此「临时 python 保活」只是逆向阶段的验证手段，**不需要进产品**。

本次顺手修掉的两个实现缺陷：

1. **临时副本被旧持有者锁住**：`File.Copy(exe, holder)` 在上一轮 holder 还活着时抛异常，
   被 `catch {}` 吞掉后会用旧的 `%TEMP%` 副本启动。旧副本可能不支持 `--hold-nolo`，
   于是被当成一次完整 3DoF 启动（重复拉起整套环境）。现在先 `StopNoloHolder()` 再复制，
   复制失败则直接用正式 exe，不再启动未知版本的旧副本。
2. **持有者写死 180 秒**：SteamVR 慢启动时可能提前释放。现在改为先等 `vrserver` 出现（最多 120 秒），
   再跟随 `vrserver` 进程存活（最长 30 分钟），`vrserver` 退出即释放。

`VrGlassOneClick-nolo-holder` 已加入 GUI/CLI 的统一进程清理名单，切换模式时会一起收掉。

## 十一、遗留事项

1. 本机 `csc.exe` 被安全策略拦截，exe 只能由 GitHub Actions 构建；仓库内的 exe 以 Release 产物为准。
2. 已手工打过补丁的 `driver_huaweicv1pro.dll` 可直接使用；重新分发未打补丁的驱动时，依赖启动器运行时自动打补丁。
3. NVIDIA 机器上补丁为无害跳过（原逻辑首次即成功），不需要做条件判断。

## 十二、三模式六方向切换实测（v3.2.4-fix）

测试版本：CI 构建的 `v3.2.4-fix`（Release 产物解压覆盖仓库根 exe），2026-12-15 07:10–07:18。
每个方向都是「上一个模式保持运行 → 直接跑下一个模式 CLI」，验证旧进程清理、驱动登记切换、加载项同步。

| 方向 | 旧模式清理 | 驱动登记 / 加载项 | 结果 |
| --- | --- | --- | --- |
| 3DoF → 投屏（07:16:59） | vrserver / vrmonitor / vrcompositor / nolo-holder 全部退出 | 加载项全部禁用；外部驱动保留 | 1 秒完成，HwVRDesktop 启动 |
| 投屏 → 6DoF（07:17:18） | HwVRDesktop 退出 | huaweicv1pro → huaweiVR；启动 HwPCVRAssistant | 本机缺 6DoF 套件（VID_12D1&PID_3A09），报 108（预期） |
| 6DoF → 3DoF（07:17:45） | HwPCVRAssistant + vrserver 退出 | 清 huaweiVR，登记 huaweicv1pro；加载项切回 | `SteamVR 已生效`，`Active HMD set to huaweicv1pro.disco` |
| 3DoF → 6DoF（07:18:05） | 3DoF 进程 + holder 退出 | external_drivers = huaweiVR | 同缺套件，报 108（预期） |
| 6DoF → 投屏（07:18:20） | HwPCVRAssistant / vrserver / vrmonitor 退出 | 加载项全部禁用 | HwVRDesktop 启动 |
| 投屏 → 3DoF（07:18:26） | HwVRDesktop 退出 | external_drivers = huaweicv1pro | `SteamVR 已生效`，`Active HMD set to huaweicv1pro.disco` |

补充观察：

- 全程 **未启动 NOLO_HOME**（v3.2.4 默认 `--no-nolo`），共享内存由 `VrGlassOneClick-nolo-holder` 提供，3DoF 两次都正常 Ready。
- 6DoF 侧 `[0]` 阶段会把 `huaweiVR` 写入 safe mode 白名单（输出重复打印了一次，属日志文案小瑕疵，不影响功能）。
- 驱动在当前仓库状态是已打补丁版，CLI 输出「驱动补丁：NVAPI 无限重试已修补，跳过」。

结论：三模式之间的 6 个切换方向全部通过；旧模式进程（含投屏 HwVRDesktop、6DoF HwPCVRAssistant、3DoF holder）均被可靠清理，驱动登记与加载项随模式正确切换。

## 十三、玩家身高 170cm + GUI 点选切换验证（v3.2.5）

### 修复：身高设置从未生效
- 旧 `EnsureStandingHeight` 只写 `%LOCALAPPDATA%\openvr\config\chaperone_info.vrchap`，该目录在本机不存在；
  SteamVR 真正读取的是 `openvrpaths.vrpath` 的 config 登记目录（本机 `D:/Program Files\Steam\config\chaperone_info.vrchap`）。
- 改为遍历 config 数组找真实存在的 chaperone 再写 standing.translation = 0,+1.70,0。
- CLI `VrGlassOneClick.cs` 原本完全没有身高逻辑，3DoF 分支补上 `EnsureStandingHeight()`，与 GUI 一致。
- Valve 开发者文档的 steamvr.vrsettings 模板里没有身高键；"玩家身高/地板"确实存于 chaperone_info.vrchap 的 standing。

### GUI 界面点选验证（Win32 BM_CLICK 触发 RadioButton.CheckedChanged）
用 ctypes 枚举 VrGlassLauncher 主窗口子控件，对三个模式 RadioButton 发 BM_CLICK，
以配置文件 Mode 字段与 steamvr.vrsettings 的 enable 状态判定：

| 点选模式 | 配置 Mode | huaweicv1pro | cf20vive | huaweiVR |
| --- | --- | --- | --- | --- |
| 6DoF | 1 | 关 | 关 | 开 |
| 投屏 | 2 | 关 | 关 | 关 |
| 3DoF | 0 | 开 | 开 | 关 |

加载项随 GUI 模式切换全部正确。

点选回 3DoF 后点"连接 VR Glass"：chaperone standing 由 `[0,0,-1.5]` 变为 `[0,1.7,0]`。
GUI 内置 `--connect` 日志进一步确认：

```
模式加载项[3DoF]已符合（无需改动）
玩家身高已设为 170cm（standing 零点 0,+1.70,0）
错误数: 0
```

结论：3DoF 玩家身高 170cm 真正写入 SteamVR 配置；加载项随 GUI 点选三模式正确切换。

### GUI 六方向连续切换（v3.2.5，07:43）

用 `gui_switch_all.py`（ctypes BM_CLICK 点选 RadioButton）从 3DoF 出发走完全部六个方向，
每步等后台清理线程写完后核对 Mode 与加载项：

| # | 方向 | Mode | huaweicv1pro | cf20vive | huaweiVR | 结果 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 3DoF→投屏 | 2 | 关 | 关 | 关 | PASS |
| 2 | 投屏→6DoF | 1 | 关 | 关 | 开 | PASS |
| 3 | 6DoF→3DoF | 0 | 开 | 开 | 关 | PASS |
| 4 | 3DoF→6DoF | 1 | 关 | 关 | 开 | PASS |
| 5 | 6DoF→投屏 | 2 | 关 | 关 | 关 | PASS |
| 6 | 投屏→3DoF | 0 | 开 | 开 | 关 | PASS |

**6/6 方向通过**；全程 chaperone standing 保持 `[0,1.7,0]` 未被切换破坏。

补充：GUI 投屏模式下点"启动投屏"未拉起 HwVRDesktop 进程（exe 在 `desktop-mode\HwVRDesktop.exe` 存在），
属投屏启动路径的独立问题，与模式切换/加载项/身高逻辑无关；此前 CLI 投屏模式能正常启动 HwVRDesktop（第十二节）。
