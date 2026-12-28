#pragma once
#include <windows.h>
#include <d3d12.h>
#include <cstdint>
#include <limits>

namespace asar {
struct FacialSlice { uintptr_t buffer; uint32_t offset, length; };
static_assert(sizeof(FacialSlice) == 16);
inline constexpr uint32_t FacialVertexStride = 32, FacialCounterBytes = 4;
inline constexpr uint32_t FacialAllocationCallRva = 0x15f166f, FacialSubmitCallRva = 0x15f167e;
inline bool ValidFacialVertexBytes(uint32_t bytes) noexcept {
    return bytes && bytes <= 16 * 1024 * 1024 - FacialCounterBytes && bytes % FacialVertexStride == 0;
}
inline bool BuildFacialOutputView(uint64_t gpu, uint64_t capacity, uint32_t offset,
    uint32_t bytes, D3D12_STREAM_OUTPUT_BUFFER_VIEW& view) noexcept {
    view = {};
    const uint64_t end = static_cast<uint64_t>(offset) + bytes + FacialCounterBytes;
    if (!gpu || !ValidFacialVertexBytes(bytes) || offset % FacialCounterBytes ||
        end > capacity || gpu > (std::numeric_limits<uint64_t>::max)() - end) return false;
    view = {gpu + offset, bytes, gpu + offset + bytes};
    return true;
}
// The pooled allocation is tracked as STREAM_OUT by Forge after the native
// bind call.  A draw writes the vertex bytes while later consumers read the
// same allocation as vertex input.  Keep the two transitions separate: D3D12
// rejects two transitions of one subresource in a single barrier batch.
inline bool BuildFacialOutputBarrierRoundTrip(ID3D12Resource* resource,
    D3D12_RESOURCE_BARRIER (&barriers)[2]) noexcept {
    if (!resource) return false;
    for (auto& barrier : barriers) {
        barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Transition.pResource = resource;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    }
    barriers[0].Transition.StateBefore = D3D12_RESOURCE_STATE_STREAM_OUT;
    barriers[0].Transition.StateAfter = D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER;
    barriers[1].Transition.StateBefore = D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER;
    barriers[1].Transition.StateAfter = D3D12_RESOURCE_STATE_STREAM_OUT;
    return true;
}
DWORD PrepareFacialDeformation(unsigned char* image) noexcept;
void CommitFacialDeformation() noexcept;
void RollbackFacialDeformation() noexcept;
FacialSlice* __fastcall AllocateFacialOutput(FacialSlice* output, uintptr_t render,
    uint32_t bytes, uint32_t* offset);
uintptr_t __fastcall CompleteFacialDeformation(uintptr_t render, uintptr_t input, uint32_t bytes);
struct FacialDeformationState {
    uint32_t installed, allocations, callbacks, draws, skipped, fault, pipelineChecks, pipelineStatus;
    uint64_t vertices, barrierTransitions;
};
FacialDeformationState ObserveFacialDeformation() noexcept;
}
