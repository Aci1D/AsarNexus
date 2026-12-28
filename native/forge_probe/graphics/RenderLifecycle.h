#pragma once
#include <windows.h>
#include <cstdint>
namespace asar {
inline constexpr uint32_t RenderSwapRva = 0x29efc40;
inline constexpr size_t RenderSwapBytes = 21;
struct RenderSwapPatch {
    unsigned char* stub{};
    unsigned char original[RenderSwapBytes]{}, patch[RenderSwapBytes]{};
    RUNTIME_FUNCTION unwind{};
    bool registered{}, committed{};
    ~RenderSwapPatch();
};
DWORD PrepareRenderSwapPatch(unsigned char* image, RenderSwapPatch& patch) noexcept;
bool RenderLifecycleUnchanged(const RenderSwapPatch& patch) noexcept;
void CommitRenderSwapPatch(RenderSwapPatch& patch) noexcept;
DWORD RollbackRenderSwapPatch(RenderSwapPatch& patch) noexcept;
// Prepared before the bridge suspends threads. Commit requires the callback
// page to be writable; the bridge restores its original protection afterwards.
DWORD PrepareRenderLifecycle(unsigned char* image) noexcept;
void CommitRenderLifecycle() noexcept;
DWORD RollbackRenderLifecycle() noexcept;
// permitTimeout counts overdue publication waits. Pending roots are retained
// and frame 3 remains denied until publicationReady() confirms completion.
struct RenderLifecycleState { uint32_t callbacks, completed, acquired, active, pending, expected, published, blocked, fault, dependencyBatches, dependencyKeys, permitTimeout, referencedBankKeys, rootlessBankKeys, deferred, flushed, fallback, queued, unownedReleases; };
RenderLifecycleState ObserveRenderLifecycle() noexcept;
// Drain bounded callback observations on the existing native UI tick.
void JournalRenderLifecycle() noexcept;
}
