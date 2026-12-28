#include "GraphicsSettingsDispatch.h"
#include "CampaignDisplay.h"
#include "ForgeImageProfile.h"
#include "NativePatchSet.h"
#include <intrin.h>
#include <atomic>
#include <array>
#include <cstring>
#include <iterator>
#include <new>
#include <span>

// Independently verified native hardware-detection callback. Its result payload
// contains only a signed dialog result at +0x28. Native rendering settings live
// at TLS +0x3050, which the app's UI dispatcher does not bind. Preserve the result
// and execute the original callback on a native thread with that context.
namespace {
// Entry through cmp [rip+0x47412fa], 0, jz, and the false return.
constexpr unsigned char ui4kAssetGateSignature[]{
    0x48, 0x83, 0xec, 0x48, 0x80, 0x3d, 0xfa, 0x12, 0x74, 0x04, 0x00,
    0x74, 0x07, 0x32, 0xc0, 0x48, 0x83, 0xc4, 0x48, 0xc3,
};
static_assert(asar::Ui4kAssetGateFnRva + 11u + 0x47412fau == asar::Ui4kAssetDisableFlagRva);
static_assert(asar::Ui4kAssetGateFnRva + sizeof(ui4kAssetGateSignature) <= asar::kForgeImageSize);
static_assert(asar::Ui4kAssetDisableFlagRva < asar::kForgeImageSize);
static_assert(asar::Ui4kAssetForceFlagRva < asar::kForgeImageSize);
static_assert(asar::WpfRequestedModeRva + sizeof(uint32_t) <= asar::kForgeImageSize);
static_assert(asar::WpfActiveModeRva + sizeof(uint32_t) <= asar::kForgeImageSize);
std::atomic<const unsigned char*> ui4kAssetGateImage{};
std::atomic<unsigned char> ui4kAssetGateBefore{};
static_assert(decltype(ui4kAssetGateImage)::is_always_lock_free);
static_assert(decltype(ui4kAssetGateBefore)::is_always_lock_free);

constexpr uint32_t fxaaSetterRva = 0x155ec80;
constexpr int32_t highResFxaaWidth = 1920;
unsigned char* image{};
using Result = bool(__fastcall*)(void*, const void*);
Result original{};
unsigned char* continuation{};
unsigned char savedPrologue[16]{};
bool settingsCommitted{};
std::atomic<uint32_t> phase{}, fault{}, deferred{}, completed{}, contextThreads{};
std::atomic<DWORD> appliedThread{};
std::atomic<uint32_t> resolutionPhase{}, resolutionFault{}, resolutionWidth{}, resolutionHeight{};
std::atomic<uint64_t> resolutionDeadline{};
std::atomic<uint32_t> fxaaNormalizePhase{0}; // idle, pending, running, done, fault
int32_t response{};
uint64_t deadline{};
template<class T> bool read(const void* at, T& value) noexcept {
    SIZE_T count{};
    return at && ReadProcessMemory(GetCurrentProcess(), at, &value, sizeof(value), &count) && count == sizeof(value);
}
bool ui4kAssetGateSignatureMatches(const unsigned char* candidate) noexcept {
    __try {
        return std::memcmp(candidate + asar::Ui4kAssetGateFnRva,
            ui4kAssetGateSignature, sizeof(ui4kAssetGateSignature)) == 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
DWORD writeUi4kAssetDisableFlag(unsigned char* candidate, unsigned char value) noexcept {
    __try {
        *reinterpret_cast<volatile unsigned char*>(candidate + asar::Ui4kAssetDisableFlagRva) = value;
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return ERROR_NOACCESS;
    }
}
bool tryReadSettingsBlock(uintptr_t& settings) noexcept {
    uint32_t index{};
    uintptr_t block{};
    const auto slots = reinterpret_cast<const uintptr_t*>(__readgsqword(0x58));
    return image && slots && read(image + 0x5f1d56c, index) && index < 1088 &&
        read(slots + index, block) && block && read(reinterpret_cast<void*>(block + 0x3050), settings) && settings;
}
void jump(unsigned char* at, const void* destination) {
    constexpr unsigned char indirect[]{0xff,0x25,0,0,0,0};
    memcpy(at, indirect, sizeof(indirect)); const auto target = reinterpret_cast<uintptr_t>(destination);
    memcpy(at + 6, &target, sizeof(target));
}
bool __fastcall receive(void* object, const void* argument) {
    uintptr_t settings{};
    if (tryReadSettingsBlock(settings)) return original(object, argument);
    int32_t value{};
    if (!read(static_cast<const unsigned char*>(argument) + 0x28, value) || value < -1 || value > 1)
        return original(object, argument);
    uint32_t expected = phase.load();
    if (expected != 0 && expected != 3) { fault.store(ERROR_BUSY); return true; }
    if (!phase.compare_exchange_strong(expected, 2)) { fault.store(ERROR_BUSY); return true; }
    response = value; deadline = GetTickCount64() + 10000; ++deferred; phase.store(1);
    return true; // Native callback acknowledges all three documented dialog results.
}
void invoke(const void* payload) noexcept {
    __try { original(nullptr, payload); ++completed; phase.store(3); appliedThread.store(GetCurrentThreadId()); }
    __except(EXCEPTION_EXECUTE_HANDLER) { fault.store(GetExceptionCode()); phase.store(4); }
}
void applyResolution() noexcept {
    __try {
        const auto width = resolutionWidth.load(), height = resolutionHeight.load();
        const auto count = *reinterpret_cast<const uint16_t*>(image + 0x48575f6);
        const auto table = *reinterpret_cast<const uint16_t* const*>(image + 0x48575f8);
        bool found = false;
        if (table && count <= 10) for (uint16_t i = 0; i < count; ++i)
            if (table[i * 2] == width && table[i * 2 + 1] == height) { found = true; break; }
        if (!found) { resolutionFault = ERROR_NOT_SUPPORTED; resolutionPhase = 4; return; }
        reinterpret_cast<void(__fastcall*)(uint32_t,uint32_t)>(image + 0x155e900)(width, height);
        resolutionPhase = 3;
    } __except(EXCEPTION_EXECUTE_HANDLER) { resolutionFault = GetExceptionCode(); resolutionPhase = 4; }
}
void normalizeColdStartFxaa(uintptr_t settings) noexcept {
    __try {
        const auto width = *reinterpret_cast<const int32_t*>(settings + 0xa4);
        const auto aaMode = *reinterpret_cast<const int32_t*>(settings + 0xa0);
        if (asar::ShouldNormalizeColdStartFxaa(width, aaMode))
            reinterpret_cast<void(__fastcall*)(int32_t)>(image + fxaaSetterRva)(2);
        fxaaNormalizePhase.store(3, std::memory_order_release);
    } __except(EXCEPTION_EXECUTE_HANDLER) {
        fxaaNormalizePhase.store(4, std::memory_order_release);
    }
}
}
DWORD asar::PrepareUi4kAssetGate(unsigned char* candidate, Ui4kAssetGatePatch& patch) noexcept {
    if (!patch.applied) patch = {};
    if (!candidate) return ERROR_INVALID_PARAMETER;
    if (patch.applied) return ERROR_ALREADY_INITIALIZED;
    if (!ui4kAssetGateSignatureMatches(candidate)) return ERROR_REVISION_MISMATCH;

    const auto* flag = candidate + Ui4kAssetDisableFlagRva;
    constexpr DWORD writable = PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    MEMORY_BASIC_INFORMATION info{};
    if (!VirtualQuery(flag, &info, sizeof(info)) || info.State != MEM_COMMIT ||
        (info.Protect & PAGE_GUARD) || !(info.Protect & writable)) return ERROR_NOACCESS;

    unsigned char before{};
    if (!read(flag, before)) return ERROR_NOACCESS;
    patch = {candidate, before, true, false};
    return ERROR_SUCCESS;
}

bool asar::Ui4kAssetGateUnchanged(const Ui4kAssetGatePatch& patch) noexcept {
    if (!patch.prepared || !patch.image || !ui4kAssetGateSignatureMatches(patch.image)) return false;
    __try {
        return *reinterpret_cast<const volatile unsigned char*>(patch.image + Ui4kAssetDisableFlagRva) == patch.before;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

DWORD asar::CommitUi4kAssetGate(Ui4kAssetGatePatch& patch) noexcept {
    if (!patch.prepared || patch.applied) return ERROR_INVALID_STATE;
    if (!Ui4kAssetGateUnchanged(patch)) return ERROR_REVISION_MISMATCH;
    if (const auto error = writeUi4kAssetDisableFlag(patch.image, 1)) return error;

    patch.applied = true;
    ui4kAssetGateBefore.store(patch.before, std::memory_order_relaxed);
    ui4kAssetGateImage.store(patch.image, std::memory_order_release);
    return ERROR_SUCCESS;
}

DWORD asar::RollbackUi4kAssetGate(Ui4kAssetGatePatch& patch) noexcept {
    if (!patch.applied || !patch.image) return ERROR_SUCCESS;
    if (const auto error = writeUi4kAssetDisableFlag(patch.image, patch.before)) return error;

    patch.applied = false;
    ui4kAssetGateImage.store(nullptr, std::memory_order_release);
    return ERROR_SUCCESS;
}

asar::Ui4kAssetGateState asar::ObserveUi4kAssetGate() noexcept {
    const auto* installedImage = ui4kAssetGateImage.load(std::memory_order_acquire);
    if (!installedImage) return {};

    Ui4kAssetGateState state{};
    state.beforeFlag = ui4kAssetGateBefore.load(std::memory_order_relaxed);
    if (!read(installedImage + Ui4kAssetDisableFlagRva, state.currentFlag) ||
        !read(installedImage + Ui4kAssetForceFlagRva, state.forceFlag) ||
        !read(installedImage + WpfRequestedModeRva, state.wpfRequested) ||
        !read(installedImage + WpfActiveModeRva, state.wpfActive) ||
        ui4kAssetGateImage.load(std::memory_order_acquire) != installedImage) return {};

    state.installed = 1;
    return state;
}

DWORD asar::PrepareHighResFxaaThreshold(unsigned char* candidate, NativePatchSet& patches) {
    static constexpr unsigned char preset[]{
        0x4c, 0x8b, 0x04, 0xfe, 0x41, 0xf7, 0xd9, 0x1b, 0xc9, 0x83, 0xe1, 0x02, 0x4b, 0x8b, 0x04, 0x07,
        0x81, 0xb8, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x7e, 0x07, 0x83, 0xf9, 0x02, 0x41,
        0x0f, 0x44, 0xcc, 0x89, 0x88, 0xa0, 0x00, 0x00, 0x00, 0xeb, 0x4a, 0x48, 0x8b, 0x04, 0xfe, 0x49,
    };
    static constexpr unsigned char resolution[]{
        0x00, 0x48, 0x8b, 0x0c, 0x0a, 0x89, 0x1d, 0xd9, 0x2f, 0xbe, 0x04, 0x89, 0x3d, 0xd7, 0x2f, 0xbe,
        0x04, 0x81, 0xb9, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x8b, 0x81, 0xa0, 0x00, 0x00,
        0x00, 0x7e, 0x0a, 0xba, 0x03, 0x00, 0x00, 0x00, 0x83, 0xf8, 0x02, 0xeb, 0x08, 0xba, 0x02, 0x00,
        0x00, 0x00, 0x83, 0xf8, 0x03, 0x0f, 0x44, 0xc2, 0x89, 0x81, 0xa0, 0x00, 0x00, 0x00, 0x48, 0x8b,
    };
    static constexpr unsigned char aaSetter[]{
        0x8b, 0x15, 0xe6, 0xe8, 0x9b, 0x04, 0x65, 0x48, 0x8b, 0x04, 0x25, 0x58, 0x00, 0x00, 0x00,
        0x41, 0xb8, 0x50, 0x30, 0x00, 0x00, 0x48, 0x8b, 0x04, 0xd0, 0x49, 0x8b, 0x14, 0x00,
        0x81, 0xba, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x7e, 0x12, 0x83, 0xf9, 0x02, 0xb8,
        0x03, 0x00, 0x00, 0x00, 0x0f, 0x44, 0xc8, 0x89, 0x8a, 0xa0, 0x00, 0x00, 0x00, 0xc3,
        0x83, 0xf9, 0x03, 0xb8, 0x02, 0x00, 0x00, 0x00, 0x0f, 0x44, 0xc8, 0x89, 0x8a, 0xa0, 0x00, 0x00, 0x00, 0xc3,
    };
    constexpr unsigned char threshold[]{highResFxaaWidth & 0xff, highResFxaaWidth >> 8, 0, 0};
    constexpr struct {
        uint32_t signatureRva, immediateRva;
        std::span<const unsigned char> signature;
    } sites[]{
        {0x155d425, 0x155d43b, preset},
        {0x155e960, 0x155e977, resolution},
        {fxaaSetterRva, 0x155eca3, aaSetter},
    };
    if (!candidate) return ERROR_INVALID_PARAMETER;
    for (const auto& site : sites) {
        if (std::memcmp(candidate + site.signatureRva, site.signature.data(), site.signature.size()))
            return ERROR_REVISION_MISMATCH;
    }
    for (const auto& site : sites) {
        if (patches.Overlaps(candidate + site.immediateRva, sizeof(threshold))) return ERROR_INVALID_PARAMETER;
    }

    // Stage all three writes before extending the shared transaction.
    try {
        std::array<NativePatch, std::size(sites)> prepared;
        for (size_t i = 0; i < std::size(sites); ++i) {
            const auto& site = sites[i];
            const auto before = site.signature.subspan(site.immediateRva - site.signatureRva, sizeof(threshold));
            prepared[i] = {candidate + site.immediateRva,
                {before.begin(), before.end()}, {std::begin(threshold), std::end(threshold)}};
        }
        patches.sites.insert(patches.sites.end(),
            std::make_move_iterator(prepared.begin()), std::make_move_iterator(prepared.end()));
    } catch (const std::bad_alloc&) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    return ERROR_SUCCESS;
}
void asar::CommitHighResFxaaThreshold() noexcept {
    fxaaNormalizePhase.store(1, std::memory_order_release);
}
void asar::RollbackHighResFxaaThreshold() noexcept {
    fxaaNormalizePhase.store(0, std::memory_order_release);
}
bool asar::HasPendingGraphicsSettingsWork() noexcept {
    return phase.load() == 1 || resolutionPhase.load() == 1 || fxaaNormalizePhase.load() == 1;
}
bool asar::ShouldNormalizeColdStartFxaa(int32_t width, int32_t aaMode) noexcept {
    return width > highResFxaaWidth && aaMode == 2;
}
DWORD asar::PrepareGraphicsSettings(unsigned char* candidate) noexcept {
    constexpr unsigned char expected[]{0x48,0x83,0xec,0x38,0x8b,0x42,0x28,0x83,0xf8,0xff,0x0f,0x84,0x88,0,0,0};
    constexpr unsigned char settings[]{0x40,0x53,0x48,0x81,0xec,0x60,0x02,0,0};
    if (!candidate || memcmp(candidate + 0x155d230, expected, sizeof(expected)) ||
        memcmp(candidate + 0x155e7a0, settings, sizeof(settings))) return ERROR_REVISION_MISMATCH;
    auto code = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!code) return GetLastError();
    // Relocate the conditional branch without changing its condition or target.
    memcpy(code, expected, 10); code[10] = 0x75; code[11] = 14;
    jump(code + 12, candidate + 0x155d2c8); jump(code + 26, candidate + 0x155d240);
    DWORD previous{};
    if (!VirtualProtect(code, 64, PAGE_EXECUTE_READ, &previous) || !FlushInstructionCache(GetCurrentProcess(), code, 40)) {
        const auto error = GetLastError(); VirtualFree(code, 0, MEM_RELEASE); return error;
    }
    image = candidate; continuation = code; original = reinterpret_cast<Result>(continuation);
    memcpy(savedPrologue, candidate + 0x155d230, sizeof(savedPrologue));
    settingsCommitted = false;
    return ERROR_SUCCESS;
}
void asar::CommitGraphicsSettings() noexcept {
    jump(image + 0x155d230, reinterpret_cast<void*>(&receive));
    image[0x155d23e] = image[0x155d23f] = 0x90;
    FlushInstructionCache(GetCurrentProcess(), image + 0x155d230, 16);
    settingsCommitted = true;
}
DWORD asar::RollbackGraphicsSettings() noexcept {
    RollbackHighResFxaaThreshold();
    if (image && settingsCommitted) {
        memcpy(image + 0x155d230, savedPrologue, sizeof(savedPrologue));
        FlushInstructionCache(GetCurrentProcess(), image + 0x155d230, 16);
        settingsCommitted = false;
    }
    if (continuation) {
        VirtualFree(continuation, 0, MEM_RELEASE);
        continuation = nullptr;
        original = nullptr;
    }
    image = nullptr;
    resolutionPhase = 0;
    return ERROR_SUCCESS;
}
void asar::ServiceGraphicsSettings(bool onRenderFrame) noexcept {
    if (!image) return;
    uintptr_t settings{};
    const bool context = tryReadSettingsBlock(settings);
    if (context) {
        ++contextThreads;
        uint32_t fxaaExpected = 1;
        if (onRenderFrame && fxaaNormalizePhase.compare_exchange_strong(fxaaExpected, 2))
            normalizeColdStartFxaa(settings);
    }
    uint32_t resolutionExpected = 1;
    if (context && resolutionPhase.compare_exchange_strong(resolutionExpected, 2)) applyResolution();
    else if (!context && resolutionPhase.load() == 1 && GetTickCount64() >= resolutionDeadline.load() &&
        resolutionPhase.compare_exchange_strong(resolutionExpected, 2)) {
        resolutionFault=WAIT_TIMEOUT; resolutionPhase=4;
    }
    if (phase.load() != 1) return;
    if (!context) {
        uint32_t timeoutExpected = 1;
        if (GetTickCount64() >= deadline && phase.compare_exchange_strong(timeoutExpected, 4)) fault.store(WAIT_TIMEOUT);
        return;
    }
    uint32_t expected = 1; if (!phase.compare_exchange_strong(expected, 2)) return;
    alignas(16) std::array<unsigned char, 0x30> payload{}; memcpy(payload.data() + 0x28, &response, sizeof(response));
    invoke(payload.data());
}
DWORD asar::RequestGraphicsResolution(uint32_t height) noexcept {
    if (!image || !settingsCommitted) return ERROR_NOT_READY;
    constexpr unsigned char signature[]{0x48,0x89,0x5c,0x24,0x18,0x57,0x48,0x81,0xec,0x60,0x01,0,0};
    if (memcmp(image + 0x155e900, signature, sizeof(signature))) return ERROR_REVISION_MISMATCH;
    if (!asar::display::IsPresetResolutionHeight(height)) return ERROR_INVALID_PARAMETER;
    if (resolutionPhase.load()) return ERROR_ALREADY_INITIALIZED;
    resolutionWidth=height * 16 / 9; resolutionHeight=height; resolutionFault=0;
    resolutionDeadline=GetTickCount64()+10000; resolutionPhase=1;
    return ERROR_SUCCESS;
}
asar::GraphicsResolutionState asar::ObserveGraphicsResolution() noexcept {
    return {resolutionPhase.load(), resolutionFault.load(), resolutionWidth.load(), resolutionHeight.load()};
}
asar::GraphicsSettingsState asar::ObserveGraphicsSettings() noexcept {
    return {phase.load(), fault.load(), deferred.load(), completed.load(), contextThreads.load(), appliedThread.load()};
}
