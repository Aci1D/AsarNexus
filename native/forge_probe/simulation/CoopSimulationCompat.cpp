// Forge 12719 <-> LocalDS 97230 simulation component and weapon-event wire alignment.
// See CoopSimulationCompat.h for verified RVAs and wire rationale.
#include "CoopSimulationCompat.h"
#include "CoopBridge.h"
#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::coopSim;

using ComponentEncodeFn = void(__fastcall*)(void* self, void* bitstream, void* ctx, uint32_t version);
using ComponentDecodeFn = uintptr_t(__fastcall*)(void* self, void* bitstream, void* ctx, uint32_t version);
using EventVersionFn = uint32_t(__fastcall*)(uint32_t eventId);
using WeaponVariantEncodeFn = void(__fastcall*)(void* variantData, void* bitstream, uint8_t flag);

uintptr_t base{};
ComponentEncodeFn originalPosEncode{};
ComponentDecodeFn originalPosDecode{};
ComponentEncodeFn originalDirEncode{};
ComponentDecodeFn originalDirDecode{};
EventVersionFn originalEventVersion{};
WeaponVariantEncodeFn originalWeaponVariantEncode{};

std::atomic<uint32_t> available{};
std::atomic<uint64_t> posEncoded{}, posDecoded{}, dirEncoded{}, dirDecoded{};
std::atomic<uint64_t> ev34TailSkipped{}, evVerDowngraded{};

bool compatActive() noexcept {
    return available.load() && (CoopBridgeHasActiveEndpoint());
}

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

bool verifyRel32Branch(uintptr_t imageBase, uint32_t siteRva, uint32_t targetRva, unsigned char opcode,
    unsigned char (&outBytes)[5]) noexcept {
    if (!readBytes(imageBase + siteRva, outBytes, sizeof(outBytes)) || outBytes[0] != opcode) return false;
    int32_t relative{};
    memcpy(&relative, outBytes + 1, sizeof(relative));
    const auto target = imageBase + siteRva + 5 + static_cast<intptr_t>(relative);
    return target == imageBase + targetRva;
}

// Generic (entity_type == 0x1a) objects must serialize on a stack copy with entity_type masked
// out so caller state stays intact and 12719-only precision/object flags are suppressed.
template<size_t CopyBytes>
void encodeWithoutGenericType(ComponentEncodeFn original, std::atomic<uint64_t>& counter,
    void* self, void* bitstream, void* ctx, uint32_t version) {
    if (!compatActive()) {
        original(self, bitstream, ctx, version);
        return;
    }
    ++counter;
    alignas(16) unsigned char copy[CopyBytes]{};
    if (ctx && readBytes(reinterpret_cast<uintptr_t>(ctx), copy, sizeof(copy))) {
        uint32_t entityType{};
        memcpy(&entityType, copy + ContextEntityTypeOffset, sizeof(entityType));
        if (entityType == GenericEntityType) {
            constexpr uint32_t cleared{};
            memcpy(copy + ContextEntityTypeOffset, &cleared, sizeof(cleared));
            ctx = copy;
        }
    }
    original(self, bitstream, ctx, version);
}

void __fastcall posEncode(void* self, void* bitstream, void* ctx, uint32_t version) {
    encodeWithoutGenericType<PosContextCopyBytes>(originalPosEncode, posEncoded, self, bitstream, ctx, version);
}

uintptr_t __fastcall posDecode(void* self, void* bitstream, void* ctx, uint32_t version) {
    if (compatActive()) {
        ++posDecoded;
        if (version > PosDecodeTargetVersion) version = PosDecodeTargetVersion;
    }
    return originalPosDecode(self, bitstream, ctx, version);
}

void __fastcall dirEncode(void* self, void* bitstream, void* ctx, uint32_t version) {
    encodeWithoutGenericType<DirContextCopyBytes>(originalDirEncode, dirEncoded, self, bitstream, ctx, version);
}

uintptr_t __fastcall dirDecode(void* self, void* bitstream, void* ctx, uint32_t version) {
    if (compatActive()) {
        ++dirDecoded;
        if (version > DirDecodeTargetVersion) version = DirDecodeTargetVersion;
    }
    return originalDirDecode(self, bitstream, ctx, version);
}

uint32_t __fastcall eventVersionZeroWhenCompat(uint32_t eventId) noexcept {
    if (compatActive()) {
        ++evVerDowngraded;
        return 0;
    }
    return originalEventVersion(eventId);
}

void __fastcall ev34EncodeTail(void* variantData, void* bitstream, uint8_t flag) {
    if (compatActive()) {
        ++ev34TailSkipped;
        return;
    }
    originalWeaponVariantEncode(variantData, bitstream, flag);
}
} // namespace

DWORD asar::PrepareCoopSimulationCompat(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (available.load()) return ERROR_ALREADY_INITIALIZED;

    static constexpr unsigned char posEncPrologue[16]{
        0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x6c, 0x24, 0x10, 0x56, 0x57, 0x41, 0x56, 0x48, 0x83};
    static constexpr unsigned char posDecPrologue[16]{
        0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x6c, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18, 0x48};
    static constexpr unsigned char dirEncPrologue[16]{
        0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x20, 0x49};
    static constexpr unsigned char dirDecPrologue[16]{
        0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x6c, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18, 0x57};
    static constexpr unsigned char evVerPrologue[16]{
        0x40, 0x53, 0x48, 0x83, 0xec, 0x20, 0x48, 0x63, 0xd9, 0xe8, 0xe2, 0x2c, 0xd6, 0xfe, 0x84, 0xc0};
    static constexpr unsigned char weaponVarEncPrologue[16]{
        0x4c, 0x8b, 0xdc, 0x53, 0x48, 0x81, 0xec, 0x80, 0x00, 0x00, 0x00, 0x49, 0xc7, 0x43, 0x98, 0xfe};

    const auto imageBase = reinterpret_cast<uintptr_t>(image);
    if (!verifyPrologue(imageBase, PosEncodeRva, posEncPrologue) ||
        !verifyPrologue(imageBase, PosDecodeRva, posDecPrologue) ||
        !verifyPrologue(imageBase, DirEncodeRva, dirEncPrologue) ||
        !verifyPrologue(imageBase, DirDecodeRva, dirDecPrologue) ||
        !verifyPrologue(imageBase, EventVersionFnRva, evVerPrologue) ||
        !verifyPrologue(imageBase, WeaponVariantEncodeRva, weaponVarEncPrologue)) {
        return ERROR_REVISION_MISMATCH;
    }

    struct VtableHook {
        uint32_t slotRva;
        uint32_t targetRva;
        const void* replacement;
    };
    const VtableHook vtableHooks[]{
        {PosVtableRva + PosEncodeSlotOffset, PosEncodeRva, reinterpret_cast<const void*>(&posEncode)},
        {PosVtableRva + PosDecodeSlotOffset, PosDecodeRva, reinterpret_cast<const void*>(&posDecode)},
        {DirVtableRva + DirEncodeSlotOffset, DirEncodeRva, reinterpret_cast<const void*>(&dirEncode)},
        {DirVtableRva + DirDecodeSlotOffset, DirDecodeRva, reinterpret_cast<const void*>(&dirDecode)},
    };
    for (const auto& hook : vtableHooks) {
        if (const auto e = patches.Pointer(reinterpret_cast<void**>(image + hook.slotRva),
                image + hook.targetRva, hook.replacement)) {
            return e;
        }
    }

    unsigned char tailJmp[5]{};
    if (!verifyRel32Branch(imageBase, Ev34EncodeTailJmpRva, WeaponVariantEncodeRva, 0xe9, tailJmp)) {
        return ERROR_REVISION_MISMATCH;
    }
    if (patches.Overlaps(image + Ev34EncodeTailJmpRva, sizeof(tailJmp))) return ERROR_INVALID_PARAMETER;
    if (const auto e = patches.Redirect(image + Ev34EncodeTailJmpRva, tailJmp,
            reinterpret_cast<const void*>(&ev34EncodeTail), false)) {
        return e;
    }

    for (const auto siteRva : EventVersionCallSites) {
        unsigned char callBytes[5]{};
        if (!verifyRel32Branch(imageBase, siteRva, EventVersionFnRva, 0xe8, callBytes)) {
            return ERROR_REVISION_MISMATCH;
        }
        if (patches.Overlaps(image + siteRva, sizeof(callBytes))) return ERROR_INVALID_PARAMETER;
        if (const auto e = patches.Redirect(image + siteRva, callBytes,
                reinterpret_cast<const void*>(&eventVersionZeroWhenCompat), true)) {
            return e;
        }
    }

    base = imageBase;
    originalPosEncode = reinterpret_cast<ComponentEncodeFn>(image + PosEncodeRva);
    originalPosDecode = reinterpret_cast<ComponentDecodeFn>(image + PosDecodeRva);
    originalDirEncode = reinterpret_cast<ComponentEncodeFn>(image + DirEncodeRva);
    originalDirDecode = reinterpret_cast<ComponentDecodeFn>(image + DirDecodeRva);
    originalEventVersion = reinterpret_cast<EventVersionFn>(image + EventVersionFnRva);
    originalWeaponVariantEncode = reinterpret_cast<WeaponVariantEncodeFn>(image + WeaponVariantEncodeRva);
    return ERROR_SUCCESS;
}

void asar::CommitCoopSimulationCompat() noexcept {
    if (base) available.store(1);
}

void asar::RollbackCoopSimulationCompat() noexcept {
    available.store(0);
    base = 0;
    originalPosEncode = nullptr;
    originalPosDecode = nullptr;
    originalDirEncode = nullptr;
    originalDirDecode = nullptr;
    originalEventVersion = nullptr;
    originalWeaponVariantEncode = nullptr;
}

asar::coopSim::Status asar::ObserveCoopSimulationCompat() noexcept {
    return {
        available.load(),
        posEncoded.load(),
        posDecoded.load(),
        dirEncoded.load(),
        dirDecoded.load(),
        ev34TailSkipped.load(),
        evVerDowngraded.load()
    };
}

std::string asar::CoopSimulationCompatEvidence() {
    const auto s = ObserveCoopSimulationCompat();
    char text[320]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"posEncoded\":%llu,\"posDecoded\":%llu,"
            "\"dirEncoded\":%llu,\"dirDecoded\":%llu,"
            "\"ev34TailSkipped\":%llu,\"evVerDowngraded\":%llu}",
            s.available,
            static_cast<unsigned long long>(s.posEncoded),
            static_cast<unsigned long long>(s.posDecoded),
            static_cast<unsigned long long>(s.dirEncoded),
            static_cast<unsigned long long>(s.dirDecoded),
            static_cast<unsigned long long>(s.ev34TailSkipped),
            static_cast<unsigned long long>(s.evVerDowngraded)) <= 0) {
        return "{}";
    }
    return text;
}
