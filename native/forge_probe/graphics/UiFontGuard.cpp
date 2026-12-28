#include "UiFontGuard.h"

#include <intrin.h>
#include <atomic>
#include <cstring>

namespace {

unsigned char* image{};
std::atomic<uint32_t> installed{};
std::atomic<uint32_t> skipped{};
std::atomic<uint32_t> repaired{};

using Valid = bool(__fastcall*)(const uint32_t*);

constexpr uint32_t kCalls[3] = {
    asar::UiFontSetCallRva, asar::UiFontCallRva, asar::UiFontGraphCallRva};
constexpr uint32_t kStubs[3] = {
    asar::UiFontSetStubRva, asar::UiFontStubRva, asar::UiFontGraphStubRva};

void writeAbsoluteJump(unsigned char* at, void* target) noexcept {
    at[0] = 0x48; at[1] = 0xb8;
    const auto address = reinterpret_cast<uint64_t>(target);
    memcpy(at + 2, &address, 8);
    at[10] = 0xff; at[11] = 0xe0;
}

// E8 rel32's displacement often sits at an unaligned address (e.g. 0x1710A0F).
// Interlocked LONG ops require 4-byte alignment; use a plain copy under the
// install transaction's suspended-thread + writable-page window instead.
void writeCallRelative(unsigned char* callSite, LONG relative) noexcept {
    memcpy(callSite + 1, &relative, sizeof(LONG));
    FlushInstructionCache(GetCurrentProcess(), callSite, 5);
}

void restoreSite(unsigned char* base, const asar::UiFontGuardSite& site) noexcept {
    memcpy(base + site.call, site.callBefore.data(), site.callBefore.size());
    memcpy(base + site.stub, site.stubBefore.data(), site.stubBefore.size());
    FlushInstructionCache(GetCurrentProcess(), base + site.call, 5);
    FlushInstructionCache(GetCurrentProcess(), base + site.stub, 16);
}

// 0 = not live, 1 = live with matching salt, 2 = tag table absent (defer to Forge).
int live(const uint32_t* handle, uint64_t& root) noexcept {
    auto table = *reinterpret_cast<const uint64_t* const volatile*>(image + asar::UiFontTagTableRva);
    if (!table) return 2;
    const auto value = *handle;
    if (value == 0xffffffffu || (value >> 15) >= 0x15400u) return 0;
    root = reinterpret_cast<const uint64_t*>(table)[value >> 15];
    if (!root) return 0;
    if (*reinterpret_cast<const volatile uint32_t*>(root + 12) != value) {
        skipped.fetch_add(1);
        return 0;
    }
    return 1;
}

bool __fastcall fontSet(const uint32_t* handle) {
    __try {
        uint64_t root = 0;
        const auto state = live(handle, root);
        if (state == 2) return reinterpret_cast<Valid>(image + asar::UiFontHandleValidRva)(handle);
        if (!state) return false;
        const auto block = *reinterpret_cast<const volatile uint64_t*>(root + 0x10);
        const auto count = *reinterpret_cast<const volatile int32_t*>(root + 0x20);
        if (count < 0 || count > 1024 || (count && block < 0x10000)) {
            skipped.fetch_add(1);
            return false;
        }
        if (count) {
            volatile auto first = *reinterpret_cast<const volatile unsigned char*>(block);
            volatile auto last = *reinterpret_cast<const volatile unsigned char*>(block + count * 0x30ull - 1);
            (void)first;
            (void)last;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        skipped.fetch_add(1);
        return false;
    }
}

bool __fastcall font(const uint32_t* handle) {
    __try {
        uint64_t root = 0;
        const auto state = live(handle, root);
        if (state == 2) return reinterpret_cast<Valid>(image + asar::UiFontHandleValidRva)(handle);
        return state == 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        skipped.fetch_add(1);
        return false;
    }
}

// A tag reference is 32 bytes: type, name length, identifier (+0xc), asset (+0x10),
// group (+0x18), handle (+0x1c).  Repair a stale handle to the live row with the
// same identifier and asset when the slot no longer matches.
bool __fastcall reference(uint32_t* handle) {
    __try {
        auto table = *reinterpret_cast<const uint64_t* const volatile*>(image + asar::UiFontTagTableRva);
        if (!table) return reinterpret_cast<Valid>(image + asar::UiFontHandleValidRva)(handle);
        const auto value = *handle;
        if (value == 0xffffffffu) return false;
        if ((value >> 15) < 0x15400u) {
            const auto root = reinterpret_cast<const uint64_t*>(table)[value >> 15];
            if (root && *reinterpret_cast<const volatile uint32_t*>(root + 12) == value) return true;
        }
        const auto entry = reinterpret_cast<const unsigned char*>(handle) - 0x1c;
        uint32_t gid{};
        uint64_t asset{};
        memcpy(&gid, entry + 0xc, 4);
        memcpy(&asset, entry + 0x10, 8);
        const auto pool = *reinterpret_cast<const uint64_t*>(image + asar::UiFontAssetPoolRva);
        if (!pool || *reinterpret_cast<const uint64_t*>(pool + 0x20) != 88) {
            skipped.fetch_add(1);
            return false;
        }
        const auto count = *reinterpret_cast<const uint32_t*>(pool + 0x4c);
        const auto rows = *reinterpret_cast<const unsigned char* const*>(pool + 0x58);
        if (!rows || count > 0x15400u) {
            skipped.fetch_add(1);
            return false;
        }
        for (uint32_t i = 0; i < count; ++i) {
            const auto row = rows + i * 88ull;
            uint32_t liveHandle{}, rowGid{};
            uint64_t rowAsset{}, root{};
            memcpy(&liveHandle, row, 4);
            memcpy(&rowGid, row + 76, 4);
            memcpy(&rowAsset, row + 16, 8);
            memcpy(&root, row + 40, 8);
            if (rowGid != gid || rowAsset != asset || !root || (liveHandle >> 15) != i) continue;
            if (reinterpret_cast<const uint64_t*>(table)[i] != root) continue;
            if (*reinterpret_cast<const volatile uint32_t*>(root + 8) != gid) continue;
            if (*reinterpret_cast<const volatile uint32_t*>(root + 12) != liveHandle) continue;
            InterlockedCompareExchange(reinterpret_cast<volatile LONG*>(handle),
                static_cast<LONG>(liveHandle), static_cast<LONG>(value));
            repaired.fetch_add(1);
            return *handle == liveHandle;
        }
        skipped.fetch_add(1);
        return false;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        skipped.fetch_add(1);
        return false;
    }
}

void* targetFor(size_t index) noexcept {
    switch (index) {
    case 0: return reinterpret_cast<void*>(&fontSet);
    case 1: return reinterpret_cast<void*>(&font);
    default: return reinterpret_cast<void*>(&reference);
    }
}

bool callTargetsHandleValid(unsigned char* base, uint32_t call) noexcept {
    const auto site = base + call;
    if (site[0] != 0xe8) return false;
    int32_t original{};
    memcpy(&original, site + 1, 4);
    const auto target = reinterpret_cast<uint64_t>(base + call + 5) + static_cast<int64_t>(original);
    return target == reinterpret_cast<uint64_t>(base + asar::UiFontHandleValidRva);
}

bool stubIsPadding(unsigned char* base, uint32_t stub) noexcept {
    for (unsigned i = 0; i < 16; ++i) if (base[stub + i] != 0xcc) return false;
    return true;
}

} // namespace

DWORD asar::PrepareUiFontGuard(unsigned char* base, UiFontGuardPatch& patch) noexcept {
    if (!base) return ERROR_INVALID_ADDRESS;
    if (installed.load()) return ERROR_ALREADY_INITIALIZED;
    patch = {};
    patch.image = base;
    for (size_t i = 0; i < 3; ++i) {
        if (!callTargetsHandleValid(base, kCalls[i])) return ERROR_REVISION_MISMATCH;
        if (!stubIsPadding(base, kStubs[i])) return ERROR_REVISION_MISMATCH;
        patch.sites[i].call = kCalls[i];
        patch.sites[i].stub = kStubs[i];
        memcpy(patch.sites[i].callBefore.data(), base + kCalls[i], 5);
        memcpy(&patch.sites[i].relativeBefore, base + kCalls[i] + 1, sizeof(LONG));
        memcpy(patch.sites[i].stubBefore.data(), base + kStubs[i], 16);
    }
    patch.prepared = true;
    return ERROR_SUCCESS;
}

bool asar::UiFontGuardUnchanged(const UiFontGuardPatch& patch) noexcept {
    if (!patch.prepared || !patch.image) return false;
    for (const auto& site : patch.sites) {
        if (!callTargetsHandleValid(patch.image, site.call)) return false;
        if (memcmp(patch.image + site.call, site.callBefore.data(), site.callBefore.size())) return false;
        if (memcmp(patch.image + site.stub, site.stubBefore.data(), site.stubBefore.size())) return false;
    }
    return true;
}

DWORD asar::CommitUiFontGuard(UiFontGuardPatch& patch) noexcept {
    if (!patch.prepared || patch.installed || !patch.image) return ERROR_INVALID_STATE;
    image = patch.image;
    for (size_t i = 0; i < patch.sites.size(); ++i) {
        auto& site = patch.sites[i];
        const auto callSite = patch.image + site.call;
        const auto stub = patch.image + site.stub;
        const auto wanted = static_cast<LONG>(
            static_cast<int64_t>(site.stub) - static_cast<int64_t>(site.call + 5));
        int32_t original{};
        memcpy(&original, callSite + 1, 4);
        if (callSite[0] == 0xe8 && original == wanted) continue;
        if (callSite[0] != 0xe8 ||
            reinterpret_cast<uint64_t>(patch.image + site.call + 5) + original !=
                reinterpret_cast<uint64_t>(patch.image + UiFontHandleValidRva)) {
            for (size_t j = i; j > 0;) {
                --j;
                restoreSite(patch.image, patch.sites[j]);
            }
            return ERROR_REVISION_MISMATCH;
        }
        for (unsigned b = 0; b < 16; ++b) {
            if (stub[b] != 0xcc) {
                for (size_t j = i; j > 0;) {
                    --j;
                    restoreSite(patch.image, patch.sites[j]);
                }
                return ERROR_REVISION_MISMATCH;
            }
        }
        writeAbsoluteJump(stub, targetFor(i));
        FlushInstructionCache(GetCurrentProcess(), stub, 12);
        writeCallRelative(callSite, wanted);
    }
    patch.installed = true;
    installed.store(1);
    return ERROR_SUCCESS;
}

DWORD asar::RollbackUiFontGuard(UiFontGuardPatch& patch) noexcept {
    if (!patch.prepared || !patch.image) return ERROR_INVALID_STATE;
    if (!patch.installed) return ERROR_SUCCESS;
    // Reverse order so a mid-restore observer never sees a hybrid of new and old.
    for (size_t i = patch.sites.size(); i > 0;) {
        --i;
        restoreSite(patch.image, patch.sites[i]);
    }
    patch.installed = false;
    installed.store(0);
    return ERROR_SUCCESS;
}

bool asar::UiFontGuardPatchContains(uintptr_t base, uintptr_t rip) noexcept {
    for (size_t i = 0; i < 3; ++i) {
        if (rip >= base + kCalls[i] && rip < base + kCalls[i] + 5) return true;
        if (rip >= base + kStubs[i] && rip < base + kStubs[i] + 16) return true;
    }
    return false;
}

asar::UiFontGuardState asar::ObserveUiFontGuard() noexcept {
    return {installed.load(), skipped.load(), repaired.load()};
}
