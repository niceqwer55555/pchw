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
    readonly Dictionary<string, ulong> _found = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
    bool _connected;

    internal Cf20Ble(int hand, DevicesHandler onDevices, LinkHandler onLink, PacketHandler onPacket)
    {
        _hand = hand; _onDevices = onDevices; _onLink = onLink; _onPacket = onPacket;
    }

    static string FormatAddress(ulong ble)
    {
        var b = BitConverter.GetBytes(ble);
        return string.Join(":", b.Take(6).Select(x => x.ToString("X2")));
    }
    static ulong ParseAddress(string s)
    {
        ulong v = 0;
        foreach (var part in s.Split(':')) v = (v << 8) | Convert.ToUInt32(part, 16);
        return v;
    }

    // 扫描 5 秒（与 Python 一致），回调设备列表
    internal void Scan()
    {
        try
        {
            StopScan();
            _found.Clear();
            _onLink("scanning", "正在扫描蓝牙，请按一下 CF20 的任意键唤醒…");
            _watcher = new BluetoothLEAdvertisementWatcher();
            _watcher.ScanningMode = BluetoothLEScanningMode.Active;
            var timer = new Timer(delegate { StopScan(); }, null, 5000, Timeout.Infinite);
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
                lock (_found) { if (!_found.ContainsKey(addr)) _found[addr] = e.BluetoothAddress; }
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

    void StopScan()
    {
        try { if (_watcher != null) { _watcher.Stop(); _watcher = null; } } catch { }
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
        _onLink("connecting", "正在连接 CF20 并订阅输入数据…");
        try
        {
            Disconnect();
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(dev.BluetoothAddress);
            if (_device == null) throw new Exception("无法打开设备。");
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
                        _onLink("idle", "手柄已断开");
                });
            _connected = true;
            Cf20Settings.Remember(dev.Address);
            if (!string.IsNullOrEmpty(dev.Name) && dev.Name != "未命名 BLE 设备" && dev.Name != "已配对 CF20")
                Cf20Settings.SaveName(dev.Address, dev.Name);
            _onLink("connected", "蓝牙已连接，等待 CF20 数据（按一下手柄唤醒）");
        }
        catch (Exception ex)
        {
            _onLink("idle", "连接失败：" + ex.Message);
        }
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
