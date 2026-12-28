#include "CoopNetworkModuleBinding.h"
#include "ForgeImageProfile.h"
#include "CoopBridge.h"
#include "NativePatchSet.h"
#include <cstring>
#include <span>

namespace asar {
namespace {
constexpr uint32_t kExpandModulesRva = 0x11018c0;
constexpr unsigned char kExpandModulesPrologue[] = {
    0x40, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57
};
constexpr uint32_t kCampaignLevelsTableRva = 0x5eb0c90;
constexpr uint32_t kCampaignLevelsStride = 0x13c0;
constexpr uint32_t kCampaignLevelsCount = 19;
constexpr uint32_t kDescriptorSize = 0x1178;
constexpr uint32_t kDescriptorModulesOffset = 0x08;
constexpr uint32_t kDescriptorModulesCapacity = 0x1040;
constexpr uint32_t kDescriptorScenarioOffset = 0x1048;
constexpr uint32_t kDescriptorScenarioCapacity = 260;
constexpr uint32_t kDescriptorMapIdOffset = 0x1150;
constexpr uint32_t kRowMapIdOffset = 0x04;
constexpr uint32_t kRowTargetSizeOffset = 0x148;
constexpr uint32_t kRowModulesOffset = 0x150;

using ExpandModulesFn = uint64_t(*)(void*, void*);

unsigned char* g_moduleBase{};
ExpandModulesFn g_expandTrampoline{};
bool g_bindingReady{};
volatile LONG64 g_observedCount{};
volatile LONG64 g_reboundCount{};
volatile LONG g_lastMapId{};
volatile LONG g_lastTargetSize{};

bool safeReadBytes(const void* src, void* dst, size_t len) noexcept {
    if (!src || !dst) return false;
    __try {
        memcpy(dst, src, len);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

template <typename T>
bool safeRead(const void* src, T& out) noexcept {
    return safeReadBytes(src, &out, sizeof(T));
}

bool tryRebindDescriptor(const void* input, uint8_t* candidate) noexcept {
    auto* image = g_moduleBase;
    if (!image || !input) return false;
    if (!safeReadBytes(input, candidate, kDescriptorSize)) return false;

    uint32_t size{};
    memcpy(&size, candidate, sizeof(size));
    if (size > kDescriptorModulesCapacity) return false;

    const auto* rawScenario = reinterpret_cast<const char*>(candidate + kDescriptorScenarioOffset);
    if (!memchr(rawScenario, 0, kDescriptorScenarioCapacity)) return false;

    char normalized[kDescriptorScenarioCapacity + 1]{};
    memcpy(normalized, rawScenario, kDescriptorScenarioCapacity);
    for (uint32_t i = 0; i < kDescriptorScenarioCapacity && normalized[i]; ++i) {
        if (normalized[i] == '\\') normalized[i] = '/';
    }
    if (strncmp(normalized, "levels/", 7) != 0) return false;

    uint32_t mapId{};
    memcpy(&mapId, candidate + kDescriptorMapIdOffset, sizeof(mapId));
    if (mapId == 0 || mapId == 0xFFFFFFFFu) return false;

    uintptr_t tableAddress{};
    if (!safeRead(image + kCampaignLevelsTableRva, tableAddress) || !tableAddress) return false;
    const auto* tableBytes = reinterpret_cast<const unsigned char*>(tableAddress);

    uint32_t stride{};
    uint32_t count{};
    uintptr_t rowsAddress{};
    if (!safeRead(tableBytes + 0x20, stride) || stride != kCampaignLevelsStride) return false;
    if (!safeRead(tableBytes + 0x50, count) || count != kCampaignLevelsCount) return false;
    if (!safeRead(tableBytes + 0x58, rowsAddress) || !rowsAddress) return false;

    const auto* rows = reinterpret_cast<const unsigned char*>(rowsAddress);
    const unsigned char* match{};
    uint32_t matches{};
    for (uint32_t i = 0; i < count; ++i) {
        const auto* row = rows + static_cast<size_t>(i) * stride;
        uint32_t rowMapId{};
        if (!safeRead(row + kRowMapIdOffset, rowMapId)) return false;
        if (rowMapId == mapId) {
            match = row;
            ++matches;
        }
    }
    if (matches != 1 || !match) return false;

    uint32_t targetSize{};
    if (!safeRead(match + kRowTargetSizeOffset, targetSize)) return false;
    if (targetSize == 0 || targetSize > kDescriptorModulesCapacity) return false;

    uint8_t target[kDescriptorModulesCapacity]{};
    if (!safeReadBytes(match + kRowModulesOffset, target, targetSize)) return false;
    if (target[targetSize - 1] != 0) return false;

    memset(candidate + kDescriptorModulesOffset, 0, kDescriptorModulesCapacity);
    memcpy(candidate + kDescriptorModulesOffset, target, targetSize);
    memcpy(candidate, &targetSize, sizeof(targetSize));

    InterlockedIncrement64(&g_reboundCount);
    InterlockedExchange(&g_lastMapId, static_cast<LONG>(mapId));
    InterlockedExchange(&g_lastTargetSize, static_cast<LONG>(targetSize));
    return true;
}

uint64_t CoopExpandNetworkModules(void* input, void* output) noexcept {
    const auto original = g_expandTrampoline;
    if (!original) return 0;
    if (!input || (!CoopBridgeHasActiveEndpoint())) {
        return original(input, output);
    }

    InterlockedIncrement64(&g_observedCount);
    alignas(16) uint8_t candidate[kDescriptorSize]{};
    const bool bound = tryRebindDescriptor(input, candidate);
    return original(bound ? candidate : input, output);
}
} // namespace

DWORD PrepareCoopNetworkModuleBinding(unsigned char* image, NativePatchSet& patches) noexcept {
    g_bindingReady = false;
    if (!image) return ERROR_INVALID_PARAMETER;

    if (!asar::VerifyForgePeHeaders(image))
        return ERROR_REVISION_MISMATCH;

    unsigned char actualPrologue[sizeof(kExpandModulesPrologue)]{};
    if (!safeReadBytes(image + kExpandModulesRva, actualPrologue, sizeof(actualPrologue)) ||
        memcmp(actualPrologue, kExpandModulesPrologue, sizeof(kExpandModulesPrologue)) != 0)
        return ERROR_REVISION_MISMATCH;

    unsigned char trampolineBytes[sizeof(kExpandModulesPrologue) + 6 + 8]{};
    memcpy(trampolineBytes, kExpandModulesPrologue, sizeof(kExpandModulesPrologue));
    constexpr unsigned char indirectJump[] = {0xff, 0x25, 0x00, 0x00, 0x00, 0x00};
    memcpy(trampolineBytes + sizeof(kExpandModulesPrologue), indirectJump, sizeof(indirectJump));
    const uint64_t resumeAddress = reinterpret_cast<uint64_t>(image + kExpandModulesRva + sizeof(kExpandModulesPrologue));
    memcpy(trampolineBytes + sizeof(kExpandModulesPrologue) + sizeof(indirectJump), &resumeAddress, sizeof(resumeAddress));

    try {
        auto* emitted = patches.Emit(std::span<const unsigned char>(trampolineBytes, sizeof(trampolineBytes)));
        const DWORD error = patches.Redirect(
            image + kExpandModulesRva,
            std::span<const unsigned char>(kExpandModulesPrologue, sizeof(kExpandModulesPrologue)),
            reinterpret_cast<const void*>(&CoopExpandNetworkModules));
        if (error) return error;
        g_moduleBase = image;
        g_expandTrampoline = reinterpret_cast<ExpandModulesFn>(emitted);
        return ERROR_SUCCESS;
    } catch (...) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}

void CommitCoopNetworkModuleBinding() noexcept {
    if (g_moduleBase && g_expandTrampoline) g_bindingReady = true;
}

void RollbackCoopNetworkModuleBinding() noexcept {
    g_bindingReady = false;
    g_expandTrampoline = nullptr;
    g_moduleBase = nullptr;
}

bool CoopNetworkModuleBindingReady() noexcept {
    return g_bindingReady;
}

void CoopNetworkModuleBindingSnapshot(CoopNetworkModuleBindingStats& stats) noexcept {
    stats.observedCount = static_cast<uint64_t>(InterlockedCompareExchange64(&g_observedCount, 0, 0));
    stats.reboundCount = static_cast<uint64_t>(InterlockedCompareExchange64(&g_reboundCount, 0, 0));
    stats.lastMapId = static_cast<uint32_t>(InterlockedCompareExchange(&g_lastMapId, 0, 0));
    stats.lastTargetSize = static_cast<uint32_t>(InterlockedCompareExchange(&g_lastTargetSize, 0, 0));
}
}
