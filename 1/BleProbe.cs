// 临时探针：验证桌面版 csc 能否编译 WinRT 蓝牙的异步调用（用完即删）
using System;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

class BleProbe
{
    // 模拟真实用法：扫描 + 连接 + GATT 订阅的异步 API 链
    static async Task ProbeAsync(ulong bleAddress)
    {
        BluetoothLEDevice device = await BluetoothLEDevice.FromBluetoothAddressAsync(bleAddress);
        if (device == null) return;
        GattDeviceServicesResult svcs = await device.GetGattServicesForUuidAsync(
            Guid.Parse("622f5b2a-60da-4484-929a-69e3a9140258"));
        if (svcs.Status != GattCommunicationStatus.Success) return;
        GattCharacteristicsResult chars = await svcs.Services[0].GetCharacteristicsForUuidAsync(
            Guid.Parse("ffb4a651-c224-420b-a134-13d3aba313fb"));
        if (chars.Status != GattCommunicationStatus.Success) return;
        GattCharacteristic notify = chars.Characteristics[0];
        notify.ValueChanged += OnValueChanged;
        GattCommunicationStatus st = await notify.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify);
        Console.WriteLine(st);
    }

    static void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        IBuffer buf = args.CharacteristicValue;
        Console.WriteLine(buf.Length);
    }

    static void Main()
    {
        // 仅验证编译，不实际连接；用 GetAwaiter().GetResult() 避免 async Main（old csc 不支持）
        try { ProbeAsync(0).GetAwaiter().GetResult(); } catch { }
        var w = new BluetoothLEAdvertisementWatcher();
        w.Received += (s, e) => { Console.WriteLine(e.BluetoothAddress); };
        w.Start();
        Console.WriteLine("ASYNC_BLE_PROBE_OK");
    }
}
