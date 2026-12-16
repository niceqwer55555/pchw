#include "network_win.hpp"
#include <openvr_driver_abi.h>
#include <stddef.h>

extern "C" {
int _fltused = 0;

// The driver has a freestanding DLL entry and no C runtime dependency.
void* memset(void* destination, int value, size_t length) {
    auto* bytes = static_cast<unsigned char*>(destination);
    for (size_t i = 0; i < length; ++i) bytes[i] = static_cast<unsigned char>(value);
    return destination;
}

void* memcpy(void* destination, const void* source, size_t length) {
    auto* out = static_cast<unsigned char*>(destination);
    const auto* in = static_cast<const unsigned char*>(source);
    for (size_t i = 0; i < length; ++i) out[i] = in[i];
    return destination;
}
} // extern "C"

namespace {
constexpr uint16_t Port = 47620;
constexpr uint8_t Active = 1;
constexpr uint8_t HasPose = 2;
constexpr uint8_t Touching = 4;
constexpr uint32_t Trigger = 0x01;
constexpr uint32_t Pad = 0x02;
constexpr uint32_t Grip = 0x04;
constexpr uint32_t Home = 0x10;
constexpr uint32_t Back = 0x20;

// Controller slots. Slot 0 is the historical right hand (wire-compatible with
// the original single-controller driver); slot 1 is the left hand. A frame's
// `hand` byte selects which physical CF20 sent it, and each slot registers its
// own SteamVR controller with the correct role hint and serial number.
constexpr int HandCount = 2;
constexpr uint8_t HandRight = 0;
constexpr uint8_t HandLeft = 1;
static const char SerialRight[] = "CF20-VIVE-RIGHT";
static const char SerialLeft[] = "CF20-VIVE-LEFT";

static const char* serial_for(uint8_t hand) {
    return hand == HandLeft ? SerialLeft : SerialRight;
}

struct Frame {
    char magic[4];
    uint8_t version;
    uint8_t flags;
    uint8_t hand;      // 0 = right, 1 = left (former reserved byte)
    uint8_t reserved;
    uint32_t session;
    uint32_t sequence;
    uint32_t buttons;
    uint32_t recenter;
    float w, x, y, z;
    float touchX, touchY;
};

struct Reply {
    char magic[4];
    uint8_t version;
    uint8_t flags;
    uint8_t hand;      // echoes the frame's hand slot
    uint8_t reserved;
    uint32_t session;
    uint32_t sequence;
};

static_assert(sizeof(Frame) == 48);
static_assert(sizeof(Reply) == 16);
static_assert(sizeof(vr::DriverPose_t) == 280);

template<class Interface>
Interface* query(vr::IVRDriverContext* context, const char* name) {
    vr::EVRInitError error = vr::VRInitError_None;
    return static_cast<Interface*>(context->GetGenericInterface(name, &error));
}

bool same_string(const char* left, const char* right) {
    if (!left || !right) return false;
    while (*left && *left == *right) {
        ++left;
        ++right;
    }
    return *left == *right;
}

vr::DriverPose_t empty_pose() {
    vr::DriverPose_t pose{};
    pose.qWorldFromDriverRotation.w = 1;
    pose.qDriverFromHeadRotation.w = 1;
    pose.qRotation.w = 1;
    pose.result = vr::TrackingResult_Uninitialized;
    return pose;
}

struct Inputs {
    vr::VRInputComponentHandle_t triggerClick = 0, triggerValue = 0;
    vr::VRInputComponentHandle_t padClick = 0, padTouch = 0, padX = 0, padY = 0;
    vr::VRInputComponentHandle_t grip = 0, menu = 0, system = 0;
    vr::VRInputComponentHandle_t haptic = 0;
};

// One Controller per hand: each owns its device index, input handles and pose.
class Controller final : public vr::ITrackedDeviceServerDriver {
public:
    void SetInterfaces(vr::IVRServerDriverHost* host, vr::IVRProperties* properties,
                       vr::IVRDriverInput* input, vr::IVRDriverLog* log, uint8_t hand) {
        host_ = host;
        props_ = properties;
        input_ = input;
        log_ = log;
        hand_ = hand < HandCount ? hand : HandRight;
    }

    vr::EVRInitError Activate(uint32_t index) override {
        const auto container = props_->TrackedDeviceToPropertyContainer(index);
        const char* serial = serial_for(hand_);
        string_property(container, vr::Prop_TrackingSystemName_String, "CF20");
        property(container, vr::Prop_SerialNumber_String,
                 const_cast<char*>(serial), static_cast<uint32_t>(strlen_local(serial) + 1),
                 vr::k_unStringPropertyTag);
        string_property(container, vr::Prop_ModelNumber_String, "Huawei CF20 (Vive)");
        string_property(container, vr::Prop_ManufacturerName_String, "CF20 Controller");
        string_property(container, vr::Prop_ControllerType_String, "vive_controller");
        string_property(container, vr::Prop_InputProfilePath_String, "{htc}/input/vive_controller_profile.json");
        string_property(container, vr::Prop_RenderModelName_String, "vr_controller_vive_1_5");
        int32_t role = hand_ == HandLeft
            ? vr::TrackedControllerRole_LeftHand
            : vr::TrackedControllerRole_RightHand;
        property(container, vr::Prop_ControllerRoleHint_Int32, &role, sizeof(role), vr::k_unInt32PropertyTag);
        bool wireless = true;
        property(container, vr::Prop_DeviceIsWireless_Bool, &wireless, sizeof(wireless), vr::k_unBoolPropertyTag);

        Inputs inputs{};
        input_->CreateBooleanComponent(container, "/input/trigger/click", &inputs.triggerClick);
        input_->CreateScalarComponent(container, "/input/trigger/value", &inputs.triggerValue,
            vr::VRScalarType_Absolute, vr::VRScalarUnits_NormalizedOneSided);
        input_->CreateBooleanComponent(container, "/input/trackpad/click", &inputs.padClick);
        input_->CreateBooleanComponent(container, "/input/trackpad/touch", &inputs.padTouch);
        input_->CreateScalarComponent(container, "/input/trackpad/x", &inputs.padX,
            vr::VRScalarType_Absolute, vr::VRScalarUnits_NormalizedTwoSided);
        input_->CreateScalarComponent(container, "/input/trackpad/y", &inputs.padY,
            vr::VRScalarType_Absolute, vr::VRScalarUnits_NormalizedTwoSided);
        input_->CreateBooleanComponent(container, "/input/grip/click", &inputs.grip);
        input_->CreateBooleanComponent(container, "/input/application_menu/click", &inputs.menu);
        input_->CreateBooleanComponent(container, "/input/system/click", &inputs.system);
        input_->CreateHapticComponent(container, "/output/haptic", &inputs.haptic);

        AcquireSRWLockExclusive(&lock_);
        index_ = index;
        inputs_ = inputs;
        ReleaseSRWLockExclusive(&lock_);

        if (log_) log_->Log(hand_ == HandLeft ? "CF20 Vive LEFT controller activated."
                                              : "CF20 Vive RIGHT controller activated.");
        return vr::VRInitError_None;
    }

    void Deactivate() override {
        AcquireSRWLockExclusive(&lock_);
        index_ = vr::k_unTrackedDeviceIndexInvalid;
        inputs_ = Inputs{};
        pose_ = empty_pose();
        ReleaseSRWLockExclusive(&lock_);
    }

    // Device index assigned at Activate; used by the provider to exclude our
    // own controllers when looking for an alternate HMD pose anchor.
    uint32_t deviceIndex() const { return index_; }

    void EnterStandby() override {}
    void* GetComponent(const char*) override { return nullptr; }

    void DebugRequest(const char*, char* response, uint32_t size) override {
        if (response && size) response[0] = '\0';
    }

    vr::DriverPose_t GetPose() override {
        AcquireSRWLockShared(&lock_);
        const vr::DriverPose_t result = pose_;
        ReleaseSRWLockShared(&lock_);
        return result;
    }

    bool Update(const vr::DriverPose_t& pose, const Frame* frame) {
        AcquireSRWLockExclusive(&lock_);
        pose_ = pose;
        const uint32_t index = index_;
        const Inputs h = inputs_;
        ReleaseSRWLockExclusive(&lock_);
        if (index == vr::k_unTrackedDeviceIndexInvalid) return false;

        const uint32_t buttons = frame ? frame->buttons : 0;
        const bool contact = frame && (frame->flags & Touching);
        bool_input(h.triggerClick, buttons & Trigger);
        scalar_input(h.triggerValue, (buttons & Trigger) ? 1.f : 0.f);
        bool_input(h.padClick, buttons & Pad);
        bool_input(h.padTouch, contact || (buttons & Pad));
        scalar_input(h.padX, contact ? frame->touchX : 0.f);
        scalar_input(h.padY, contact ? frame->touchY : 0.f);
        bool_input(h.grip, buttons & Grip);
        bool_input(h.menu, buttons & Back);
        bool_input(h.system, buttons & Home);
        host_->TrackedDevicePoseUpdated(index, pose, sizeof(pose));
        return true;
    }

private:
    static size_t strlen_local(const char* text) {
        size_t n = 0;
        while (text[n]) ++n;
        return n;
    }

    void property(vr::PropertyContainerHandle_t container, vr::ETrackedDeviceProperty id,
                  void* data, uint32_t bytes, vr::PropertyTypeTag_t tag) {
        vr::PropertyWrite_t value{};
        value.prop = id;
        value.writeType = vr::PropertyWrite_Set;
        value.pvBuffer = data;
        value.unBufferSize = bytes;
        value.unTag = tag;
        props_->WritePropertyBatch(container, &value, 1);
    }

    template<size_t N>
    void string_property(vr::PropertyContainerHandle_t container, vr::ETrackedDeviceProperty id,
                         const char (&value)[N]) {
        property(container, id, const_cast<char*>(value), N, vr::k_unStringPropertyTag);
    }

    void bool_input(vr::VRInputComponentHandle_t handle, bool value) {
        if (handle) input_->UpdateBooleanComponent(handle, value, 0.);
    }

    void scalar_input(vr::VRInputComponentHandle_t handle, float value) {
        if (handle) input_->UpdateScalarComponent(handle, value, 0.);
    }

    uint8_t hand_ = HandRight;
    RwLock lock_ = nullptr;
    uint32_t index_ = vr::k_unTrackedDeviceIndexInvalid;
    Inputs inputs_{};
    vr::DriverPose_t pose_{};
    vr::IVRServerDriverHost* host_ = nullptr;
    vr::IVRProperties* props_ = nullptr;
    vr::IVRDriverInput* input_ = nullptr;
    vr::IVRDriverLog* log_ = nullptr;
};

// Volatile per-hand state, independent for the two physical CF20s.
struct HandState {
    Frame frame{};
    SocketAddress sender{};
    bool arrived = false;
    bool announced = false;
    bool wasActive = false;
    bool aligned = false;
    uint32_t recenter = 0;
    uint64_t nextTry = 0;
    uint64_t lastFrame = 0;
    uint64_t lastReply = 0;
    double backX = 0, backZ = 1, headingW = 1, headingY = 0;
};

class Provider final : public vr::IServerTrackedDeviceProvider {
public:
    vr::EVRInitError Init(vr::IVRDriverContext* context) override {
        if (!context) return vr::VRInitError_Init_InterfaceNotFound;
        host_ = query<vr::IVRServerDriverHost>(context, vr::IVRServerDriverHost_Version);
        auto* props = query<vr::IVRProperties>(context, vr::IVRProperties_Version);
        auto* input = query<vr::IVRDriverInput>(context, vr::IVRDriverInput_Version);
        log_ = query<vr::IVRDriverLog>(context, vr::IVRDriverLog_Version);
        if (!host_ || !props || !input) return vr::VRInitError_Init_InterfaceNotFound;
        props_ = props;
        for (int hand = 0; hand < HandCount; ++hand)
            controllers_[hand].SetInterfaces(host_, props, input, log_, static_cast<uint8_t>(hand));

        alignas(void*) unsigned char socketData[512]{};
        if (WSAStartup(0x0202, socketData) != 0) return vr::VRInitError_Driver_Failed;
        socketsStarted_ = true;
        listener_ = socket(2, 2, 17);
        const SocketAddress local{2, network_port(Port), Loopback, {}};
        unsigned long nonblocking = 1;
        const int exclusive = 1;
        if (listener_ == InvalidSocket ||
            setsockopt(listener_, 0xffff, -5, reinterpret_cast<const char*>(&exclusive), sizeof(exclusive)) ||
            bind(listener_, &local, sizeof(local)) ||
            ioctlsocket(listener_, static_cast<long>(0x8004667e), &nonblocking)) {
            if (log_) log_->Log("CF20 could not bind UDP loopback port 47620.");
            Cleanup();
            return vr::VRInitError_Driver_Failed;
        }
        if (log_) log_->Log("CF20 Vive driver listening on 127.0.0.1:47620 (dual-hand capable).");
        return vr::VRInitError_None;
    }

    void Cleanup() override {
        for (int hand = 0; hand < HandCount; ++hand) controllers_[hand].Deactivate();
        if (listener_ != InvalidSocket) {
            closesocket(listener_);
            listener_ = InvalidSocket;
        }
        if (socketsStarted_) {
            WSACleanup();
            socketsStarted_ = false;
        }
        for (int hand = 0; hand < HandCount; ++hand) hands_[hand] = HandState{};
    }

    const char* const* GetInterfaceVersions() override { return vr::k_InterfaceVersions; }
    bool ShouldBlockStandbyMode() override { return false; }
    void EnterStandby() override {}
    void LeaveStandby() override {}

    void RunFrame() override {
        if (listener_ == InvalidSocket) return;
        const uint64_t now = GetTickCount64();
        receive(now);

        // The horizontal heading is derived once per frame from the HMD and
        // shared by both hands; only the lateral anchor differs by hand.
        double backX = 0, backZ = 1;
        vr::TrackedDevicePose_t hmd{};
        if (head_pose(hmd)) {
            const auto& m = hmd.mDeviceToAbsoluteTracking.m;
            const double horizontal = m[0][2]*m[0][2] + m[2][2]*m[2][2];
            if (horizontal > 0.001 && horizontal < 1.1) {
                const double inverse = 1.0 / __builtin_sqrt(horizontal);
                backX = m[0][2] * inverse;
                backZ = m[2][2] * inverse;
            }
        }

        for (int hand = 0; hand < HandCount; ++hand) {
            HandState& state = hands_[hand];
            const bool active = state.arrived && (state.frame.flags & Active) && now - state.lastFrame <= 800;
            if (active && !state.announced && now >= state.nextTry) {
                state.nextTry = now + 1000;
                state.announced = host_->TrackedDeviceAdded(
                    serial_for(static_cast<uint8_t>(hand)), vr::TrackedDeviceClass_Controller,
                    &controllers_[hand]);
            }

            bool device = false;
            bool tracking = false;
            if (active && state.announced) {
                const vr::DriverPose_t pose = make_pose(state, static_cast<uint8_t>(hand), backX, backZ);
                device = controllers_[hand].Update(pose, &state.frame);
                tracking = device && pose.poseIsValid;
            } else if (state.wasActive && state.announced) {
                controllers_[hand].Update(empty_pose(), nullptr);
                state.aligned = false;
            }
            state.wasActive = active;

            // Reply once per frame per hand that has ever produced a frame.
            if (state.arrived && (state.lastReply == 0 || now - state.lastReply >= 150)) {
                const Reply reply{{'C', '2', '0', 'A'}, 1,
                    static_cast<uint8_t>((device ? 1 : 0) | (tracking ? 2 : 0)),
                    static_cast<uint8_t>(hand), 0, state.frame.session, state.frame.sequence};
                sendto(listener_, reinterpret_cast<const char*>(&reply), sizeof(reply), 0,
                       &state.sender, sizeof(state.sender));
                state.lastReply = now;
            }
        }
    }

private:
    // HMD is index 0 by OpenVR standard (k_unTrackedDeviceIndex_Hmd). Read it
    // first. In some NOLO/huaweicv1pro setups the head pose at index 0 is not
    // yet valid (or is reported by a non-zero index), so fall back to scanning
    // all devices for one whose class is HMD and whose raw pose is valid.
    // Never use one of our own controller poses as the anchor (circular).
    bool head_pose(vr::TrackedDevicePose_t& out) {
        if (!host_) return false;
        host_->GetRawTrackedDevicePoses(0, &out, 1);
        if (out.bDeviceIsConnected && out.bPoseIsValid) return true;

        // NOTE: this array lives as a Provider member (static storage), not on
        // the stack. TrackedDevicePose_t is large; a 64-entry stack array would
        // require the __chkstk stack probe, which this freestanding (no-CRT)
        // build does not provide, causing an undefined-symbol link error.
        host_->GetRawTrackedDevicePoses(0, allPoses_, vr::k_unMaxTrackedDeviceCount);
        // Prefer a device explicitly tagged HMD. IVRProperties exposes only
        // ReadPropertyBatch (GetProperty lives in the removed helper class).
        if (props_) {
            for (uint32_t i = 0; i < vr::k_unMaxTrackedDeviceCount; ++i) {
                if (!allPoses_[i].bDeviceIsConnected || !allPoses_[i].bPoseIsValid) continue;
                if (i == controllers_[0].deviceIndex() || i == controllers_[1].deviceIndex()) continue;
                auto container = props_->TrackedDeviceToPropertyContainer(static_cast<vr::TrackedDeviceIndex_t>(i));
                int32_t deviceClass = 0;
                vr::PropertyRead_t read{};
                read.prop = vr::Prop_DeviceClass_Int32;
                read.pvBuffer = &deviceClass;
                read.unBufferSize = sizeof(deviceClass);
                props_->ReadPropertyBatch(container, &read, 1);
                if (read.eError == vr::TrackedProp_Success && deviceClass == vr::TrackedDeviceClass_HMD) {
                    out = allPoses_[i];
                    return true;
                }
            }
        }
        // Last resort: any valid, connected pose that is not one of ours.
        for (uint32_t i = 0; i < vr::k_unMaxTrackedDeviceCount; ++i) {
            if (!allPoses_[i].bDeviceIsConnected || !allPoses_[i].bPoseIsValid) continue;
            if (i == controllers_[0].deviceIndex() || i == controllers_[1].deviceIndex()) continue;
            out = allPoses_[i];
            return true;
        }
        return false;
    }

    bool receive(uint64_t now) {
        bool received = false;
        for (int i = 0; i < 64; ++i) {
            char packet[80];
            SocketAddress source{};
            int bytes = sizeof(source);
            const int length = recvfrom(listener_, packet, sizeof(packet), 0, &source, &bytes);
            if (length < 0) break;
            if (length != sizeof(Frame) || source.ipv4 != Loopback) continue;
            Frame next{};
            memcpy(&next, packet, sizeof(next));
            if (next.magic[0] != 'C' || next.magic[1] != 'F' || next.magic[2] != '2' ||
                next.magic[3] != '0' || next.version != 1 || (next.flags & ~7) ||
                next.hand >= HandCount || next.reserved || !next.session ||
                !(next.touchX >= -1.f && next.touchX <= 1.f && next.touchY >= -1.f && next.touchY <= 1.f)) continue;

            HandState& state = hands_[next.hand];
            if (state.arrived && next.session == state.frame.session) {
                const uint32_t advance = next.sequence - state.frame.sequence;
                if (!advance || advance >= 0x80000000u) continue;
            } else {
                state.aligned = false;
                state.lastReply = 0;
            }
            state.frame = next;
            state.sender = source;
            state.arrived = true;
            state.lastFrame = now;
            received = true;
        }
        return received;
    }

    vr::DriverPose_t make_pose(HandState& state, uint8_t hand, double backX, double backZ) {
        vr::DriverPose_t pose = empty_pose();
        pose.deviceIsConnected = true;
        pose.result = vr::TrackingResult_Running_OutOfRange;

        const double w = state.frame.w, x = state.frame.x, y = state.frame.y, z = state.frame.z;
        const double lengthSquared = w*w + x*x + y*y + z*z;
        if (!(state.frame.flags & HasPose) || !(lengthSquared > 0.2 && lengthSquared < 2.5)) return pose;

        vr::TrackedDevicePose_t hmd{};
        if (!head_pose(hmd)) return pose;
        const auto& m = hmd.mDeviceToAbsoluteTracking.m;
        if (!state.aligned || state.recenter != state.frame.recenter) {
            const double cosine = backZ < -1 ? -1 : backZ > 1 ? 1 : backZ;
            state.headingW = __builtin_sqrt((1 + cosine) * 0.5);
            state.headingY = __builtin_sqrt((1 - cosine) * 0.5) * (backX < 0 ? -1 : 1);
            state.recenter = state.frame.recenter;
            state.aligned = true;
        }
        state.backX = backX;
        state.backZ = backZ;

        // A right-hand anchor is estimated at the headset's right-front-below.
        // 位置 = 0.23 * 横向(backZ,-backX) + 0.34 * 前后(backX,backZ)。
        // 左手只把「横向」分量取反，前后深度两手一致；否则左手会被镜像到身后，
        // SteamVR 场景里就只剩右手模型可见。
        const double side = (hand == HandLeft) ? -1.0 : 1.0;
        pose.vecPosition[0] = m[0][3] + 0.23 * backZ * side - 0.34 * backX;
        pose.vecPosition[1] = m[1][3] - 0.22;
        pose.vecPosition[2] = m[2][3] - 0.23 * backX * side - 0.34 * backZ;
        const double inverse = 1.0 / __builtin_sqrt(lengthSquared);
        pose.qRotation = {(state.headingW*w - state.headingY*y) * inverse,
                          (state.headingW*x + state.headingY*z) * inverse,
                          (state.headingW*y + state.headingY*w) * inverse,
                          (state.headingW*z - state.headingY*x) * inverse};
        pose.result = vr::TrackingResult_Running_OK;
        pose.poseIsValid = true;
        return pose;
    }

    Controller controllers_[HandCount]{};
    HandState hands_[HandCount]{};
    // Pose scratch buffer kept in static storage (Provider is a global): a
    // 64-entry stack array would pull in __chkstk, absent in this no-CRT build.
    vr::TrackedDevicePose_t allPoses_[vr::k_unMaxTrackedDeviceCount]{};
    vr::IVRServerDriverHost* host_ = nullptr;
    vr::IVRProperties* props_ = nullptr;
    vr::IVRDriverLog* log_ = nullptr;
    Socket listener_ = InvalidSocket;
    bool socketsStarted_ = false;
};

constinit Provider provider;
} // namespace

extern "C" __declspec(dllexport) void* HmdDriverFactory(const char* interfaceName, int* error) {
    if (same_string(interfaceName, vr::IServerTrackedDeviceProvider_Version)) {
        if (error) *error = vr::VRInitError_None;
        return &provider;
    }
    if (error) *error = vr::VRInitError_Init_InterfaceNotFound;
    return nullptr;
}
