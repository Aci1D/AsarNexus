// Missing shield/body vitality record guard.
// See ShieldVitalityGuard.h for verified RVAs and fallback semantics.
#include "ShieldVitalityGuard.h"
#include "CampaignBootstrap.h"
#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::shieldVitality;
using RecordLookupFn = uintptr_t(__fastcall*)(uintptr_t model);

// Zeroed 0x50-byte record returned when a model lacks vitality data; every float
// read across +0x10..0x48 evaluates to 0.0f, matching 0x2965780 fallback semantics.
alignas(16) const unsigned char kZeroVitalityRecord[FallbackRecordBytes]{};

uintptr_t base{};
RecordLookupFn originalBodyGet{};
RecordLookupFn originalVitalityGet{};
std::atomic<uint32_t> available{};
std::atomic<uint64_t> kept{}, refused{};
std::atomic<uint32_t> lastMissingHlmtTag{}, lastMissingHlmtHandle{UINT32_MAX};

bool readBytes(uintptr_t address, void* out, size_t bytes) noexcept {
    if (!address) return false;
    __try {
        memcpy(out, reinterpret_cast<const void*>(address), bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool verifyPrologue(uintptr_t imageBase, uint32_t rva, std::span<const unsigned char> expected) noexcept {
    if (expected.empty() || expected.size() > 32) return false;
    unsigned char observed[32]{};
    return readBytes(imageBase + rva, observed, expected.size()) &&
        memcmp(observed, expected.data(), expected.size()) == 0;
}

bool verifyRel32Call(uintptr_t imageBase, uint32_t callRva, uint32_t targetRva,
    unsigned char (&outCall)[5]) noexcept {
    if (!readBytes(imageBase + callRva, outCall, sizeof(outCall)) || outCall[0] != 0xE8) return false;
    int32_t relative{};
    memcpy(&relative, outCall + 1, sizeof(relative));
    return imageBase + callRva + 5 + static_cast<intptr_t>(relative) == imageBase + targetRva;
}

void recordMissingHlmt(uintptr_t model, bool faulted) noexcept {
    uint32_t tagId{}, handle{UINT32_MAX};
    if (model) {
        (void)readBytes(model + TagGlobalIdOffset, &tagId, sizeof(tagId));
        (void)readBytes(model + TagHandleOffset, &handle, sizeof(handle));
    }
    const auto count = ++refused;
    const auto prevTag = lastMissingHlmtTag.exchange(tagId);
    const auto prevHandle = lastMissingHlmtHandle.exchange(handle);
    if (count == 1 || tagId != prevTag || handle != prevHandle) {
        char text[256]{};
        const auto n = sprintf_s(text,
            "{\"event\":\"campaign.shield-vitality-fallback\",\"hlmtTagId\":%u,\"hlmtHandle\":%u,\"faulted\":%s,\"count\":%llu}",
            tagId, handle, faulted ? "true" : "false", static_cast<unsigned long long>(count));
        if (n > 0) CampaignRecordTransition(text, static_cast<uint32_t>(n));
    }
}

uintptr_t guardedLookup(RecordLookupFn original, uintptr_t model) noexcept {
    const auto incoming = GetLastError();
    if (!original || !model) {
        recordMissingHlmt(model, false);
        SetLastError(incoming);
        return reinterpret_cast<uintptr_t>(kZeroVitalityRecord);
    }
    uintptr_t record{};
    bool faulted{};
    __try {
        record = original(model);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        faulted = true;
        record = 0;
    }
    if (!record || faulted) {
        recordMissingHlmt(model, faulted);
        SetLastError(incoming);
        return reinterpret_cast<uintptr_t>(kZeroVitalityRecord);
    }
    // Verify the full record range accessed by 0x28EEDD0 (+0x10..0x48) is readable.
    unsigned char probe[FallbackRecordBytes]{};
    if (!readBytes(record, probe, sizeof(probe))) {
        recordMissingHlmt(model, true);
        SetLastError(incoming);
        return reinterpret_cast<uintptr_t>(kZeroVitalityRecord);
    }
    ++kept;
    SetLastError(incoming);
    return record;
}

uintptr_t __fastcall guardedBodyGet(uintptr_t model) noexcept {
    return guardedLookup(originalBodyGet, model);
}

uintptr_t __fastcall guardedVitalityGet(uintptr_t model) noexcept {
    return guardedLookup(originalVitalityGet, model);
}
} // namespace

DWORD asar::PrepareShieldVitalityGuard(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (available.load()) return ERROR_ALREADY_INITIALIZED;

    static constexpr unsigned char lookupFuncPrologue[16]{
        0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x41, 0x8B, 0x00, 0x49, 0x8B, 0xD9, 0x3B, 0x05, 0xBA, 0x5E};
    static constexpr unsigned char bodyGetPrologue[16]{
        0xF3, 0x0F, 0x10, 0x89, 0x98, 0x00, 0x00, 0x00, 0x0F, 0x57, 0xC0, 0x0F, 0x2F, 0xC8, 0x76, 0x0B};
    static constexpr unsigned char vitalityGetPrologue[16]{
        0xF3, 0x0F, 0x10, 0x89, 0x98, 0x00, 0x00, 0x00, 0x0F, 0x57, 0xC0, 0x0F, 0x2F, 0xC8, 0x76, 0x24};

    const auto imageBase = reinterpret_cast<uintptr_t>(image);
    if (!verifyPrologue(imageBase, LookupFuncRva, lookupFuncPrologue) ||
        !verifyPrologue(imageBase, BodyGetRva, bodyGetPrologue) ||
        !verifyPrologue(imageBase, VitalityGetRva, vitalityGetPrologue)) {
        return ERROR_REVISION_MISMATCH;
    }

    const auto redirectSites = [&](auto& sites, uint32_t targetRva, const void* replacement) -> DWORD {
        for (const auto callRva : sites) {
            unsigned char callBytes[5]{};
            if (!verifyRel32Call(imageBase, callRva, targetRva, callBytes)) return ERROR_REVISION_MISMATCH;
            if (patches.Overlaps(image + callRva, sizeof(callBytes))) return ERROR_INVALID_PARAMETER;
            if (const auto e = patches.Redirect(image + callRva, callBytes, replacement, true)) return e;
        }
        return ERROR_SUCCESS;
    };

    if (const auto e = redirectSites(BodyCallSites, BodyGetRva, reinterpret_cast<const void*>(&guardedBodyGet))) {
        return e;
    }
    if (const auto e = redirectSites(VitalityCallSites, VitalityGetRva, reinterpret_cast<const void*>(&guardedVitalityGet))) {
        return e;
    }

    base = imageBase;
    originalBodyGet = reinterpret_cast<RecordLookupFn>(image + BodyGetRva);
    originalVitalityGet = reinterpret_cast<RecordLookupFn>(image + VitalityGetRva);
    return ERROR_SUCCESS;
}

void asar::CommitShieldVitalityGuard() noexcept {
    if (base) available.store(1);
}

void asar::RollbackShieldVitalityGuard() noexcept {
    available.store(0);
    base = 0;
    originalBodyGet = nullptr;
    originalVitalityGet = nullptr;
}

asar::shieldVitality::Status asar::ObserveShieldVitalityGuard() noexcept {
    return {
        available.load(),
        kept.load(),
        refused.load(),
        lastMissingHlmtTag.load(),
        lastMissingHlmtHandle.load()
    };
}

std::string asar::ShieldVitalityGuardEvidence() {
    const auto s = ObserveShieldVitalityGuard();
    char text[256]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"kept\":%llu,\"fallback\":%llu,\"lastMissingHlmtTag\":%u,\"lastMissingHlmtHandle\":%u}",
            s.available,
            static_cast<unsigned long long>(s.kept),
            static_cast<unsigned long long>(s.refused),
            s.lastMissingHlmtTag,
            s.lastMissingHlmtHandle) <= 0) {
        return "{}";
    }
    return text;
}
