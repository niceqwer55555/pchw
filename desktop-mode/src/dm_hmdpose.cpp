// dm_hmdpose.cpp
#include "dm_hmdpose.h"
#include "dm_log.h"
#include <stdio.h>
#include <cmath>
#include <string>
#include <vector>

typedef void* (*PFN_Create)();
typedef void* (*PFN_Pose)(void* out);
typedef void  (*PFN_Void)();

static const wchar_t* kCandidates[] = {
    L"C:\\Program\\HwPCVR Assistant\\pcCastScreen",
    L"C:\\Program Files\\HwVRGlassLite\\steamVRDriver\\huaweiVR\\bin\\win64",
    NULL
};

bool DmHmdPose::Start() {
    DmLog("姿态源：开始加载官方 Hmd.dll");
    if (dll) return true;

    // 候选目录：打包版 exe 同目录 → 源码布局的随包驱动目录 → 华为助手注册表 Path → 老硬编码路径。
    // 之前只查两条写死的 C:\ 路径，源码版/自定义目录里明明有 Hmd.dll 却总是“没找到”，
    // 导致官方姿态源永远加载不上，只能退回自研 HID 陀螺。
    std::vector<std::wstring> cands;
    wchar_t exe[MAX_PATH] = {0};
    GetModuleFileNameW(NULL, exe, MAX_PATH);
    wchar_t* slash = wcsrchr(exe, L'\\');
    if (slash) *(slash + 1) = 0;
    std::wstring exeDir(exe);
    cands.push_back(exeDir);
    cands.push_back(exeDir + L"..\\driver\\huaweicv1pro\\bin\\win64\\");
    cands.push_back(exeDir + L"..\\steamVRDriver\\huaweiVR\\bin\\win64\\");
    cands.push_back(exeDir + L"..\\driver\\huaweiVR\\bin\\win64\\");

    HKEY hk = NULL;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"SOFTWARE\\HuaweiPCVRAssistant", 0, KEY_READ, &hk) == ERROR_SUCCESS) {
        wchar_t path[MAX_PATH] = {0};
        DWORD sz = sizeof(path);
        if (RegQueryValueExW(hk, L"Path", NULL, NULL, (LPBYTE)path, &sz) == ERROR_SUCCESS && path[0]) {
            std::wstring root(path);
            if (root[root.size() - 1] != L'\\') root += L'\\';
            cands.push_back(root + L"steamVRDriver\\huaweiVR\\bin\\win64\\");
            cands.push_back(root + L"driver\\huaweiVR\\bin\\win64\\");
        }
        RegCloseKey(hk);
    }
    for (int i = 0; kCandidates[i]; i++) cands.push_back(kCandidates[i]);

    std::wstring dir;
    for (size_t i = 0; i < cands.size(); i++) {
        std::wstring d = cands[i];
        if (!d.empty() && d[d.size() - 1] != L'\\') d += L'\\';
        std::wstring probe = d + L"Hmd.dll";
        if (GetFileAttributesW(probe.c_str()) != INVALID_FILE_ATTRIBUTES) { dir = d; break; }
    }
    if (dir.empty()) { DmLog("姿态源：官方 Hmd.dll 没找到"); return false; }
    DmLog("姿态源：找到 Hmd.dll 目录 %ls", dir.c_str());

    SetDllDirectoryW(dir.c_str());
    SetCurrentDirectoryW(dir.c_str());
    dll = LoadLibraryW(L"Hmd.dll");
    if (!dll) { DmLog("加载 Hmd.dll 失败（err=%lu）", GetLastError()); return false; }

    crtFn = (void*)GetProcAddress(dll, "createHmdDriver");
    rawFn = (void*)GetProcAddress(dll, "getRawPose");
    imuFn = (void*)GetProcAddress(dll, "enableHmdImu");
    if (!rawFn) { DmLog("Hmd.dll 里没有 getRawPose"); return false; }

    if (crtFn) drv = ((PFN_Create)crtFn)();
    if (imuFn) ((PFN_Void)imuFn)();
    DmLog("姿态源：已加载 官方 Hmd.dll (driver=%p rawPose=%p)", drv, rawFn);
    return true;
}

void DmHmdPose::Stop() {
    if (dll) { FreeLibrary(dll); dll = NULL; }
    drv = NULL; rawFn = crtFn = imuFn = NULL; ok = 0;
}

bool DmHmdPose::Read(float* a, float* b, float* c, float* d) {
    if (!rawFn) return false;
    // 官方 getRawPose 写入的字段数量未知，给足空间避免踩栈（曾经用 8 个 float 导致崩溃）
    float buf[64];
    ZeroMemory(buf, sizeof(buf));
    ((PFN_Pose)rawFn)(buf);
    last[0] = buf[0]; last[1] = buf[1]; last[2] = buf[2]; last[3] = buf[3];
    if (a) *a = buf[0];
    if (b) *b = buf[1];
    if (c) *c = buf[2];
    if (d) *d = buf[3];
    // 三个角全是 0 视为没有数据（未连接/未使能）
    bool have = (fabsf(buf[0]) > 0.001f || fabsf(buf[1]) > 0.001f || fabsf(buf[2]) > 0.001f);
    ok = have ? 1 : 0;
    return have;
}

// 官方 getRawPose：11 个 float
//   [0..2] 加速度 m/s²   [3..5] 角速度 rad/s   [6..8] 磁力计 µT   [9] 时间戳 s   [10] 状态
// 依据：Hmd.dll 里 K1=1/9.8（g→m/s²）、K2=π/180（度→弧度）、K3=1e9（ns→s），
//       以及 ./log/imulog.txt 的格式串 accel/gyro/magn/orientation。
bool DmHmdPose::ReadRaw(float acc[3], float gyro[3], float mag[3], float* t, float* status) {
    if (!rawFn) return false;
    float buf[64];
    ZeroMemory(buf, sizeof(buf));
    ((PFN_Pose)rawFn)(buf);

    if (acc)  { acc[0] = buf[0];  acc[1] = buf[1];  acc[2] = buf[2]; }
    if (gyro) { gyro[0] = buf[3]; gyro[1] = buf[4]; gyro[2] = buf[5]; }
    if (mag)  { mag[0] = buf[6];  mag[1] = buf[7];  mag[2] = buf[8]; }
    if (t)    *t = buf[9];
    if (status) *status = buf[10];

    // 加速度模长应接近 9.8（重力）。远离这个量级说明没数据。
    float n = sqrtf(buf[0] * buf[0] + buf[1] * buf[1] + buf[2] * buf[2]);
    bool have = (n > 5.0f && n < 20.0f);
    ok = have ? 1 : 0;
    return have;
}
