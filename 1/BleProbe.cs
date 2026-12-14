// 临时探针：验证桌面版 csc 能否引用 WinRT 蓝牙 API 编译（用完即删）
using System;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

class BleProbe
{
    static void Main()
    {
        Guid svc = Guid.Parse("622f5b2a-60da-4484-929a-69e3a9140258");
        Type t = typeof(BluetoothLEDevice);
        Type g = typeof(GattCharacteristic);
        Type b = typeof(IBuffer);
        Console.WriteLine(svc + " | " + t.FullName + " | " + g.FullName + " | " + b.FullName);
    }
}
