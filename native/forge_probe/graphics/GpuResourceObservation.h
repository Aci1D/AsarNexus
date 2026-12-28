#pragma once
#include "RenderDiagnostics.h"

namespace asar {
using CommittedCreate = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_HEAP_PROPERTIES*, D3D12_HEAP_FLAGS,
    const D3D12_RESOURCE_DESC*, D3D12_RESOURCE_STATES, const D3D12_CLEAR_VALUE*, REFIID, void**);
inline void CaptureGpuSafely(CaptureGpu capture, const GpuObservation& value) noexcept {
    __try { (void)capture(&value); } __except(EXCEPTION_EXECUTE_HANDLER) {}
}
inline HRESULT ObserveCommittedResource(CommittedCreate original, CaptureGpu (*currentObserver)() noexcept, ID3D12Device* device,
    const D3D12_HEAP_PROPERTIES* heap, D3D12_HEAP_FLAGS flags, const D3D12_RESOURCE_DESC* desc,
    D3D12_RESOURCE_STATES initial, const D3D12_CLEAR_VALUE* clear, REFIID iid, void** result, const void* caller) {
    // Invoke the native API exactly once; preserve its output and HRESULT,
    // including S_FALSE validation calls that intentionally return no resource.
    const auto status = original(device, heap, flags, desc, initial, clear, iid, result);
    if (SUCCEEDED(status)) return status;

    const auto incoming = GetLastError();
    if (const auto capture = currentObserver()) {
        const GpuObservation value{sizeof(value), 1, 1, 0, status, 0, device, desc, heap,
            static_cast<uint32_t>(flags), static_cast<uint32_t>(initial), caller};
        CaptureGpuSafely(capture, value);
    }
    SetLastError(incoming);
    return status;
}
}
