#include "RenderDiagnostics.h"
#include "ExceptionDiagnostics.h"
#include "DredObservation.h"
#include <d3d12sdklayers.h>
#include <atomic>
#include <sstream>

namespace {
std::atomic<ID3D12Device*> mainDevice{};
std::atomic<HRESULT> lastReason{S_OK};
std::atomic<bool> dredRecorded{};
std::atomic_flag dredBusy = ATOMIC_FLAG_INIT;
std::atomic<uint32_t> dredAttempts{};
// Only a successfully registered COM device is queried; observation faults do
// not replace the caller's HRESULT or become game faults.
HRESULT reason(ID3D12Device* device) noexcept {
    __try { return device ? device->GetDeviceRemovedReason() : S_OK; }
    __except(EXCEPTION_EXECUTE_HANDLER) { return E_UNEXPECTED; }
}
HRESULT queryDred(ID3D12Device* device, ID3D12DeviceRemovedExtendedData** result) noexcept {
    if (result) *result = nullptr;
    if (!device || !result) return E_INVALIDARG;
    __try {
        auto** table = *reinterpret_cast<void***>(device);
        if (!table || !table[0]) return E_NOINTERFACE;
        using Query = HRESULT(STDMETHODCALLTYPE*)(void*, REFIID, void**);
        return reinterpret_cast<Query>(table[0])(device, __uuidof(ID3D12DeviceRemovedExtendedData), reinterpret_cast<void**>(result));
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return E_UNEXPECTED; }
}
void outputs(ID3D12DeviceRemovedExtendedData* dred, D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT* breadcrumbs,
    D3D12_DRED_PAGE_FAULT_OUTPUT* pageFault, HRESULT* breadcrumbStatus, HRESULT* pageFaultStatus) noexcept {
    __try {
        *breadcrumbStatus = dred->GetAutoBreadcrumbsOutput(breadcrumbs);
        *pageFaultStatus = dred->GetPageFaultAllocationOutput(pageFault);
    } __except (EXCEPTION_EXECUTE_HANDLER) { *breadcrumbStatus = E_UNEXPECTED; *pageFaultStatus = E_UNEXPECTED; }
}
void releaseDred(ID3D12DeviceRemovedExtendedData* dred) noexcept {
    __try { if (dred) dred->Release(); } __except (EXCEPTION_EXECUTE_HANDLER) {}
}
void recordDred(ID3D12Device* device, HRESULT removed) noexcept {
    if (!device || dredRecorded.load() || dredBusy.test_and_set()) return;
    ID3D12DeviceRemovedExtendedData* dred{};
    try {
        const auto attempt = ++dredAttempts;
        const auto query = queryDred(device, &dred);
        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT breadcrumbs{};
        D3D12_DRED_PAGE_FAULT_OUTPUT pageFault{};
        HRESULT breadcrumbStatus = E_NOINTERFACE, pageFaultStatus = E_NOINTERFACE;
        if (SUCCEEDED(query) && dred) outputs(dred, &breadcrumbs, &pageFault, &breadcrumbStatus, &pageFaultStatus);
        // Independent bounded events avoid dropping a large breadcrumb array.
        // Partial batches can repeat on retry; attempt + index identify them.
        auto emit = [](const std::string& value) {
            return value.size() <= 4096 && asar::WriteDiagnosticEvent(value.c_str(), static_cast<uint32_t>(value.size())) == ERROR_SUCCESS;
        };
        LARGE_INTEGER qpc{}; QueryPerformanceCounter(&qpc);
        std::ostringstream out;
        out << "{\"event\":\"render.dred\",\"attempt\":" << attempt << ",\"tid\":" << GetCurrentThreadId()
            << ",\"qpc\":" << qpc.QuadPart << ",\"device\":" << reinterpret_cast<uintptr_t>(device)
            << ",\"queryStatus\":" << static_cast<uint32_t>(query) << ",\"deviceRemovedReason\":" << static_cast<uint32_t>(removed)
            << ",\"breadcrumbsStatus\":" << static_cast<uint32_t>(breadcrumbStatus) << ",\"pageFaultStatus\":" << static_cast<uint32_t>(pageFaultStatus)
            << ",\"pageFaultVA\":" << pageFault.PageFaultVA << '}';
        bool saved = emit(out.str());
        if (saved && SUCCEEDED(breadcrumbStatus)) saved = asar::dred::breadcrumbs(breadcrumbs.pHeadAutoBreadcrumbNode, attempt, emit);
        if (saved && SUCCEEDED(pageFaultStatus)) saved = asar::dred::allocations(pageFault.pHeadExistingAllocationNode, "existing", attempt, emit) &&
            asar::dred::allocations(pageFault.pHeadRecentFreedAllocationNode, "recently-freed", attempt, emit);
        if (saved) saved = emit("{\"event\":\"render.dred-complete\",\"attempt\":" + std::to_string(attempt) + "}");
        if (saved) dredRecorded.store(true);
    } catch (...) {}
    releaseDred(dred);
    dredBusy.clear();
}
}
namespace {
struct DredEnableResult {
    HRESULT getStatus;
    HRESULT breadcrumbsStatus;
    HRESULT pageFaultStatus;
    HRESULT watsonStatus;
};
DredEnableResult applyDredSettings() noexcept {
    DredEnableResult result{E_NOINTERFACE, E_FAIL, E_FAIL, E_FAIL};
    ID3D12DeviceRemovedExtendedDataSettings* settings{};
    __try {
        result.getStatus = D3D12GetDebugInterface(__uuidof(ID3D12DeviceRemovedExtendedDataSettings), reinterpret_cast<void**>(&settings));
        if (SUCCEEDED(result.getStatus) && settings) {
            settings->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            result.breadcrumbsStatus = S_OK;
            settings->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            result.pageFaultStatus = S_OK;
            settings->SetWatsonDumpEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            result.watsonStatus = S_OK;
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result.getStatus = E_UNEXPECTED;
        result.breadcrumbsStatus = E_UNEXPECTED;
        result.pageFaultStatus = E_UNEXPECTED;
        result.watsonStatus = E_UNEXPECTED;
    }
    if (settings) {
        __try { settings->Release(); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
    return result;
}
}
bool asar::ShouldEnableDredFromEnvironment() noexcept {
    wchar_t value[2]{};
    return GetEnvironmentVariableW(L"ASARNEXUS_ENABLE_DRED", value, 2) == 1 && value[0] == L'1';
}

HRESULT asar::EnableDeviceRemovedExtendedData() noexcept {
    // Idempotent: settings must stick for the process; emit one journal line.
    static std::atomic<int> attempted{0};
    static std::atomic<HRESULT> cached{E_PENDING};
    int expected = 0;
    if (!attempted.compare_exchange_strong(expected, 1)) return cached.load();
    const auto applied = applyDredSettings();
    try {
        LARGE_INTEGER qpc{}; QueryPerformanceCounter(&qpc);
        std::ostringstream out;
        out << "{\"event\":\"render.dred-enable\",\"tid\":" << GetCurrentThreadId()
            << ",\"qpc\":" << qpc.QuadPart
            << ",\"getDebugInterface\":" << static_cast<uint32_t>(applied.getStatus)
            << ",\"autoBreadcrumbs\":" << static_cast<uint32_t>(applied.breadcrumbsStatus)
            << ",\"pageFault\":" << static_cast<uint32_t>(applied.pageFaultStatus)
            << ",\"watson\":" << static_cast<uint32_t>(applied.watsonStatus) << '}';
        const auto line = out.str();
        (void)asar::WriteDiagnosticEvent(line.c_str(), static_cast<uint32_t>(line.size()));
    } catch (...) {}
    cached.store(applied.getStatus);
    return applied.getStatus;
}
extern "C" __declspec(dllexport) HRESULT WINAPI AsarEnableDeviceRemovedExtendedData() {
    const auto incoming = GetLastError();
    const auto status = asar::EnableDeviceRemovedExtendedData();
    SetLastError(incoming);
    return status;
}
void asar::RegisterGraphicsDevice(ID3D12Device* device) noexcept {
    if (!device || mainDevice.load()) return;
    __try {
        device->AddRef(); ID3D12Device* expected{};
        if (!mainDevice.compare_exchange_strong(expected, device)) device->Release();
        // The diagnostics DLL is never unloaded. This reference keeps the
        // monitored device valid throughout the worker's lifetime.
    } __except(EXCEPTION_EXECUTE_HANDLER) {}
}
void asar::PollGraphicsDevice() noexcept {
    const auto device = mainDevice.load(); if (!device) return;
    const auto status = reason(device);
    if (SUCCEEDED(status)) return;
    recordDred(device, status); // Retry even if removed-reason telemetry was saved.
    if (lastReason.load() == status) return;
    GpuObservation v{sizeof(v), 1, 2, 0, status, 0, device, nullptr, nullptr, 0, 0, nullptr};
    if (RecordGpuObservation(v, status)) lastReason.store(status);
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarObserveGpuCall(const asar::GpuObservation* request) {
    asar::GpuObservation v{}; SIZE_T read{};
    if (!request || !ReadProcessMemory(GetCurrentProcess(), request, &v, sizeof(v), &read) || read != sizeof(v) ||
        v.size != sizeof(v) || v.version != 1 || v.operation > 1 || v.reserved || v.padding || !v.device) return ERROR_INVALID_PARAMETER;
    const auto incoming = GetLastError();
    if (v.operation == 0) asar::RegisterGraphicsDevice(v.device);
    else if (FAILED(v.status)) {
        const auto removed = reason(v.device);
        if (FAILED(removed)) recordDred(v.device, removed); // Before a secondary AV.
        asar::RecordGpuObservation(v, removed);
    }
    SetLastError(incoming); return ERROR_SUCCESS;
}
