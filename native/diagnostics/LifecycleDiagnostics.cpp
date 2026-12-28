#include "RenderDiagnostics.h"
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.ApplicationModel.Core.h>
#include <atomic>
#include <sstream>

extern "C" DWORD WINAPI AsarCaptureEngineEvent(const char*, uint32_t);
namespace {
// 0 = active, 1 = suspending/suspended, 2 = resuming (until swapchain surfaces are ready)
std::atomic<uint32_t> plmSuspendState{0};

void record(const char* eventId, uint32_t fault = 0) noexcept {
    try {
        std::ostringstream event;
        event << "{\"event\":\"" << eventId << "\",\"tick\":" << GetTickCount64()
            << ",\"thread\":" << GetCurrentThreadId() << ",\"hresult\":" << fault << '}';
        const auto text = event.str(); AsarCaptureEngineEvent(text.data(), static_cast<uint32_t>(text.size()));
    } catch (...) {}
}
}
extern "C" __declspec(dllexport) uint32_t WINAPI AsarGetPlmSuspendState() noexcept {
    return plmSuspendState.load(std::memory_order_acquire);
}
extern "C" __declspec(dllexport) BOOL WINAPI AsarIsInPlmSuspendWindow() noexcept {
    return plmSuspendState.load(std::memory_order_acquire) != 0 ? TRUE : FALSE;
}
extern "C" __declspec(dllexport) void WINAPI AsarClearPlmSuspendWindow() noexcept {
    uint32_t resuming = 2;
    plmSuspendState.compare_exchange_strong(resuming, 0, std::memory_order_acq_rel);
}
void asar::InitializeLifecycleDiagnostics() noexcept {
    bool apartment{};
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded); apartment = true;
        winrt::Windows::ApplicationModel::Core::CoreApplication::Suspending([](const auto&, const auto&) {
            plmSuspendState.store(1, std::memory_order_release);
            record("application.suspending");
        });
        winrt::Windows::ApplicationModel::Core::CoreApplication::Resuming([](const auto&, const auto&) {
            plmSuspendState.store(2, std::memory_order_release);
            record("application.resuming");
        });
        record("application.lifecycle-observer-ready");
    } catch (const winrt::hresult_error& error) { record("application.lifecycle-observer-unavailable", static_cast<uint32_t>(error.code().value)); }
    catch (...) { record("application.lifecycle-observer-unavailable", static_cast<uint32_t>(E_FAIL)); }
    if (apartment) winrt::uninit_apartment();
}
