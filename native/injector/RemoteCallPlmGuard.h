#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace asar {
inline constexpr wchar_t ForgePackageFullName[] = L"Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe";

enum class PlmExecutionState : int32_t {
    Unknown = 0,
    Running = 1,
    Suspending = 2,
    Suspended = 3,
    Terminated = 4
};

struct ForgeExecutionSnapshot {
    bool stateKnown{};
    int32_t executionState{};
    HRESULT queryHresult{S_OK};
    HRESULT enableHresult{S_OK};
    HRESULT resumeHresult{S_OK};
    bool exemptionAcquired{};
};

struct PlmPackageOps {
    HRESULT (*getState)(const wchar_t* packageFullName, int32_t* state, void* context) noexcept {};
    HRESULT (*enableDebugging)(const wchar_t* packageFullName, void* context) noexcept {};
    HRESULT (*resume)(const wchar_t* packageFullName, void* context) noexcept {};
    void* context{};
};

using RemoteCallInvokeFn = DWORD (*)(
    HANDLE process,
    uintptr_t function,
    const void* bytes,
    size_t length,
    std::vector<unsigned char>* response,
    void* context);

// Inspects UWP PLM state and attempts to resume if suspended or suspending.
// Returns ERROR_SUCCESS when ready, ERROR_PROCESS_IS_PROTECTED when still suspended,
// or ERROR_PROCESS_ABORTED if the package has terminated.
DWORD WaitOrResumePackageRunning(
    const wchar_t* packageFullName,
    const PlmPackageOps& ops,
    bool enableExemption,
    DWORD maxWaitMs,
    ForgeExecutionSnapshot* snapshot = nullptr) noexcept;

// Preflights target UWP suspension before invoking VirtualAllocEx / CreateRemoteThread.
// If the target remains suspended after a single Resume attempt, never invokes remoteCall
// and populates response error offset (+12) with ERROR_PROCESS_IS_PROTECTED.
DWORD GuardedRemoteCall(
    HANDLE process,
    uintptr_t function,
    const void* bytes,
    size_t length,
    std::vector<unsigned char>* response,
    const wchar_t* packageFullName,
    const PlmPackageOps* preflightOps,
    RemoteCallInvokeFn invoke,
    void* invokeContext = nullptr);

void* AcquireForgePlmExemption(ForgeExecutionSnapshot* snapshot = nullptr) noexcept;
HRESULT ReleaseForgePlmExemption(void* hold, bool targetStillAlive = false) noexcept;
DWORD EnsureForgeExecutionRunning(bool autoResume, DWORD maxWaitMs, ForgeExecutionSnapshot* snapshot = nullptr) noexcept;
HRESULT ReleaseForgePackageDebuggingIdempotent() noexcept;
const PlmPackageOps& DefaultComPlmOps() noexcept;
}
