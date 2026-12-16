// CF20 总控：把 BLE 层 + 输出层 + 设置串起来，供启动器 UI 直接驱动。
// 双手柄：每只手一个 BLE 连接 + 一个 ViveHandOutput，共享一个 UDP socket 收发帧/ACK。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;

internal sealed class Cf20Controller
{
    internal delegate void LogHandler(string text);
    internal delegate void DevicesHandler(List<BleDeviceInfo> devices);
    internal delegate void LinkHandler(int hand, string state, string text);

    readonly LogHandler _log;
    readonly DevicesHandler _onDevices;
    readonly LinkHandler _onLink;

    readonly object _gate = new object();
    UdpClient _udp;
    Thread _rxThread;
    volatile bool _running;

    // 每只手一个 BLE + Vive 输出
#if CF20_WINRT
    readonly Cf20Ble[] _ble = new Cf20Ble[2];
#endif
    internal readonly ViveHandOutput[] _vive = new ViveHandOutput[2];
    XboxOutput _xbox;
    MouseOutput _mouse;
    Cf20Settings.Mode _mode = Cf20Settings.Mode.Vive;
    bool _viveOutputReady;

#if CF20_WINRT
    // 修复1：对齐上游 check_auto() 的"唤醒即连"后台守候。
    // AutoConnectAsync 是一次性流程（直连+8秒扫描），手柄当时没开就再也不连；
    // 上游则持续用 find_device_by_filter(已知地址, 30s) 守候广播，手柄一唤醒就自动连。
    // 这里用定时器周期性做短扫描（复用 FindCf20Async），发现已唤醒的已知手柄就连接。
    Timer _presenceTimer;
    int _presenceBusy;              // 0=空闲 1=正在守候扫描（防重入）
    bool _presenceActive;           // 停止控制器时关闭守候
    bool _lastDual = true;          // 记住最近一次单/双手柄选择，供守候分配手别
    const int PRESENCE_PERIOD_MS = 3000;
    const int PRESENCE_SCAN_MS = 4000;
    const int QUICK_OP_TIMEOUT_MS = 6000; // 自动连接单步 WinRT 调用上限：失败快、尽快轮到扫描兜底
#endif

    internal Cf20Controller(LogHandler log, DevicesHandler onDevices, LinkHandler onLink)
    {
        _log = log; _onDevices = onDevices; _onLink = onLink;
    }

    static void NoLink(int h, string s, string t) { }
    static void NoDevices(List<BleDeviceInfo> d) { }

    // 扫描设备（用右手槽的扫描器；扫描本身不区分手）
    internal void Scan()
    {
#if CF20_WINRT
        EnsureBle(Cf20Protocol.HAND_RIGHT);
        _ble[Cf20Protocol.HAND_RIGHT].Scan();
#else
        _log("蓝牙扫描需要 Windows 版本（当前为验证环境）。");
#endif
    }

    void EnsureBle(int hand)
    {
#if CF20_WINRT
        if (_ble[hand] == null)
        {
            int h = hand;
            _ble[h] = new Cf20Ble(h,
                delegate(List<BleDeviceInfo> list) { if (_onDevices != null) _onDevices(list); },
                delegate(string state, string text) { if (_onLink != null) _onLink(h, state, text); },
                delegate(byte[] packet) { OnPacket(h, packet); });
        }
#endif
    }

    // 自动连接已配对/已唤醒的手柄：先按历史地址直连，再扫描广播识别
    internal void AutoConnect(bool dual)
    {
#if CF20_WINRT
        _lastDual = dual;
        StartPresenceWatch();   // 修复1：一次性连接后仍持续守候手柄唤醒
        AutoConnectAsync(dual);
#else
        _log("自动连接需要 Windows 版本。");
#endif
    }

#if CF20_WINRT
    bool _autoConnecting;

    async void AutoConnectAsync(bool dual)
    {
        if (_autoConnecting) { _log("自动连接已在进行中…"); return; }
        _autoConnecting = true;
        try
        {
            var known = Cf20Settings.ReadKnown();
            var names = Cf20Settings.ReadNames();
            var hands = Cf20Settings.ReadHands();
            var seen = new HashSet<ulong>();
            bool[] used = new bool[2];
            int wanted = dual ? 2 : 1;
            int connected = 0;

            // 0) 已连接的手柄直接沿用，绝不重复连接。
            //    用户常先手动连好两只手柄、面板显示"已连接"，再点启动 3dof；
            //    启动流程会再次 AutoConnect。若这里不跳过，下面 ConnectAsync 开头的
            //    Disconnect(false) 会把已连的手先踢掉再重连——重连期间/失败后就停在
            //    "未连接"，表现为"点启动后手柄很快掉线"。已连的手只需占槽+计入，不再重连。
            for (int h = 0; h < 2; h++)
            {
                // 只有 BLE 链路真正连着（IsConnected）、或看门狗正在重连（IsBusy）才算"已接管"。
                // 绝不能用 HasLastDev：手柄休眠/掉线后 IsConnected=false，但 HasLastDev 仍为 true
                // （只有手动 Disconnect(true) 才清），若据此"沿用跳过"，历史直连和扫描阶段也会因
                // seen 命中而跳过这只手 -> 点「连接已配对」永远无法重连休眠手柄，表现为
                // "只能点一次，再点连不上"。休眠且无人接管的手必须进入下面的直连/扫描流程重连。
                if (_ble[h] != null && (_ble[h].IsConnected || _ble[h].IsBusy))
                {
                    used[h] = true;
                    connected++;
                    ulong addr = _ble[h].LastAddress;
                    if (addr != 0) { seen.Add(addr); seen.Add(SwapNumber(addr)); }
                    _log("自动连接：第 " + (h == Cf20Protocol.HAND_LEFT ? "左" : "右") + " 手已连接，沿用不重连。");
                }
            }

            // 1) 先短扫描广播：这是最可靠、最快的方式（上游 check_auto 也是只靠扫描 + 过滤已知地址）。
            //    手柄唤醒后会广播自己的地址，发现即连；休眠/未开的手柄不会让这里卡住（最多 5 秒）。
            //    旧实现先逐个「按历史地址直连」，休眠手柄会让每次 WinRT 调用挂到 12 秒超时，
            //    两只手叠加可卡住几十秒，期间界面停在未连接，也就表现为「无法自动连接」。
            if (connected < wanted)
            {
                _log(connected == 0 ? "自动连接：扫描已配对/唤醒中的 CF20 手柄…" : "自动连接：继续扫描另一只 CF20 手柄…");
                var excl = new List<ulong>(seen);
                var found = await Cf20Ble.FindCf20Async(wanted - connected, 5000, KnownNumbers(known), excl.ToArray());
                foreach (var dev in found)
                {
                    if (connected >= wanted) break;
                    if (seen.Contains(dev.BluetoothAddress) || seen.Contains(SwapNumber(dev.BluetoothAddress))) continue;
                    int hand = PickHand(dev.Address, hands, used, dual);
                    if (hand < 0) continue;
                    EnsureBle(hand);
                    if (await _ble[hand].ConnectAsync(dev, QUICK_OP_TIMEOUT_MS))
                    {
                        used[hand] = true; connected++;
                        seen.Add(dev.BluetoothAddress); seen.Add(SwapNumber(dev.BluetoothAddress));
                        SaveHandAssignment(dev.Address, hand);
                        Cf20Settings.SaveName(dev.Address, dev.Name);
                        hands = Cf20Settings.ReadHands();
                        _log("自动连接：已连接" + HandLabel(hand) + "手柄（" + dev.Name + "）。");
                    }
                }
            }

            // 2) 对扫描不到的历史地址再尝试直连（覆盖「系统已连着、设备不再广播」的情况）。
            //    每一步 WinRT 调用用较短超时，失败快速落回后台守候，不长时间卡住流程。
            foreach (var addr in known)
            {
                if (connected >= wanted) break;
                ulong num;
                if (!TryParseAddress(addr, out num)) continue;
                if (seen.Contains(num) || seen.Contains(SwapNumber(num))) continue;
                int hand = PickHand(addr, hands, used, dual);
                if (hand < 0) continue;
                EnsureBle(hand);
                var dev = new BleDeviceInfo {
                    Address = addr, BluetoothAddress = num, Name = NameForAddress(addr, names), Recognized = true
                };
                // ConnectAsync 会把 dev.Address 改写成系统返回的真实地址（并纠正旧版反序地址）
                if (await _ble[hand].ConnectAsync(dev, QUICK_OP_TIMEOUT_MS))
                {
                    used[hand] = true; connected++;
                    seen.Add(dev.BluetoothAddress); seen.Add(SwapNumber(dev.BluetoothAddress));
                    SaveHandAssignment(dev.Address, hand);
                    Cf20Settings.SaveName(dev.Address, dev.Name);
                    hands = Cf20Settings.ReadHands();
                    _log("自动连接：已直连" + HandLabel(hand) + "手柄（" + dev.Name + "）。");
                }
            }

            // 手柄数量按"实际连接成功"自动识别，不由勾选框预先写死：
            // 连上 2 只 -> 双手柄；只连上 1 只 -> 单手柄（再唤醒另一只即可在运行中升级）。
            if (connected == 0)
                _log("没有找到可用的 CF20 手柄：按一下手柄任意键唤醒，后台会持续守候并自动连接；或点「扫描手柄」重新配对。");
            else if (connected >= 2)
                _log("自动识别：已连接 2 只手柄 → 双手柄模式（左手 + 右手）。");
            else
                _log("自动识别：已连接 1 只手柄 → 单手柄模式；唤醒另一只手柄后将自动升级为双手柄。");
        }
        catch (Exception e) { _log("自动连接失败：" + e.Message); }
        finally { _autoConnecting = false; }
    }

    // ==== 修复1：唤醒即连的后台守候（对齐上游 ble.py::check_auto）====
    // 一次性 AutoConnectAsync 结束后手柄若未开，后续唤醒需能自动连接。
    // 定时器每 3 秒检查：对未连接、未手动断开的手槽做一个 4 秒短扫描，
    // 发现广播中的已知 CF20 就分配手别并连接。BLE 看门狗的直连重连与本守候共用
    // Cf20Ble 内部的连接闸门，互不重叠，任一方先连上都算成功。
    void StartPresenceWatch()
    {
        if (!Cf20Settings.ReadAutoConnect()) return; // 总开关关闭则全局不守候
        if (!_presenceActive)
        {
            _presenceActive = true;
            _presenceTimer = new Timer(delegate { PresenceTick(); }, null, PRESENCE_PERIOD_MS, PRESENCE_PERIOD_MS);
        }
    }

    void StopPresenceWatch()
    {
        _presenceActive = false;
        try { if (_presenceTimer != null) { _presenceTimer.Dispose(); _presenceTimer = null; } } catch { }
    }

    static string HandLabel(int hand) { return hand == Cf20Protocol.HAND_LEFT ? "左手" : "右手"; }

    async void PresenceTick()
    {
        if (!_presenceActive || !Cf20Settings.ReadAutoConnect()) return;
        if (_autoConnecting) return; // 一次性连接流程进行中，避免并发抢同一设备
        if (Interlocked.Exchange(ref _presenceBusy, 1) != 0) return;
        try
        {
            var known = Cf20Settings.ReadKnown();
            if (known.Count == 0) return; // 无任何历史地址：需用户先手动配对一次（与上游一致）

            var hands = Cf20Settings.ReadHands();
            var names = Cf20Settings.ReadNames();
            bool[] used = new bool[2];
            var needHand = new List<int>();
            var excl = new List<ulong>();
            for (int h = 0; h < 2; h++)
            {
                // 已连接的手跳过，并把它占用的设备地址排除出扫描（防止同一设备被误分给另一只手）
                if (_ble[h] != null && _ble[h].IsConnected)
                {
                    used[h] = true;
                    if (_ble[h].LastAddress != 0)
                    {
                        excl.Add(_ble[h].LastAddress);
                        excl.Add(SwapNumber(_ble[h].LastAddress));
                    }
                    continue;
                }
                // 用户手动断开、或看门狗正在重连中 → 本守候不重复处理
                if (_ble[h] != null && (_ble[h].IsBusy || _ble[h].ManualDisconnect)) continue;
                needHand.Add(h);
            }
            if (needHand.Count == 0) return;

            // 短扫描广播，凑够缺口就提前返回；KnownNumbers 让"已记住但没广播名字"的手也能被发现
            int want = _lastDual ? needHand.Count : 1;
            var found = await Cf20Ble.FindCf20Async(want, PRESENCE_SCAN_MS, KnownNumbers(known), excl.ToArray());
            if (found.Count == 0) return;
            _log("守候扫描：发现 " + found.Count + " 个唤醒中的手柄，尝试自动连接…");
            foreach (var dev in found)
            {
                if (needHand.Count == 0) break;
                int hand = PickHand(dev.Address, hands, used, _lastDual);
                if (hand < 0 || !needHand.Contains(hand)) continue;
                EnsureBle(hand);
                dev.Name = NameForAddress(dev.Address, names);
                if (await _ble[hand].ConnectAsync(dev, QUICK_OP_TIMEOUT_MS))
                {
                    used[hand] = true;
                    needHand.Remove(hand);
                    SaveHandAssignment(dev.Address, hand);
                    Cf20Settings.SaveName(dev.Address, dev.Name);
                    _log("唤醒即连：已自动连接" + HandLabel(hand) + "手柄。");
                    _onLink(hand, "connected", "手柄已唤醒并自动连接");
                }
            }
        }
        catch (Exception e) { _log("守候扫描异常：" + e.Message); } // 守候是后台增强，异常只记日志，不影响主流程
        finally { Interlocked.Exchange(ref _presenceBusy, 0); }
    }
#endif

    // 自动重连开关被重新勾选时恢复守候（修复3 的控制器侧配合）。
    // 放在 CF20_WINRT 块外，保证非 WinRT 验证环境也能编译（方法体内再条件编译）。
    internal void ResumeAutoWatch()
    {
#if CF20_WINRT
        for (int h = 0; h < 2; h++) if (_ble[h] != null) _ble[h].ResumeAutoReconnect();
        if (Cf20Settings.ReadAutoConnect()) StartPresenceWatch();
#endif
    }

    // 单手柄模式固定占右手；双手柄模式优先用 hands.json 记住的手别，冲突时换到空闲手
    static int PickHand(string address, Dictionary<string, int> hands, bool[] used, bool dual)
    {
        if (!dual) return used[Cf20Protocol.HAND_RIGHT] ? -1 : Cf20Protocol.HAND_RIGHT;
        int mapped = MappedHand(hands, address);
        if (mapped >= 0 && !used[mapped]) return mapped;
        if (mapped >= 0)
        {
            int other = mapped == Cf20Protocol.HAND_RIGHT ? Cf20Protocol.HAND_LEFT : Cf20Protocol.HAND_RIGHT;
            return used[other] ? -1 : other;
        }
        if (!used[Cf20Protocol.HAND_RIGHT]) return Cf20Protocol.HAND_RIGHT;
        return used[Cf20Protocol.HAND_LEFT] ? -1 : Cf20Protocol.HAND_LEFT;
    }

    static int MappedHand(Dictionary<string, int> hands, string address)
    {
        int hand;
        if (hands.TryGetValue(address, out hand)) return hand;
        // 旧版本用反序地址写过 hands.json，再按反序字符串匹配一次
        if (hands.TryGetValue(ReverseAddressString(address), out hand)) return hand;
        return -1;
    }

    static string NameForAddress(string address, Dictionary<string, string> names)
    {
        string name;
        if (names.TryGetValue(address, out name) && !string.IsNullOrEmpty(name)) return name;
        if (names.TryGetValue(ReverseAddressString(address), out name) && !string.IsNullOrEmpty(name)) return name;
        return "已配对 CF20";
    }

    static ulong[] KnownNumbers(List<string> known)
    {
        var result = new List<ulong>();
        foreach (var addr in known)
        {
            ulong num;
            if (TryParseAddress(addr, out num)) result.Add(num);
        }
        return result.ToArray();
    }

    static string ReverseAddressString(string address)
    {
        if (string.IsNullOrEmpty(address)) return "";
        var parts = address.Split(':');
        Array.Reverse(parts);
        return string.Join(":", parts);
    }

    static ulong SwapNumber(ulong v)
    {
        return ((v & 0xFFUL) << 40) | ((v & 0xFF00UL) << 24) | ((v & 0xFF0000UL) << 8) |
               ((v & 0xFF000000UL) >> 8) | ((v & 0xFF00000000UL) >> 24) | ((v & 0xFF0000000000UL) >> 40);
    }

    static bool TryParseAddress(string s, out ulong v)
    {
        v = 0;
        if (string.IsNullOrEmpty(s)) return false;
        var parts = s.Split(':');
        if (parts.Length != 6) return false;
        foreach (var part in parts)
        {
            uint b;
            if (!uint.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b) || b > 0xFF) return false;
            v = (v << 8) | b;
        }
        return true;
    }

    // 把某设备连到指定手，返回实际使用的手（0=右 1=左）。
    // 手动逐只连接时用户常忘记切换手别下拉框（默认右手），若两只都连到同一只手，
    // ConnectAsync 开头的 Disconnect(false) 会把前一只踢掉 → SteamVR 只剩一个图标。
    // 这里自动避让：目标手已占用就改用空闲手，保证两只手柄落到左右两个槽。
    internal int Connect(BleDeviceInfo dev, int hand)
    {
#if CF20_WINRT
        if (hand != 0 && hand != 1) hand = 0;
        if (HandConnected(hand))
        {
            int other = hand == Cf20Protocol.HAND_RIGHT ? Cf20Protocol.HAND_LEFT : Cf20Protocol.HAND_RIGHT;
            if (!HandConnected(other)) hand = other;
        }
        EnsureBle(hand);
        _ble[hand].Connect(dev);
#else
        _log("蓝牙连接需要 Windows 版本。");
#endif
        return hand;
    }

    internal void Disconnect(int hand)
    {
#if CF20_WINRT
        if (hand >= 0 && hand < 2 && _ble[hand] != null) _ble[hand].Disconnect();
#endif
        if (hand >= 0 && hand < 2 && _vive[hand] != null) _vive[hand].Recenter();
    }

    internal void DisconnectAll()
    {
        for (int h = 0; h < 2; h++) Disconnect(h);
    }

    internal void Recenter(int hand)
    {
        if (hand >= 0 && hand < 2 && _vive[hand] != null) _vive[hand].Recenter();
    }

    // 回正所有“已连接/已激活”的手。界面上的「回正」按钮用这个：
    // 旧实现按「映射到」下拉框（默认右手）只回正一只手，双手柄时左手永远不回正。
    internal void RecenterAll()
    {
        for (int h = 0; h < 2; h++)
        {
            if (_vive[h] != null && HandConnected(h)) _vive[h].Recenter();
        }
    }

    internal void SetMode(Cf20Settings.Mode mode)
    {
        if (mode == _mode) return;
        CloseOutputs();
        _mode = mode;
        _log("输出模式切换为：" + Cf20Settings.MODE_NAMES[(int)mode]);
    }

    internal Cf20Settings.Mode Mode { get { return _mode; } }

    // 该手是否有 BLE 手柄连接（用于输出层判断是否发 ACTIVE 帧）。
    // 非 WinRT 验证环境没有 _ble：为便于验证渲染，返回 true 保持两只手都激活。
    bool HandConnected(int hand)
    {
#if CF20_WINRT
        if (hand < 0 || hand >= 2 || _ble[hand] == null) return false;
        // 激活判据用「已成功连接并记住设备」(HasLastDev)，而不是易波动的 IsConnected。
        // WinRT 的 ConnectionStatus 在手柄休眠 / 看门狗重连握手期间会短暂(甚至持续)报
        // Disconnected，若仅凭 IsConnected，明明配对好的两只手柄里那只状态稍有波动的
        // 就会被误判为“不存在”→ 停止发 ACTIVE → SteamVR 里对应控制器图标不亮/消失
        // （典型现象：连了两只却只有右手图标亮）。
        // HasLastDev 在连接成功时置位、仅用户手动断开(Disconnect(true))时清除，稳定表达
        // “这只手柄在本会话是存在的”；休眠时看门狗保持它并自动重连，图标得以保留。
        // 自动识别仍成立：从未连过的手 HasLastDev=false → 不激活（连几只显示几只）。
        return _ble[hand].HasLastDev || _ble[hand].IsConnected;
#else
        return true;
#endif
    }

    void EnsureViveOutput()
    {
        if (_viveOutputReady) return;
        try
        {
            if (_udp == null)
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                _udp.Client.ReceiveTimeout = 150;
            }
            for (int h = 0; h < 2; h++)
            {
                int hand = h;
                // 只有对应 BLE 手柄真正连接时该手才发 ACTIVE 帧；未连接的手不激活，
                // 驱动端因此只注册实际存在的手柄（连1只=单手柄，连2只=双手柄，自动识别）。
                _vive[h] = new ViveHandOutput(_udp, delegate(string s) { _log(s); },
                    Cf20Settings.DefaultProfile(Cf20Settings.Mode.Vive), hand,
                    delegate { return HandConnected(hand); });
            }
            _viveOutputReady = true;
            StartRx();
        }
        catch (Exception e) { _log("Vive 输出初始化失败：" + e.Message); }
    }

    void StartRx()
    {
        if (_rxThread != null) return;
        _running = true;
        _rxThread = new Thread(delegate()
        {
            var lastTick = DateTime.UtcNow;
            while (_running)
            {
                try
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] packet = _udp.Receive(ref from);
                    if (from.Address.Equals(IPAddress.Loopback) && from.Port == Cf20Protocol.VIVE_HOST.Port)
                    {
                        foreach (var v in _vive) if (v != null) v.FeedAck(packet, DateTime.UtcNow);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }

                var now = DateTime.UtcNow;
                if ((now - lastTick).TotalMilliseconds >= 90)
                {
                    lastTick = now;
                    // 每只手独立加保护：任一手的 Tick 异常都不能中断循环、更不能杀死 Rx 线程，
                    // 否则另一只手从此不再被 Tick（表现为"只有一只手亮/发帧"）。
                    for (int h = 0; h < 2; h++)
                    {
                        try { if (_vive[h] != null) _vive[h].Tick(now); }
                        catch (Exception e) { _log("Vive Tick 异常(手" + h + ")：" + e.Message); }
                    }
                }
            }
        });
        _rxThread.IsBackground = true;
        _rxThread.Start();
    }

    void OnPacket(int hand, byte[] packet)
    {
        Cf20Protocol.Report r;
        if (!Cf20Protocol.TryDecode(packet, out r)) return;
        r.hand = hand;
        // 记住手别映射
        try
        {
#if CF20_WINRT
            var ble = _ble[hand];
#endif
        }
        catch { }

        switch (_mode)
        {
            case Cf20Settings.Mode.Vive:
                EnsureViveOutput();
                if (_vive[hand] != null) _vive[hand].Report(r, DateTime.UtcNow);
                break;
            case Cf20Settings.Mode.Xbox:
                try
                {
                    if (_xbox == null) _xbox = new XboxOutput(Cf20Settings.DefaultProfile(Cf20Settings.Mode.Xbox), delegate(string s) { _log(s); });
                    _xbox.Report(r);
                }
                catch (Exception e) { _log("Xbox 输出：" + e.Message); }
                break;
            default:
                try
                {
                    if (_mouse == null) _mouse = new MouseOutput(_mode, Cf20Settings.DefaultProfile(_mode), delegate(string s) { _log(s); });
                    _mouse.Report(r);
                }
                catch (Exception e) { _log("鼠标输出：" + e.Message); }
                break;
        }
    }

    void CloseOutputs()
    {
        _running = false;
        if (_rxThread != null) { try { _rxThread.Join(300); } catch { } _rxThread = null; }
        foreach (var v in _vive) if (v != null) { /* ViveHandOutput 无独立资源 */ }
        if (_xbox != null) { _xbox.Close(); _xbox = null; }
        if (_mouse != null) { _mouse.Close(); _mouse = null; }
        if (_udp != null) { try { _udp.Close(); } catch { } _udp = null; }
        _vive[0] = _vive[1] = null;
        _viveOutputReady = false;
    }

    internal void Stop()
    {
#if CF20_WINRT
        StopPresenceWatch(); // 修复1：停止"唤醒即连"守候
#endif
        DisconnectAll();
        CloseOutputs();
    }

    internal void SaveHandAssignment(string address, int hand)
    {
        if (string.IsNullOrEmpty(address)) return;
        var hands = Cf20Settings.ReadHands();
        string canonical = address.ToUpperInvariant();
        ulong num;
        bool hasNum = TryParseAddress(canonical, out num);
        // 旧版用反序地址保存过同一条记录，写入前先清掉，避免同一只手柄出现两条手别映射
        foreach (var key in new List<string>(hands.Keys))
        {
            ulong old;
            if (hasNum && TryParseAddress(key, out old) && (old == num || SwapNumber(old) == num))
                hands.Remove(key);
        }
        hands[canonical] = hand;
        Cf20Settings.SaveHands(hands);
    }
}
