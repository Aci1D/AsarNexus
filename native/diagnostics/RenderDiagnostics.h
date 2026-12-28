#pragma once
#include <windows.h>
#include <d3d12.h>
#include <cstdint>
#include <string>

namespace asar {
inline constexpr uint32_t GraphicsObservationFlagMatched = 1u;
// A synchronous, read-only observation. No COM object or borrowed pointer is retained.
struct GraphicsObservation {
    uint32_t size, version;
    HRESULT status;
    uint32_t flags;
    ID3D12Device* device;
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* descriptor;
    const void* source;
    uint32_t sourceBytes, auxiliaryBytes;
    const void* auxiliary;
};
static_assert(sizeof(GraphicsObservation) == 56);
using CaptureGraphics = DWORD(WINAPI*)(const GraphicsObservation*);
// Forge's version-checked bridge supplies borrowed pointers synchronously.
// Phase 1 observes release, phase 2 observes the completed reload.
struct MaterialObservation {
    uint32_t size, version, phase, reserved;
    const void* material;
    const void* bank;
};
static_assert(sizeof(MaterialObservation) == 32);
using CaptureMaterial = DWORD(WINAPI*)(const MaterialObservation*);
using CaptureEngine = DWORD(WINAPI*)(const char*, uint32_t);
// 0 registers the main device; 1 observes resource creation; 2 is the monitor.
struct GpuObservation {
    uint32_t size, version, operation, reserved;
    HRESULT status;
    uint32_t padding;
    ID3D12Device* device;
    const D3D12_RESOURCE_DESC* resource;
    const D3D12_HEAP_PROPERTIES* heap;
    uint32_t heapFlags, initialState;
    const void* caller;
};
static_assert(sizeof(GpuObservation) == 64);
using CaptureGpu = DWORD(WINAPI*)(const GpuObservation*);
void RegisterGraphicsDevice(ID3D12Device*) noexcept;
void PollGraphicsDevice() noexcept;
bool ShouldEnableDredFromEnvironment() noexcept;
// Best-effort DRED settings before/near device creation. Soft-fails if unavailable.
HRESULT EnableDeviceRemovedExtendedData() noexcept;
DWORD WriteDiagnosticEvent(const char*, uint32_t) noexcept;
void InitializeRenderJournal(const std::wstring& path, bool game = false);
DWORD InstallExitDiagnostics();
void InitializeLifecycleDiagnostics() noexcept;
}
