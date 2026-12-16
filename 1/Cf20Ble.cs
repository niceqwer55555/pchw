// CF20 BLE 层（Windows Runtime 蓝牙 LE）。仅 Windows CI 编译（需 CF20_WINRT 符号 + WinRT 引用）。
// 从 Python ble.py 移植：扫描 → 连接 → 订阅 NOTIFY 特征 → 20 字节包回投给协议层。
#if CF20_WINRT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

internal sealed class Cf20Ble
{
    internal delegate void DevicesHandler(List<BleDeviceInfo> devices);
    internal delegate void LinkHandler(string state, string text);
    internal delegate void PacketHandler(byte[] packet);

    readonly DevicesHandler _onDevices;
    readonly LinkHandler _onLink;
    readonly PacketHandler _onPacket;
    readonly int _hand;

    BluetoothLEAdvertisementWatcher _watcher;
    BluetoothLEDevice _device;
    GattCharacteristic _notify;
    TypedEventHandler<BluetoothLEDevice, object> _statusHandler;
    volatile bool _connected;
    int _connecting;                 // 0/1 连接闸门：看门狗/守候/手动连接不得并发操作同一个 BLE 实例

    // ==== 断线自动重连（对齐上游 v0.1.2）====
    // 手柄休眠/被系统断开后，连接对象可能“假活”（WinRT 不一定触发 ConnectionStatusChanged），
    // 所以既看断开事件、也看最后数据时间；超时后用记住的地址直连重连。
    // 图标能显示是 UDP keepalive 在撑，姿态靠这里的 BLE 数据，断了场景就没手柄模型。
    BleDeviceInfo _lastDev;          // 最近一次成功连接的设备（含真实蓝牙地址）
    DateTime _lastData = DateTime.MinValue;
    DateTime _connectedAt = DateTime.MinValue;
    Timer _watchdog;
    int _reconnecting;               // 0=空闲 1=正在重连（Interlocked 防重入）
    volatile bool _manualDisconnect; // 用户主动断开后不再自动重连
    volatile bool _validDataSeen;    // 本次连接是否收到过有效数据（对齐上游"仅有效数据才记住设备"）

    // 修复4：WinRT 调用超时保护。蓝牙适配器异常时 FromBluetoothAddressAsync /
    // GetGattServices 等可能永久挂起，导致看门狗/连接流程卡死。统一用 Task.WhenAny
    // 设上限，超时抛异常交给调用方 catch 并退避重试。
    // 自动连接/守候/重连用短超时（QUICK_TIMEOUT_MS）：手柄休眠时尽快失败、交给扫描兜底，
    // 不能让一次直连把整个自动连接卡住几十秒。
    const int OP_TIMEOUT_MS = 12000;
    internal const int QUICK_TIMEOUT_MS = 6000;
    static async Task<T> WithTimeout<T>(Task<T> task, string what, int timeoutMs)
    {
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false) != task)
            throw new TimeoutException(what + "超时（" + (timeoutMs / 1000.0).ToString("0.#") + "秒）");
        return await task.ConfigureAwait(false);
    }
    static async Task WithTimeout(Task task, string what, int timeoutMs)
    {
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false) != task)
            throw new TimeoutException(what + "超时（" + (timeoutMs / 1000.0).ToString("0.#") + "秒）");
        await task.ConfigureAwait(false);
    }

    internal Cf20Ble(int hand, DevicesHandler onDevices, LinkHandler onLink, PacketHandler onPacket)
    {
        _hand = hand; _onDevices = onDevices; _onLink = onLink; _onPacket = onPacket;
    }

    // 上游 v0.1.2：12 秒无数据视为休眠/掉线；每 3 秒巡检一次。
    const int DATA_TIMEOUT_MS = 12000;
    const int WATCHDOG_PERIOD_MS = 3000;

    void StartWatchdog()
    {
        if (_watchdog == null)
            _watchdog = new Timer(delegate { WatchdogTick(); }, null, WATCHDOG_PERIOD_MS, WATCHDOG_PERIOD_MS);
    }

    void StopWatchdog()
    {
        try { if (_watchdog != null) { _watchdog.Dispose(); _watchdog = null; } } catch { }
    }

    void WatchdogTick()
    {
        // 自动连接/断线重连总开关（对齐上游 controllers.json 的 enabled）。
        // 用户关闭后停止一切自动重连，但保留已建立的连接不受影响。
        if (!Cf20Settings.ReadAutoConnect()) return;
        if (_manualDisconnect || _lastDev == null) return;
        var now = DateTime.UtcNow;
        if (_connected)
        {
            // 已连接时只有一种情况需要重连：握手 12 秒内从未收到过有效数据（假连接/半开）。
            // 对齐上游：收到过有效数据后，即使手柄静置十余秒没有通知（IMU 暂停上报），
            // 也不主动拆掉健康连接——旧实现用「12 秒无数据」一律重连，静置的手柄会被
            // 反复 Disconnect→重连，重连期间/失败后就表现为「用一会儿就连不上」。
            if (_validDataSeen) return;
            if ((now - _connectedAt).TotalMilliseconds <= DATA_TIMEOUT_MS) return;
        }
        else if (_lastData != DateTime.MinValue && (now - _lastData).TotalMilliseconds < 3000)
        {
            // 数据仍在持续到达 → ConnectionStatus 误报断开，恢复标记，不拆连接
            _connected = true;
            return;
        }
        // 断开或握手超时：尝试重连（历史地址直连，不依赖广播）
        if (Interlocked.Exchange(ref _reconnecting, 1) != 0) return;
        ReconnectAsync(); // async void：内部自行 await，不用 .Wait() 避免线程池同步等待风险
    }

    // async void 由看门狗触发；_reconnecting 在结束时释放。
    async void ReconnectAsync()
    {
        try
        {
            if (_manualDisconnect || _lastDev == null) return;
            var now = DateTime.UtcNow;
            if (_connected && (_validDataSeen || (now - _connectedAt).TotalMilliseconds <= DATA_TIMEOUT_MS)) return;
            _onLink("connecting", "手柄断开/休眠，正在自动重连…");
            BleDeviceInfo dev = _lastDev; // 抓取快照，避免 await 期间被 UI 改动
            bool ok = await ConnectAsync(dev, QUICK_TIMEOUT_MS);
            // 成功才刷新时间窗；失败保持旧值，让看门狗下个周期/守候扫描继续尝试。
            if (ok) _lastData = DateTime.UtcNow;
        }
        catch { }
        finally { Interlocked.Exchange(ref _reconnecting, 0); }
    }

    // BluetoothLEDevice.BluetoothAddress 是 48 位地址按小端存放（高位补 0）。
    // 必须先反序再跳过两个补零字节，否则得到的是“FF:EE:DD:CC:BB:AA”这种反序地址，
    // 再由它反解回 ulong 就永远打不开设备（3DoF 自动连接失效的根因）。
    internal static string FormatAddress(ulong ble)
    {
        var b = BitConverter.GetBytes(ble);
        Array.Reverse(b);
        return string.Join(":", b.Skip(2).Select(x => x.ToString("X2")));
    }
    internal static ulong ParseAddress(string s)
    {
        ulong v = 0;
        foreach (var part in s.Split(':')) v = (v << 8) | Convert.ToUInt32(part, 16);
        return v;
    }
    // 旧版本按错误字节序保存过地址；反序一次即可兼容这些历史记录。
    internal static ulong SwapAddress(ulong v)
    {
        return ((v & 0xFFUL) << 40) | ((v & 0xFF00UL) << 24) | ((v & 0xFF0000UL) << 8) |
               ((v & 0xFF000000UL) >> 8) | ((v & 0xFF00000000UL) >> 24) | ((v & 0xFF0000000000UL) >> 40);
    }

    // 扫描 5 秒（与 Python 一致），回调设备列表
    internal void Scan()
    {
        try
        {
            StopScan(false);
            lock (_pending) _pending.Clear();
            int scanId = ++_scanId;
            _onLink("scanning", "正在扫描蓝牙，请按一下 CF20 的任意键唤醒…");
            _watcher = new BluetoothLEAdvertisementWatcher();
            _watcher.ScanningMode = BluetoothLEScanningMode.Active;
            // 定时器捕获本次扫描的序号，避免上一次扫描的定时器提前停掉新扫描
            _scanTimer = new Timer(delegate { if (scanId == _scanId) StopScan(true); }, null, 5000, Timeout.Infinite);
            _watcher.Received += (s, e) =>
            {
                string addr = FormatAddress(e.BluetoothAddress);
                string name = "";
                if (e.Advertisement != null && !string.IsNullOrEmpty(e.Advertisement.LocalName))
                    name = e.Advertisement.LocalName;
                var uuids = new List<string>();
                if (e.Advertisement != null)
                    foreach (var u in e.Advertisement.ServiceUuids) uuids.Add(u.ToString());
                bool rec = Cf20Protocol.IsCf20(name, uuids);
                // 设备信息通过下面的定时器统一汇总回调
                lock (_pending)
                {
                    _pending[addr] = new BleDeviceInfo {
                        Address = addr, BluetoothAddress = e.BluetoothAddress, Name = string.IsNullOrEmpty(name) ? "未命名 BLE 设备" : name,
                        Rssi = e.RawSignalStrengthInDBm, Recognized = rec
                    };
                }
            };
            _watcher.Start();
        }
        catch (Exception ex) { _onLink("idle", "扫描失败：" + ex.Message); }
    }

    readonly Dictionary<string, BleDeviceInfo> _pending = new Dictionary<string, BleDeviceInfo>(StringComparer.OrdinalIgnoreCase);
    Timer _scanTimer;
    int _scanId;

    void StopScan(bool publish)
    {
        _scanId++;
        try { if (_watcher != null) { _watcher.Stop(); _watcher = null; } } catch { }
        try { if (_scanTimer != null) { _scanTimer.Dispose(); _scanTimer = null; } } catch { }
        if (!publish) return;
        var list = new List<BleDeviceInfo>();
        lock (_pending) { list.AddRange(_pending.Values); }
        list.Sort((a, b) =>
        {
            int ra = a.Recognized ? 0 : 1, rb = b.Recognized ? 0 : 1;
            if (ra != rb) return ra.CompareTo(rb);
            return b.Rssi.CompareTo(a.Rssi);
        });
        // 记住扫描到的设备名，供「左右手绑定状态」显示具体手柄
        foreach (var d in list)
            if (d.Recognized && d.Name != "未命名 BLE 设备") Cf20Settings.SaveName(d.Address, d.Name);
        if (list.Count > 0) _onDevices(list);
        int matches = list.Count(d => d.Recognized);
        _onLink("idle", matches > 0
            ? ("找到 " + matches + " 个疑似 CF20，选中后点连接。")
            : "没匹配到 CF20 名称，唤醒手柄后重扫。");
    }

    // 连接设备并订阅 NOTIFY 特征
    internal async void Connect(BleDeviceInfo dev)
    {
        await ConnectAsync(dev);
    }

    // 关闭当前 GATT 连接对象（保留 _lastDev，供看门狗/守候继续重连）。
    // 关键：失败路径也必须调用，否则半开的 BluetoothLEDevice 句柄残留在系统里，
    // 下一次 FromBluetoothAddressAsync/GetGattServices 会一直失败 → 表现为“无法自动连接”。
    void CloseLink()
    {
        try { if (_notify != null) { _notify.ValueChanged -= OnValueChanged; _notify = null; } } catch { }
        try
        {
            if (_device != null)
            {
                if (_statusHandler != null) _device.ConnectionStatusChanged -= _statusHandler;
                _device.Dispose();
                _device = null;
            }
        }
        catch { }
        _statusHandler = null;
        _connected = false;
    }

    void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        // 只认当前连接对象的状态；旧设备对象（已被替换/释放）迟到的事件直接忽略。
        if (sender == null || !ReferenceEquals(sender, _device)) return;
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected)
        {
            _connected = true;
            return;
        }
        _connected = false;
        // 告诉用户状态；看门狗会在 ~3s 内用记住的地址重连，守候扫描继续等唤醒广播。
        if (!_manualDisconnect && _lastDev != null)
            _onLink("idle", "手柄已断开，正在准备自动重连…");
        else
            _onLink("idle", "手柄已断开");
    }

    // 返回是否连接成功，供自动连接流程按顺序分配左右手。
    // opTimeoutMs：单步 WinRT 调用超时（手动连接 12s；自动连接/重连 6s 快速失败）。
    // 同一实例同一时刻只允许一个连接流程（看门狗与守候可能同时触发），后到者直接返回 false。
    internal async Task<bool> ConnectAsync(BleDeviceInfo dev, int opTimeoutMs = OP_TIMEOUT_MS)
    {
        _onLink("connecting", "正在连接 CF20 并订阅输入数据…");
        if (Interlocked.Exchange(ref _connecting, 1) != 0) return false;
        try
        {
            CloseLink(); // 内部清理旧连接；不清除重连所需的设备信息
            if (dev == null) throw new Exception("设备信息为空。");
            BluetoothLEDevice device = null;
            if (dev.BluetoothAddress != 0)
            {
                try { device = await WithTimeout(BluetoothLEDevice.FromBluetoothAddressAsync(dev.BluetoothAddress).AsTask(), "打开设备", opTimeoutMs); }
                catch { device = null; }
            }
            // 兼容旧版保存的反序地址：按反序再试一次
            if (device == null && dev.BluetoothAddress != 0)
            {
                try { device = await WithTimeout(BluetoothLEDevice.FromBluetoothAddressAsync(SwapAddress(dev.BluetoothAddress)).AsTask(), "打开设备(反序)", opTimeoutMs); }
                catch { device = null; }
            }
            if (device == null) throw new Exception("无法打开设备，请确认手柄已唤醒并已配对。");
            _device = device;
            // 以系统返回的真实地址为准，顺手把历史记录里的反序地址纠正过来
            dev.BluetoothAddress = device.BluetoothAddress;
            dev.Address = FormatAddress(device.BluetoothAddress);
            if (!string.IsNullOrEmpty(device.Name)) dev.Name = device.Name;
            var svcs = await WithTimeout(_device.GetGattServicesForUuidAsync(Guid.Parse(Cf20Protocol.SERVICE)).AsTask(), "读取服务", opTimeoutMs);
            if (svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0)
                throw new Exception("设备没有 CF20 服务（" + svcs.Status + "），请确认选中的是正确的手柄。");
            var chars = await WithTimeout(svcs.Services[0].GetCharacteristicsForUuidAsync(Guid.Parse(Cf20Protocol.NOTIFY)).AsTask(), "读取输入特征", opTimeoutMs);
            if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0)
                throw new Exception("设备没有 CF20 输入特征（" + chars.Status + "）。");
            _notify = chars.Characteristics[0];
            _notify.ValueChanged += OnValueChanged;
            var st = await WithTimeout(
                _notify.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(), "订阅输入特征", opTimeoutMs);
            if (st != GattCommunicationStatus.Success) throw new Exception("订阅输入特征失败：" + st);
            _statusHandler = new TypedEventHandler<BluetoothLEDevice, object>(OnConnectionStatusChanged);
            _device.ConnectionStatusChanged += _statusHandler;
            _connected = true;
            _manualDisconnect = false;
            _lastDev = dev;              // 记住这只手连的设备，供断线自动重连
            _lastData = DateTime.UtcNow; // 连接成功先给一个时间窗，避免握手期被判超时
            _connectedAt = DateTime.UtcNow;
            _validDataSeen = false;      // 修复2：等收到有效数据才写入历史地址
            StartWatchdog();
            // 修复2（对齐上游 packet()）：连接成功不再立即 Remember。
            // 上游只有 decode() 成功的有效数据包才把地址存进 controllers.json，
            // 避免把「名字像 CF20 但不是手柄」的设备记进去反复尝试。见 OnValueChanged。
            if (!string.IsNullOrEmpty(dev.Name) && dev.Name != "未命名 BLE 设备" && dev.Name != "已配对 CF20")
                Cf20Settings.SaveName(dev.Address, dev.Name);
            _onLink("connected", "蓝牙已连接，等待 CF20 数据（按一下手柄唤醒）");
            return true;
        }
        catch (Exception ex)
        {
            CloseLink(); // 失败即释放半开句柄，避免残留连接让后续重连持续失败
            _onLink("idle", "连接失败：" + ex.Message);
            return false;
        }
        finally { Interlocked.Exchange(ref _connecting, 0); }
    }

    // 自动连接/守候用：监听广播，匹配 CF20 名称/服务，或在已知地址列表里（含历史反序地址）。
    // exclude：已连接/已处理过的地址，直接忽略，避免“凑够数量提前返回”被已连设备白白占掉名额。
    // 在 timeoutMs 内凑够 wanted 只就提前返回，否则超时返回已找到的设备。
    internal static Task<List<BleDeviceInfo>> FindCf20Async(int wanted, int timeoutMs, ulong[] known, ulong[] exclude = null)
    {
        var tcs = new TaskCompletionSource<List<BleDeviceInfo>>();
        var found = new Dictionary<ulong, BleDeviceInfo>();
        var gate = new object();
        BluetoothLEAdvertisementWatcher watcher = null;
        Timer timer = null;
        bool finished = false;

        Action finish = delegate
        {
            lock (gate)
            {
                if (finished) return;
                finished = true;
            }
            try { if (watcher != null) watcher.Stop(); } catch { }
            try { if (timer != null) timer.Dispose(); } catch { }
            List<BleDeviceInfo> list;
            lock (gate) { list = new List<BleDeviceInfo>(found.Values); }
            list.Sort(delegate(BleDeviceInfo a, BleDeviceInfo b) { return b.Rssi.CompareTo(a.Rssi); });
            tcs.TrySetResult(list);
        };

        try
        {
            if (wanted < 1) wanted = 1;
            watcher = new BluetoothLEAdvertisementWatcher();
            watcher.ScanningMode = BluetoothLEScanningMode.Active;
            watcher.Received += delegate(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
            {
                if (MatchesKnown(exclude, e.BluetoothAddress)) return; // 已连/已处理的手柄不再占用名额
                string name = "";
                var uuids = new List<string>();
                if (e.Advertisement != null)
                {
                    if (!string.IsNullOrEmpty(e.Advertisement.LocalName)) name = e.Advertisement.LocalName;
                    foreach (var u in e.Advertisement.ServiceUuids) uuids.Add(u.ToString());
                }
                if (!Cf20Protocol.IsCf20(name, uuids) && !MatchesKnown(known, e.BluetoothAddress)) return;
                bool enough;
                lock (gate)
                {
                    if (finished) return;
                    found[e.BluetoothAddress] = new BleDeviceInfo {
                        Address = FormatAddress(e.BluetoothAddress),
                        BluetoothAddress = e.BluetoothAddress,
                        Name = string.IsNullOrEmpty(name) ? "已配对 CF20" : name,
                        Rssi = e.RawSignalStrengthInDBm,
                        Recognized = true
                    };
                    enough = found.Count >= wanted;
                }
                if (enough) ThreadPool.QueueUserWorkItem(delegate { finish(); });
            };
            timer = new Timer(delegate { finish(); }, null, timeoutMs, Timeout.Infinite);
            watcher.Start();
        }
        catch { finish(); }
        return tcs.Task;
    }

    static bool MatchesKnown(ulong[] known, ulong address)
    {
        if (known == null) return false;
        for (int i = 0; i < known.Length; i++)
            if (known[i] == address || SwapAddress(known[i]) == address) return true;
        return false;
    }

    void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            _lastData = DateTime.UtcNow; // 收到手柄数据即刷新，证明连接真的活着
            var reader = DataReader.FromBuffer(args.CharacteristicValue);
            byte[] data = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(data);
            // 修复2（对齐上游 ble.py::packet）：只有收到「有效数据」才把设备写进历史。
            // 上游 decode() 要求 len==20 且 packet[0]&0xC0==0xC0；本地用 TryDecode 等价判断。
            // 这样名字像 CF20 却发无效数据的设备不会被记住，不会污染自动连接地址列表。
            if (!_validDataSeen)
            {
                Cf20Protocol.Report report;
                if (Cf20Protocol.TryDecode(data, out report))
                {
                    _validDataSeen = true;
                    if (_lastDev != null)
                    {
                        Cf20Settings.Remember(_lastDev.Address);
                        if (!string.IsNullOrEmpty(_lastDev.Name) && _lastDev.Name != "未命名 BLE 设备" && _lastDev.Name != "已配对 CF20")
                            Cf20Settings.SaveName(_lastDev.Address, _lastDev.Name);
                    }
                    // 对齐上游：收到有效数据才把链路标记为“已连接”，避免握手后一直停在“等待数据”。
                    _onLink("connected", "CF20 已连接，收到有效数据");
                }
            }
            _onPacket(data);
        }
        catch { }
    }

    // manual=true：用户主动断开，停止自动重连；manual=false：内部切换连接，保留重连信息。
    internal void Disconnect(bool manual = true)
    {
        if (manual) { _manualDisconnect = true; _lastDev = null; StopWatchdog(); }
        CloseLink();
    }

    // 修复3（对齐上游 dispatch("auto", True)）：用户重新勾选「自动重连」后，
    // 清除手动断开标志，让看门狗恢复工作。若之前有记住的设备则立即触发一次重连探测。
    internal void ResumeAutoReconnect()
    {
        if (!Cf20Settings.ReadAutoConnect()) return; // 总开关仍关闭时不恢复
        _manualDisconnect = false;
        if (_lastDev != null)
        {
            _lastData = DateTime.MinValue; // 迫使看门狗下一拍判定为需要重连
            StartWatchdog();
        }
    }

    internal bool ManualDisconnect { get { return _manualDisconnect; } }
    // 供控制器级"唤醒即连"守候判断：本会话是否曾连上过设备（有 lastDev 时由本类看门狗负责重连）。
    internal bool HasLastDev { get { return _lastDev != null; } }
    internal bool IsBusy { get { return _reconnecting != 0; } }
    // 当前已连接（或本会话记住）设备的蓝牙地址，供自动连接跳过已连手柄、避免重复 ConnectAsync 踢掉重连。
    internal ulong LastAddress { get { return _lastDev == null ? 0 : _lastDev.BluetoothAddress; } }

    internal bool IsConnected { get { return _connected; } }
}
#endif
