#include <windows.h>
#include <appmodel.h>
#include <objbase.h>
#include <cstdint>
#include <string>
#include <array>
#include <algorithm>
#include <atomic>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.ApplicationModel.Core.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.Core.h>
#include "ProbeProtocol.h"
#include "ProbePipeWorker.h"
#include "CampaignDisplay.h"
#include "PerfOverlay.h"
#include "NativeDisplayWindow.h"
#include "CoopBridge.h"
#include "CoopUpdateService.h"
#include "StorageReadinessProbe.h"
#include "TmsClientBridge.h"
DWORD SourceRegistryRequest(ProbeFrame& frame) noexcept;

namespace {
class ScopedMtaApartment {
public:
    ScopedMtaApartment() : result_(CoInitializeEx(nullptr, COINIT_MULTITHREADED)) {
        if (result_ != RPC_E_CHANGED_MODE) winrt::check_hresult(result_);
    }

    ScopedMtaApartment(const ScopedMtaApartment&) = delete;
    ScopedMtaApartment& operator=(const ScopedMtaApartment&) = delete;

    ~ScopedMtaApartment() {
        if (result_ == S_OK || result_ == S_FALSE) CoUninitialize();
    }

private:
    HRESULT result_;
};
}

// Read-only operations remain independent of explicitly requested campaign bridge operations.
static std::atomic<uint32_t> windowState{}, windowError{}, windowVisible{}, windowStage{};
static bool windowSensors{}; // Accessed only in the owning UI apartment.
static void windowFailed(HRESULT error) { windowError.store(static_cast<uint32_t>(error)); windowState.store(3); }
static void attachWindowSensors(const winrt::Windows::UI::Core::CoreWindow& window) {
    if (windowSensors) return;
    window.VisibilityChanged([](const auto&, const auto& args) { windowVisible.store(args.Visible() ? 1u : 0u); });
    window.KeyDown([](const winrt::Windows::UI::Core::CoreWindow& sender,
                      const winrt::Windows::UI::Core::KeyEventArgs& args) {
        const auto status = args.KeyStatus();
        constexpr auto kDown = winrt::Windows::UI::Core::CoreVirtualKeyStates::Down;
        const bool barePress = !status.WasKeyDown && !status.IsMenuKeyDown &&
            (sender.GetKeyState(winrt::Windows::System::VirtualKey::Menu) & kDown) != kDown &&
            (sender.GetKeyState(winrt::Windows::System::VirtualKey::Control) & kDown) != kDown &&
            (sender.GetKeyState(winrt::Windows::System::VirtualKey::Shift) & kDown) != kDown;
        if (barePress && asar::ShouldTogglePerfOverlayKey(static_cast<uint32_t>(args.VirtualKey()))) {
            asar::CyclePerfOverlayMode(); // Never set args.Handled(true)!
        }
    });
    windowSensors = true;
}
void asar::EnsureCoreWindowSensors() noexcept {
    try {
        const ScopedMtaApartment apartment;
        const auto dispatcher = winrt::Windows::ApplicationModel::Core::CoreApplication::MainView().Dispatcher();
        (void)dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, [] {
            try {
                if (const auto window = winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread()) {
                    attachWindowSensors(window);
                }
            } catch (...) {}
        });
    } catch (...) {}
}
static void activateGameWindow() {
    try {
        windowStage.store(1);
        const auto dispatcher = winrt::Windows::ApplicationModel::Core::CoreApplication::MainView().Dispatcher();
        windowStage.store(2);
        const auto action = dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, [] {
            try {
                windowStage.store(3);
                // Resolve the window in its owning apartment, without carrying a
                // view proxy from the preparation thread into the UI callback.
                const auto window = winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread();
                if (!window) { windowFailed(E_UNEXPECTED); return; }
                attachWindowSensors(window);
                windowStage.store(4); window.Activate();
                windowStage.store(5); windowVisible.store(window.Visible() ? 1u : 0u);
                windowState.store(2);
            } catch (const winrt::hresult_error& e) { windowFailed(e.code().value); }
            catch (...) { windowFailed(E_FAIL); }
        });
        action.Completed([](const auto& operation, const auto status) {
            if (status != winrt::Windows::Foundation::AsyncStatus::Completed) {
                try { operation.GetResults(); }
                catch (const winrt::hresult_error& e) { windowFailed(e.code().value); }
                catch (...) { windowFailed(E_FAIL); }
            }
        });
    } catch (const winrt::hresult_error& e) { windowFailed(e.code().value); }
    catch (...) { windowFailed(E_FAIL); }
}
// Pure metadata: package verification can check this ABI without a game or hooks.
extern "C" __declspec(dllexport) uint64_t WINAPI AsarProbeDisplayContract() noexcept {
    return asar::DisplayProtocolContract;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarProbe(ProbeFrame* request) noexcept {
    if (!request) return ERROR_INVALID_PARAMETER;
    // The probe installs no identity or storage hook at load time and has no
    // platform experiment to settle: identity and storage belong to the
    // signed-in Xbox user, and the retired synthetic-platform/V3 bridge modules
    // are no longer compiled, staged or loaded here.
    request->error = ERROR_INVALID_PARAMETER; request->returned = 0;
    if (request->magic != kProbeFrameMagic || request->version != kProbeFrameVersion) return ERROR_INVALID_PARAMETER;
    if (!asar::abi::IsProbeOpcode(request->operation)) return request->error = ERROR_NOT_SUPPORTED;
    if (request->operation == 39) {
        uint32_t header[3]{};
        if (request->requested < sizeof(header)) return ERROR_INVALID_PARAMETER;
        memcpy(header, request->bytes, sizeof(header));
        if ((request->requested == 192 && header[0] == 0x504c5341) || !asar::abi::IsCoopAction(header[2]))
            return request->error = ERROR_NOT_SUPPORTED;
    }
    if (request->operation == 49) {
        wchar_t family[256]{}; UINT32 count = 256;
        if (GetCurrentPackageFamilyName(&count, family) != ERROR_SUCCESS ||
            wcscmp(family, L"Microsoft.Halo5Forge_8wekyb3d8bbwe")) {
            request->error = ERROR_ACCESS_DENIED; return request->error;
        }
        request->error = asar::storage::TmsClientBridgeRequest(*request); return request->error;
    }
    if(request->operation==42) {
        wchar_t family[256]{};UINT32 count=256;
        if(GetCurrentPackageFamilyName(&count,family)!=ERROR_SUCCESS||wcscmp(family,L"Microsoft.Halo5Forge_8wekyb3d8bbwe")) {request->error=ERROR_ACCESS_DENIED;return request->error;}
        const auto height=request->requested;
        if(height && !asar::display::IsPresetResolutionHeight(height)) return ERROR_INVALID_PARAMETER;
        if(height) {
            if(asar::window::phase==1) {request->error=ERROR_BUSY;return request->error;}
            try {
                const ScopedMtaApartment apartment;
                asar::window::resize(height);
            }
            catch(const winrt::hresult_error& e) {asar::window::fail(static_cast<uint32_t>(e.code().value));}
            catch(...) {asar::window::fail(ERROR_UNHANDLED_EXCEPTION);}
        }
        request->returned=asar::window::phase.load();request->offset=asar::window::fault.load();
        request->length=(uint64_t{asar::window::width.load()}<<32)|asar::window::height.load();
        const auto image=reinterpret_cast<const unsigned char*>(GetModuleHandleW(nullptr));
        SIZE_T read{};uint32_t rendering[2]{};
        if(ReadProcessMemory(GetCurrentProcess(),image+0x4857610,rendering,sizeof(rendering),&read) && read==sizeof(rendering))
            memcpy(request->bytes,rendering,sizeof(rendering));
        request->error=0;return 0;
    }
    if(request->operation==39){
        wchar_t family[256]{};UINT32 count=256;
        if(GetCurrentPackageFamilyName(&count,family)!=ERROR_SUCCESS||wcscmp(family,L"Microsoft.Halo5Forge_8wekyb3d8bbwe")){request->error=ERROR_ACCESS_DENIED;return request->error;}
        if(request->requested==sizeof(CoopUpdateCommand)) {
            uint32_t header[3]{}; memcpy(header,request->bytes,sizeof(header));
            if(header[2]==CoopUpdateAction) {
                request->error=CoopUpdateRequest(*request); return request->error;
            }
        }
        request->error=CoopBridgeRequest(*request);return request->error;
    }
    if (request->operation == 27) {
        request->error = StorageReadinessRequest(*request); return request->error;
    }
    if (request->operation == 23) {
        wchar_t family[256]{}; UINT32 count = 256;
        if (GetCurrentPackageFamilyName(&count, family) != ERROR_SUCCESS ||
            std::wstring(family) != L"Microsoft.Halo5Forge_8wekyb3d8bbwe") { request->error = ERROR_ACCESS_DENIED; return request->error; }
        uint32_t expected = windowState.load();
        const bool schedule = expected == 0 || (expected == 2 && request->requested == 1);
        if (schedule && windowState.compare_exchange_strong(expected, 1)) {
            windowError.store(0);
            try {
                const ScopedMtaApartment apartment;
                activateGameWindow();
            }
            catch (const winrt::hresult_error& e) { windowError.store(static_cast<uint32_t>(e.code().value)); windowState.store(3); }
            catch (...) { windowError.store(ERROR_UNHANDLED_EXCEPTION); windowState.store(3); }
        }
        request->returned = windowState.load(); request->offset = windowError.load(); request->length = windowVisible.load(); request->requested = windowStage.load(); request->error = 0;
        return 0;
    }
    if ((request->operation >= 7 && request->operation <= 18) || request->operation == 20 || request->operation == 22 || request->operation == 24 || request->operation == 26 || request->operation == 30 || request->operation == 31 || (request->operation >= 34 && request->operation <= 38) || request->operation == 40 || request->operation == 41 || request->operation == 50 || request->operation == 51) {
        wchar_t family[256]{}; UINT32 count = 256;
        if (GetCurrentPackageFamilyName(&count, family) != ERROR_SUCCESS ||
            std::wstring(family) != L"Microsoft.Halo5Forge_8wekyb3d8bbwe") { request->error = ERROR_ACCESS_DENIED; return request->error; }
        request->error = CampaignRequest(*request);
        if (request->operation == 50 && request->error == ERROR_SUCCESS) asar::EnsureCoreWindowSensors();
        return request->error;
    }
    if (request->operation == 32) return SourceRegistryRequest(*request);
    if (request->operation == 5 || request->operation == 6) {
        wchar_t family[256]{}; UINT32 count = 256;
        if (GetCurrentPackageFamilyName(&count, family) != ERROR_SUCCESS ||
            std::wstring(family) != L"Microsoft.Halo5Forge_8wekyb3d8bbwe") { request->error = ERROR_ACCESS_DENIED; return request->error; }
        const auto base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return ERROR_BAD_EXE_FORMAT;
        if (request->operation == 6) {
            const auto size = nt->OptionalHeader.SizeOfImage;
            const auto directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
            auto within = [size](uint64_t at, uint64_t bytes) { return at < size && bytes <= size - at; };
            if (!directory.Size) { request->length = 0; request->returned = 4; ZeroMemory(request->bytes, 4); request->error = 0; return 0; }
            if (!within(directory.VirtualAddress, sizeof(IMAGE_EXPORT_DIRECTORY))) return ERROR_BAD_EXE_FORMAT;
            const auto exports = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(base + directory.VirtualAddress);
            if (exports->NumberOfNames > 65536 || exports->NumberOfFunctions > 65536 ||
                !within(exports->AddressOfNames, exports->NumberOfNames * 4ull) ||
                !within(exports->AddressOfNameOrdinals, exports->NumberOfNames * 2ull) ||
                !within(exports->AddressOfFunctions, exports->NumberOfFunctions * 4ull) ||
                request->offset > exports->NumberOfNames || request->requested == 0 || request->requested > 64) return ERROR_BAD_EXE_FORMAT;
            const auto names = reinterpret_cast<const DWORD*>(base + exports->AddressOfNames);
            const auto ordinals = reinterpret_cast<const WORD*>(base + exports->AddressOfNameOrdinals);
            const auto functions = reinterpret_cast<const DWORD*>(base + exports->AddressOfFunctions);
            const uint32_t records = std::min<uint32_t>(request->requested, exports->NumberOfNames - static_cast<uint32_t>(request->offset));
            memcpy(request->bytes, &records, 4); uint32_t written = 4;
            for (uint32_t i = 0; i < records; ++i) {
                const auto index = static_cast<uint32_t>(request->offset) + i;
                if (!within(names[index], 1) || ordinals[index] >= exports->NumberOfFunctions) return ERROR_BAD_EXE_FORMAT;
                const auto name = reinterpret_cast<const char*>(base + names[index]);
                const auto end = static_cast<const char*>(memchr(name, 0, std::min<uint32_t>(512, size - names[index])));
                if (!end) return ERROR_BAD_EXE_FORMAT;
                const auto nameLength = static_cast<uint32_t>(end - name); const auto function = functions[ordinals[index]];
                if (!within(function, 1) || written + 8 + nameLength > sizeof(request->bytes)) return ERROR_BAD_EXE_FORMAT;
                memcpy(request->bytes + written, &function, 4); memcpy(request->bytes + written + 4, &nameLength, 4);
                memcpy(request->bytes + written + 8, name, nameLength); written += 8 + nameLength;
            }
            request->length = exports->NumberOfNames; request->returned = written; request->error = 0; return 0;
        }
        // Evidence about the actual image. A private engine bridge must supply its own verified ABI;
        // reading a file in this process does not imply registration or scene loading.
        const uint64_t values[] = {nt->FileHeader.Machine, nt->FileHeader.TimeDateStamp, nt->OptionalHeader.SizeOfImage,
            nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT].Size,
            nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].Size, 0};
        memcpy(request->bytes, values, sizeof(values)); request->returned = sizeof(values);
        request->error = 0; return 0;
    }
    if (request->operation != 1 || request->requested == 0 || request->requested > sizeof(request->bytes)) return ERROR_INVALID_PARAMETER;
    const auto end = std::find(std::begin(request->relative), std::end(request->relative), wchar_t{});
    if (end == std::end(request->relative)) return ERROR_INVALID_PARAMETER;
    std::wstring relative(request->relative, end);
    const bool module = relative.starts_with(L"deploy/") && relative.ends_with(L".module");
    const bool audio = relative == L"sound/win/SFX/soundbank.pck" || relative == L"sound/win/SFX/soundstream.pck" || relative == L"sound/win/English(US)/soundvoice.pck";
    if ((!module && !audio && relative != L"halo5forge.exe") ||
        relative.find(L"..") != std::wstring::npos || relative.find_first_of(L":\\") != std::wstring::npos)
        return ERROR_INVALID_PARAMETER;
    for (auto& ch : relative) if (ch == L'/') ch = L'\\';
    std::array<wchar_t, 32768> package{}; UINT32 size = static_cast<UINT32>(package.size());
    auto result = GetCurrentPackagePath(&size, package.data());
    if (result != ERROR_SUCCESS) { request->error = result; return result; }
    const std::wstring path = std::wstring(package.data()) + L"\\" + relative;
    const auto file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) { request->error = GetLastError(); return request->error; }
    LARGE_INTEGER length{}, position{}; position.QuadPart = static_cast<LONGLONG>(request->offset);
    if (!GetFileSizeEx(file, &length)) {
        request->error = GetLastError(); CloseHandle(file); return request->error;
    }
    if (length.QuadPart < 0 || request->offset > static_cast<uint64_t>(length.QuadPart)) {
        request->error = ERROR_INVALID_PARAMETER; CloseHandle(file); return request->error;
    }
    if (!SetFilePointerEx(file, position, nullptr, FILE_BEGIN)) {
        request->error = GetLastError(); CloseHandle(file); return request->error;
    }
    FILETIME modified{};
    if(!GetFileTime(file,nullptr,nullptr,&modified)) { request->error=GetLastError();CloseHandle(file);return request->error; }
    memcpy(&request->offset,&modified,sizeof(modified));
    request->length = static_cast<uint64_t>(length.QuadPart);
    DWORD received{};
    const auto ok = ReadFile(file, request->bytes, request->requested, &received, nullptr);
    request->error = ok ? ERROR_SUCCESS : GetLastError(); request->returned = received;
    CloseHandle(file); return request->error;
}
BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID) {
    // Identity and storage belong to the signed-in Xbox user; the probe patches
    // nothing at load time.
    return TRUE;
}
