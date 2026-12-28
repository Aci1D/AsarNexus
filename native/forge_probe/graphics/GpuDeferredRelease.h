#pragma once

#include <windows.h>
#include <unknwn.h>
#include <array>
#include <cstdint>

struct ID3D12Fence;

namespace asar {

struct GpuDeferredReleaseState {
    uint32_t installed{}, pending{}, released{}, overflow{};
    uint32_t fenced{}, gpuWaits{}, unsafe{};
    uint64_t frame{}, gpuWaitMs{};
};

// One FIFO. Frame end tags aged entries with the native submission value and
// makes the completed prefix available to the worker.
class GpuDeferredReleaseQueue {
public:
    static constexpr uint64_t Frames = 4;
    static constexpr size_t MaxHeld = 4096;

    explicit GpuDeferredReleaseQueue(size_t maximum = MaxHeld) noexcept;
    bool Reset() noexcept;
    bool HoldOwned(IUnknown* resource) noexcept;
    bool EndFrame(uint64_t submitted, uint64_t completed, bool fenced, uint64_t now) noexcept;
    uint32_t DrainReady() noexcept;
    void Stop() noexcept;
    GpuDeferredReleaseState Observe() noexcept;

private:
    struct Entry {
        IUnknown* resource{};
        uint64_t retireAt{}, submission{};
    };

    void StopLocked() noexcept;

    SRWLOCK lock_ = SRWLOCK_INIT;
    const size_t capacity_;
    std::array<Entry, MaxHeld> entries_{};
    uint64_t head_{}, ready_{}, tagged_{}, tail_{};
    uint64_t waitStarted_{};
    bool stopping_{}, waiting_{};
    GpuDeferredReleaseState state_{};
};

inline constexpr uint32_t GpuDestroyRva = 0x157a5d0;
inline constexpr uint32_t GpuFrameEndCallRva = 0x152b2bb;
inline constexpr uint32_t GpuFrameEndStubRva = 0x1523ad0;

using GpuResourceDestroyFn = void(__fastcall*)(void*);
bool ShouldDeferGpuResourceRelease(IUnknown* resource) noexcept;
void HandleGpuResourceDestroy(void* wrapper, GpuResourceDestroyFn original, GpuDeferredReleaseQueue& target) noexcept;

struct GpuDeferredReleasePatch {
    unsigned char* image{};
    unsigned char* trampoline{};
    HANDLE wake{}, thread{};
    ID3D12Fence* fence{};
    std::array<unsigned char, 16> destroyBefore{}, stubBefore{};
    std::array<unsigned char, 5> callBefore{};
    bool prepared{}, installed{}, workerStarted{};
};

DWORD PrepareGpuDeferredRelease(unsigned char* image, GpuDeferredReleasePatch& patch) noexcept;
bool GpuDeferredReleaseUnchanged(const GpuDeferredReleasePatch& patch) noexcept;
DWORD CommitGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept;
// Restore code under the existing patch transaction. Abandon joins the worker
// after sibling threads resume.
DWORD RollbackGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept;
void AbandonGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept;
bool GpuDeferredReleasePatchContains(uintptr_t image, uintptr_t rip) noexcept;
GpuDeferredReleaseState ObserveGpuDeferredRelease() noexcept;

}
