// CF20 总控：把 BLE 层 + 输出层 + 设置串起来，供启动器 UI 直接驱动。
// 双手柄：每只手一个 BLE 连接 + 一个 ViveHandOutput，共享一个 UDP socket 收发帧/ACK。
using System;
using System.Collections.Generic;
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

    // 自动连接已配对的手柄：从 controllers.json + hands.json 读出记忆地址与手别映射
    internal void AutoConnect(bool dual)
    {
#if CF20_WINRT
        var known = Cf20Settings.ReadKnown();
        var hands = Cf20Settings.ReadHands();
        int connected = 0;
        // 已占用的手别，避免两只未记忆手柄都落到 HAND_RIGHT 互相覆盖（只剩一只生效）。
        bool rightUsed = false, leftUsed = false;
        var assignChanged = false;
        foreach (var addr in known)
        {
            int hand;
            if (hands.ContainsKey(addr))
            {
                hand = hands[addr];
                // 若记忆的手别已被前一只占用，自动改分到空闲手（容错：重复记忆同一手）。
                bool used = hand == Cf20Protocol.HAND_RIGHT ? rightUsed : leftUsed;
                if (used && dual)
                {
                    hand = hand == Cf20Protocol.HAND_RIGHT ? Cf20Protocol.HAND_LEFT : Cf20Protocol.HAND_RIGHT;
                    hands[addr] = hand; assignChanged = true;
                }
            }
            else
            {
                // 未记忆手别：右手空闲先给右手，否则给左手（保证两只手柄分到不同手）。
                hand = !rightUsed ? Cf20Protocol.HAND_RIGHT : Cf20Protocol.HAND_LEFT;
                hands[addr] = hand; assignChanged = true;
            }
            if (!dual && hand != Cf20Protocol.HAND_RIGHT) continue;
            EnsureBle(hand);
            var dev = new BleDeviceInfo { Address = addr, BluetoothAddress = ParseAddress(addr), Name = "已配对 CF20", Recognized = true };
            _ble[hand].Connect(dev);
            if (hand == Cf20Protocol.HAND_RIGHT) rightUsed = true; else leftUsed = true;
            connected++;
            if (!dual && connected >= 1) break;
            if (dual && connected >= 2) break;
        }
        // 把自动补齐的手别映射写回，供下次直接使用。
        if (assignChanged) Cf20Settings.SaveHands(hands);
        if (connected == 0)
            _log("没有已配对的手柄，请先点「扫描手柄」配对。");
        else
            _log("正在自动连接 " + connected + " 只已配对手柄…（唤醒手柄后会自动连上）");
#else
        _log("自动连接需要 Windows 版本。");
#endif
    }

    static ulong ParseAddress(string s)
    {
        ulong v = 0;
        foreach (var part in s.Split(':')) v = (v << 8) | Convert.ToUInt32(part, 16);
        return v;
    }

    // 把某设备连到指定手
    internal void Connect(BleDeviceInfo dev, int hand)
    {
#if CF20_WINRT
        if (hand != 0 && hand != 1) hand = 0;
        EnsureBle(hand);
        _ble[hand].Connect(dev);
#else
        _log("蓝牙连接需要 Windows 版本。");
#endif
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

    internal void SetMode(Cf20Settings.Mode mode)
    {
        if (mode == _mode) return;
        CloseOutputs();
        _mode = mode;
        _log("输出模式切换为：" + Cf20Settings.MODE_NAMES[(int)mode]);
    }

    internal Cf20Settings.Mode Mode { get { return _mode; } }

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
                _vive[h] = new ViveHandOutput(_udp, delegate(string s) { _log(s); }, Cf20Settings.DefaultProfile(Cf20Settings.Mode.Vive), h);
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
                    foreach (var v in _vive) if (v != null) v.Tick(now);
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
        DisconnectAll();
        CloseOutputs();
    }

    internal void SaveHandAssignment(string address, int hand)
    {
        var hands = Cf20Settings.ReadHands();
        hands[address.ToUpperInvariant()] = hand;
        Cf20Settings.SaveHands(hands);
    }
}
