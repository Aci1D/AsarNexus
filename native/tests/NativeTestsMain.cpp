#include "NativeTests.h"

#include <iostream>
#include <string_view>

namespace fs = std::filesystem;

int wmain(int argc, wchar_t** argv) {
    if (argc == 4 && std::wstring_view(argv[1]) == L"--test-vfs-iat")
        return TestDsVfsIat(argv[2], std::wstring_view(argv[3]) == L"standalone");
    if (argc != 1 && (argc != 3 || std::wstring_view(argv[1]) != L"--filter")) return 2;
    const std::wstring_view filter = argc == 3 ? argv[2] : L"";
    wchar_t image[32768]{};
    const auto chars = GetModuleFileNameW(nullptr, image, static_cast<DWORD>(std::size(image)));
    if (!chars || chars >= std::size(image)) return 2;
    const auto binaryDir = fs::path(image).parent_path();
    const auto products = binaryDir.parent_path().parent_path();
    const auto scratch = fs::temp_directory_path() /
        (L"AsarNexus.NativeTests-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
    if (!fs::create_directory(scratch)) return 2;
    unsigned total{}, failed{};
    const auto run = [&](const wchar_t* name, auto test) {
        if (std::wstring_view(name).find(filter) == std::wstring_view::npos) return;
        ++total;
        try {
            test();
            std::wcout << L"PASS " << name << L'\n';
        } catch (const std::exception& error) {
            ++failed;
            std::wcerr << L"FAIL " << name << L" " << error.what() << L'\n';
        }
    };
    run(L"PeAndPatchSafety", [&] { TestPeAndPatchSafety(products); });
    run(L"ProbePipeAndCampaign", [&] { TestProbePipeAndCampaign(products); });
    run(L"HighResFxaaThreshold", &TestHighResFxaaThreshold);
    run(L"Ui4kAssetGate", &TestUi4kAssetGate);
    run(L"DisplayTiming", &TestDisplayTiming);
    run(L"ScreenModePolicy", &TestScreenModePolicy);
    run(L"GpuDeferredRelease", &TestGpuDeferredRelease);
    run(L"PipelineLibrary", &TestPipelineLibrary);
    run(L"InflateAccel", &TestInflateAccel);
    run(L"SoundTagGuard", &TestSoundTagGuard);
    run(L"CoopNonBlockingAndGates", [] { TestCoopGrants(); TestHandoffObserver(); TestLobbyTransport(); });
    run(L"TmsClient", [&] { TestTmsClient(scratch); });
    run(L"DsVfsAndProtocol", [&] { TestDsVfsAndProtocol(scratch, image); });
    run(L"DsPlatformAndTms", &TestDsPlatformAndTms);
    std::error_code cleanupError;
    fs::remove_all(scratch, cleanupError);
    if (cleanupError) {
        ++failed;
        std::cerr << "Test scratch cleanup failed: " << cleanupError.message() << '\n';
    }
    std::cout << "Native tests total=" << total << " failed=" << failed << '\n';
    return total && !failed ? 0 : 1;
}
