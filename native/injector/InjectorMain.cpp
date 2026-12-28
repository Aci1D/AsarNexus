#include "Injector.h"
#include <iostream>

int wmain(int argc, wchar_t** argv) {
    try {
        if (argc == 2 && wcscmp(argv[1], L"--inspect-forge-state") == 0) return InspectForgeExecution(false);
        if (argc == 2 && wcscmp(argv[1], L"--resume-forge") == 0) return InspectForgeExecution(true);
        if (argc == 2 && wcscmp(argv[1], L"--release-forge-debugging") == 0) return ReleaseForgeDebugging();
        if (argc == 2 && wcscmp(argv[1], L"--release-localds-debugging") == 0) return ReleaseLocalDsDebugging();
        if (argc == 7 && wcscmp(argv[1], L"--startup-ds-session") == 0 && wcscmp(argv[3], L"-p") == 0 && wcscmp(argv[5], L"-tid") == 0)
            return PrepareDsSession(argv[2], std::stoul(argv[4]), std::stoul(argv[6]));
        if (argc == 7 && wcscmp(argv[1], L"--init-localds-win32") == 0)
            return InitLocalDsWin32(argc, argv);
        if (argc == 3 && wcscmp(argv[1], L"--activate-forge-app") == 0) return ActivateForge(argv[2]);
        if ((argc == 4 || argc == 5 || argc == 6) && wcscmp(argv[1], L"--activate-localds") == 0) {
            const wchar_t* appArgs = L"";
            bool handoffAck = false;
            if (argc == 5) {
                if (wcscmp(argv[4], L"--handoff-ack") == 0) handoffAck = true;
                else appArgs = argv[4];
            } else if (argc == 6) {
                if (wcscmp(argv[5], L"--handoff-ack") != 0) {
                    std::cerr << "{\"status\":\"invalid-arguments\"}\n";
                    return 2;
                }
                appArgs = argv[4];
                handoffAck = true;
            }
            return ActivateLocalDs(argv[2], argv[3], appArgs, handoffAck);
        }
        if (argc == 11 && wcscmp(argv[1], L"--inject-probe") == 0) return injectProbe(argv);
        if (argc == 7 && wcscmp(argv[1], L"--collect-game") == 0) return collectGame(argv);
        if (argc == 4 && wcscmp(argv[1], L"--self-test-game") == 0) return selfTestGame(argv[2], argv[3], false);
        if ((argc == 4 || argc == 5) && wcscmp(argv[1], L"--self-test-game-exit") == 0) return selfTestGame(argv[2], argv[3], true);
        std::cerr << "{\"status\":\"invalid-arguments\"}\n";
        return 2;
    } catch (const std::exception& error) { std::cerr << "{\"status\":\"error\",\"message\":" << json(error.what()) << "}\n"; return 1; }
}
