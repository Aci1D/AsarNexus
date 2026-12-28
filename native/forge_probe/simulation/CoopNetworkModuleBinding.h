#pragma once
#include <windows.h>
#include <cstdint>

namespace asar {
class NativePatchSet;

struct CoopNetworkModuleBindingStats {
    uint64_t observedCount;
    uint64_t reboundCount;
    uint32_t lastMapId;
    uint32_t lastTargetSize;
};

// S7: Rebind DS-side network module stacks (e.g. 75160-3) at 0x11018C0 back to
// Forge's already-registered PC module stack across all campaign missions when
// CoopSession permits dedicated dispatch.
DWORD PrepareCoopNetworkModuleBinding(unsigned char* image, NativePatchSet& patches) noexcept;
void CommitCoopNetworkModuleBinding() noexcept;
void RollbackCoopNetworkModuleBinding() noexcept;
bool CoopNetworkModuleBindingReady() noexcept;
void CoopNetworkModuleBindingSnapshot(CoopNetworkModuleBindingStats& stats) noexcept;
}
