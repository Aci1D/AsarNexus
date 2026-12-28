#pragma once
#include <cstddef>

#include <windows.h>
#include <filesystem>
#include <stdexcept>

inline void check(bool pass, const char* description) {
    if (!pass) throw std::runtime_error(description);
}

void FailAllocationOfSizeForTest(std::size_t size) noexcept;

struct TestHandle {
    HANDLE value;
    explicit TestHandle(HANDLE handle) noexcept : value(handle) {}
    ~TestHandle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    TestHandle(const TestHandle&) = delete;
    TestHandle& operator=(const TestHandle&) = delete;
    explicit operator bool() const noexcept { return value && value != INVALID_HANDLE_VALUE; }
    operator HANDLE() const noexcept { return value; }
};

inline std::filesystem::path ActiveBuildConfigDir() {
    wchar_t image[32768]{};
    const auto chars = GetModuleFileNameW(nullptr, image, static_cast<DWORD>(std::size(image)));
    if (chars && chars < std::size(image)) {
        const auto name = std::filesystem::path(image).parent_path().filename();
        if (!name.empty()) return name;
    }
    return L"Release";
}

void TestPeAndPatchSafety(const std::filesystem::path& products);
void TestProbePipeAndCampaign(const std::filesystem::path& products);
void TestHighResFxaaThreshold();
void TestUi4kAssetGate();
void TestDisplayTiming();
void TestScreenModePolicy();
void TestGpuDeferredRelease();
void TestPipelineLibrary();
void TestInflateAccel();
void TestSoundTagGuard();
void TestCoopGrants();
void TestHandoffObserver();
void TestLobbyTransport();
void TestTmsClient(const std::filesystem::path& scratch);
int TestDsVfsIat(const std::filesystem::path& root, bool standalone);
void TestDsVfsAndProtocol(const std::filesystem::path& scratch, const wchar_t* image);
void TestDsPlatformAndTms();
