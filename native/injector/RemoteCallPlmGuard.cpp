#include "RemoteCallPlmGuard.h"
#include "ForgeImageProfile.h"
#include <shobjidl.h>
#include <wrl/client.h>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>

namespace {
std::wstring resolveForgePackage() {
    std::wstring resolved;
    return asar::ResolveInstalledPackageFullName(asar::kForgePackageFamily, &resolved) ? resolved : asar::ForgePackageFullName;
}
struct ComApartment {
    bool owned{};
    ComApartment() noexcept {
        const auto hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        owned = hr == S_OK || hr == S_FALSE;
    }
    ComApartment(const ComApartment&) = delete;
    ComApartment& operator=(const ComApartment&) = delete;
    ~ComApartment() {
        if (owned) CoUninitialize();
    }
    static bool Accessible(HRESULT hr) noexcept {
        return SUCCEEDED(hr) || hr == RPC_E_CHANGED_MODE;
    }
};

struct ForgeExemptionLease {
    ComApartment apartment;
    Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
    std::wstring packageFullName;
    bool enabled{};
};

HRESULT comGetState(const wchar_t* packageFullName, int32_t* outState, void*) noexcept {
    if (!packageFullName || !outState) return E_INVALIDARG;
    *outState = static_cast<int32_t>(asar::PlmExecutionState::Unknown);
    const auto hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool owned = hrInit == S_OK || hrInit == S_FALSE;
    if (!ComApartment::Accessible(hrInit)) return hrInit;
    Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
    HRESULT hr = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
    if (SUCCEEDED(hr)) {
        PACKAGE_EXECUTION_STATE pes = PES_UNKNOWN;
        hr = settings->GetPackageExecutionState(packageFullName, &pes);
        if (SUCCEEDED(hr)) *outState = static_cast<int32_t>(pes);
    }
    settings.Reset();
    if (owned) CoUninitialize();
    return hr;
}

HRESULT comEnableDebugging(const wchar_t* packageFullName, void*) noexcept {
    if (!packageFullName) return E_INVALIDARG;
    const auto hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool owned = hrInit == S_OK || hrInit == S_FALSE;
    if (!ComApartment::Accessible(hrInit)) return hrInit;
    Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
    HRESULT hr = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
    if (SUCCEEDED(hr)) hr = settings->EnableDebugging(packageFullName, nullptr, nullptr);
    settings.Reset();
    if (owned) CoUninitialize();
    return hr;
}

HRESULT comResume(const wchar_t* packageFullName, void*) noexcept {
    if (!packageFullName) return E_INVALIDARG;
    const auto hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool owned = hrInit == S_OK || hrInit == S_FALSE;
    if (!ComApartment::Accessible(hrInit)) return hrInit;
    Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
    HRESULT hr = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
    if (SUCCEEDED(hr)) hr = settings->Resume(packageFullName);
    settings.Reset();
    if (owned) CoUninitialize();
    return hr;
}

bool isSuspendedState(int32_t state) noexcept {
    return state == static_cast<int32_t>(asar::PlmExecutionState::Suspended) ||
           state == static_cast<int32_t>(asar::PlmExecutionState::Suspending);
}
} // namespace

const asar::PlmPackageOps& asar::DefaultComPlmOps() noexcept {
    static constexpr PlmPackageOps kComOps{&comGetState, &comEnableDebugging, &comResume, nullptr};
    return kComOps;
}

DWORD asar::WaitOrResumePackageRunning(
    const wchar_t* packageFullName,
    const PlmPackageOps& ops,
    bool enableExemption,
    DWORD maxWaitMs,
    ForgeExecutionSnapshot* snapshot) noexcept {
    ForgeExecutionSnapshot local{};
    auto& snap = snapshot ? *snapshot : local;
    snap = {};
    if (!packageFullName || !*packageFullName || !ops.getState) return ERROR_SUCCESS;

    int32_t state = static_cast<int32_t>(PlmExecutionState::Unknown);
    snap.queryHresult = ops.getState(packageFullName, &state, ops.context);
    snap.stateKnown = SUCCEEDED(snap.queryHresult);
    snap.executionState = state;
    if (!snap.stateKnown) return ERROR_SUCCESS;
    if (state == static_cast<int32_t>(PlmExecutionState::Terminated)) return ERROR_PROCESS_ABORTED;
    if (!isSuspendedState(state)) return ERROR_SUCCESS;

    if (enableExemption && ops.enableDebugging) {
        snap.enableHresult = ops.enableDebugging(packageFullName, ops.context);
        snap.exemptionAcquired = SUCCEEDED(snap.enableHresult);
    }
    if (ops.resume) snap.resumeHresult = ops.resume(packageFullName, ops.context);

    const ULONGLONG deadline = maxWaitMs > 0 ? GetTickCount64() + maxWaitMs : 0;
    for (;;) {
        int32_t nextState = state;
        const HRESULT pollHr = ops.getState(packageFullName, &nextState, ops.context);
        if (SUCCEEDED(pollHr)) {
            snap.executionState = nextState;
            if (nextState == static_cast<int32_t>(PlmExecutionState::Running)) return ERROR_SUCCESS;
            if (nextState == static_cast<int32_t>(PlmExecutionState::Terminated)) return ERROR_PROCESS_ABORTED;
            if (!isSuspendedState(nextState)) return ERROR_SUCCESS;
        }
        if (maxWaitMs == 0 || GetTickCount64() >= deadline) return ERROR_PROCESS_IS_PROTECTED;
        Sleep(25);
    }
}

DWORD asar::GuardedRemoteCall(
    HANDLE process,
    uintptr_t function,
    const void* bytes,
    size_t length,
    std::vector<unsigned char>* response,
    const wchar_t* packageFullName,
    const PlmPackageOps* preflightOps,
    RemoteCallInvokeFn invoke,
    void* invokeContext) {
    if (!invoke) return ERROR_INVALID_PARAMETER;
    if (packageFullName && *packageFullName && preflightOps) {
        const DWORD status = WaitOrResumePackageRunning(packageFullName, *preflightOps, false, 0, nullptr);
        if (status != ERROR_SUCCESS) {
            if (response) {
                response->resize(length);
                if (bytes && length > 0) memcpy(response->data(), bytes, length);
                if (length >= 16) {
                    const uint32_t err = static_cast<uint32_t>(status);
                    memcpy(response->data() + 12, &err, sizeof(err));
                }
            }
            return status;
        }
    }
    return invoke(process, function, bytes, length, response, invokeContext);
}

void* asar::AcquireForgePlmExemption(ForgeExecutionSnapshot* snapshot) noexcept {
    ForgeExecutionSnapshot local{};
    auto& snap = snapshot ? *snapshot : local;
    snap = {};
    try {
        auto hold = std::make_unique<ForgeExemptionLease>();
        hold->packageFullName = resolveForgePackage();
        const wchar_t* pkg = hold->packageFullName.c_str();
        const HRESULT createHr = CoCreateInstance(
            CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&hold->settings));
        if (FAILED(createHr) || !hold->settings) {
            snap.enableHresult = createHr;
            return nullptr;
        }
        snap.enableHresult = hold->settings->EnableDebugging(pkg, nullptr, nullptr);
        hold->enabled = SUCCEEDED(snap.enableHresult);
        snap.exemptionAcquired = hold->enabled;

        PACKAGE_EXECUTION_STATE state = PES_UNKNOWN;
        snap.queryHresult = hold->settings->GetPackageExecutionState(pkg, &state);
        snap.stateKnown = SUCCEEDED(snap.queryHresult);
        snap.executionState = static_cast<int32_t>(state);
        if (snap.stateKnown && isSuspendedState(snap.executionState)) {
            snap.resumeHresult = hold->settings->Resume(pkg);
        }
        return hold.release();
    } catch (...) {
        snap.enableHresult = E_OUTOFMEMORY;
        return nullptr;
    }
}

HRESULT asar::ReleaseForgePlmExemption(void* hold, bool targetStillAlive) noexcept {
    HRESULT hr = S_OK;
    if (auto* lease = static_cast<ForgeExemptionLease*>(hold)) {
        if (!targetStillAlive && lease->settings) {
            const wchar_t* pkg = lease->packageFullName.empty() ? ForgePackageFullName : lease->packageFullName.c_str();
            hr = lease->settings->DisableDebugging(pkg);
        }
        lease->enabled = false;
        delete lease;
        return hr;
    }
    if (!targetStillAlive) hr = ReleaseForgePackageDebuggingIdempotent();
    return hr;
}

DWORD asar::EnsureForgeExecutionRunning(bool autoResume, DWORD maxWaitMs, ForgeExecutionSnapshot* snapshot) noexcept {
    try {
        const auto pkg = resolveForgePackage();
        return WaitOrResumePackageRunning(pkg.c_str(), DefaultComPlmOps(), autoResume, maxWaitMs, snapshot);
    } catch (...) {
        return ERROR_OUTOFMEMORY;
    }
}

HRESULT asar::ReleaseForgePackageDebuggingIdempotent() noexcept {
    const auto hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool owned = hrInit == S_OK || hrInit == S_FALSE;
    if (!ComApartment::Accessible(hrInit)) return hrInit;
    HRESULT hr = E_OUTOFMEMORY;
    try {
        const auto pkg = resolveForgePackage();
        Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
        hr = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
        if (SUCCEEDED(hr)) hr = settings->DisableDebugging(pkg.c_str());
        settings.Reset();
    } catch (...) {
        hr = E_OUTOFMEMORY;
    }
    if (owned) CoUninitialize();
    return hr;
}
