// LocalDS 97230 simulation script table lookup guard.
// See DsSimScriptGuard.h for verified RVAs and table layout.
#include "DsSimScriptGuard.h"
#include "DsProbe.h"
#include <atomic>
#include <cstring>

namespace dsprobe::simScript {
namespace {
using LookupFn = uintptr_t(__fastcall*)(uintptr_t manager, int32_t scriptId);

LookupFn originalLookup{};
std::atomic<bool> installed{};
std::atomic<uint64_t> kept{}, refused{};
std::atomic<int32_t> lastRefusedId{-1};
std::atomic<uint64_t> lastTotalCount{};

bool validateScriptEntry(uintptr_t manager, int32_t scriptId, uint64_t& totalOut) noexcept {
    totalOut = 0;
    if (!manager) return false;
    __try {
        const auto table = *reinterpret_cast<const uintptr_t*>(manager + 0xF0);
        if (!table) return false;
        const auto begin0 = *reinterpret_cast<const uintptr_t*>(table + 0x50);
        const auto end0 = *reinterpret_cast<const uintptr_t*>(table + 0x58);
        const auto begin1 = *reinterpret_cast<const uintptr_t*>(table + 0x68);
        const auto end1 = *reinterpret_cast<const uintptr_t*>(table + 0x70);
        if (end0 < begin0 || end1 < begin1) return false;
        const auto span0 = end0 - begin0;
        const auto span1 = end1 - begin1;
        if ((span0 & 7u) != 0 || (span1 & 7u) != 0) return false;
        const auto count0 = static_cast<uint64_t>(span0 >> 3);
        const auto count1 = static_cast<uint64_t>(span1 >> 3);
        if (count0 > MaxSaneScriptCount || count1 > MaxSaneScriptCount) return false;
        totalOut = count0 + count1;
        if (scriptId < 0 || static_cast<uint64_t>(scriptId) >= totalOut) return false;

        const auto index = static_cast<uint64_t>(scriptId);
        const auto slotAddress = index < count0
            ? begin0 + static_cast<size_t>(index) * sizeof(uintptr_t)
            : begin1 + static_cast<size_t>(index - count0) * sizeof(uintptr_t);
        if ((index < count0 && !begin0) || (index >= count0 && !begin1)) return false;
        const volatile uintptr_t probe = *reinterpret_cast<const volatile uintptr_t*>(slotAddress);
        (void)probe;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void recordRefusal(int32_t scriptId, uint64_t total, uintptr_t manager) noexcept {
    const auto n = ++refused;
    lastRefusedId.store(scriptId);
    lastTotalCount.store(total);
    if (n <= 16 || (n & (n - 1)) == 0) {
        log("sim-script refused scriptId=%d total=%llu mgr=%p count=%llu",
            scriptId,
            static_cast<unsigned long long>(total),
            reinterpret_cast<void*>(manager),
            static_cast<unsigned long long>(n));
    }
}

uintptr_t __fastcall guardedLookup(uintptr_t manager, int32_t scriptId) noexcept {
    const auto incoming = GetLastError();
    uint64_t total{};
    if (!originalLookup || !validateScriptEntry(manager, scriptId, total)) {
        recordRefusal(scriptId, total, manager);
        SetLastError(incoming);
        return 0;
    }
    ++kept;
    uintptr_t result = 0;
    __try {
        result = originalLookup(manager, scriptId);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        recordRefusal(scriptId, total, manager);
        result = 0;
    }
    SetLastError(incoming);
    return result;
}

unsigned char* allocNearCallSite(uintptr_t siteAddress) noexcept {
    const auto center = siteAddress & ~uintptr_t(65535);
    for (uintptr_t offset = 65536; offset < 0x70000000; offset += 65536) {
        const uintptr_t candidates[2]{center + offset, center > offset ? center - offset : uintptr_t(0)};
        for (const auto candidate : candidates) {
            if (candidate < 65536) continue;
            auto* page = static_cast<unsigned char*>(VirtualAlloc(
                reinterpret_cast<void*>(candidate), 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
            if (page) return page;
        }
    }
    return nullptr;
}
} // namespace

Stats simScriptStats() noexcept {
    return {kept.load(), refused.load(), lastRefusedId.load(), lastTotalCount.load()};
}
} // namespace dsprobe::simScript

namespace dsprobe {
bool installSimScriptGuard() noexcept {
    using namespace dsprobe::simScript;
    if (installed.load()) return true;
    if (!stampMatches(exeBase, asar::profiles::kLocalDsExe)) return false;

    static constexpr unsigned char callerPrologue[13]{0x48, 0x89, 0x5C, 0x24, 0x10, 0x57, 0x48, 0x81, 0xEC, 0x10, 0x01, 0x00, 0x00};
    static constexpr unsigned char lookupPrologue[7]{0x4C, 0x8B, 0x81, 0xF0, 0x00, 0x00, 0x00};
    static constexpr unsigned char callBytes[5]{0xE8, 0x51, 0xAC, 0xCF, 0xFE};
    static constexpr unsigned char nullCheckBytes[5]{0x48, 0x85, 0xC0, 0x74, 0x50};

    if (!bytesMatch(CallerFuncRva, callerPrologue, sizeof(callerPrologue)) ||
        !bytesMatch(LookupFuncRva, lookupPrologue, sizeof(lookupPrologue)) ||
        !bytesMatch(CallLookupRva, callBytes, sizeof(callBytes)) ||
        !bytesMatch(NullCheckRva, nullCheckBytes, sizeof(nullCheckBytes))) {
        log("sim-script guard refused: signature mismatch");
        return false;
    }

    const uintptr_t site = exeBase + CallLookupRva;
    unsigned char* thunk = allocNearCallSite(site);
    if (!thunk) {
        log("sim-script guard refused: VirtualAlloc near site failed");
        return false;
    }
    // 14-byte indirect absolute jump preserves RCX/RDX and return value RAX.
    thunk[0] = 0xFF;
    thunk[1] = 0x25;
    memset(thunk + 2, 0, 4);
    const uintptr_t target = reinterpret_cast<uintptr_t>(&guardedLookup);
    memcpy(thunk + 6, &target, sizeof(target));

    DWORD old{};
    if (!VirtualProtect(thunk, 4096, PAGE_EXECUTE_READ, &old) ||
        !FlushInstructionCache(GetCurrentProcess(), thunk, 14)) {
        VirtualFree(thunk, 0, MEM_RELEASE);
        return false;
    }

    const intptr_t delta = reinterpret_cast<intptr_t>(thunk) - static_cast<intptr_t>(site + 5);
    if (delta < INT32_MIN || delta > INT32_MAX) {
        VirtualFree(thunk, 0, MEM_RELEASE);
        return false;
    }
    const int32_t rel = static_cast<int32_t>(delta);

    originalLookup = reinterpret_cast<LookupFn>(exeBase + LookupFuncRva);
    DWORD siteOld{}, ignored{};
    if (!VirtualProtect(reinterpret_cast<void*>(site), sizeof(callBytes), PAGE_EXECUTE_READWRITE, &siteOld)) {
        originalLookup = nullptr;
        VirtualFree(thunk, 0, MEM_RELEASE);
        return false;
    }
    memcpy(reinterpret_cast<void*>(site + 1), &rel, sizeof(rel));
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(site), sizeof(callBytes));
    VirtualProtect(reinterpret_cast<void*>(site), sizeof(callBytes), siteOld, &ignored);
    installed.store(true);
    log("sim-script guard installed site=0x%x", CallLookupRva);
    return true;
}
} // namespace dsprobe
