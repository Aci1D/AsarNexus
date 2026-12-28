// LocalDS in-process probe: shared trace/session helpers and module selection.
// See DsProbe.h for the modules. Environment:
//   ASARNEXUS_DSL_TRACE   trace file (appended)
//   ASARNEXUS_DSL_MODE    observe | answer                 lobby module
//   ASARNEXUS_DS_START    1                                start module
//   ASARNEXUS_DS_SCENARIO, ASARNEXUS_DS_MAP_ID             start module inputs
//   ASARNEXUS_DS_CRYPTO   1                                default key derivation for Forge
#include "DsProbe.h"
#include "DsSelectionObserver.h"
#include "DsVfs.h"
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <new>

namespace dsprobe {

uintptr_t exeBase{};

namespace {
CRITICAL_SECTION traceLock;
HANDLE trace = INVALID_HANDLE_VALUE;

void write(const char* text, size_t length) noexcept {
    if (trace == INVALID_HANDLE_VALUE) return;
    EnterCriticalSection(&traceLock);
    DWORD written{};
    WriteFile(trace, text, static_cast<DWORD>(length), &written, nullptr);
    LeaveCriticalSection(&traceLock);
}

bool flag(const char* name) noexcept {
    char value[8]{};
    return GetEnvironmentVariableA(name, value, sizeof(value)) == 1 && value[0] == '1';
}
} // namespace

void log(const char* format, ...) noexcept {
    char line[1536];
    int prefix = _snprintf_s(line, sizeof(line), _TRUNCATE, "[ms=%llu] ", GetTickCount64());
    va_list args;
    va_start(args, format);
    int body = _vsnprintf_s(line + prefix, sizeof(line) - prefix - 2, _TRUNCATE, format, args);
    va_end(args);
    size_t length = prefix + (body < 0 ? strlen(line + prefix) : static_cast<size_t>(body));
    line[length++] = '\n';
    write(line, length);
}

void logX1AccessFailure(const char* operation, DWORD error, const wchar_t* path) noexcept {
    if (!error) return;
    static volatile LONG reported = 0;
    if (InterlockedCompareExchange(&reported, 1, 0) != 0) return;

    const auto lastError = GetLastError();
    char prefix[128];
    const int prefixLength = _snprintf_s(prefix, sizeof(prefix), _TRUNCATE,
        "X1 access failed (%s, Win32 %lu) ", operation, error);
    const int pathLength = WideCharToMultiByte(CP_UTF8, 0, path, -1, nullptr, 0, nullptr, nullptr);
    if (prefixLength > 0 && pathLength > 0) {
        const auto length = static_cast<size_t>(prefixLength) + pathLength;
        std::unique_ptr<char[]> line(new (std::nothrow) char[length]);
        if (line && WideCharToMultiByte(CP_UTF8, 0, path, -1, line.get() + prefixLength, pathLength, nullptr, nullptr)) {
            memcpy(line.get(), prefix, prefixLength);
            line[length - 1] = '\n';
            write(line.get(), length);
        }
    }
    SetLastError(lastError);
}

bool bytesMatch(uintptr_t rva, const unsigned char* bytes, size_t length) noexcept {
    return memcmp(reinterpret_cast<const void*>(exeBase + rva), bytes, length) == 0;
}

bool writeCodeByte(uintptr_t address, unsigned char value) noexcept {
    DWORD old{}, ignored{};
    if (!VirtualProtect(reinterpret_cast<void*>(address), 1, PAGE_EXECUTE_READWRITE, &old)) return false;
    *reinterpret_cast<volatile unsigned char*>(address) = value;
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(address), 1);
    VirtualProtect(reinterpret_cast<void*>(address), 1, old, &ignored);
    return true;
}

void readSession(uintptr_t* gsg, unsigned char id[16]) noexcept {
    *gsg = 0;
    memset(id, 0, 16);
    __try {
        *gsg = *reinterpret_cast<const uintptr_t*>(exeBase + kLobbyManagerRva + 0x48);
        if (*gsg) memcpy(id, reinterpret_cast<const void*>(*gsg + 0x38), 16);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *gsg = ~uintptr_t{};
    }
}

namespace {
SRWLOCK g_initLock = SRWLOCK_INIT;
LONG g_traceInitialized = 0;
enum class InitState : LONG {
    NotStarted = 0,
    Applying = 1,
    Applied = 2,
    Failed = 3,
};
InitState g_initState = InitState::NotStarted;
DWORD g_initError = ERROR_SUCCESS;

void openTraceIfConfigured(const wchar_t* fallbackPath = nullptr) noexcept {
    if (trace != INVALID_HANDLE_VALUE) return;
    wchar_t path[512]{};
    const wchar_t* target = nullptr;
    if (GetEnvironmentVariableW(L"ASARNEXUS_DSL_TRACE", path, 512) > 0) {
        target = path;
    } else if (fallbackPath && fallbackPath[0]) {
        target = fallbackPath;
    }
    if (target) {
        trace = CreateFileW(target, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    }
}

void ensureBaseInitialized() noexcept {
    if (InterlockedCompareExchange(&g_traceInitialized, 1, 0) == 0) {
        InitializeCriticalSection(&traceLock);
        exeBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    }
}

DWORD applyConfiguredProbes() noexcept {
    log("dsprobe start pid=%lu", GetCurrentProcessId());
    if (!stampMatches(exeBase, asar::profiles::kLocalDsExe)) {
        log("refused: executable stamp mismatch");
        return ERROR_INVALID_DATA;
    }

    auto requireInstaller = [](bool enabled, const char* name, bool ok) noexcept -> bool {
        if (!enabled) return true;
        log(ok ? "%s module installed" : "%s module FAILED", name);
        return ok;
    };

    if (!requireInstaller(flag("ASARNEXUS_DS_LOCAL_BOOTSTRAP"), "bootstrap", installBootstrap())) {
        return ERROR_DLL_INIT_FAILED;
    }

    if (!requireInstaller(flag("ASARNEXUS_DS_CRYPTO"), "crypto", installCrypto())) {
        return ERROR_DLL_INIT_FAILED;
    }

    const bool startEnabled = flag("ASARNEXUS_DS_START");
    if (startEnabled) {
        char scenario[256]{}, map[32]{};
        GetEnvironmentVariableA("ASARNEXUS_DS_SCENARIO", scenario, sizeof(scenario));
        GetEnvironmentVariableA("ASARNEXUS_DS_MAP_ID", map, sizeof(map));
        const auto mapId = static_cast<uint32_t>(strtoul(map, nullptr, 0));
        if (!scenario[0] || !mapId) {
            log("start module refused: ASARNEXUS_DS_SCENARIO and ASARNEXUS_DS_MAP_ID are required");
            return ERROR_BAD_CONFIGURATION;
        }
        if (!requireInstaller(true, "start", installStart(scenario, mapId))) {
            return ERROR_DLL_INIT_FAILED;
        }
    }

    const bool protocolEnabled = flag("ASARNEXUS_DS_PROTOCOL");
    if (!requireInstaller(protocolEnabled, "protocol", installProtocol())) {
        return ERROR_DLL_INIT_FAILED;
    }

    if (!requireInstaller(startEnabled || protocolEnabled, "sim-script guard", installSimScriptGuard())) {
        return ERROR_DLL_INIT_FAILED;
    }

    if (!requireInstaller(flag("ASARNEXUS_DS_REPORT"), "report", installReport())) {
        return ERROR_DLL_INIT_FAILED;
    }

    if (soloSelectionOverrideEnabled()) {
        if (!requireInstaller(true, "selection solo override", tryInstallSoloSelectionOverride(exeBase))) {
            return ERROR_DLL_INIT_FAILED;
        }
    }

    if (!requireInstaller(flag("ASARNEXUS_DS_PLATFORM"), "platform", installPlatform())) {
        return ERROR_DLL_INIT_FAILED;
    }

    if (!requireInstaller(flag("ASARNEXUS_DS_TMS"), "tms storage", installTmsStorage())) {
        return ERROR_DLL_INIT_FAILED;
    }

    char lobby[16]{};
    const DWORD lobbyLen = GetEnvironmentVariableA("ASARNEXUS_DSL_MODE", lobby, sizeof(lobby));
    if (lobbyLen > 0) {
        if (strcmp(lobby, "observe") != 0 && strcmp(lobby, "answer") != 0) {
            log("lobby module refused: unsupported ASARNEXUS_DSL_MODE='%s'", lobby);
            return ERROR_BAD_CONFIGURATION;
        }
        if (!requireInstaller(true, "lobby", installLobby(strcmp(lobby, "answer") == 0))) {
            return ERROR_DLL_INIT_FAILED;
        }
    }

    log("dsprobe all configured modules initialized");
    return ERROR_SUCCESS;
}

bool readCampaignInput(const std::wstring& mutableRoot) {
    const auto path = mutableRoot + L"\\campaign-start.bond";
    const HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    unsigned char bytes[kMaximumPlatformBodyBytes];
    LARGE_INTEGER size{};
    DWORD read{};
    const bool ok = GetFileSizeEx(file, &size) && size.QuadPart > 0 && size.QuadPart <= sizeof(bytes) &&
        ReadFile(file, bytes, static_cast<DWORD>(size.QuadPart), &read, nullptr) && read == size.QuadPart;
    CloseHandle(file);
    return ok && seedPlatformCampaign(bytes, read);
}

DWORD initializeEarlyLocked(const wchar_t* cfgPath) noexcept {
    ensureBaseInitialized();
    if (!cfgPath || !cfgPath[0]) return ERROR_INVALID_PARAMETER;
    if (!stampMatches(exeBase, asar::profiles::kLocalDsExe)) {
        log("early-init refused: executable stamp mismatch");
        return ERROR_INVALID_DATA;
    }

    vfs::VfsConfig cfg{};
    if (!vfs::loadConfigFile(cfgPath, &cfg)) {
        log("early-init refused: invalid or unreadable VFS cfg");
        return ERROR_BAD_CONFIGURATION;
    }

    for (const auto& [k, v] : cfg.envVars) {
        if (!SetEnvironmentVariableW(k.c_str(), v.c_str())) {
            log("early-init refused: failed setting env variable");
            return ERROR_BAD_CONFIGURATION;
        }
    }
    openTraceIfConfigured(cfg.logFile.c_str());
    if (flag("ASARNEXUS_DS_MATCH_INPUT") && !readCampaignInput(cfg.mutableRoot)) {
        log("early-init refused: missing or invalid campaign-start.bond");
        return ERROR_INVALID_DATA;
    }
    if (!vfs::installVfs(cfg)) {
        log("dsvfs install failed during early init");
        return ERROR_GEN_FAILURE;
    }

    return applyConfiguredProbes();
}
} // namespace

} // namespace dsprobe

extern "C" __declspec(dllexport) DWORD WINAPI AsarLocalDsInitializeEarly(LPVOID param) {
    const auto* cfgPath = static_cast<const wchar_t*>(param);
    if (!cfgPath || !cfgPath[0]) return ERROR_INVALID_PARAMETER;

    AcquireSRWLockExclusive(&dsprobe::g_initLock);
    DWORD result = ERROR_DLL_INIT_FAILED;
    if (dsprobe::g_initState == dsprobe::InitState::Applied) {
        result = ERROR_SUCCESS;
    } else if (dsprobe::g_initState == dsprobe::InitState::Failed) {
        result = dsprobe::g_initError ? dsprobe::g_initError : ERROR_DLL_INIT_FAILED;
    } else if (dsprobe::g_initState == dsprobe::InitState::Applying) {
        result = ERROR_BUSY;
    } else {
        dsprobe::g_initState = dsprobe::InitState::Applying;
        result = dsprobe::initializeEarlyLocked(cfgPath);
        if (result == ERROR_SUCCESS) {
            dsprobe::g_initState = dsprobe::InitState::Applied;
            dsprobe::g_initError = ERROR_SUCCESS;
        } else {
            dsprobe::g_initState = dsprobe::InitState::Failed;
            dsprobe::g_initError = result;
        }
    }
    ReleaseSRWLockExclusive(&dsprobe::g_initLock);
    return result;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}
