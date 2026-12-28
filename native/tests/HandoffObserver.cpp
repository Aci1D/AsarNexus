#include "NativeTests.h"
#include "CoopHandoffObserver.h"

extern "C" uintptr_t g_coopDedicatedJoinResume;
extern "C" uintptr_t g_coopCoreEndpointResume;
extern "C" uintptr_t g_coopEndpointResultNonzero;
extern "C" uintptr_t g_coopEndpointResultZero;
extern "C" uintptr_t g_coopEndpointResultFallthrough;
extern "C" uintptr_t g_coopUdpJoinStartedAddress;
extern "C" uintptr_t g_coopUdpJoinStartedResume;
extern "C" unsigned CoopDedicatedJoinThunk() noexcept;
extern "C" unsigned CoopCoreEndpointThunk() noexcept;
extern "C" unsigned TestEndpointResult(const unsigned char*, unsigned) noexcept;
extern "C" uintptr_t TestUdpStarted() noexcept;
extern "C" void ReturnDedicatedJoin(), ReturnCoreEndpoint(), ReturnEndpointResult(), ReturnUdpStarted();

void TestHandoffObserver() {
    g_coopDedicatedJoinResume = reinterpret_cast<uintptr_t>(&ReturnDedicatedJoin);
    g_coopCoreEndpointResume = reinterpret_cast<uintptr_t>(&ReturnCoreEndpoint);
    g_coopEndpointResultNonzero = reinterpret_cast<uintptr_t>(&ReturnEndpointResult);
    g_coopEndpointResultZero = reinterpret_cast<uintptr_t>(&ReturnEndpointResult);
    g_coopEndpointResultFallthrough = reinterpret_cast<uintptr_t>(&ReturnEndpointResult);
    const uintptr_t target = 0x8877665544332211ull;
    g_coopUdpJoinStartedAddress = reinterpret_cast<uintptr_t>(&target);
    g_coopUdpJoinStartedResume = reinterpret_cast<uintptr_t>(&ReturnUdpStarted);
    const auto before = ReadCoopHandoffObserverCounts();
    const unsigned char empty = 0, existing = 7;
    check(CoopDedicatedJoinThunk() == 1 && CoopCoreEndpointThunk() == 2,
        "Entry thunks preserve x64 call alignment and resume with replayed prologues");
    check(TestEndpointResult(&empty, 0) == 0 && TestEndpointResult(&empty, 1) == 1 &&
        TestEndpointResult(&existing, 2) == 2 && TestUdpStarted() == target,
        "Mid-function thunks preserve x64 call alignment, branch inputs and UDP address load");
    const auto after = ReadCoopHandoffObserverCounts();
    check(after.dedicatedJoinEnter == before.dedicatedJoinEnter + 1 &&
        after.coreEndpointEnter == before.coreEndpointEnter + 1 && after.endpointResult == before.endpointResult + 3 &&
        after.udpJoinStarted == before.udpJoinStarted + 1 && after.lastEndpointSessionByte == 7 &&
        after.lastEndpointResultAl == 2, "All four Action 37 observer counts report actual calls");
}
