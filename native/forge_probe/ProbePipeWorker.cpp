#include "ProbePipeWorker.h"
#include "ProbePipeSession.h"
#include <appmodel.h>
#include <objbase.h>
#include <cstring>
#include <cwchar>
#include <iterator>
#include <memory>
#include <new>
#include <string>

extern "C" DWORD WINAPI AsarProbe(ProbeFrame* request) noexcept;

namespace {

constexpr DWORD kReconnectWaitMilliseconds = 250;
constexpr DWORD kWorkerReadyTimeoutMilliseconds = 15000;

SRWLOCK gWorkerLock = SRWLOCK_INIT;
HANDLE gWorkerThread = nullptr;
HANDLE gStopEvent = nullptr;
HANDLE gReadyEvent = nullptr;
std::wstring gActivePipeName;
DWORD gWorkerInitError = ERROR_SUCCESS;


struct WorkerComGuard {
    bool initialized = false;
    WorkerComGuard() noexcept {
        const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        initialized = (hr == S_OK || hr == S_FALSE);
    }
    WorkerComGuard(const WorkerComGuard&) = delete;
    WorkerComGuard& operator=(const WorkerComGuard&) = delete;
    ~WorkerComGuard() { if (initialized) CoUninitialize(); }
};

struct HandleCloser {
    HANDLE value = nullptr;
    explicit HandleCloser(HANDLE h = nullptr) noexcept : value(h) {}
    HandleCloser(const HandleCloser&) = delete;
    HandleCloser& operator=(const HandleCloser&) = delete;
    ~HandleCloser() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
};

bool validatePipeName(const ProbePipeInit& init, std::wstring& outName) {
    if (init.size != sizeof(ProbePipeInit) || init.version != kProbePipeInitVersion) return false;
    const wchar_t* nul = wmemchr(init.pipeName, L'\0', kProbePipeNameMaxChars);
    if (!nul) return false;
    const size_t length = static_cast<size_t>(nul - init.pipeName);
    constexpr size_t prefixLen = std::size(kProbePipeNamePrefix) - 1;
    if (length < 26 || length >= kProbePipeNameMaxChars) return false;
    if (wcsncmp(init.pipeName, kProbePipeNamePrefix, prefixLen) != 0) return false;
    if (wcsstr(init.pipeName, L"..") != nullptr) return false;
    if (wcschr(init.pipeName + prefixLen, L'\\') != nullptr ||
        wcschr(init.pipeName + prefixLen, L'/') != nullptr) {
        return false;
    }
    outName.assign(init.pipeName, length);
    return true;
}

DWORD WINAPI workerProc(LPVOID) noexcept {
    WorkerComGuard com;
    std::wstring pipeName;
    HANDLE stopEvent = nullptr;
    HANDLE readyEvent = nullptr;
    AcquireSRWLockShared(&gWorkerLock);
    pipeName = gActivePipeName;
    stopEvent = gStopEvent;
    readyEvent = gReadyEvent;
    ReleaseSRWLockShared(&gWorkerLock);

    auto message = std::unique_ptr<ProbePipeMessage>(new (std::nothrow) ProbePipeMessage{});
    HandleCloser ioEvent(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!message || !ioEvent.value || !stopEvent || !readyEvent) {
        const DWORD err = !message ? ERROR_NOT_ENOUGH_MEMORY : !ioEvent.value ? GetLastError() : ERROR_INVALID_HANDLE;
        AcquireSRWLockExclusive(&gWorkerLock);
        gWorkerInitError = err;
        ReleaseSRWLockExclusive(&gWorkerLock);
        if (readyEvent) SetEvent(readyEvent);
        return err;
    }

    AcquireSRWLockExclusive(&gWorkerLock);
    gWorkerInitError = ERROR_SUCCESS;
    ReleaseSRWLockExclusive(&gWorkerLock);
    SetEvent(readyEvent);

    while (WaitForSingleObject(stopEvent, 0) != WAIT_OBJECT_0) {
        HANDLE pipe = CreateFileW(
            pipeName.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe == INVALID_HANDLE_VALUE) {
            if (GetLastError() == ERROR_PIPE_BUSY) {
                if (!WaitNamedPipeW(pipeName.c_str(), kReconnectWaitMilliseconds) &&
                    WaitForSingleObject(stopEvent, 50) == WAIT_OBJECT_0) {
                    break;
                }
            } else if (WaitForSingleObject(stopEvent, kReconnectWaitMilliseconds) == WAIT_OBJECT_0) {
                break;
            }
            continue;
        }

        HandleCloser pipeGuard(pipe);
        ServeProbePipeFrames(pipe, stopEvent, ioEvent.value, *message, &AsarProbe);
    }
    return ERROR_SUCCESS;
}

DWORD waitForWorkerReady(HANDLE readyEvent, HANDLE thread) noexcept {
    const HANDLE handles[] = { readyEvent, thread };
    const DWORD wait = WaitForMultipleObjects(2, handles, FALSE, kWorkerReadyTimeoutMilliseconds);
    if (wait == WAIT_TIMEOUT) return ERROR_TIMEOUT;
    if (wait == WAIT_FAILED) return GetLastError();
    if (wait == WAIT_OBJECT_0 + 1) {
        DWORD exitCode;
        return GetExitCodeThread(thread, &exitCode) ? exitCode : GetLastError();
    }
    AcquireSRWLockShared(&gWorkerLock);
    const DWORD err = gWorkerInitError;
    ReleaseSRWLockShared(&gWorkerLock);
    return err;
}

} // namespace

extern "C" __declspec(dllexport) DWORD WINAPI AsarStartProbePipe(ProbePipeInit* init) noexcept {
    if (!init || init->size != sizeof(ProbePipeInit) || init->version != kProbePipeInitVersion) {
        return ERROR_INVALID_PARAMETER;
    }
    ProbePipeInit localInit{};
    memcpy(&localInit, init, sizeof(localInit));
    std::wstring targetPipe;
    if (!validatePipeName(localInit, targetPipe)) return ERROR_INVALID_PARAMETER;

    wchar_t family[256]{};
    UINT32 familyCount = static_cast<UINT32>(std::size(family));
    if (GetCurrentPackageFamilyName(&familyCount, family) != ERROR_SUCCESS ||
        wcscmp(family, L"Microsoft.Halo5Forge_8wekyb3d8bbwe") != 0) {
        return ERROR_ACCESS_DENIED;
    }

    HANDLE readyEventToWait = nullptr;
    AcquireSRWLockExclusive(&gWorkerLock);
    if (gWorkerThread != nullptr) {
        const bool samePipe = (gActivePipeName == targetPipe);
        readyEventToWait = gReadyEvent;
        ReleaseSRWLockExclusive(&gWorkerLock);
        if (!samePipe) return ERROR_ALREADY_INITIALIZED;
        return waitForWorkerReady(readyEventToWait, gWorkerThread);
    }

    HMODULE selfModule = nullptr;
    if (!GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&AsarStartProbePipe),
            &selfModule)) {
        const DWORD pinErr = GetLastError();
        ReleaseSRWLockExclusive(&gWorkerLock);
        return pinErr ? pinErr : ERROR_MOD_NOT_FOUND;
    }

    if (!gStopEvent) gStopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    else ResetEvent(gStopEvent);
    if (!gReadyEvent) gReadyEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    else ResetEvent(gReadyEvent);
    if (!gStopEvent || !gReadyEvent) {
        const DWORD eventErr = GetLastError();
        ReleaseSRWLockExclusive(&gWorkerLock);
        return eventErr ? eventErr : ERROR_NOT_ENOUGH_MEMORY;
    }

    gActivePipeName = targetPipe;
    gWorkerInitError = ERROR_SUCCESS;
    gWorkerThread = CreateThread(nullptr, 0, &workerProc, nullptr, 0, nullptr);
    if (!gWorkerThread) {
        const DWORD threadErr = GetLastError();
        gActivePipeName.clear();
        ReleaseSRWLockExclusive(&gWorkerLock);
        return threadErr ? threadErr : ERROR_NOT_ENOUGH_MEMORY;
    }
    readyEventToWait = gReadyEvent;
    ReleaseSRWLockExclusive(&gWorkerLock);

    return waitForWorkerReady(readyEventToWait, gWorkerThread);
}
