#pragma once
#include <stdint.h>

// Small Win64 ABI declarations for the system functions used by the driver.
using Socket = uintptr_t;

struct SocketAddress {
    uint16_t family;
    uint16_t port;
    uint32_t ipv4;
    uint8_t padding[8];
};

static_assert(sizeof(SocketAddress) == 16);

using RwLock = void*;

extern "C" {
__declspec(dllimport) int __stdcall WSAStartup(uint16_t version, void* data);
__declspec(dllimport) int __stdcall WSACleanup();
__declspec(dllimport) Socket __stdcall socket(int family, int type, int protocol);
__declspec(dllimport) int __stdcall bind(Socket s, const SocketAddress* address, int size);
__declspec(dllimport) int __stdcall ioctlsocket(Socket s, long request, unsigned long* value);
__declspec(dllimport) int __stdcall setsockopt(Socket s, int level, int option, const char* value, int size);
__declspec(dllimport) int __stdcall recvfrom(Socket s, char* data, int size, int flags, SocketAddress* address, int* addressSize);
__declspec(dllimport) int __stdcall sendto(Socket s, const char* data, int size, int flags, const SocketAddress* address, int addressSize);
__declspec(dllimport) int __stdcall closesocket(Socket s);

__declspec(dllimport) uint64_t __stdcall GetTickCount64();
__declspec(dllimport) void __stdcall AcquireSRWLockExclusive(RwLock*);
__declspec(dllimport) void __stdcall ReleaseSRWLockExclusive(RwLock*);
__declspec(dllimport) void __stdcall AcquireSRWLockShared(RwLock*);
__declspec(dllimport) void __stdcall ReleaseSRWLockShared(RwLock*);
}

constexpr Socket InvalidSocket = static_cast<Socket>(-1);
constexpr uint32_t Loopback = 0x0100007f;

constexpr uint16_t network_port(uint16_t port) {
    return static_cast<uint16_t>((port << 8) | (port >> 8));
}
