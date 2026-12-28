#include "DsSelectionObserver.h"
#include "DsProbe.h"
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace dsprobe {
namespace {

constexpr uint32_t kDifficultyKey = 0x59461567u;
// Canonical Halo 5 GameSkull enum order (0..15) verified from ds+0x143C010 / forge+0x147E220.
// Bit i in DecodedCampaignVariant::skullMask maps 1:1 to ds+0x135B5F0(variant, i, enabled)
// and *(uint16_t*)(variant + 154782).
constexpr std::array<uint32_t, kKnownSkullCount> kKnownSkullKeys = {
    0xAA52E902u, // 0: Iron
    0xF439A3B8u, // 1: BlackEye
    0x1E5BFE8Fu, // 2: ToughLuck
    0x8BDFFD7Au, // 3: Catch
    0x7AD915FEu, // 4: Fog
    0xBD8B8E6Au, // 5: Famine
    0xCDB3CD41u, // 6: Thunderstorm
    0x4D6D65B2u, // 7: Tilt
    0x69BC7C5Cu, // 8: Mythic
    0x1CC95B94u, // 9: Blind
    0xFE2AC615u, // 10: Superman
    0xA0CE877Fu, // 11: GruntBirthdayParty
    0xE21D92AEu, // 12: IWHBYD
    0xEB5026FDu, // 13: Red
    0x1E44B725u, // 14: Yellow
    0xE8C3F103u, // 15: Blue
};
// Exact _value_to_name_GameSkull strings whose string_id_new hashes match kKnownSkullKeys 1:1.
constexpr std::array<const char*, kKnownSkullCount> kKnownSkullNames = {
    "Iron", "BlackEye", "ToughLuck", "Catch",
    "Fog", "Famine", "Thunderstorm", "Tilt",
    "Mythic", "Blind", "Superman", "GruntBirthdayParty",
    "IWHBYD", "Red", "Yellow", "Blue",
};

bool readVarUInt(const unsigned char* data, size_t& pos, size_t end, uint64_t& value) noexcept {
    value = 0;
    for (int shift = 0; shift < 64; shift += 7) {
        if (pos >= end) return false;
        const unsigned char b = data[pos++];
        value |= static_cast<uint64_t>(b & 0x7Fu) << shift;
        if ((b & 0x80u) == 0) return true;
    }
    return false;
}

int32_t zigZagDecode32(uint64_t v) noexcept {
    const auto u = static_cast<uint32_t>(v);
    return static_cast<int32_t>((u >> 1) ^ (0u - (u & 1u)));
}

bool skipBondVal(const unsigned char* data, size_t& pos, size_t end, unsigned char type, int depth) noexcept {
    if (depth > 24) return false;
    uint64_t count{};
    switch (type) {
    case 2: case 3: case 14:
        if (pos >= end) return false;
        ++pos;
        return true;
    case 4: case 5: case 6: case 15: case 16: case 17:
        return readVarUInt(data, pos, end, count);
    case 8:
        if (end - pos < 8) return false;
        pos += 8;
        return true;
    case 9:
        if (!readVarUInt(data, pos, end, count) || count > end - pos) return false;
        pos += static_cast<size_t>(count);
        return true;
    case 18:
        if (!readVarUInt(data, pos, end, count) || count > (end - pos) / 2) return false;
        pos += static_cast<size_t>(count) * 2;
        return true;
    case 10:
        if (!readVarUInt(data, pos, end, count) || count == 0 || count > end - pos) return false;
        pos += static_cast<size_t>(count);
        return true;
    case 11: case 12: {
        if (pos >= end) return false;
        const unsigned char head = data[pos++];
        const unsigned char elemType = head & 31u;
        const unsigned char packed = head >> 5;
        if (packed) count = packed - 1;
        else if (!readVarUInt(data, pos, end, count)) return false;
        if (count > 512) return false;
        for (uint64_t i = 0; i < count; ++i)
            if (!skipBondVal(data, pos, end, elemType, depth + 1)) return false;
        return true;
    }
    case 13: {
        if (end - pos < 2) return false;
        const unsigned char kt = data[pos++], vt = data[pos++];
        if (!readVarUInt(data, pos, end, count) || count > 512) return false;
        for (uint64_t i = 0; i < count; ++i)
            if (!skipBondVal(data, pos, end, kt, depth + 1) || !skipBondVal(data, pos, end, vt, depth + 1)) return false;
        return true;
    }
    default:
        return false;
    }
}

bool findFieldInSingleOrDerivedStruct(
    const unsigned char* data,
    size_t frameStart,
    size_t frameEnd,
    uint16_t targetId,
    int requiredLayer,
    unsigned char& outType,
    size_t& outStart,
    size_t& outEnd) noexcept {
    size_t pos = frameStart;
    uint64_t bodyLen{};
    if (!readVarUInt(data, pos, frameEnd, bodyLen) || bodyLen == 0 || bodyLen > frameEnd - pos) return false;
    const size_t structEnd = pos + static_cast<size_t>(bodyLen);
    int layer = 0;
    while (pos < structEnd) {
        const unsigned char head = data[pos++];
        if (head == 0) return false;
        if (head == 1) { ++layer; continue; }
        uint16_t id = head >> 5;
        const unsigned char type = head & 31u;
        if (id == 6) { if (pos >= structEnd) return false; id = data[pos++]; }
        else if (id == 7) {
            if (structEnd - pos < 2) return false;
            id = static_cast<uint16_t>(data[pos]) | (static_cast<uint16_t>(data[pos + 1]) << 8);
            pos += 2;
        }
        const size_t valStart = pos;
        if (!skipBondVal(data, pos, structEnd, type, 1)) return false;
        if (layer == requiredLayer && id == targetId) {
            outType = type; outStart = valStart; outEnd = pos;
            return true;
        }
    }
    return false;
}

bool readFieldIdType(const unsigned char* data, size_t& pos, size_t end, uint16_t& id, unsigned char& type) noexcept {
    if (pos >= end) return false;
    const unsigned char head = data[pos++];
    if (head == 0 || head == 1) return false;
    id = head >> 5;
    type = head & 31u;
    if (id == 6) { if (pos >= end) return false; id = data[pos++]; }
    else if (id == 7) {
        if (end - pos < 2) return false;
        id = static_cast<uint16_t>(data[pos]) | (static_cast<uint16_t>(data[pos + 1]) << 8);
        pos += 2;
    }
    return true;
}

bool parseSingleOption(const unsigned char* data, size_t& pos, size_t end, uint32_t& outKey, unsigned char& outValField, int32_t& outVal) noexcept {
    uint64_t optLen{};
    if (!readVarUInt(data, pos, end, optLen) || optLen == 0 || optLen > end - pos) return false;
    const size_t optEnd = pos + static_cast<size_t>(optLen);

    uint16_t f0Id{}; unsigned char f0Type{};
    if (!readFieldIdType(data, pos, optEnd, f0Id, f0Type) || f0Id != 0 || f0Type != 10) return false;
    uint64_t keyStructLen{};
    if (!readVarUInt(data, pos, optEnd, keyStructLen) || keyStructLen == 0 || keyStructLen > optEnd - pos) return false;
    const size_t keyEnd = pos + static_cast<size_t>(keyStructLen);
    uint16_t kfId{}; unsigned char kfType{};
    if (!readFieldIdType(data, pos, keyEnd, kfId, kfType) || kfId != 0 || kfType != 16) return false;
    uint64_t keyRaw{};
    if (!readVarUInt(data, pos, keyEnd, keyRaw) || pos >= keyEnd || data[pos++] != 0 || pos != keyEnd) return false;
    outKey = static_cast<uint32_t>(zigZagDecode32(keyRaw));

    uint16_t vf1Id{}; unsigned char vf1Type{};
    if (!readFieldIdType(data, pos, optEnd, vf1Id, vf1Type) || vf1Id != 1 || vf1Type != 10) return false;
    uint64_t valStructLen{};
    if (!readVarUInt(data, pos, optEnd, valStructLen) || valStructLen == 0 || valStructLen > optEnd - pos) return false;
    const size_t valEnd = pos + static_cast<size_t>(valStructLen);
    uint16_t vFieldId{}; unsigned char vListType{};
    if (!readFieldIdType(data, pos, valEnd, vFieldId, vListType) || vListType != 11 || pos >= valEnd) return false;
    outValField = static_cast<unsigned char>(vFieldId);
    const unsigned char listHead = data[pos++];
    const unsigned char elemType = listHead & 31u;
    const unsigned char packed = listHead >> 5;
    uint64_t cnt = packed ? (packed - 1) : 0;
    if (!packed && !readVarUInt(data, pos, valEnd, cnt)) return false;
    if (cnt != 1) return false;

    if (outValField == 1 && elemType == 16) {
        uint64_t vRaw{};
        if (!readVarUInt(data, pos, valEnd, vRaw)) return false;
        outVal = zigZagDecode32(vRaw);
    } else if (outValField == 4 && elemType == 2) {
        if (pos >= valEnd) return false;
        const unsigned char b = data[pos++];
        if (b > 1) return false;
        outVal = b;
    } else {
        return false;
    }
    if (pos >= valEnd || data[pos++] != 0 || pos != valEnd) return false;
    if (pos >= optEnd || data[pos++] != 0 || pos != optEnd) return false;
    return true;
}

} // namespace

const char* knownSkullOptionName(size_t index) noexcept {
    return index < kKnownSkullNames.size() ? kKnownSkullNames[index] : nullptr;
}

bool tryDecodeCampaignVariantFromClientState(
    const unsigned char* clientBytes,
    size_t clientLen,
    DecodedCampaignVariant* out) noexcept {
    if (!out) return false;
    *out = {};
    if (!clientBytes || clientLen == 0) { out->valid = true; return true; }

    // Locate field 2 (GameVariantOptions maybe<struct>) in layer 1 (or layer 0 if unlayered).
    unsigned char gvoType{}; size_t gvoStart{}, gvoEnd{};
    bool foundGvo = findFieldInSingleOrDerivedStruct(clientBytes, 0, clientLen, 2, 1, gvoType, gvoStart, gvoEnd);
    if (!foundGvo) foundGvo = findFieldInSingleOrDerivedStruct(clientBytes, 0, clientLen, 2, 0, gvoType, gvoStart, gvoEnd);
    if (!foundGvo) { out->valid = true; return true; }
    if (gvoType != 11 || gvoStart >= gvoEnd) return false;

    size_t pos = gvoStart;
    const unsigned char head = clientBytes[pos++];
    const unsigned char elemType = head & 31u;
    const unsigned char packed = head >> 5;
    uint64_t count = packed ? (packed - 1) : 0;
    if (!packed && !readVarUInt(clientBytes, pos, gvoEnd, count)) return false;
    if (elemType != 10) return false;
    if (count == 0) { out->valid = true; return true; }
    if (count != 1) return false;

    const size_t gvoStructFrameStart = pos;
    uint64_t gvoLen{};
    if (!readVarUInt(clientBytes, pos, gvoEnd, gvoLen) || gvoLen == 0 || pos + static_cast<size_t>(gvoLen) != gvoEnd)
        return false;
    if (gvoLen == 1 && clientBytes[pos] == 0x00) { out->valid = true; return true; } // empty 1-layer struct

    unsigned char innerType{}; size_t innerStart{}, innerEnd{};
    if (!findFieldInSingleOrDerivedStruct(clientBytes, gvoStructFrameStart, gvoEnd, 0, 1, innerType, innerStart, innerEnd) ||
        innerType != 10)
        return false;

    unsigned char listType{}; size_t listStart{}, listEnd{};
    if (!findFieldInSingleOrDerivedStruct(clientBytes, innerStart, innerEnd, 2, 0, listType, listStart, listEnd) ||
        listType != 11 || listStart >= listEnd)
        return false;

    size_t lp = listStart;
    const unsigned char lHead = clientBytes[lp++];
    if ((lHead & 31u) != 10) return false;
    const unsigned char lPacked = lHead >> 5;
    uint64_t optCount = lPacked ? (lPacked - 1) : 0;
    if (!lPacked && !readVarUInt(clientBytes, lp, listEnd, optCount)) return false;
    if (optCount > 17) return false;
    if (optCount == 0) {
        if (lp != listEnd) return false;
        out->valid = true;
        out->hasOptions = false;
        out->difficulty = 1;
        out->skullMask = 0;
        out->optionCount = 0;
        return true;
    }

    bool seenDifficulty{};
    uint32_t difficulty{1};
    uint32_t seenSkullsMask{};
    uint32_t activeSkullsMask{};
    for (uint64_t i = 0; i < optCount; ++i) {
        uint32_t key{}; unsigned char valField{}; int32_t val{};
        if (!parseSingleOption(clientBytes, lp, listEnd, key, valField, val)) return false;
        if (key == kDifficultyKey) {
            if (seenDifficulty || valField != 1 || val < 0 || val > 3) return false;
            seenDifficulty = true;
            difficulty = static_cast<uint32_t>(val);
        } else {
            size_t idx = kKnownSkullKeys.size();
            for (size_t k = 0; k < kKnownSkullKeys.size(); ++k) {
                if (kKnownSkullKeys[k] == key) { idx = k; break; }
            }
            if (idx == kKnownSkullKeys.size() || valField != 4) return false;
            const uint32_t bit = 1u << idx;
            if (seenSkullsMask & bit) return false;
            seenSkullsMask |= bit;
            if (val != 0) activeSkullsMask |= bit;
        }
    }
    if (lp != listEnd) return false;
    out->valid = true;
    out->hasOptions = true;
    out->difficulty = difficulty;
    out->skullMask = activeSkullsMask;
    out->optionCount = static_cast<uint32_t>(optCount);
    return true;
}

namespace {

bool readMemChecked(uintptr_t address, void* target, size_t bytes) noexcept {
    if (address < 65536 || !target || bytes == 0) return false;
    SIZE_T got{};
    return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), target, bytes, &got) != FALSE && got == bytes;
}

template <typename T>
bool readTyped(uintptr_t address, T& value) noexcept {
    return readMemChecked(address, &value, sizeof(value));
}

bool patchCodeByte(uintptr_t address, unsigned char value) noexcept {
    DWORD old{}, ignored{};
    if (!VirtualProtect(reinterpret_cast<void*>(address), 1, PAGE_EXECUTE_READWRITE, &old)) return false;
    *reinterpret_cast<volatile unsigned char*>(address) = value;
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(address), 1);
    VirtualProtect(reinterpret_cast<void*>(address), 1, old, &ignored);
    return true;
}

constexpr uintptr_t kSelectionManagerRva = 0x6617480;
constexpr uintptr_t kSelectionManagerVtableRva = 0x39200A0;
constexpr uintptr_t kSelectionReceiveRequestVtableSlotRva = kSelectionManagerVtableRva + 0xC0;
constexpr uintptr_t kSelectionReceiveRequestRva = 0x12BD5D0;
constexpr uintptr_t kPlayersTlsIndexRva = 0x661AC08;
constexpr uint64_t kPlayerStride = 0x5948;
constexpr uintptr_t kSelectionCase1SoloBranchRva = 0x12BAF1B;
constexpr uintptr_t kSelectionCase3SoloBranchRva = 0x12BA9AF;
constexpr std::array<unsigned char, 9> kCase1Expected{0x83, 0x7B, 0x48, 0x01, 0x48, 0x8B, 0xCB, 0x74, 0x6A};
constexpr std::array<unsigned char, 9> kCase1Patched{0x83, 0x7B, 0x48, 0x01, 0x48, 0x8B, 0xCB, 0x74, 0x00};
constexpr std::array<unsigned char, 5> kCase3Expected{0x83, 0xF8, 0x01, 0x75, 0x2E};
constexpr std::array<unsigned char, 5> kCase3Patched{0x83, 0xF8, 0x01, 0xEB, 0x2E};
constexpr std::array<unsigned char, 8> kReceiveRequestExpected{0x40, 0x56, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x48};

using ReceiveRequestFn = char(__fastcall*)(uintptr_t manager, int* request);
std::atomic<ReceiveRequestFn> g_origReceiveRequest{nullptr};
std::atomic<uint64_t> g_packedSlots{0};

char __fastcall receiveRequestSoloWrapper(uintptr_t manager, int* request) {
    const auto orig = g_origReceiveRequest.load(std::memory_order_acquire);
    if (!orig) return 0;
    uint32_t activePlayers{};
    if (manager >= 65536 && readTyped(manager + 0x48, activePlayers) && activePlayers == 1) {
        SoloHeroBypassGuard guard(activePlayers, reinterpret_cast<uint8_t*>(manager + 0x55));
        return orig(manager, request);
    }
    return orig(manager, request);
}

bool swapVtablePointer(uintptr_t slotAddress, void* expected, void* replacement) noexcept {
    DWORD old{}, ignored{};
    if (!VirtualProtect(reinterpret_cast<void*>(slotAddress), sizeof(void*), PAGE_READWRITE, &old)) return false;
    void* prior = InterlockedCompareExchangePointer(reinterpret_cast<void* volatile*>(slotAddress), replacement, expected);
    VirtualProtect(reinterpret_cast<void*>(slotAddress), sizeof(void*), old, &ignored);
    return prior == expected;
}

} // namespace

bool soloSelectionOverrideEnabled() noexcept {
    char v[8]{};
    return GetEnvironmentVariableA("ASARNEXUS_DS_CHARSEL_ALLOW_SOLO", v, sizeof(v)) == 1 && v[0] == '1';
}

bool tryInstallSoloSelectionOverride(uintptr_t imageBase) noexcept {
    if (!soloSelectionOverrideEnabled() || !imageBase) return false;

    std::array<unsigned char, kCase1Expected.size()> case1{};
    std::array<unsigned char, kCase3Expected.size()> case3{};
    std::array<unsigned char, kReceiveRequestExpected.size()> recvReq{};
    void* vtEntry{};
    const uintptr_t vtSlotAddr = imageBase + kSelectionReceiveRequestVtableSlotRva;
    void* const expectedRecvFn = reinterpret_cast<void*>(imageBase + kSelectionReceiveRequestRva);
    void* const wrapperRecvFn = reinterpret_cast<void*>(&receiveRequestSoloWrapper);
    if (!readMemChecked(imageBase + kSelectionCase1SoloBranchRva, case1.data(), case1.size()) ||
        !readMemChecked(imageBase + kSelectionCase3SoloBranchRva, case3.data(), case3.size()) ||
        !readMemChecked(imageBase + kSelectionReceiveRequestRva, recvReq.data(), recvReq.size()) ||
        !readTyped(vtSlotAddr, vtEntry)) {
        log("ds-selection-override refused: unreadable target instructions");
        return false;
    }

    if (recvReq != kReceiveRequestExpected) {
        log("ds-selection-override refused: ReceiveRequest prologue mismatch");
        return false;
    }
    const bool vtableAlreadyPatched = (vtEntry == wrapperRecvFn);
    if (case1 == kCase1Patched && case3 == kCase3Patched && vtableAlreadyPatched) return true;
    if (case1 != kCase1Expected || case3 != kCase3Expected || (!vtableAlreadyPatched && vtEntry != expectedRecvFn)) {
        log("ds-selection-override refused: instruction prefix or vtable mismatch");
        return false;
    }

    if (!patchCodeByte(imageBase + kSelectionCase1SoloBranchRva + 8, 0x00)) {
        log("ds-selection-override refused: failed to patch case1 branch");
        return false;
    }
    if (!patchCodeByte(imageBase + kSelectionCase3SoloBranchRva + 3, 0xEB)) {
        (void)patchCodeByte(imageBase + kSelectionCase1SoloBranchRva + 8, 0x6A);
        log("ds-selection-override refused: failed to patch case3 branch");
        return false;
    }
    if (!vtableAlreadyPatched) {
        g_origReceiveRequest.store(reinterpret_cast<ReceiveRequestFn>(expectedRecvFn), std::memory_order_release);
        if (!swapVtablePointer(vtSlotAddr, expectedRecvFn, wrapperRecvFn)) {
            (void)patchCodeByte(imageBase + kSelectionCase3SoloBranchRva + 3, 0x75);
            (void)patchCodeByte(imageBase + kSelectionCase1SoloBranchRva + 8, 0x6A);
            log("ds-selection-override refused: failed to hook ReceiveRequest vtable slot");
            return false;
        }
    }

    log("ds-selection-override installed case1Rva=0x%llx case3Rva=0x%llx recvReqVtRva=0x%llx",
        static_cast<unsigned long long>(kSelectionCase1SoloBranchRva),
        static_cast<unsigned long long>(kSelectionCase3SoloBranchRva),
        static_cast<unsigned long long>(kSelectionReceiveRequestVtableSlotRva));
    return true;
}

void sampleSelectionSlotsFromPool(uintptr_t poolAddress) noexcept {
    if (poolAddress < 65536) return;
    uint64_t stride{}, rows{};
    uint32_t count{};
    if (!readTyped(poolAddress + 0x20, stride) || stride != kPlayerStride ||
        !readTyped(poolAddress + 0x4C, count) || count > 32 ||
        !readTyped(poolAddress + 0x58, rows) || rows < 65536) {
        return;
    }

    uint64_t packed = 0;
    const uint32_t limit = count < 4 ? count : 4;
    for (uint32_t i = 0; i < limit; ++i) {
        const uintptr_t player = static_cast<uintptr_t>(rows) + i * static_cast<size_t>(kPlayerStride);
        uint16_t allocated{};
        uint64_t flags{}, xuid{};
        uint8_t phase{}, choice{};
        if (readTyped(player, allocated) && allocated != 0 &&
            readTyped(player + 8, flags) && (flags & 2u) == 0 &&
            readTyped(player + 16, xuid) && xuid != 0 &&
            readTyped(player + 0x544A, phase) && readTyped(player + 0x544B, choice)) {
            const uint64_t entry = 0x8000ull | (static_cast<uint64_t>(phase & 0x7Fu) << 8) | choice;
            packed |= entry << (i * 16u);
        }
    }
    g_packedSlots.store(packed, std::memory_order_relaxed);
}

void sampleSelectionSlotsOnMainThread(uintptr_t imageBase) noexcept {
    if (!imageBase) return;
    uint32_t tlsIndex{};
    if (!readTyped(imageBase + kPlayersTlsIndexRva, tlsIndex) || tlsIndex >= 1088) return;
    const auto poolAddress = reinterpret_cast<uintptr_t>(TlsGetValue(tlsIndex));
    if (poolAddress) sampleSelectionSlotsFromPool(poolAddress);
}

void observeReportSelectionState(
    uint32_t lifecycle,
    uint32_t pregame,
    uint32_t hostState,
    uint32_t members,
    uint32_t validMask) noexcept {
    bool mgrValid = false;
    uint32_t mgrState{}, mgrActive{}, mgrState2{}, mgrConfirmed{};
    if (exeBase >= 65536) {
        uintptr_t vt{};
        const uintptr_t mgr = exeBase + kSelectionManagerRva;
        if (readTyped(mgr, vt) && vt == exeBase + kSelectionManagerVtableRva) {
            mgrValid = true;
            (void)readTyped(mgr + 0x34, mgrState);
            (void)readTyped(mgr + 0x48, mgrActive);
            (void)readTyped(mgr + 0x4C, mgrState2);
            (void)readTyped(mgr + 0x50, mgrConfirmed);
        }
    }

    const uint64_t slots = g_packedSlots.load(std::memory_order_relaxed);
    static uint32_t prevLifecycle = ~0u, prevPregame = ~0u, prevMembers = ~0u, prevMask = ~0u;
    static uint32_t prevMgrState = ~0u, prevMgrActive = ~0u, prevMgrConfirmed = ~0u;
    static uint64_t prevSlots = ~0ull;
    if (lifecycle == prevLifecycle && pregame == prevPregame &&
        members == prevMembers && validMask == prevMask &&
        mgrState == prevMgrState && mgrActive == prevMgrActive &&
        mgrConfirmed == prevMgrConfirmed && slots == prevSlots) {
        return;
    }
    prevLifecycle = lifecycle;
    prevPregame = pregame;
    prevMembers = members;
    prevMask = validMask;
    prevMgrState = mgrState;
    prevMgrActive = mgrActive;
    prevMgrConfirmed = mgrConfirmed;
    prevSlots = slots;

    auto fmtSlot = [slots](unsigned idx, char (&buf)[16]) {
        const uint16_t entry = static_cast<uint16_t>((slots >> (idx * 16u)) & 0xFFFFu);
        if ((entry & 0x8000u) == 0) {
            strcpy_s(buf, "-");
            return;
        }
        const unsigned phase = (entry >> 8) & 0x7Fu;
        const int choice = static_cast<int8_t>(entry & 0xFFu);
        snprintf(buf, sizeof(buf), "%u:%d", phase, choice);
    };
    char s0[16]{}, s1[16]{}, s2[16]{}, s3[16]{};
    fmtSlot(0, s0); fmtSlot(1, s1); fmtSlot(2, s2); fmtSlot(3, s3);

    log("ds-selection-observe lifecycle=%u pregame=%u hostState=%u members=%u validMask=0x%x "
        "mgrValid=%d mgrState=%u active=%u state2=%u confirmed=%u slots=[%s,%s,%s,%s] soloOverride=%d",
        lifecycle, pregame, hostState, members, validMask,
        mgrValid ? 1 : 0, mgrState, mgrActive, mgrState2, mgrConfirmed,
        s0, s1, s2, s3, soloSelectionOverrideEnabled() ? 1 : 0);
}

} // namespace dsprobe
