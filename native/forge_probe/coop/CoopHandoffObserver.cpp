#include "CoopHandoffObserver.h"
#include "ImageProfiles.h"
#include "NativePatchSet.h"
#include <cstring>

namespace {
constexpr uint32_t kDedicatedJoinRva = 0x256d4c0;
constexpr uint32_t kCoreEndpointRva = 0x27e3280;
constexpr uint32_t kEndpointResultRva = 0x256d5d2;
constexpr uint32_t kUdpJoinStartedRva = 0x256d601;
constexpr unsigned char kDedicatedJoinEntry[] = {
    0x4c,0x8b,0xdc,0x55,0x56,0x57,0x48,0x83,0xec,0x60
};
constexpr unsigned char kCoreEndpointEntry[] = {
    0x48,0x89,0x5c,0x24,0x20,0x55,0x56,0x57,
    0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57
};
constexpr unsigned char kEndpointResultEntry[] = {
    0x80,0x3e,0x00,0x0f,0x85,0x32,0x01,0x00,0x00,
    0x84,0xc0,0x0f,0x84,0x99,0x00,0x00,0x00
};
constexpr unsigned char kUdpJoinStartedEntry[] = {
    0x48,0x8b,0x05,0xe0,0x5a,0xd1,0x00
};

volatile LONG64 observerDedicatedJoin{};
volatile LONG64 observerCoreEndpoint{};
volatile LONG64 observerEndpointResult{};
volatile LONG64 observerUdpJoinStarted{};
volatile LONG observerLastEndpointSessionByte{};
volatile LONG observerLastEndpointResultAl{};
template <typename T>
bool imageBytesEqual(unsigned char* image,uint32_t rva,const T& expected) noexcept {
    return memcmp(image+rva,expected,sizeof(expected))==0;
}

}

extern "C" uintptr_t g_coopDedicatedJoinResume{};
extern "C" uintptr_t g_coopCoreEndpointResume{};
extern "C" uintptr_t g_coopEndpointResultNonzero{};
extern "C" uintptr_t g_coopEndpointResultZero{};
extern "C" uintptr_t g_coopEndpointResultFallthrough{};
extern "C" uintptr_t g_coopUdpJoinStartedAddress{};
extern "C" uintptr_t g_coopUdpJoinStartedResume{};
extern "C" void CoopDedicatedJoinThunk() noexcept;
extern "C" void CoopCoreEndpointThunk() noexcept;
extern "C" void CoopEndpointResultThunk() noexcept;
extern "C" void CoopUdpJoinStartedThunk() noexcept;

extern "C" void CoopHandoffObserveDedicatedJoin() noexcept {
    InterlockedIncrement64(&observerDedicatedJoin);
}

extern "C" void CoopHandoffObserveCoreEndpoint() noexcept {
    InterlockedIncrement64(&observerCoreEndpoint);
}

extern "C" void CoopHandoffObserveEndpointResult(uint32_t sessionByte,uint32_t resultAl) noexcept {
    InterlockedIncrement64(&observerEndpointResult);
    InterlockedExchange(&observerLastEndpointSessionByte,static_cast<LONG>(sessionByte));
    InterlockedExchange(&observerLastEndpointResultAl,static_cast<LONG>(resultAl));
}

extern "C" void CoopHandoffObserveUdpJoinStarted() noexcept {
    InterlockedIncrement64(&observerUdpJoinStarted);
}

CoopHandoffObserverCounts ReadCoopHandoffObserverCounts() noexcept {
    CoopHandoffObserverCounts output{};
    output.dedicatedJoinEnter=static_cast<uint64_t>(
        InterlockedCompareExchange64(&observerDedicatedJoin,0,0));
    output.coreEndpointEnter=static_cast<uint64_t>(
        InterlockedCompareExchange64(&observerCoreEndpoint,0,0));
    output.endpointResult=static_cast<uint64_t>(
        InterlockedCompareExchange64(&observerEndpointResult,0,0));
    output.udpJoinStarted=static_cast<uint64_t>(
        InterlockedCompareExchange64(&observerUdpJoinStarted,0,0));
    output.lastEndpointSessionByte=static_cast<uint32_t>(
        InterlockedCompareExchange(&observerLastEndpointSessionByte,0,0));
    output.lastEndpointResultAl=static_cast<uint32_t>(
        InterlockedCompareExchange(&observerLastEndpointResultAl,0,0));
    return output;
}

DWORD PrepareCoopHandoffObserver(unsigned char* image,asar::NativePatchSet& patches) noexcept {
    if(!image)return ERROR_INVALID_PARAMETER;
    if(!asar::profiles::MatchesAmd64Pe(image, asar::profiles::kForgeExe))
        return ERROR_REVISION_MISMATCH;
    if(!imageBytesEqual(image,kDedicatedJoinRva,kDedicatedJoinEntry)||
        !imageBytesEqual(image,kCoreEndpointRva,kCoreEndpointEntry)||
        !imageBytesEqual(image,kEndpointResultRva,kEndpointResultEntry)||
        !imageBytesEqual(image,kUdpJoinStartedRva,kUdpJoinStartedEntry))
        return ERROR_REVISION_MISMATCH;

    // The exact instruction arrays above bind the RIP-relative destinations.
    const auto* endpointNonzero=image+0x256d70d;
    const auto* endpointZero=image+0x256d67c;
    const auto* udpAddress=image+0x32830e8;

    g_coopDedicatedJoinResume=reinterpret_cast<uintptr_t>(image+kDedicatedJoinRva+sizeof(kDedicatedJoinEntry));
    g_coopCoreEndpointResume=reinterpret_cast<uintptr_t>(image+kCoreEndpointRva+sizeof(kCoreEndpointEntry));
    g_coopEndpointResultNonzero=reinterpret_cast<uintptr_t>(endpointNonzero);
    g_coopEndpointResultZero=reinterpret_cast<uintptr_t>(endpointZero);
    g_coopEndpointResultFallthrough=reinterpret_cast<uintptr_t>(image+kEndpointResultRva+sizeof(kEndpointResultEntry));
    g_coopUdpJoinStartedAddress=reinterpret_cast<uintptr_t>(udpAddress);
    g_coopUdpJoinStartedResume=reinterpret_cast<uintptr_t>(image+kUdpJoinStartedRva+sizeof(kUdpJoinStartedEntry));

    try {
        DWORD error=patches.Redirect(image+kDedicatedJoinRva,
            std::span<const unsigned char>(kDedicatedJoinEntry,sizeof(kDedicatedJoinEntry)),
            reinterpret_cast<const void*>(&CoopDedicatedJoinThunk));
        if(!error)error=patches.Redirect(image+kCoreEndpointRva,
            std::span<const unsigned char>(kCoreEndpointEntry,sizeof(kCoreEndpointEntry)),
            reinterpret_cast<const void*>(&CoopCoreEndpointThunk));
        if(!error)error=patches.Redirect(image+kEndpointResultRva,
            std::span<const unsigned char>(kEndpointResultEntry,sizeof(kEndpointResultEntry)),
            reinterpret_cast<const void*>(&CoopEndpointResultThunk));
        if(!error)error=patches.Redirect(image+kUdpJoinStartedRva,
            std::span<const unsigned char>(kUdpJoinStartedEntry,sizeof(kUdpJoinStartedEntry)),
            reinterpret_cast<const void*>(&CoopUdpJoinStartedThunk));
        if(error)return error;
    } catch(...) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    return ERROR_SUCCESS;
}
