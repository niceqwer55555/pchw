// CF20 输出层：Vive loopback(UDP) / Xbox(ViGEm) / 飞鼠·触摸板(SendInput)。
// 从 Python outputs.py / vigem.py / winmouse.py 移植。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// ---------------- Vive driver loopback：每只手独立 session/seq/origin ----------------
internal sealed class ViveHandOutput
{
    readonly UdpClient _udp;
    readonly Action<string> _status;
    readonly int _hand;
    // 该手是否"应激活"：由 Cf20Controller 用对应 Cf20Ble.IsConnected 注入。
    // 未连接的手不发 ACTIVE 帧 -> 驱动端不执行 TrackedDeviceAdded -> SteamVR 不注册幽灵手柄，
    // 从而实现"实际连上几只手柄，就显示几只"的自动识别。为 null 时按历史行为（始终激活）。
    readonly Func<bool> _isActive;
    Cf20Profile _profile;
    uint _session, _sequence = 0, _recenterSerial = 1;
    // 诊断计数器：累计已发帧数，供启动后定位"某只手是否真的在发帧"。
    internal uint FramesSent;
    internal int Hand { get { return _hand; } }
    DateTime _diagTime = DateTime.MinValue;
    int _lastFlags;
    Cf20Protocol.Quat _origin, _attitude;
    Cf20Protocol.Quat _rawAttitude;          // 最近一次手柄上报的原始姿态（回正时用作新原点）
    bool _hasOrigin, _hasAttitude, _touching, _hasRawAttitude;
    bool _recenterHeld;                      // 手柄回正键是否按住（上升沿触发一次）
    int _touchX, _touchY;
    uint _buttons;

    // 与上游 VIVE_BITS 一致：回正键（VOLUME_UP）不映射成 SteamVR 按键位，只触发回正动作；
    // 否则它会被当作多余的按钮位发给驱动。
    static uint ViveButtonBits(HashSet<string> actions)
    {
        uint bits = 0;
        if (actions.Contains("trigger")) bits |= (uint)Cf20Protocol.TRIGGER;
        if (actions.Contains("pad")) bits |= (uint)Cf20Protocol.PAD;
        if (actions.Contains("menu")) bits |= (uint)Cf20Protocol.BACK;
        if (actions.Contains("system")) bits |= (uint)Cf20Protocol.HOME;
        if (actions.Contains("grip")) bits |= (uint)Cf20Protocol.VOLUME_DOWN;
        return bits;
    }
    DateTime _attitudeTime = DateTime.MinValue, _sent = DateTime.MinValue, _ackTime = DateTime.MinValue;
    int _ackFlags;
    string _desc = "";

    internal ViveHandOutput(UdpClient udp, Action<string> status, Cf20Profile profile, int hand, Func<bool> isActive = null)
    {
        _udp = udp; _status = status; _profile = profile; _hand = hand; _isActive = isActive;
        _attitude = new Cf20Protocol.Quat { w = 1 };
        _session = (uint)(DateTime.UtcNow.Ticks & 0xFFFFFFFF);
        if (_session == 0) _session = 1;
        _attitude = new Cf20Protocol.Quat { w = 1 };
        Tick(DateTime.UtcNow);
    }

    internal void Configure(Cf20Profile p) { _profile = p; }

    // 回正：把该手最近一次上报的姿态设为新原点（与上游 recenter(report) 一致），
    // 姿态立即归零，下一包开始 Relative(cur, origin)=单位四元数后再随手部转动。
    // 序列号 +1 通知驱动重新对齐头显朝向。
    internal void Recenter()
    {
        if (_hasRawAttitude) { _origin = _rawAttitude; _hasOrigin = true; }
        else { _hasOrigin = false; }
        _attitude = new Cf20Protocol.Quat { w = 1 };
        _attitudeTime = DateTime.MinValue;
        _recenterSerial++;
    }

    bool HandActive { get { return _isActive == null || _isActive(); } }

    void Send(DateTime now, bool active)
    {
        // 手柄未连接（或用户只连了一只）：仍发帧维持连接/ACK 通道，但不置 ACTIVE，
        // 驱动端便不会为这只不存在/已断开的手注册控制器，也不产生幽灵模型。
        bool handActive = active && HandActive;
        _sequence++;
        FramesSent++;
        int flags = handActive ? Cf20Protocol.ACTIVE : 0;
        // 手柄连着就持续上报姿态有效：有实时姿态用实时姿态，静置（IMU 暂不上报）时
        // 沿用最近一次/默认单位姿态。旧逻辑要求"最近 0.6 秒收到姿态包"才置位，
        // 静置手超时后 POSE_VALID 被清 -> 驱动 make_pose 返回 poseIsValid=false -> 图标变灰。
        // 未连接的手（handActive=false）仍不置位，驱动不会注册幽灵手柄，自动识别不受影响。
        if (handActive) flags |= Cf20Protocol.POSE_VALID;
        if (handActive && _touching) flags |= Cf20Protocol.TOUCHING;
        _lastFlags = flags;
        double tx = 0, ty = 0;
        if (handActive && _touching)
        {
            var t = Cf20Protocol.TouchAxes(true, _touchX, _touchY);
            tx = t[0]; ty = t[1];
        }
        byte[] frame = Cf20Protocol.BuildFrame(flags, _hand, _session, _sequence,
            handActive ? _buttons : 0, _recenterSerial, _attitude, tx, ty);
        try { _udp.Send(frame, frame.Length, Cf20Protocol.VIVE_HOST); }
        catch (SocketException) { }
        _sent = now;
    }

    internal void Report(Cf20Protocol.Report r, DateTime now)
    {
        var map = Cf20Settings.MappingFor(Cf20Settings.Mode.Vive);
        var actions = _profile.ActiveActionSet(r.buttons, map);
        _buttons = ViveButtonBits(actions);
        // 手柄上的回正键（默认音量+）：按下瞬间把本手当前姿态设为新原点。
        // 旧移植版漏了这一步，只有界面按钮能回正，且界面按钮只作用于「当前手」。
        bool recenterNow = actions.Contains("recenter");
        if (recenterNow && !_recenterHeld)
        {
            if (r.hasAttitude) { _rawAttitude = new Cf20Protocol.Quat { w = r.w, x = r.x, y = r.y, z = r.z }; _hasRawAttitude = true; }
            Recenter();
        }
        _recenterHeld = recenterNow;
        _touching = r.hasTouch; _touchX = r.touchX; _touchY = r.touchY;
        if (r.hasAttitude)
        {
            var cur = new Cf20Protocol.Quat { w = r.w, x = r.x, y = r.y, z = r.z };
            _rawAttitude = cur; _hasRawAttitude = true;
            if (!_hasOrigin) { _origin = cur; _hasOrigin = true; }
            var rel = Cf20Protocol.Relative(cur, _origin);
            _attitude = Cf20Protocol.AdjustableSteamPose(rel, _profile.flipH, _profile.flipV, _profile.sensitivity);
            _hasAttitude = true;
            _attitudeTime = now;
        }
        Send(now, true);
    }

    // 由统一的接收循环喂 ACK（15 字节以内多次 recv），并定期发 keepalive
    internal void Tick(DateTime now)
    {
        string label;
        if (!HandActive)
            label = "未连接（无手柄，SteamVR 不显示）";
        else if ((now - _ackTime).TotalSeconds > 1.3)
            label = "等待 Vive 驱动回应，请查看驱动状态";
        else if ((_ackFlags & Cf20Protocol.ACK_TRACKING) != 0)
            label = "Vive 驱动已接收 · 控制器姿态有效";
        else if ((_ackFlags & Cf20Protocol.ACK_DEVICE) != 0)
            label = "Vive 控制器已登记 · 等待姿态";
        else
            label = "Vive 驱动在线 · 等待 SteamVR 接受控制器";
        string full = (_hand == Cf20Protocol.HAND_LEFT ? "左手 · " : "右手 · ") + label;
        if (full != _desc) { _desc = full; _status(full); }

        // 诊断：每 3 秒打印一次该手的硬状态（帧数/激活/ACK），定位"只有一只手工作"的环节。
        if ((now - _diagTime).TotalSeconds >= 3)
        {
            _diagTime = now;
            _status((_hand == Cf20Protocol.HAND_LEFT ? "[诊断-左手]" : "[诊断-右手]")
                + " 已发帧=" + FramesSent
                + " 激活=" + (HandActive ? "是" : "否")
                + " 帧标志=0x" + _lastFlags.ToString("X")
                + " ACK=0x" + _ackFlags.ToString("X")
                + " session=" + _session);
        }

        if ((now - _sent).TotalSeconds >= 0.10) Send(now, true);
    }

    // 处理收到的 ACK 字节
    internal void FeedAck(byte[] packet, DateTime now)
    {
        int hand, flags; uint session;
        if (!Cf20Protocol.TryParseAck(packet, out hand, out flags, out session)) return;
        // 旧版单手柄驱动对所有 ACK 都报 hand=0：右手槽接受它。
        if (session == _session && (hand == _hand || (hand == Cf20Protocol.HAND_RIGHT && _hand == Cf20Protocol.HAND_RIGHT)))
        { _ackTime = now; _ackFlags = flags; }
    }
}

// ---------------- Xbox 虚拟手柄（ViGEm P/Invoke） ----------------
internal sealed class XboxOutput
{
    const uint SUCCESS = 0x20000000;
    IntPtr _client = IntPtr.Zero, _target = IntPtr.Zero;
    bool _added, _connected;
    Cf20Profile _profile;

    [StructLayout(LayoutKind.Sequential)]
    struct XboxReport
    {
        public ushort buttons; public byte lt, rt;
        public short lx, ly, rx, ry;
    }

    [DllImport("ViGEmClient.dll")] static extern IntPtr vigem_alloc();
    [DllImport("ViGEmClient.dll")] static extern void vigem_free(IntPtr p);
    [DllImport("ViGEmClient.dll")] static extern uint vigem_connect(IntPtr p);
    [DllImport("ViGEmClient.dll")] static extern void vigem_disconnect(IntPtr p);
    [DllImport("ViGEmClient.dll")] static extern IntPtr vigem_target_x360_alloc();
    [DllImport("ViGEmClient.dll")] static extern void vigem_target_free(IntPtr p);
    [DllImport("ViGEmClient.dll")] static extern uint vigem_target_add(IntPtr c, IntPtr t);
    [DllImport("ViGEmClient.dll")] static extern uint vigem_target_remove(IntPtr c, IntPtr t);
    [DllImport("ViGEmClient.dll")] static extern uint vigem_target_x360_update(IntPtr c, IntPtr t, XboxReport r);

    internal XboxOutput(Cf20Profile profile, Action<string> status)
    {
        _profile = profile;
        _client = vigem_alloc();
        if (_client == IntPtr.Zero) throw new Exception("无法分配 ViGEm 客户端。");
        if (vigem_connect(_client) != SUCCESS) throw new Exception("Xbox 模式需要 ViGEmBus 驱动（请安装后重试）。");
        _connected = true;
        _target = vigem_target_x360_alloc();
        if (_target == IntPtr.Zero) throw new Exception("无法创建 Xbox 360 手柄。");
        if (vigem_target_add(_client, _target) != SUCCESS) throw new Exception("无法登记虚拟 Xbox 手柄。");
        _added = true;
        status("虚拟 Xbox 360 手柄已连接");
    }

    internal void Configure(Cf20Profile p) { _profile = p; }

    internal void Report(Cf20Protocol.Report r)
    {
        // 与上游 XBOX_BITS + profile.bindings 一致：按键映射由默认配置驱动，
        // 不再硬编码错位的值（旧版 PAD→0x2000/BACK→0x4000 与上游 A/B 位错开）。
        var map = Cf20Settings.MappingFor(Cf20Settings.Mode.Xbox);
        uint buttons = (uint)_profile.ActiveActions(r.buttons, map);
        bool lt = HasAction(r, "lt", map);
        bool rt = HasAction(r, "rt", map);

        var axes = Cf20Protocol.TouchAxes(r.hasTouch, r.touchX, r.touchY);
        double x = axes[0] * _profile.sensitivity * (_profile.flipH ? -1 : 1);
        double y = axes[1] * _profile.sensitivity * (_profile.flipV ? -1 : 1);
        var rep = new XboxReport {
            buttons = (ushort)buttons, lt = (byte)(lt ? 255 : 0), rt = (byte)(rt ? 255 : 0),
            lx = 0, ly = 0, rx = Axis(x), ry = Axis(y)
        };
        vigem_target_x360_update(_client, _target, rep);
    }

    // 判断某个动作（尤其是模拟扳机 rt/lt）是否由当前物理按键触发。
    bool HasAction(Cf20Protocol.Report r, string action, Dictionary<string, int> map)
    {
        int bit;
        if (!map.TryGetValue(action, out bit)) return false;
        for (int i = 0; i < Cf20Profile.PHYS_MASKS.Length && i < _profile.bindings.Length; i++)
        {
            if (!string.Equals(_profile.bindings[i], action, StringComparison.Ordinal)) continue;
            if ((r.buttons & Cf20Profile.PHYS_MASKS[i]) != 0) return true;
        }
        return false;
    }

    static short Axis(double v)
    {
        v = Cf20Protocol.Clamp(v, -1, 1);
        if (Math.Abs(v) <= 0.12) return 0;
        return (short)Math.Round(Math.Sign(v) * (Math.Abs(v) - 0.12) / 0.88 * 32767);
    }

    internal void Close()
    {
        try
        {
            if (_added) { vigem_target_x360_update(_client, _target, new XboxReport()); vigem_target_remove(_client, _target); _added = false; }
            if (_target != IntPtr.Zero) { vigem_target_free(_target); _target = IntPtr.Zero; }
            if (_connected) { vigem_disconnect(_client); _connected = false; }
            if (_client != IntPtr.Zero) { vigem_free(_client); _client = IntPtr.Zero; }
        }
        catch { }
    }
}

// ---------------- 飞鼠 / 触摸板鼠标（SendInput） ----------------
internal sealed class MouseOutput
{
    const int INPUT_MOUSE = 0;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_XDOWN = 0x0080, MOUSEEVENTF_XUP = 0x0100;
    const uint MOUSEEVENTF_WHEEL = 0x0800;

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public MouseInput mi; }
    [StructLayout(LayoutKind.Sequential)]
    struct Input { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, Input[] p, int size);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }

    readonly Cf20Settings.Mode _mode;
    Cf20Profile _profile;
    readonly HashSet<string> _held = new HashSet<string>();
    bool _hasOrigin; Cf20Protocol.Quat _origin;
    double[] _angles; bool _hasContact; int _lastTouchX, _lastTouchY;
    double _fracX, _fracY;

    internal MouseOutput(Cf20Settings.Mode mode, Cf20Profile profile, Action<string> status)
    {
        _mode = mode; _profile = profile;
        status(mode == Cf20Settings.Mode.Air ? "飞鼠已启用" : "触摸板鼠标已启用");
    }

    internal void Configure(Cf20Profile p) { _profile = p; }

    void Button(string name, bool pressed)
    {
        uint mask = 0, data = 0;
        switch (name)
        {
            case "left": mask = pressed ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
            case "right": mask = pressed ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
            case "middle": mask = pressed ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
            case "back": mask = pressed ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 1; break;
            default: return;
        }
        if (pressed == _held.Contains(name)) return;
        Send(mask, data);
        if (pressed) _held.Add(name); else _held.Remove(name);
    }

    void Send(uint flags, uint data)
    {
        var inp = new Input[1];
        inp[0].type = INPUT_MOUSE;
        inp[0].u.mi = new MouseInput { dwFlags = flags, mouseData = data };
        SendInput(1, inp, Marshal.SizeOf(typeof(Input)));
    }

    void Move(double dx, double dy)
    {
        double gx = _profile.sensitivity * (_profile.flipH ? -1 : 1);
        double gy = _profile.sensitivity * (_profile.flipV ? -1 : 1);
        _fracX += dx * gx; _fracY += dy * gy;
        int px = (int)_fracX, py = (int)_fracY;
        if (px != 0 || py != 0)
        {
            POINT p;
            if (GetCursorPos(out p)) SetCursorPos(p.x + px, p.y + py);
            _fracX -= px; _fracY -= py;
        }
    }

    internal void Report(Cf20Protocol.Report r)
    {
        Button("left", HasAction(r, "left"));
        Button("right", HasAction(r, "right"));
        Button("middle", HasAction(r, "middle"));
        Button("back", HasAction(r, "back"));
        if (HasAction(r, "scroll_up")) Send(MOUSEEVENTF_WHEEL, 120);
        if (HasAction(r, "scroll_down")) Send(MOUSEEVENTF_WHEEL, unchecked((uint)-120));
        if (HasAction(r, "recenter"))
        {
            _hasOrigin = false; _angles = null; _hasContact = false; _fracX = _fracY = 0;
            SetCursorPos(GetSystemMetrics(0) / 2, GetSystemMetrics(1) / 2);
        }
        if (_mode == Cf20Settings.Mode.Air && r.hasAttitude)
        {
            var cur = new Cf20Protocol.Quat { w = r.w, x = r.x, y = r.y, z = r.z };
            if (!_hasOrigin) { _origin = cur; _hasOrigin = true; }
            var ang = Cf20Protocol.PointingAngles(Cf20Protocol.Relative(cur, _origin));
            if (_angles == null) { _angles = ang; return; }
            double dx = Remainder(ang[0] - _angles[0], 2 * Math.PI);
            double dy = ang[1] - _angles[1];
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 0.0015) return;
            _angles = ang;
            if (dist < 0.48)
            {
                double gain = Math.Max(GetSystemMetrics(0), 800) / (50 * Math.PI / 180);
                Move(dx * gain, -dy * gain);
            }
        }
        else if (_mode == Cf20Settings.Mode.Touch)
        {
            if (r.hasTouch && _hasContact)
            {
                if (Math.Max(Math.Abs(r.touchX - _lastTouchX), Math.Abs(r.touchY - _lastTouchY)) < 64)
                    Move((r.touchX - _lastTouchX) * 4.0, (r.touchY - _lastTouchY) * 4.0);
            }
            _hasContact = r.hasTouch; _lastTouchX = r.touchX; _lastTouchY = r.touchY;
        }
    }

    bool HasAction(Cf20Protocol.Report r, string action)
    {
        var map = Cf20Settings.MappingFor(_mode);
        return (_profile.ActiveActions(r.buttons, map) & LookupBit(action)) != 0;
    }
    int LookupBit(string action)
    {
        var map = Cf20Settings.MappingFor(_mode);
        int b; return map.TryGetValue(action, out b) ? b : 0;
    }
    static double Remainder(double a, double b) { return a - Math.Floor(a / b + 0.5) * b; }

    internal void Close()
    {
        foreach (var name in new List<string>(_held)) { try { Button(name, false); } catch { } }
    }
}
