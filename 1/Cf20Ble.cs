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
    bool _connected;

    internal Cf20Ble(int hand, DevicesHandler onDevices, LinkHandler onLink, PacketHandler onPacket)
    {
        _hand = hand; _onDevices = onDevices; _onLink = onLink; _onPacket = onPacket;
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

    // 返回是否连接成功，供自动连接流程按顺序分配左右手
    internal async Task<bool> ConnectAsync(BleDeviceInfo dev)
    {
        _onLink("connecting", "正在连接 CF20 并订阅输入数据…");
        try
        {
            Disconnect();
            if (dev == null) throw new Exception("设备信息为空。");
            BluetoothLEDevice device = null;
            if (dev.BluetoothAddress != 0)
            {
                try { device = await BluetoothLEDevice.FromBluetoothAddressAsync(dev.BluetoothAddress); }
                catch { device = null; }
            }
            // 兼容旧版保存的反序地址：按反序再试一次
            if (device == null && dev.BluetoothAddress != 0)
            {
                try { device = await BluetoothLEDevice.FromBluetoothAddressAsync(SwapAddress(dev.BluetoothAddress)); }
                catch { device = null; }
            }
            if (device == null) throw new Exception("无法打开设备，请确认手柄已唤醒并已配对。");
            _device = device;
            // 以系统返回的真实地址为准，顺手把历史记录里的反序地址纠正过来
            dev.BluetoothAddress = device.BluetoothAddress;
            dev.Address = FormatAddress(device.BluetoothAddress);
            if (!string.IsNullOrEmpty(device.Name)) dev.Name = device.Name;
            var svcs = await _device.GetGattServicesForUuidAsync(Guid.Parse(Cf20Protocol.SERVICE));
            if (svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0)
                throw new Exception("设备没有 CF20 服务，请确认选中的是正确的手柄。");
            var chars = await svcs.Services[0].GetCharacteristicsForUuidAsync(Guid.Parse(Cf20Protocol.NOTIFY));
            if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0)
                throw new Exception("设备没有 CF20 输入特征。");
            _notify = chars.Characteristics[0];
            _notify.ValueChanged += OnValueChanged;
            var st = await _notify.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
            if (st != GattCommunicationStatus.Success) throw new Exception("订阅输入特征失败：" + st);
            _device.ConnectionStatusChanged += new TypedEventHandler<BluetoothLEDevice, object>(
                delegate(BluetoothLEDevice sender, object args)
                {
                    if (_device != null && _device.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                    {
                        _connected = false;
                        _onLink("idle", "手柄已断开");
                    }
                });
            _connected = true;
            Cf20Settings.Remember(dev.Address);
            if (!string.IsNullOrEmpty(dev.Name) && dev.Name != "未命名 BLE 设备" && dev.Name != "已配对 CF20")
                Cf20Settings.SaveName(dev.Address, dev.Name);
            _onLink("connected", "蓝牙已连接，等待 CF20 数据（按一下手柄唤醒）");
            return true;
        }
        catch (Exception ex)
        {
            _onLink("idle", "连接失败：" + ex.Message);
            return false;
        }
    }

    // 自动连接用：监听广播，匹配 CF20 名称/服务，或在已知地址列表里（含历史反序地址）。
    // 在 timeoutMs 内凑够 wanted 只就提前返回，否则超时返回已找到的设备。
    internal static Task<List<BleDeviceInfo>> FindCf20Async(int wanted, int timeoutMs, ulong[] known)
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
            var reader = DataReader.FromBuffer(args.CharacteristicValue);
            byte[] data = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(data);
            _onPacket(data);
        }
        catch { }
    }

    internal void Disconnect()
    {
        try { if (_notify != null) { _notify.ValueChanged -= OnValueChanged; _notify = null; } } catch { }
        try { if (_device != null) { _device.Dispose(); _device = null; } } catch { }
        _connected = false;
    }

    internal bool IsConnected { get { return _connected; } }
}
#endif
