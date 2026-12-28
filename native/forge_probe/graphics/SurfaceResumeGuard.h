#pragma once
#include "NativePatchSet.h"
#include <windows.h>
#include <cstdint>

namespace asar {
// Halo5Forge.exe 1.194.6192.2 RVAs verified against IDA DB:
//   0x5E7777  : call sub_152B000 (main loop frame begin; checks return al != 0)
//   0xAD1114  : call sub_152B000 (main_render frame begin; checks return al != 0)
//   0x152B000 : char beginFrame() -> calls 0x152C720 -> 0x152C0E2 ([surface + 0x10])
//   0x60AF788 : qword_7FF7691AF788 (render target table; rows at +8, stride 80, row+64 slots, table+8072 frame slot)
//   0x61415B0 : qword_7FF7692415B0 (active target directory used by sub_1529830(0, 1))
inline constexpr uint32_t MainLoopBeginFrameCallRva = 0x5E7777;
inline constexpr uint32_t MainRenderBeginFrameCallRva = 0xAD1114;
inline constexpr uint32_t RenderBeginFrameRva = 0x152B000;
inline constexpr uint32_t RenderTargetTablePtrRva = 0x60AF788;
inline constexpr uint32_t SwapChainTargetDirectoryPtrRva = 0x61415B0;
inline constexpr uint32_t RenderTargetRowStride = 80;
inline constexpr uint32_t RenderTargetRowCount = 87;
inline constexpr uint32_t RenderSurfaceElementStride = 296;

using PlmSuspendStateQueryFn = uint32_t (WINAPI*)() noexcept;
using PlmSuspendWindowClearFn = void (WINAPI*)() noexcept;

struct SurfaceResumeStats {
    uint64_t guardedSkips{};
    uint64_t suspendStateSkips{};
    uint64_t nullSurfaceSkips{};
    uint64_t resumeClears{};
};

DWORD PrepareSurfaceResumeGuard(unsigned char* image, NativePatchSet& patches);
void CommitSurfaceResumeGuard() noexcept;
void RollbackSurfaceResumeGuard() noexcept;

// Pure evaluation helper reusable by tests without installing code patches.
bool ShouldBeginRenderFrameSafely(
    const unsigned char* image,
    PlmSuspendStateQueryFn queryState = nullptr,
    PlmSuspendWindowClearFn clearWindow = nullptr) noexcept;

SurfaceResumeStats ObserveSurfaceResumeStats() noexcept;
}
