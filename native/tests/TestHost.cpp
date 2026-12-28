#include <windows.h>
#include <string>

static void handledException() {
    __try {
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

int wmain(int argc, wchar_t** argv) {
    if (argc != 2 && !(argc == 3 && wcscmp(argv[2], L"--exit") == 0)) return 2;
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    const auto eventName = std::wstring(argv[1]) + L"-trigger";
    const auto trigger = OpenEventW(SYNCHRONIZE, FALSE, eventName.c_str());
    if (!trigger) return 3;
    const auto wait = WaitForSingleObject(trigger, 45000);
    CloseHandle(trigger);
    if (wait != WAIT_OBJECT_0) return 4;
    handledException();
    if (argc == 3) ExitProcess(1);
    RaiseException(EXCEPTION_ACCESS_VIOLATION, EXCEPTION_NONCONTINUABLE, 0, nullptr);
    return 5;
}
