// CF20 协议与输出层（纯 C#，无 WinRT 依赖）。
// 从原 Python 工具 cf20-controller 完整移植：20 字节 BLE 包解析、四元数数学、
// 48 字节 Vive loopback 帧、ACK 解析、ViGEm Xbox 输出、SendInput 鼠标输出、设置持久化。
// 与原生 driver_cf20vive.dll 的线格式严格一致。
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

internal static class Cf20Protocol
{
    // 与 native 驱动、Python 工具完全一致的常量
    internal const string SERVICE = "622f5b2a-60da-4484-929a-69e3a9140258";
    internal const string NOTIFY = "ffb4a651-c224-420b-a134-13d3aba313fb";
    internal static readonly string[] NAMES = { "testmotion", "huawei controller", "huawei cf20", "cf20" };

    internal const int TRIGGER = 0x01, PAD = 0x02, VOLUME_DOWN = 0x04, VOLUME_UP = 0x08, HOME = 0x10, BACK = 0x20;
    internal const int ACTIVE = 1, POSE_VALID = 2, TOUCHING = 4;
    internal const int ACK_DEVICE = 1, ACK_TRACKING = 2;
    internal const int HAND_RIGHT = 0, HAND_LEFT = 1;
    internal static readonly IPEndPoint VIVE_HOST = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47620);

    internal struct Report
    {
        internal int buttons;
        internal double w, x, y, z;      // 姿态四元数；hasAttitude=false 时无效
        internal bool hasAttitude;
        internal int touchX, touchY;     // 触摸坐标；hasTouch=false 时无效
        internal bool hasTouch;
        internal int hand;
    }

    internal struct Quat { internal double w, x, y, z; }

    // 20 字节 BLE 通知包：byte0 高两位必须是 0xC0，低 6 位是按键位图；
    // byte1..8 是大端 4×int16 四元数；byte15/16 是触摸坐标。
    internal static bool TryDecode(byte[] p, out Report r)
    {
        r = new Report();
        if (p == null || p.Length != 20 || (p[0] & 0xC0) != 0xC0) return false;
        r.buttons = p[0] & 0x3F;
        short q0 = BE16(p, 1), q1 = BE16(p, 3), q2 = BE16(p, 5), q3 = BE16(p, 7);
        double len = Math.Sqrt((double)q0 * q0 + q1 * q1 + q2 * q2 + q3 * q3);
        if (len >= 16384.0)
        {
            r.w = q0 / len; r.x = q1 / len; r.y = q2 / len; r.z = q3 / len;
            r.hasAttitude = true;
        }
        r.touchX = p[15]; r.touchY = p[16];
        r.hasTouch = (p[15] != 0 || p[16] != 0);
        r.hand = HAND_RIGHT;
        return true;
    }

    static short BE16(byte[] p, int o) { return (short)((p[o] << 8) | p[o + 1]); }
    internal static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }

    // 把设备名或服务 UUID 判定为 CF20
    internal static bool IsCf20(string name, IEnumerable<string> serviceUuids)
    {
        string n = (name ?? "").Trim();
        foreach (var prefix in NAMES)
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        if (serviceUuids != null)
            foreach (var u in serviceUuids)
                if (string.Equals(u, SERVICE, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // 以 origin 为基准把当前姿态表示到校准后的 CF20 坐标系
    internal static Quat Relative(Quat attitude, Quat origin)
    {
        Quat o = new Quat();
        o.w = origin.w * attitude.w + origin.x * attitude.x + origin.y * attitude.y + origin.z * attitude.z;
        o.x = origin.w * attitude.x - origin.x * attitude.w - origin.y * attitude.z + origin.z * attitude.y;
        o.y = origin.w * attitude.y + origin.x * attitude.z - origin.y * attitude.w - origin.z * attitude.x;
        o.z = origin.w * attitude.z - origin.x * attitude.y + origin.y * attitude.x - origin.z * attitude.w;
        return o;
    }

    // CF20 轴(前/右/下) → OpenVR 轴(右/上/后)
    internal static Quat SteamAxes(Quat a) { return new Quat { w = a.w, x = a.y, y = -a.z, z = -a.x }; }

    internal static double[] PointingAngles(Quat a)
    {
        double forward = 1 - 2 * (a.y * a.y + a.z * a.z);
        double right = 2 * (a.x * a.y + a.w * a.z);
        double up = 2 * (a.w * a.y - a.x * a.z);
        return new double[] { Math.Atan2(right, forward), Math.Atan2(up, Math.Sqrt(forward * forward + right * right)) };
    }

    internal static double[] TouchAxes(bool hasTouch, int tx, int ty)
    {
        if (!hasTouch) return new double[] { 0, 0 };
        return new double[] { Clamp((tx - 132.0) / 122.0, -1, 1), Clamp((138.5 - ty) / 106.5, -1, 1) };
    }

    // 可调朝向：保留实测 roll，只缩放/翻转 yaw、pitch
    internal static Quat AdjustableSteamPose(Quat attitude, bool flipH, bool flipV, double sensitivity)
    {
        Quat vr = SteamAxes(attitude);
        if (!flipH && !flipV && Math.Abs(sensitivity - 1.0) < 1e-12) return vr;
        double horizontal = 2 * (vr.x * vr.z + vr.w * vr.y);
        double elevation = 2 * (vr.w * vr.x - vr.y * vr.z);
        double forward = 1 - 2 * (vr.x * vr.x + vr.y * vr.y);
        double yaw = Math.Atan2(horizontal, forward);
        double pitch = Math.Atan2(elevation, Math.Sqrt(horizontal * horizontal + forward * forward));
        double roll = Math.Atan2(2 * (vr.x * vr.y + vr.w * vr.z), 1 - 2 * (vr.x * vr.x + vr.z * vr.z));
        double halfYaw = Math.Atan2(sensitivity * Math.Sin(yaw / 2), Math.Cos(yaw / 2));
        double halfPitch = 0.5 * Math.Atan2(sensitivity * Math.Sin(pitch), Math.Cos(pitch));
        if (flipH) halfYaw = -halfYaw;
        if (flipV) halfPitch = -halfPitch;
        double cy = Math.Cos(halfYaw), sy = Math.Sin(halfYaw);
        double cp = Math.Cos(halfPitch), sp = Math.Sin(halfPitch);
        double cr = Math.Cos(roll / 2), sr = Math.Sin(roll / 2);
        return new Quat {
            w = cy * cp * cr + sy * sp * sr,
            x = cy * sp * cr + sy * cp * sr,
            y = sy * cp * cr - cy * sp * sr,
            z = cy * cp * sr - sy * sp * cr
        };
    }

    // 打包 48 字节 Vive 帧：<4sBBBBIIII6f  (little-endian)
    internal static byte[] BuildFrame(int flags, int hand, uint session, uint sequence,
                                      uint buttons, uint recenter, Quat attitude, double tx, double ty)
    {
        if (hand != HAND_RIGHT && hand != HAND_LEFT) hand = HAND_RIGHT;
        byte[] b = new byte[48];
        int o = 0;
        b[o++] = (byte)'C'; b[o++] = (byte)'F'; b[o++] = (byte)'2'; b[o++] = (byte)'0';
        b[o++] = 1;                 // version
        b[o++] = (byte)flags;
        b[o++] = (byte)hand;
        b[o++] = 0;                 // reserved
        W32(b, o, session); o += 4;
        W32(b, o, sequence); o += 4;
        W32(b, o, buttons); o += 4;
        W32(b, o, recenter); o += 4;
        WF(b, o, (float)attitude.w); o += 4;
        WF(b, o, (float)attitude.x); o += 4;
        WF(b, o, (float)attitude.y); o += 4;
        WF(b, o, (float)attitude.z); o += 4;
        WF(b, o, (float)tx); o += 4;
        WF(b, o, (float)ty);
        return b;
    }

    static void W32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }
    static void WF(byte[] b, int o, float f)
    {
        byte[] t = BitConverter.GetBytes(f);
        if (!BitConverter.IsLittleEndian) Array.Reverse(t);
        Array.Copy(t, 0, b, o, 4);
    }

    // 解析 16 字节 C20A ACK → (hand, flags, session)；无效返回 false
    internal static bool TryParseAck(byte[] p, out int hand, out int flags, out uint session)
    {
        hand = flags = 0; session = 0;
        if (p == null || p.Length != 16) return false;
        if (p[0] != 'C' || p[1] != '2' || p[2] != '0' || p[3] != 'A') return false;
        if (p[4] != 1) return false;
        flags = p[5]; hand = p[6];
        if (hand != HAND_RIGHT && hand != HAND_LEFT) return false;
        session = (uint)(p[8] | (p[9] << 8) | (p[10] << 16) | (p[11] << 24));
        return true;
    }
}

// ---------------- 设置持久化 ----------------
internal sealed class Cf20Profile
{
    internal bool flipH, flipV;
    internal double sensitivity;
    internal string[] bindings; // 6 个物理按键对应的动作

    internal static readonly string[] PHYS_KEYS = { "trigger", "pad", "back", "home", "volume_up", "volume_down" };
    internal static readonly int[] PHYS_MASKS = { Cf20Protocol.TRIGGER, Cf20Protocol.PAD, Cf20Protocol.BACK,
                                                  Cf20Protocol.HOME, Cf20Protocol.VOLUME_UP, Cf20Protocol.VOLUME_DOWN };

    internal Cf20Profile(bool flipH, bool flipV, double sensitivity, string[] bindings)
    {
        this.flipH = flipH; this.flipV = flipV; this.sensitivity = sensitivity; this.bindings = bindings;
    }

    // 返回本帧物理按键激活的动作集合所对应的位图
    internal int ActiveActions(int buttons, Dictionary<string, int> mapping)
    {
        int result = 0;
        for (int i = 0; i < PHYS_MASKS.Length && i < bindings.Length; i++)
        {
            if ((buttons & PHYS_MASKS[i]) == 0) continue;
            int bit;
            if (mapping.TryGetValue(bindings[i], out bit)) result |= bit;
        }
        return result;
    }

    // 返回本帧被物理按键触发的动作名集合（供 Vive 输出区分「按键位」与「回正动作」：
    // 上游回正不占 Vive 按键位，而是在上升沿把该手当前姿态设为新原点）。
    internal HashSet<string> ActiveActionSet(int buttons, Dictionary<string, int> mapping)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < PHYS_MASKS.Length && i < bindings.Length; i++)
        {
            if ((buttons & PHYS_MASKS[i]) == 0) continue;
            string action = bindings[i];
            if (string.IsNullOrEmpty(action)) continue;
            int bit;
            if (mapping.TryGetValue(action, out bit)) result.Add(action);
        }
        return result;
    }
}

internal static class Cf20Settings
{
    internal enum Mode { Vive = 0, Xbox = 1, Air = 2, Touch = 3 }
    internal static readonly string[] MODE_NAMES = { "模拟 Vive", "模拟 Xbox 手柄", "飞鼠", "触摸板鼠标" };

    static string SettingsPath { get { return Path.Combine(AppDataDir(), "CF20Controller", "settings.json"); } }
    static string HandsPath { get { return Path.Combine(AppDataDir(), "CF20Controller", "hands.json"); } }
    static string HistoryPath { get { return Path.Combine(AppDataDir(), "CF20Controller", "controllers.json"); } }
    static string NamesPath { get { return Path.Combine(AppDataDir(), "CF20Controller", "names.json"); } }

    static string AppDataDir()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    internal static Dictionary<string, int> ReadHands()
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var ser = new JavaScriptSerializer();
            var d = ser.DeserializeObject(File.ReadAllText(HandsPath)) as Dictionary<string, object>;
            if (d == null) return result;
            object ho;
            if (!d.TryGetValue("hands", out ho)) return result;
            var hands = ho as Dictionary<string, object>;
            if (hands == null) return result;
            foreach (var kv in hands)
            {
                int hand;
                if (int.TryParse(Convert.ToString(kv.Value), out hand) && (hand == 0 || hand == 1))
                    result[kv.Key] = hand;
            }
        }
        catch { }
        return result;
    }

    internal static void SaveHands(Dictionary<string, int> hands)
    {
        try
        {
            string dir = Path.GetDirectoryName(HandsPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var body = new Dictionary<string, object>();
            body["hands"] = hands;
            File.WriteAllText(HandsPath, new JavaScriptSerializer().Serialize(body), new UTF8Encoding(false));
        }
        catch { }
    }

    internal static List<string> ReadKnown()
    {
        var list = new List<string>();
        try
        {
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(HistoryPath)) as Dictionary<string, object>;
            object a;
            if (d == null || !d.TryGetValue("addresses", out a)) return list;
            var arr = a as object[];
            if (arr == null) return list;
            foreach (var v in arr) if (v != null) list.Add(Convert.ToString(v).ToUpperInvariant());
        }
        catch { }
        return list;
    }

    // 自动连接/断线重连总开关（对齐上游 controllers.json 的 enabled）。
    // 默认 true；用户手动关闭后 Remember 不应把它改回 true。
    internal static bool ReadAutoConnect()
    {
        try
        {
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(HistoryPath)) as Dictionary<string, object>;
            if (d == null) return true;
            object e;
            if (!d.TryGetValue("enabled", out e)) return true;
            // JSON 数字经 JavaScriptSerializer 反序列化为 int/double，布尔以 bool 表示。
            if (e is bool) return (bool)e;
            if (e != null)
            {
                bool b;
                if (bool.TryParse(Convert.ToString(e), out b)) return b;
                double num;
                if (double.TryParse(Convert.ToString(e), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out num)) return num != 0;
            }
            return true;
        }
        catch { return true; } // 文件不存在=首次使用，默认开启
    }

    internal static void SaveAutoConnect(bool enabled)
    {
        try
        {
            var known = ReadKnown();
            string dir = Path.GetDirectoryName(HistoryPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var body = new Dictionary<string, object>();
            body["enabled"] = enabled;
            body["addresses"] = known.ToArray();
            File.WriteAllText(HistoryPath, new JavaScriptSerializer().Serialize(body), new UTF8Encoding(false));
        }
        catch { }
    }

    internal static void Remember(string address)
    {
        // 保留用户是否已关闭自动连接（SaveAutoConnect 写入的值），不要强制改回 true。
        bool auto = ReadAutoConnect();
        address = (address ?? "").ToUpperInvariant();
        if (address.Length == 0) return;
        var known = ReadKnown();
        // 旧版本按小端顺序保存地址（如 AA:BB:.. 存成 FF:EE:..）。写入正确地址时
        // 顺手把同一只手柄的反序旧记录删掉，避免下次启动先尝试一个打不开的地址。
        string reversed = ReverseAddress(address);
        known.RemoveAll(delegate(string a)
        {
            return string.Equals(a, address, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a, reversed, StringComparison.OrdinalIgnoreCase);
        });
        known.Add(address);
        try
        {
            string dir = Path.GetDirectoryName(HistoryPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var body = new Dictionary<string, object>();
            body["enabled"] = auto;
            body["addresses"] = known.ToArray();
            File.WriteAllText(HistoryPath, new JavaScriptSerializer().Serialize(body), new UTF8Encoding(false));
        }
        catch { }
    }

    static string ReverseAddress(string address)
    {
        var parts = address.Split(':');
        Array.Reverse(parts);
        return string.Join(":", parts);
    }

    // 记住设备显示名（扫描到的 BLE 名称），供 UI 显示「左手/右手具体绑了哪只手柄」
    internal static Dictionary<string, string> ReadNames()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(NamesPath)) as Dictionary<string, object>;
            object no;
            if (d == null || !d.TryGetValue("names", out no)) return result;
            var names = no as Dictionary<string, object>;
            if (names == null) return result;
            foreach (var kv in names) result[kv.Key] = Convert.ToString(kv.Value);
        }
        catch { }
        return result;
    }

    internal static void SaveName(string address, string name)
    {
        if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(name)) return;
        try
        {
            var names = ReadNames();
            names[address.ToUpperInvariant()] = name;
            string dir = Path.GetDirectoryName(NamesPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var body = new Dictionary<string, object>();
            body["names"] = names;
            File.WriteAllText(NamesPath, new JavaScriptSerializer().Serialize(body), new UTF8Encoding(false));
        }
        catch { }
    }

    // 默认按键映射（与 Python default_profile 一致）
    internal static Dictionary<string, int> MappingFor(Mode mode)
    {
        var m = new Dictionary<string, int>();
        if (mode == Mode.Vive)
        {
            m["trigger"] = Cf20Protocol.TRIGGER; m["pad"] = Cf20Protocol.PAD;
            m["menu"] = Cf20Protocol.BACK; m["system"] = Cf20Protocol.HOME;
            m["recenter"] = Cf20Protocol.VOLUME_UP; m["grip"] = Cf20Protocol.VOLUME_DOWN;
        }
        else if (mode == Mode.Xbox)
        {
            // 与上游 XBOX_BITS 严格一致：a=0x1000, b=0x2000, x=0x4000, y=0x8000,
            // view=0x0020, menu=0x0010, dpad_up=0x0001, dpad_down=0x0002。
            // lt/rt 是模拟扳机，由 XboxOutput 单独填 255，不占按钮位。
            m["rt"] = 0; m["lt"] = 0;
            m["a"] = 0x1000; m["b"] = 0x2000; m["x"] = 0x4000; m["y"] = 0x8000;
            m["lb"] = 0x0100; m["rb"] = 0x0200;
            m["view"] = 0x0020; m["menu"] = 0x0010;
            m["l3"] = 0x0040; m["r3"] = 0x0080;
            m["dpad_up"] = 0x0001; m["dpad_down"] = 0x0002;
            m["dpad_left"] = 0x0004; m["dpad_right"] = 0x0008;
        }
        else
        {
            m["left"] = Cf20Protocol.TRIGGER; m["right"] = Cf20Protocol.PAD;
            m["back"] = Cf20Protocol.BACK; m["recenter"] = Cf20Protocol.VOLUME_UP;
            m["scroll_up"] = Cf20Protocol.VOLUME_DOWN; m["scroll_down"] = Cf20Protocol.HOME;
        }
        return m;
    }

    internal static Cf20Profile DefaultProfile(Mode mode)
    {
        string[] b;
        if (mode == Mode.Vive) b = new[] { "trigger", "pad", "menu", "system", "recenter", "grip" };
        else if (mode == Mode.Xbox) b = new[] { "rt", "a", "b", "view", "dpad_up", "dpad_down" };
        else b = new[] { "left", "right", "back", "recenter", "scroll_up", "scroll_down" };
        return new Cf20Profile(mode == Mode.Vive, false, 1.0, b);
    }
}

// BLE 扫描结果的纯数据载体（无 WinRT 依赖，UI 与控制器共享）
internal sealed class BleDeviceInfo
{
    internal string Address;      // "AA:BB:CC:DD:EE:FF"
    internal ulong BluetoothAddress;
    internal string Name;
    internal int Rssi;
    internal bool Recognized;
}
