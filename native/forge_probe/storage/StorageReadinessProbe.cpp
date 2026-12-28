#include "StorageReadinessProbe.h"
#include "ForgeImageProfile.h"
#include <cstring>

#include <array>
#include <atomic>
#include <mutex>
#include <sstream>
#include <winrt/Windows.ApplicationModel.Core.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Gaming.XboxLive.Storage.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.Core.h>

namespace {
constexpr wchar_t kScid[] = L"e51a0100-805a-4b6c-b777-5d492db37aec";
std::mutex gate;
std::string fresh = R"({"phase":0,"users":[]})";
std::atomic<bool> refreshing{};
bool callWrapperUser(FARPROC hasProc, FARPROC xuidProc, bool* signedIn, unsigned long long* xuid, DWORD* fault) noexcept {
    using GetCurrentXuid = unsigned long long(*)();
    using HasSignedInUser = bool(*)();
    __try {
        if (hasProc) *signedIn = reinterpret_cast<HasSignedInUser>(hasProc)();
        if (xuidProc) *xuid = reinterpret_cast<GetCurrentXuid>(xuidProc)();
        *fault = ERROR_SUCCESS;
        return true;
    } __except(EXCEPTION_EXECUTE_HANDLER) {
        *fault = static_cast<DWORD>(GetExceptionCode());
        return false;
    }
}
bool callWrapperEngine(FARPROC getProc, FARPROC connectionProc, FARPROC readyProc,
    unsigned long long xuid, bool* enginePresent, bool* connected, bool* ready, DWORD* fault) noexcept {
    using GetEngine = void*(*)();
    using HasConnection = bool(*)(void*);
    using IsReady = bool(*)(void*, unsigned long long);
    __try {
        auto engine = getProc ? reinterpret_cast<GetEngine>(getProc)() : nullptr;
        *enginePresent = engine != nullptr;
        if (engine && connectionProc) *connected = reinterpret_cast<HasConnection>(connectionProc)(engine);
        if (engine && readyProc && xuid) *ready = reinterpret_cast<IsReady>(readyProc)(engine, xuid);
        *fault = ERROR_SUCCESS;
        return true;
    } __except(EXCEPTION_EXECUTE_HANDLER) {
        *fault = static_cast<DWORD>(GetExceptionCode());
        return false;
    }
}
template<class T> bool readLocal(const void* address, T& value) noexcept {
    SIZE_T got{};
    return address && ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(value), &got) && got == sizeof(value);
}
struct ConnectedStorageMapProbe {
    bool versionMatched{};
    bool headPresent{};
    bool rootPresent{};
    bool entryPresent{};
    bool storageObjectPresent{};
    uintptr_t objectIdentity{};
    bool stable{};
    uint32_t traversed{};
    DWORD fault{};
};
bool readNodeKey(const unsigned char* node, std::wstring& key, DWORD& fault) noexcept {
    struct StringLayout { unsigned char storage[16]; uint64_t size; uint64_t capacity; } layout{};
    if (!readLocal(node + 0x20, layout)) { fault = GetLastError(); return false; }
    if (layout.size > 31 || layout.capacity > 0x100000) { fault = ERROR_INVALID_DATA; return false; }
    const wchar_t* text = nullptr;
    if (layout.capacity < 8) text = reinterpret_cast<const wchar_t*>(node + 0x20);
    else {
        uintptr_t pointer{};
        memcpy(&pointer, layout.storage, sizeof(pointer));
        text = reinterpret_cast<const wchar_t*>(pointer);
    }
    std::array<wchar_t, 32> buffer{};
    if (layout.size) {
        SIZE_T got{};
        const auto bytes = static_cast<SIZE_T>(layout.size * sizeof(wchar_t));
        if (!text || !ReadProcessMemory(GetCurrentProcess(), text, buffer.data(), bytes, &got) || got != bytes) {
            fault = GetLastError(); return false;
        }
    }
    key.assign(buffer.data(), static_cast<size_t>(layout.size));
    return true;
}
ConnectedStorageMapProbe inspectConnectedStorageMap(HMODULE module, unsigned long long xuid) noexcept {
    ConnectedStorageMapProbe result{};
    if (!module || !xuid) { result.fault = ERROR_INVALID_PARAMETER; return result; }
    try {
        const auto image = reinterpret_cast<unsigned char*>(module);
        if (!asar::profiles::MatchesAmd64Pe(module, asar::profiles::kForgeXboxWrapperDll)) {
            result.fault = ERROR_REVISION_MISMATCH; return result;
        }
        result.versionMatched = true;
        // Wrapper 1.194.6192.2: internal ConnectedStorageManager accessor returns
        // image + 0x2841F0; its std::map head pointer lives at manager + 0x38.
        auto manager = image + 0x2841f0;
        unsigned char* head{};
        if (!readLocal(manager + 0x38, head)) { result.fault = GetLastError(); return result; }
        result.headPresent = head != nullptr;
        if (!head) { result.fault = ERROR_INVALID_DATA; return result; }
        unsigned char* root{};
        if (!readLocal(head + 0x08, root)) { result.fault = GetLastError(); return result; }
        result.rootPresent = root && root != head;
        wchar_t targetBuffer[32]{};
        if (_ui64tow_s(xuid, targetBuffer, std::size(targetBuffer), 10) != 0) { result.fault = ERROR_INVALID_DATA; return result; }
        const std::wstring target(targetBuffer);
        auto node = root;
        auto candidate = head;
        for (; node && node != head && result.traversed < 128; ++result.traversed) {
            unsigned char nil{};
            if (!readLocal(node + 0x19, nil)) { result.fault = GetLastError(); return result; }
            if (nil) break;
            std::wstring key;
            if (!readNodeKey(node, key, result.fault)) return result;
            if (key < target) {
                if (!readLocal(node + 0x10, node)) { result.fault = GetLastError(); return result; }
            } else {
                candidate = node;
                if (!readLocal(node, node)) { result.fault = GetLastError(); return result; }
            }
        }
        if (result.traversed >= 128) { result.fault = ERROR_TOO_MANY_LINKS; return result; }
        if (candidate != head) {
            std::wstring key;
            if (!readNodeKey(candidate, key, result.fault)) return result;
            result.entryPresent = key == target;
            if (result.entryPresent) {
                void* storage{};
                if (!readLocal(candidate + 0x40, storage)) { result.fault = GetLastError(); return result; }
                result.storageObjectPresent = storage != nullptr;
                // A present entry with a pending null object is still a request.
                result.objectIdentity = reinterpret_cast<uintptr_t>(storage ? storage : candidate);
            }
        }
        unsigned char* headAfter{};
        if (!readLocal(manager + 0x38, headAfter)) { result.fault = GetLastError(); return result; }
        result.stable = headAfter == head;
        if (!result.stable) result.fault = ERROR_RETRY;
        return result;
    } catch (...) { result.fault = ERROR_GEN_FAILURE; return result; }
}

std::string sampleWrapper() {
    const auto module = GetModuleHandleW(L"XboxLiveServicesWrapperLib_Release_UWP.dll");
    if (!module) return "{}";
    if (!asar::profiles::MatchesAmd64Pe(module, asar::profiles::kForgeXboxWrapperDll))
        return R"({"fault":1306})";
    const auto getXuid = GetProcAddress(module,
        "?UserManager_GetCurrentXuid@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SA_KXZ");
    const auto hasUser = GetProcAddress(module,
        "?UserManager_HasSignedInUser@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SA_NXZ");
    const auto getEngine = GetProcAddress(module,
        "?Get@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@SAPEAV123@XZ");
    const auto hasConnection = GetProcAddress(module,
        "?HasXboxLIVEConnection@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAA_NXZ");
    const auto storageReady = GetProcAddress(module,
        "?ConnectedStorageManager_IsReadyForXuid@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAA_N_K@Z");

    bool signedIn{}, enginePresent{}, connected{}, ready{};
    unsigned long long xuid{};
    DWORD wrapperFault{}, engineFault{};
    callWrapperUser(hasUser, getXuid, &signedIn, &xuid, &wrapperFault);
    callWrapperEngine(getEngine, hasConnection, storageReady, xuid, &enginePresent, &connected, &ready, &engineFault);
    const auto map = inspectConnectedStorageMap(module, xuid);
    std::ostringstream out;
    out << std::boolalpha << "{\"hasSignedInUser\":" << signedIn
        << ",\"currentXuidPresent\":" << (xuid != 0) << ",\"xboxLiveConnected\":" << connected
        << ",\"connectedStorageReady\":" << ready << ",\"fault\":" << wrapperFault
        << ",\"engineFault\":" << engineFault << ",\"storageMap\":{\"versionMatched\":" << map.versionMatched
        << ",\"stable\":" << map.stable << ",\"storageObjectPresent\":" << map.storageObjectPresent
        << ",\"fault\":" << map.fault << "}}";
    return out.str();
}

winrt::fire_and_forget refresh() {
    using namespace winrt::Windows;
    uint32_t fault{};
    std::ostringstream users;
    try {
        co_await winrt::resume_background();
        UI::Core::CoreDispatcher dispatcher{nullptr};
        try {
            const auto view = ApplicationModel::Core::CoreApplication::MainView();
            if (view) dispatcher = view.Dispatcher();
        } catch (const winrt::hresult_error&) {}
        if (dispatcher) co_await winrt::resume_foreground(dispatcher);
        const auto found = co_await System::User::FindAllAsync();
        unsigned count{};
        for (const auto& user : found) {
            if (count == 8) break;
            if (count++) users << ',';
            const auto status = user.AuthenticationStatus();
            users << "{\"authentication\":" << static_cast<int32_t>(status);
            if (status == System::UserAuthenticationStatus::LocallyAuthenticated) {
                try {
                    const auto provider = co_await Gaming::XboxLive::Storage::GameSaveProvider::GetForUserAsync(user, kScid);
                    users << std::boolalpha << ",\"status\":" << static_cast<uint32_t>(provider.Status())
                        << ",\"providerPresent\":" << static_cast<bool>(provider.Value());
                } catch (const winrt::hresult_error& error) {
                    users << ",\"hresult\":" << static_cast<uint32_t>(error.code().value);
                }
            }
            users << '}';
        }
    } catch (const winrt::hresult_error& error) {
        fault = static_cast<uint32_t>(error.code().value);
    } catch (...) {
        fault = static_cast<uint32_t>(E_FAIL);
    }
    try {
        auto result = "{\"phase\":2,\"users\":[" + (fault ? std::string{} : users.str()) +
            "],\"fault\":" + std::to_string(fault) + '}';
        std::lock_guard lock(gate);
        fresh = std::move(result);
    } catch (...) {}
    refreshing.store(false);
}
} // namespace

DWORD StorageReadinessRequest(ProbeFrame& request) noexcept {
    if (!asar::abi::IsStorageReadinessAction(request.requested)) return ERROR_NOT_SUPPORTED;
    wchar_t family[PACKAGE_FAMILY_NAME_MAX_LENGTH + 1]{};
    UINT32 count = static_cast<UINT32>(std::size(family));
    if (GetCurrentPackageFamilyName(&count, family) != ERROR_SUCCESS ||
        wcscmp(family, asar::profiles::kForgePackageFamily)) return ERROR_ACCESS_DENIED;
    try {
        if (request.requested == 2 && !refreshing.exchange(true)) {
            try {
                {
                    std::lock_guard lock(gate);
                    fresh = R"({"phase":1,"users":[]})";
                }
                refresh();
            } catch (...) {
                refreshing.store(false);
                throw;
            }
        }
        // Cold bootstrap needs this observation before CampaignUpdateUi is installed.
        const auto wrapper = sampleWrapper();
        std::string freshSnapshot;
        {
            std::lock_guard lock(gate);
            freshSnapshot = fresh;
        }
        const auto report = "{\"fresh\":" + freshSnapshot + ",\"wrapperUser\":" + wrapper + '}';
        if (report.size() > sizeof(request.bytes)) return ERROR_INSUFFICIENT_BUFFER;
        memcpy(request.bytes, report.data(), report.size());
        request.returned = static_cast<uint32_t>(report.size());
        return ERROR_SUCCESS;
    } catch (...) {
        return ERROR_GEN_FAILURE;
    }
}
