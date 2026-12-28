#include "Telemetry.h"
#include <string>
#include <intrin.h>
#include "RenderDiagnostics.h"
#include "ExceptionDiagnostics.h"
#include "FreeTypeRasterGuard.h"

static asar::Shared* shared = nullptr;
static HANDLE mapping = nullptr, crashEvent = nullptr, stopEvent = nullptr, worker = nullptr;
static PVOID handler = nullptr;
static volatile LONG initialized = 0;
static SRWLOCK initLock = SRWLOCK_INIT;
static DWORD observeTls = TLS_OUT_OF_INDEXES;
static HANDLE telemetryFile = nullptr;
static bool gameMode = false;
static std::wstring gamePath;

static void cleanupPartialInit() noexcept {
    if (stopEvent) SetEvent(stopEvent);
    if (worker) {
        (void)WaitForSingleObject(worker, 2000);
        CloseHandle(worker);
        worker = nullptr;
    }
    if (handler) {
        RemoveVectoredExceptionHandler(handler);
        handler = nullptr;
    }
    if (stopEvent) { CloseHandle(stopEvent); stopEvent = nullptr; }
    if (crashEvent) { CloseHandle(crashEvent); crashEvent = nullptr; }
    if (shared) { UnmapViewOfFile(shared); shared = nullptr; }
    if (mapping) { CloseHandle(mapping); mapping = nullptr; }
    if (telemetryFile && telemetryFile != INVALID_HANDLE_VALUE) { CloseHandle(telemetryFile); }
    telemetryFile = nullptr;
    gameMode = false;
    gamePath.clear();
}

static void waitForSnapshot(asar::CrashSnapshot* slot) noexcept {
    if (!gameMode) {
        if (crashEvent) SetEvent(crashEvent);
    } else if (!shared || !InterlockedCompareExchange(&shared->collectorReady, 0, 0)) {
        return;
    }
    const auto until = GetTickCount64() + (gameMode ? 1500 : 5000);
    while (InterlockedCompareExchange(&slot->state, 0, 0) != 3 && GetTickCount64() < until) Sleep(10);
}
extern "C" __declspec(dllexport) void WINAPI AsarCaptureProcessExit(DWORD status, const void* caller) {
    // A synthetic dump reason describes a requested exit; it is not raised as an exception.
    if (!shared) return;
    auto* slot = asar::reserveSnapshot(shared, true); if (!slot) return;
    if (gameMode) asar::RecordNativeExit(status, caller);
    RtlCaptureContext(&slot->context);
    slot->exception = {}; slot->exception.ExceptionCode = 0xe0420001;
    slot->exception.ExceptionAddress = const_cast<void*>(caller);
    slot->exception.NumberParameters = 2; slot->exception.ExceptionInformation[0] = status;
    slot->exception.ExceptionInformation[1] = reinterpret_cast<uintptr_t>(caller);
    asar::emit(shared, 6, status); asar::publishSnapshot(slot); waitForSnapshot(slot);
}

extern "C" __declspec(dllexport) void WINAPI AsarRecordGameEvent(DWORD id, DWORD code) {
    if (shared && gameMode && id == 5) asar::emit(shared, id, code);
}

extern "C" __declspec(dllexport) DWORD WINAPI AsarGetFreeTypeGuardState(uint64_t* splits) noexcept {
    const auto state = asar::ObserveFreeTypeRasterGuard();
    if (splits) *splits = state.splits;
    return state.installed ? ERROR_SUCCESS : ERROR_NOT_READY;
}

static bool copyExceptionSnapshot(asar::CrashSnapshot* slot, EXCEPTION_POINTERS* exception, DWORD& outCode) noexcept {
    __try {
        if (!exception || !exception->ExceptionRecord || !exception->ContextRecord) return false;
        outCode = exception->ExceptionRecord->ExceptionCode;
        slot->exception = *exception->ExceptionRecord;
        slot->exception.ExceptionRecord = nullptr;
        slot->context = *exception->ContextRecord;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

static bool readExceptionCodeSafe(EXCEPTION_POINTERS* exception, DWORD& outCode) noexcept {
    __try {
        if (!exception || !exception->ExceptionRecord || !exception->ContextRecord) return false;
        outCode = exception->ExceptionRecord->ExceptionCode;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

static LONG CALLBACK Observe(EXCEPTION_POINTERS* exception) {
    const auto incoming = GetLastError();
    if (!exception || !exception->ExceptionRecord || !exception->ContextRecord) {
        SetLastError(incoming);
        return EXCEPTION_CONTINUE_SEARCH;
    }
    const DWORD tlsSlot = observeTls;
    if (tlsSlot != TLS_OUT_OF_INDEXES) {
        if (TlsGetValue(tlsSlot) != nullptr) {
            SetLastError(incoming);
            return EXCEPTION_CONTINUE_SEARCH;
        }
        TlsSetValue(tlsSlot, reinterpret_cast<void*>(uintptr_t{1}));
    }
    if (shared) asar::RecordFirstChanceException(exception);
    DWORD code{};
    if (shared && readExceptionCodeSafe(exception, code) &&
        (code == EXCEPTION_ACCESS_VIOLATION || code == EXCEPTION_ILLEGAL_INSTRUCTION)) {
        // Existing game helpers use breakpoints/VEH. Never consume or misclassify those traps.
        if (auto* slot = asar::reserveSnapshot(shared, false)) {
            if (copyExceptionSnapshot(slot, exception, code)) {
                asar::emit(shared, 3, code);
                asar::publishSnapshot(slot);
                waitForSnapshot(slot);
            } else {
                InterlockedExchange(&slot->state, 0);
            }
        }
    }
    if (tlsSlot != TLS_OUT_OF_INDEXES) TlsSetValue(tlsSlot, nullptr);
    SetLastError(incoming);
    return EXCEPTION_CONTINUE_SEARCH;
}
static DWORD WINAPI Pump(void*) {
    asar::emit(shared, 1);
    auto heartbeat = GetTickCount64();
    while (WaitForSingleObject(stopEvent, 100) == WAIT_TIMEOUT) {
        asar::PollGraphicsDevice(); asar::DrainExceptionObservations();
        if (GetTickCount64() - heartbeat >= (gameMode ? 1000u : 100u)) {
            asar::emit(shared, 2); heartbeat = GetTickCount64();
        }
    }
    asar::DrainExceptionObservations();
    asar::emit(shared, 4); return 0;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarInitializeGame(asar::GameInit* init) {
    if (!init || init->size != sizeof(asar::GameInit) || init->abi != asar::Abi ||
        !wmemchr(init->path, 0, 1024) || init->pid != GetCurrentProcessId()) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&initLock);
    if (InterlockedCompareExchange(&initialized, 0, 0) != 0) {
        const DWORD status = (gameMode && gamePath == init->path) ? ERROR_SUCCESS : ERROR_ALREADY_INITIALIZED;
        ReleaseSRWLockExclusive(&initLock);
        return status;
    }
    DWORD result = ERROR_SUCCESS;
    try {
        gameMode = true; gamePath = init->path;
        telemetryFile = CreateFileW(init->path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (telemetryFile == INVALID_HANDLE_VALUE) {
            result = GetLastError();
            telemetryFile = nullptr;
        }
        if (!result) {
            mapping = CreateFileMappingW(telemetryFile, nullptr, PAGE_READWRITE, 0, 0, nullptr);
            if (mapping) shared = static_cast<asar::Shared*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(asar::Shared)));
            if (!shared || shared->magic != asar::Magic || shared->abi != asar::Abi || shared->targetPid != init->pid || shared->creation != init->creation)
                result = ERROR_REVISION_MISMATCH;
        }
        if (!result) {
            asar::InitializeRenderJournal(gamePath + L".render.jsonl", true);
            if (asar::ShouldEnableDredFromEnvironment())
                (void)asar::EnableDeviceRemovedExtendedData();
            asar::InitializeLifecycleDiagnostics();
            stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!stopEvent) result = GetLastError();
        }
        if (!result) result = asar::InstallFreeTypeRasterGuardOnStartup();
        if (!result) result = asar::InstallExitDiagnostics();
        if (!result) {
            handler = AddVectoredExceptionHandler(0, Observe);
            if (!handler) result = ERROR_NOT_ENOUGH_MEMORY;
        }
        if (!result) {
            worker = CreateThread(nullptr, 0, Pump, nullptr, 0, nullptr);
            if (!worker) result = GetLastError();
        }
        if (!result) {
            InterlockedExchange(&shared->initialized, 1);
            InterlockedExchange(&initialized, 1);
        } else {
            cleanupPartialInit();
        }
    } catch (...) {
        cleanupPartialInit();
        result = ERROR_NOT_ENOUGH_MEMORY;
    }
    ReleaseSRWLockExclusive(&initLock);
    return result;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarInitialize(asar::Init* init) {
    if (!init || init->size != sizeof(asar::Init) || init->abi != asar::Abi || !wmemchr(init->channel, 0, 128) || !wmemchr(init->renderPath, 0, 1024) || !init->renderPath[0]) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&initLock);
    if (InterlockedCompareExchange(&initialized, 0, 0) != 0) {
        ReleaseSRWLockExclusive(&initLock);
        return ERROR_ALREADY_INITIALIZED;
    }
    DWORD result = ERROR_SUCCESS;
    try {
        const std::wstring name(init->channel);
        mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name.c_str());
        if (mapping) shared = static_cast<asar::Shared*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(asar::Shared)));
        if (!shared || shared->magic != asar::Magic || shared->abi != asar::Abi) result = ERROR_REVISION_MISMATCH;
        if (!result) {
            asar::InitializeRenderJournal(init->renderPath);
            crashEvent = OpenEventW(EVENT_MODIFY_STATE, FALSE, (name + L"-crash").c_str());
            stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!crashEvent || !stopEvent) result = ERROR_INVALID_HANDLE;
        }
        if (!result) result = asar::InstallExitDiagnostics();
        if (!result) {
            handler = AddVectoredExceptionHandler(0, Observe);
            if (!handler) result = ERROR_NOT_ENOUGH_MEMORY;
        }
        if (!result) {
            worker = CreateThread(nullptr, 0, Pump, nullptr, 0, nullptr);
            if (!worker) result = GetLastError();
        }
        if (!result) {
            InterlockedExchange(&initialized, 1);
        } else {
            cleanupPartialInit();
        }
    } catch (...) {
        cleanupPartialInit();
        result = ERROR_NOT_ENOUGH_MEMORY;
    }
    ReleaseSRWLockExclusive(&initLock);
    return result;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarStopTelemetry(void*) {
    if (stopEvent) SetEvent(stopEvent);
    return ERROR_SUCCESS; // No unload while callbacks or exception handlers may still be active.
}
BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(instance);
        observeTls = TlsAlloc();
        asar::InitializeExceptionDiagnostics();
    } else if (reason == DLL_PROCESS_DETACH) {
        asar::ShutdownExceptionDiagnostics();
        if (observeTls != TLS_OUT_OF_INDEXES) {
            TlsFree(observeTls);
            observeTls = TLS_OUT_OF_INDEXES;
        }
    }
    return TRUE;
}
