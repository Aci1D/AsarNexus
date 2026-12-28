#include "Injector.h"
#include "ForgeImageProfile.h"
#include <shobjidl.h>
#include <shlobj.h>
#include <wrl/client.h>
#include <appmodel.h>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <string>
#include <sstream>

namespace {
constexpr wchar_t DsFamily[] = L"Microsoft.Halo5LocalDS_8wekyb3d8bbwe";
constexpr wchar_t DsAumid[] = L"Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server";

struct Lease {
    Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
    std::wstring packageName;
    bool enabled{};
    ~Lease() { if (enabled) settings->DisableDebugging(packageName.c_str()); }
    HRESULT close() {
        const auto result = enabled ? settings->DisableDebugging(packageName.c_str()) : S_OK;
        if (SUCCEEDED(result)) enabled = false;
        return result;
    }
};

std::wstring resolveForgePackageFullName() {
    std::wstring resolved;
    return asar::ResolveInstalledPackageFullName(asar::kForgePackageFamily, &resolved) ? resolved : L"Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe";
}
std::wstring resolveDsPackageFullName() {
    std::wstring resolved;
    return asar::ResolveInstalledPackageFullName(DsFamily, &resolved) ? resolved : L"Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe";
}

std::filesystem::path packageStartupDirectory(const std::wstring& session, const wchar_t* packageFamily) {
    if (session.size() != 32 || session.find_first_not_of(L"0123456789abcdef") != std::wstring::npos)
        throw std::runtime_error("Startup session identity");
    PWSTR local{};
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)))
        throw std::runtime_error("Startup account directory");
    const auto root = std::filesystem::path(local); CoTaskMemFree(local);
    return root / L"Packages" / packageFamily / L"LocalState/AsarNexus/startup" / session;
}
} // namespace

int ReleaseForgeDebugging() {
    const auto apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(apartment)) return 1;
    const auto forgePkg = resolveForgePackageFullName();
    HRESULT disable = E_FAIL, stateResult = E_FAIL, resumeResult = S_OK;
    PACKAGE_EXECUTION_STATE state = PES_UNKNOWN;
    {
        Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
        auto result = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
        if (SUCCEEDED(result)) disable = settings->DisableDebugging(forgePkg.c_str()); else disable = result;
        if (SUCCEEDED(disable)) {
            stateResult = settings->GetPackageExecutionState(forgePkg.c_str(), &state);
            if (SUCCEEDED(stateResult) && state == PES_SUSPENDED) resumeResult = settings->Resume(forgePkg.c_str());
        }
    }
    CoUninitialize();
    std::cout << "{\"debuggingRestored\":" << (SUCCEEDED(disable) ? "true" : "false")
        << ",\"disableHresult\":" << static_cast<unsigned long>(disable)
        << ",\"stateHresult\":" << static_cast<unsigned long>(stateResult)
        << ",\"state\":" << state
        << ",\"resumeHresult\":" << static_cast<unsigned long>(resumeResult) << "}\n";
    return SUCCEEDED(disable) && (FAILED(stateResult) || state != PES_SUSPENDED || SUCCEEDED(resumeResult)) ? 0 : 1;
}
int InspectForgeExecution(bool resume) {
    const auto apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(apartment)) return 1;
    const auto forgePkg = resolveForgePackageFullName();
    PACKAGE_EXECUTION_STATE state = PES_UNKNOWN; HRESULT result{};
    {
        Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
        result = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
        if (SUCCEEDED(result)) result = settings->GetPackageExecutionState(forgePkg.c_str(), &state);
        if (SUCCEEDED(result) && resume && state == PES_SUSPENDED) {
            result = settings->Resume(forgePkg.c_str());
            if (SUCCEEDED(result)) result = settings->GetPackageExecutionState(forgePkg.c_str(), &state);
        }
    }
    CoUninitialize();
    std::cout << "{\"state\":" << state << ",\"hresult\":" << static_cast<unsigned long>(result) << "}\n";
    return SUCCEEDED(result) ? 0 : 1;
}
int ActivateForge(const wchar_t* appId) {
    if (!appId || wcscmp(appId, asar::profiles::kForgeAumid)) return 2;
    const auto apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(apartment)) return 1;
    DWORD pid{};
    HRESULT result{};
    {
        // Clear any stale PLM EnableDebugging registration from a prior crashed session before UWP activation.
        const auto forgePkg = resolveForgePackageFullName();
        Microsoft::WRL::ComPtr<IPackageDebugSettings> debugSettings;
        if (SUCCEEDED(CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&debugSettings)))) {
            (void)debugSettings->DisableDebugging(forgePkg.c_str());
        }
        Microsoft::WRL::ComPtr<IApplicationActivationManager> activation;
        result = CoCreateInstance(CLSID_ApplicationActivationManager, nullptr, CLSCTX_LOCAL_SERVER,
            IID_PPV_ARGS(&activation));
        if (SUCCEEDED(result)) {
            CoAllowSetForegroundWindow(activation.Get(), nullptr);
            result = activation->ActivateApplication(appId, L"", AO_NONE, &pid);
        }
    }
    CoUninitialize();
    std::cout << "{\"kind\":\"forge.direct-launch\",\"processId\":" << pid
        << ",\"hresult\":" << static_cast<unsigned long>(result)
        << ",\"stage\":\"activation-manager\",\"resumeHresult\":0,"
           "\"debuggingRestored\":true,\"debuggingHeld\":false}\n";
    return SUCCEEDED(result) && pid ? 0 : 1;
}

namespace {
std::wstring utf8ToWideLocal(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (n <= 0) return {};
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

struct DsSessionCfg {
    std::filesystem::path probeDll;
    std::filesystem::path vfsCfg;
    std::wstring packageFullName;
    std::filesystem::path installRoot;
};

bool loadDsSessionCfg(const std::filesystem::path& sessionDir, DsSessionCfg* out) {
    const auto path = sessionDir / L"ds-session.cfg";
    std::ifstream in(path);
    if (!in.is_open()) return false;
    std::string line;
    while (std::getline(in, line)) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.empty() || line[0] == '#') continue;
        const auto eq = line.find('=');
        if (eq == std::string::npos || eq == 0) return false;
        const auto key = line.substr(0, eq);
        const auto val = line.substr(eq + 1);
        if (val.empty()) return false;
        if (key == "probe_dll") out->probeDll = utf8ToWideLocal(val);
        else if (key == "vfs_cfg") out->vfsCfg = utf8ToWideLocal(val);
        else if (key == "package_full_name") out->packageFullName = utf8ToWideLocal(val);
        else if (key == "install_root") out->installRoot = utf8ToWideLocal(val);
        else return false;
    }
    return !out->probeDll.empty() && !out->vfsCfg.empty();
}

bool verifySessionProcessInstallRoot(HANDLE process, const DsSessionCfg& cfg, std::filesystem::path* outExpectedExe) noexcept {
    if (cfg.installRoot.empty()) {
        if (outExpectedExe) outExpectedExe->clear();
        return true;
    }
    wchar_t exeBuf[32768]{};
    DWORD exeLen = 32768;
    if (!QueryFullProcessImageNameW(process, 0, exeBuf, &exeLen) || exeLen == 0) {
        return false;
    }
    const auto exePath = std::filesystem::path(std::wstring(exeBuf, exeLen)).lexically_normal();
    const auto rootPath = cfg.installRoot.lexically_normal();
    auto exeStr = exePath.wstring();
    auto rootStr = rootPath.wstring();
    while (rootStr.size() > 3 && (rootStr.back() == L'\\' || rootStr.back() == L'/')) rootStr.pop_back();
    if (exeStr.size() <= rootStr.size() ||
        _wcsnicmp(exeStr.c_str(), rootStr.c_str(), rootStr.size()) != 0 ||
        (exeStr[rootStr.size()] != L'\\' && exeStr[rootStr.size()] != L'/')) {
        return false;
    }
    if (outExpectedExe) *outExpectedExe = exePath;
    return true;
}

bool initUwpDsProcess(
    const std::filesystem::path& directory,
    HANDLE process,
    DWORD pid,
    const char* attachPath,
    RemoteDsInitResult* outRes,
    uint64_t* outCreated) noexcept {
    *outRes = {};
    outRes->attachPath = attachPath;
    outRes->stage = "session-cfg";
    *outCreated = 0;

    DsSessionCfg cfg{};
    if (!process || !loadDsSessionCfg(directory, &cfg)) {
        outRes->errorCode = ERROR_BAD_CONFIGURATION;
        return false;
    }

    FILETIME c{}, e{}, k{}, u{};
    if (!GetProcessTimes(process, &c, &e, &k, &u)) {
        outRes->errorCode = GetLastError() ? GetLastError() : ERROR_INVALID_HANDLE;
        return false;
    }
    *outCreated = (static_cast<uint64_t>(c.dwHighDateTime) << 32) | c.dwLowDateTime;

    std::filesystem::path expectedExe;
    if (!verifySessionProcessInstallRoot(process, cfg, &expectedExe)) {
        outRes->stage = "verify-install-root";
        outRes->errorCode = ERROR_ACCESS_DENIED;
        return false;
    }

    const std::wstring expectedPkg = cfg.packageFullName.empty() ? resolveDsPackageFullName() : cfg.packageFullName;
    const auto* exePtr = expectedExe.empty() ? nullptr : &expectedExe;
    return LoadAndInitializeDsProbe(
        process, pid, *outCreated, cfg.probeDll, cfg.vfsCfg, exePtr, expectedPkg.c_str(), attachPath, outRes);
}

bool queryProcessCreation(HANDLE process, uint64_t* outCreation) noexcept {
    if (!process || process == INVALID_HANDLE_VALUE || !outCreation) return false;
    FILETIME c{}, e{}, k{}, u{};
    if (!GetProcessTimes(process, &c, &e, &k, &u)) {
        *outCreation = 0;
        return false;
    }
    *outCreation = (static_cast<uint64_t>(c.dwHighDateTime) << 32) | c.dwLowDateTime;
    return *outCreation != 0;
}

bool queryProcessPackageMatches(HANDLE process, const std::wstring& expectedPkg) noexcept {
    if (!process || process == INVALID_HANDLE_VALUE || expectedPkg.empty()) return false;
    UINT32 len = 256;
    wchar_t pkgName[256]{};
    const LONG rc = GetPackageFullName(process, &len, pkgName);
    return rc == ERROR_SUCCESS && len > 1 && _wcsicmp(pkgName, expectedPkg.c_str()) == 0;
}

bool terminateVerifiedLocalDs(HANDLE process, uint64_t expectedCreation, const std::wstring& expectedPkg) noexcept {
    if (!process || process == INVALID_HANDLE_VALUE || expectedCreation == 0) return false;
    uint64_t actualCreation{};
    if (!queryProcessCreation(process, &actualCreation) || actualCreation != expectedCreation) return false;
    if (!expectedPkg.empty() && !queryProcessPackageMatches(process, expectedPkg)) return false;
    (void)TerminateProcess(process, 1);
    return WaitForSingleObject(process, 3000) == WAIT_OBJECT_0;
}

enum class HandoffDecision { Ack, Abort, Timeout };

struct StdinLineState {
    HANDLE stdinHandle{};
    HANDLE doneEvent{};
    std::string line;
    std::atomic<int> refs{2};

    void release() noexcept {
        if (refs.fetch_sub(1, std::memory_order_acq_rel) == 1) {
            if (doneEvent) CloseHandle(doneEvent);
            delete this;
        }
    }
};

DWORD WINAPI stdinLineReaderProc(LPVOID param) {
    auto* state = static_cast<StdinLineState*>(param);
    if (state->stdinHandle && state->stdinHandle != INVALID_HANDLE_VALUE) {
        char ch{};
        DWORD read{};
        while (state->line.size() < 64 && ReadFile(state->stdinHandle, &ch, 1, &read, nullptr) && read == 1) {
            if (ch == '\n') break;
            if (ch != '\r') state->line.push_back(ch);
        }
    }
    if (state->doneEvent) SetEvent(state->doneEvent);
    state->release();
    return 0;
}

HandoffDecision waitForHandoffDecision(DWORD timeoutMs) noexcept {
    const HANDLE stdinHandle = GetStdHandle(STD_INPUT_HANDLE);
    if (!stdinHandle || stdinHandle == INVALID_HANDLE_VALUE) return HandoffDecision::Abort;
    const HANDLE doneEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!doneEvent) return HandoffDecision::Abort;

    auto* state = new StdinLineState();
    state->stdinHandle = stdinHandle;
    state->doneEvent = doneEvent;

    HANDLE thread = CreateThread(nullptr, 0, stdinLineReaderProc, state, 0, nullptr);
    if (!thread) {
        state->refs.store(1, std::memory_order_release);
        state->release();
        return HandoffDecision::Abort;
    }

    const DWORD waited = WaitForSingleObject(doneEvent, timeoutMs);
    HandoffDecision decision = HandoffDecision::Abort;
    if (waited == WAIT_OBJECT_0) {
        decision = state->line == "ACK" ? HandoffDecision::Ack : HandoffDecision::Abort;
    } else {
        decision = HandoffDecision::Timeout;
        (void)CancelSynchronousIo(thread);
        (void)WaitForSingleObject(thread, 500);
    }

    CloseHandle(thread);
    state->release();
    return decision;
}
} // namespace

static bool writeDsStartupProof(
    const std::filesystem::path& directory,
    DWORD pid,
    DWORD tid,
    uint64_t created,
    bool vfsInitialized,
    DWORD initExitCode,
    DWORD error,
    DWORD resumeError,
    DWORD resumed,
    const std::string& attachPath) {
    std::error_code ec;
    std::filesystem::create_directories(directory, ec);
    const auto output = directory / (L"startup-" + std::to_wstring(pid) + L".json");
    const auto pending = directory / (L"startup-" + std::to_wstring(pid) + L"-" + std::to_wstring(tid) + L".pending");
    std::ostringstream proof;
    proof << "{\"schemaVersion\":1,\"pid\":" << pid << ",\"tid\":" << tid << ",\"creation\":" << created
          << ",\"attachPath\":" << json(attachPath)
          << ",\"vfsInitialized\":" << (vfsInitialized ? "true" : "false")
          << ",\"initExitCode\":" << initExitCode
          << ",\"error\":" << error
          << ",\"resumeError\":" << resumeError
          << ",\"suspensionBeforeResume\":" << resumed << "}\n";
    const auto text = proof.str();
    const HANDLE pf = CreateFileW(pending.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH, nullptr);
    bool saved = false;
    if (pf != INVALID_HANDLE_VALUE) {
        DWORD count{};
        saved = WriteFile(pf, text.data(), static_cast<DWORD>(text.size()), &count, nullptr) && count == text.size() && FlushFileBuffers(pf);
        CloseHandle(pf);
        if (saved) saved = MoveFileExW(pending.c_str(), output.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
        if (!saved) DeleteFileW(pending.c_str());
    }
    return saved;
}

int PrepareDsSession(const wchar_t* session, DWORD pid, DWORD tid) {
    const auto directory = packageStartupDirectory(session, DsFamily);
    DWORD error = ERROR_ACCESS_DENIED, resumeError = 0, resumed = MAXDWORD, initExitCode = MAXDWORD;
    uint64_t created{};
    bool vfsInitialized = false;
    std::string attachPath = "debugger-callback";

    HANDLE process = OpenProcess(
        PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ |
        PROCESS_VM_WRITE | PROCESS_VM_OPERATION | SYNCHRONIZE,
        FALSE, pid);
    HANDLE thread = OpenThread(THREAD_QUERY_INFORMATION | THREAD_SUSPEND_RESUME, FALSE, tid);
    RemoteDsInitResult initRes{};
    const bool validTarget = process && thread && GetProcessIdOfThread(thread) == pid &&
        initUwpDsProcess(directory, process, pid, "debugger-callback", &initRes, &created);
    error = initRes.errorCode;
    initExitCode = initRes.earlyInitResult;
    vfsInitialized = initRes.ok;
    if (!initRes.attachPath.empty()) attachPath = initRes.attachPath;

    if (validTarget && vfsInitialized && !error) {
        resumed = ResumeThread(thread);
        if (resumed == MAXDWORD) {
            resumeError = GetLastError() ? GetLastError() : ERROR_GEN_FAILURE;
            error = resumeError;
        }
    }
    if (thread) CloseHandle(thread);
    if (process) CloseHandle(process);

    const bool saved = writeDsStartupProof(directory, pid, tid, created, vfsInitialized, initExitCode, error, resumeError, resumed, attachPath);
    return validTarget && vfsInitialized && error == 0 && saved ? 0 : 1;
}

int ReleaseLocalDsDebugging() {
    const auto apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(apartment)) return 1;
    HRESULT disable = E_FAIL, stateResult = E_FAIL, resumeResult = S_OK;
    PACKAGE_EXECUTION_STATE state = PES_UNKNOWN;
    {
        const auto dsPkg = resolveDsPackageFullName();
        Microsoft::WRL::ComPtr<IPackageDebugSettings> settings;
        const auto result = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&settings));
        if (SUCCEEDED(result)) disable = settings->DisableDebugging(dsPkg.c_str()); else disable = result;
        if (SUCCEEDED(disable)) {
            stateResult = settings->GetPackageExecutionState(dsPkg.c_str(), &state);
            if (SUCCEEDED(stateResult) && state == PES_SUSPENDED) resumeResult = settings->Resume(dsPkg.c_str());
        }
    }
    CoUninitialize();
    std::cout << "{\"kind\":\"localds.release\",\"debuggingRestored\":" << (SUCCEEDED(disable) ? "true" : "false")
              << ",\"hresult\":" << static_cast<unsigned long>(disable)
              << ",\"state\":" << static_cast<int>(state)
              << ",\"resumeHresult\":" << static_cast<unsigned long>(resumeResult) << "}\n";
    return SUCCEEDED(disable) && SUCCEEDED(resumeResult) ? 0 : 1;
}

int ActivateLocalDs(const wchar_t* aumid, const wchar_t* session, const wchar_t* appArgs, bool handoffAck) {
    if (!aumid || _wcsicmp(aumid, DsAumid) != 0) return 2;
    const auto apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(apartment)) return 1;

    DWORD pid{};
    uint64_t creation{};
    HRESULT result = S_OK, resumeResult = S_OK;
    bool debuggingRestored = true;
    bool ownershipTransferred = false;
    bool terminatedByHelper = false;
    const char* stage = "session";
    std::string attachPath = "unknown";
    try {
        const auto directory = packageStartupDirectory(session, DsFamily);
        DsSessionCfg cfg{};
        if (!loadDsSessionCfg(directory, &cfg)) {
            result = E_INVALIDARG;
        } else {
            const auto dsPkg = cfg.packageFullName.empty() ? resolveDsPackageFullName() : cfg.packageFullName;
            Lease lease;
            lease.packageName = dsPkg;
            Handle targetProc;
            std::filesystem::path proof;
            Microsoft::WRL::ComPtr<IApplicationActivationManager> activation;
            wchar_t executable[32768]{};
            result = GetModuleFileNameW(nullptr, executable, 32768) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
            if (SUCCEEDED(result)) {
                stage = "debug-settings";
                result = CoCreateInstance(CLSID_PackageDebugSettings, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&lease.settings));
            }
            if (SUCCEEDED(result)) {
                stage = "startup-registration";
                const auto debugger = quote(executable) + L" --startup-ds-session " + session;
                result = lease.settings->EnableDebugging(dsPkg.c_str(), debugger.c_str(), nullptr);
                lease.enabled = SUCCEEDED(result);
            }
            if (SUCCEEDED(result)) {
                stage = "activation-manager";
                result = CoCreateInstance(CLSID_ApplicationActivationManager, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&activation));
            }
            if (SUCCEEDED(result)) {
                stage = "activate-application";
                result = activation->ActivateApplication(aumid, appArgs ? appArgs : L"", AO_NONE, &pid);
            }
            if (SUCCEEDED(result)) {
                stage = "startup-proof";
                proof = directory / (L"startup-" + std::to_wstring(pid) + L".json");
                const auto until = GetTickCount64() + 300;
                while (!std::filesystem::exists(proof) && GetTickCount64() < until) Sleep(20);
                if (!std::filesystem::exists(proof)) {
                    attachPath = "post-activate-attach";
                    // Windows.FullTrustApplication (Desktop Bridge) spawns without invoking the PLM debugger callback.
                    // Attach and initialize DsProbe immediately after ActivateApplication returns the process id.
                    targetProc.value = OpenProcess(
                        PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ |
                        PROCESS_VM_WRITE | PROCESS_VM_OPERATION | SYNCHRONIZE | PROCESS_TERMINATE,
                        FALSE, pid);
                    if (!targetProc) {
                        result = HRESULT_FROM_WIN32(GetLastError());
                    } else {
                        RemoteDsInitResult initRes{};
                        if (initUwpDsProcess(directory, targetProc, pid, "post-activate-attach", &initRes, &creation) &&
                            creation != 0 &&
                            queryProcessPackageMatches(targetProc, dsPkg)) {
                            if (!writeDsStartupProof(directory, pid, 0, creation, true, initRes.earlyInitResult, 0, 0, 0, attachPath)) {
                                stage = "startup-proof";
                                terminatedByHelper = terminateVerifiedLocalDs(targetProc, creation, dsPkg);
                                result = HRESULT_FROM_WIN32(ERROR_WRITE_FAULT);
                            }
                        } else {
                            stage = "probe-inject";
                            terminatedByHelper = terminateVerifiedLocalDs(targetProc, creation, dsPkg);
                            result = HRESULT_FROM_WIN32(initRes.errorCode ? initRes.errorCode : ERROR_DLL_INIT_FAILED);
                        }
                    }
                } else {
                    attachPath = "debugger-callback";
                    targetProc.value = OpenProcess(
                        PROCESS_QUERY_INFORMATION | PROCESS_TERMINATE | SYNCHRONIZE,
                        FALSE, pid);
                    const bool hasIdentity = targetProc &&
                        queryProcessCreation(targetProc, &creation) &&
                        queryProcessPackageMatches(targetProc, dsPkg);
                    std::ifstream proofStream(proof, std::ios::binary);
                    std::string proofText;
                    std::getline(proofStream, proofText);
                    const auto identity = ",\"creation\":" + std::to_string(creation) + ",";
                    if (!hasIdentity || proofText.find(identity) == std::string::npos ||
                        proofText.find(",\"vfsInitialized\":true,\"initExitCode\":0,\"error\":0,\"resumeError\":0,") ==
                            std::string::npos) {
                        stage = "probe-inject";
                        // Fail closed: ONLY terminate when targetProc has a verified non-zero creation and package match.
                        if (hasIdentity) {
                            terminatedByHelper = terminateVerifiedLocalDs(targetProc, creation, dsPkg);
                        }
                        result = HRESULT_FROM_WIN32(ERROR_DLL_INIT_FAILED);
                    }
                }
            }

            if (SUCCEEDED(result) && targetProc && creation != 0) {
                if (handoffAck) {
                    stage = "handoff-wait";
                    std::cout << "{\"kind\":\"localds.handoff\",\"processId\":" << pid
                              << ",\"creation\":" << creation
                              << ",\"attachPath\":" << json(attachPath)
                              << ",\"proofPath\":" << json(utf8(proof.wstring())) << "}\n"
                              << std::flush;
                    const auto decision = waitForHandoffDecision(15000);
                    if (decision == HandoffDecision::Ack) {
                        ownershipTransferred = true;
                        stage = "resume";
                        PACKAGE_EXECUTION_STATE state = PES_UNKNOWN;
                        if (SUCCEEDED(lease.settings->GetPackageExecutionState(dsPkg.c_str(), &state)) && state == PES_SUSPENDED) {
                            resumeResult = lease.settings->Resume(dsPkg.c_str());
                        } else {
                            resumeResult = S_OK;
                        }
                        debuggingRestored = SUCCEEDED(lease.close());
                    } else {
                        ownershipTransferred = false;
                        stage = decision == HandoffDecision::Timeout ? "handoff-timeout" : "handoff-aborted";
                        terminatedByHelper = terminateVerifiedLocalDs(targetProc, creation, dsPkg);
                        debuggingRestored = SUCCEEDED(lease.close());
                        result = HRESULT_FROM_WIN32(decision == HandoffDecision::Timeout ? ERROR_TIMEOUT : ERROR_CANCELLED);
                    }
                } else {
                    stage = "resume";
                    PACKAGE_EXECUTION_STATE state = PES_UNKNOWN;
                    if (SUCCEEDED(lease.settings->GetPackageExecutionState(dsPkg.c_str(), &state)) && state == PES_SUSPENDED) {
                        resumeResult = lease.settings->Resume(dsPkg.c_str());
                    } else {
                        resumeResult = S_OK;
                    }
                    debuggingRestored = SUCCEEDED(lease.close());
                    if (FAILED(resumeResult) || !debuggingRestored) {
                        terminatedByHelper = terminateVerifiedLocalDs(targetProc, creation, dsPkg);
                    }
                }
            } else {
                debuggingRestored = SUCCEEDED(lease.close());
            }
        }
    } catch (...) {
        result = E_INVALIDARG;
    }

    CoUninitialize();
    std::cout << "{\"kind\":\"localds.activate\",\"processId\":" << pid
              << ",\"creation\":" << creation
              << ",\"hresult\":" << static_cast<unsigned long>(result)
              << ",\"stage\":\"" << stage
              << "\",\"attachPath\":" << json(attachPath)
              << ",\"resumeHresult\":" << static_cast<unsigned long>(resumeResult)
              << ",\"debuggingRestored\":" << (debuggingRestored ? "true" : "false")
              << ",\"ownershipTransferred\":" << (ownershipTransferred ? "true" : "false")
              << ",\"terminatedByHelper\":" << (terminatedByHelper ? "true" : "false") << "}\n"
              << std::flush;
    return SUCCEEDED(result) && SUCCEEDED(resumeResult) && pid && creation != 0 && debuggingRestored ? 0 : 1;
}
