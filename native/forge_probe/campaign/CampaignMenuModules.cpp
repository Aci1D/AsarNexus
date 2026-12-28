#include "CampaignMenuModules.h"
#include "NativePatchSet.h"
#include <atomic>
#include <cstring>

namespace {
using namespace asar::menuModules;
unsigned char* image{};
char alias[256]{};
std::atomic<bool> configured{};
std::atomic<uint32_t> carried{}, present{}, missing{}, faults{};
bool named(uintptr_t object, const char* name) { return !strcmp(reinterpret_cast<const char*>(object + 0x4228), name); }
CarryResult carry(uintptr_t backend) {
    try {
        return Carry(*reinterpret_cast<const List*>(backend + 0x168), *reinterpret_cast<List*>(backend + 0x180),
            alias, reinterpret_cast<Grow>(image + 0xa5fc60), named);
    } catch (...) { return CarryResult::Invalid; }
}
void carryCaught(uintptr_t backend) noexcept {
    // Native allocation may throw; malformed native pointers may raise SEH.
    // Neither failure is allowed to prevent the backend's original swap.
    __try {
        switch (carry(backend)) {
        case CarryResult::Carried: ++carried; break;
        case CarryResult::Present: ++present; break;
        case CarryResult::Missing: ++missing; break;
        default: ++faults; break;
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) { ++faults; }
}
uint64_t __fastcall swap(uintptr_t backend) {
    const auto incoming = GetLastError();
    if (configured.load(std::memory_order_acquire)) carryCaught(backend);
    SetLastError(incoming);
    return reinterpret_cast<uint64_t(__fastcall*)(uintptr_t)>(image + 0xa5a330)(backend);
}
}

DWORD asar::SetCampaignMenuModule(const char* name) noexcept {
    if (!name || !*name || strnlen_s(name, sizeof(alias)) >= sizeof(alias) || strchr(name, '/') || strchr(name, '\\'))
        return ERROR_INVALID_NAME;
    if (configured.load(std::memory_order_acquire)) return strcmp(alias, name) ? ERROR_ALREADY_INITIALIZED : ERROR_SUCCESS;
    strcpy_s(alias, name); configured.store(true, std::memory_order_release); return ERROR_SUCCESS;
}
asar::MenuModuleObservation asar::ObserveCampaignMenuModules() noexcept {
    return {carried.load(), present.load(), missing.load(), faults.load()};
}
DWORD asar::PrepareCampaignMenuModules(unsigned char* candidate, NativePatchSet& patches) noexcept {
    // IDA: A5D980 worker is the sole caller; retain the original function's
    // prologue/unwind and return value by redirecting this CALL, not its entry.
    constexpr unsigned char call[]{0xe8,0xa5,0xc7,0xff,0xff};
    constexpr unsigned char swapFirst[]{0x48,0x89,0x5c,0x24,0x20,0x57,0x48,0x83,0xec,0x20,0x48,0x8d,0x99,0x80,0x01,0,0};
    constexpr unsigned char growFirst[]{0x48,0x83,0xec,0x28,0x4c,0x8b,0x51,0x10,0x4c,0x8b,0xc9,0x4c,0x8b,0x41,0x08};
    constexpr unsigned char moduleName[]{0x49,0x8d,0x89,0x28,0x42,0,0};
    if (!candidate || memcmp(candidate + 0xa5a330, swapFirst, sizeof(swapFirst)) ||
        memcmp(candidate + 0xa5fc60, growFirst, sizeof(growFirst)) ||
        memcmp(candidate + 0xa5d5a5, moduleName, sizeof(moduleName))) return ERROR_REVISION_MISMATCH;
    try {
        const auto error = patches.Redirect(candidate + 0xa5db86, call, reinterpret_cast<void*>(&swap), true);
        if (!error) image = candidate;
        return error;
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}
