#pragma once
#include "TmsClientHooks.h"
#include <filesystem>
#include <string>
#include <vector>

namespace asar::storage {

inline constexpr size_t kMaxLocalBlobBytes = 16u * 1024u * 1024u;
inline constexpr const wchar_t* kServerScidW = L"1370999b-fca2-4c53-8ec5-73493bcb67e5";
inline constexpr const wchar_t* kSavePrefixW = L"thunderhead_campaign_saves/";
inline constexpr uint64_t kFileTimeUnixEpochOffsetSec = 11644473600ull;
inline constexpr uint64_t kFileTimeTicksPerSecond = 10000000ull;

constexpr uint64_t UnixSecondsToFileTime(uint64_t unixSec) noexcept {
    constexpr uint64_t kMaxUnixSec = (~uint64_t{0} / kFileTimeTicksPerSecond) - kFileTimeUnixEpochOffsetSec;
    return unixSec > kMaxUnixSec
        ? ~uint64_t{0}
        : (unixSec + kFileTimeUnixEpochOffsetSec) * kFileTimeTicksPerSecond;
}

struct CoopSlotSpec {
    int slotId;
    const wchar_t* relW;
    const char* relA;
};

inline constexpr CoopSlotSpec kCoopSlots[5] = {
    {5, L"Auto/Campaign.gs", "Auto/Campaign.gs"},
    {6, L"Auto/Challenge.gs", "Auto/Challenge.gs"},
    {7, L"Save/Campaign/Slot0.gs", "Save/Campaign/Slot0.gs"},
    {8, L"Save/Campaign/Slot1.gs", "Save/Campaign/Slot1.gs"},
    {9, L"Save/Campaign/Slot2.gs", "Save/Campaign/Slot2.gs"},
};

struct LocalSlotMetadataItem {
    std::wstring fullName;
    std::wstring displayJson;
    uint64_t sizeBytes{};
    uint64_t timestampFileTime{};
};

std::wstring Utf8ToWide(const std::string& utf8);
std::string WideToUtf8(const std::wstring& wide);

std::filesystem::path ResolveLocalSlotDataPath(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW);

bool WriteLocalSlotAtomic(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    const void* data,
    size_t length,
    const std::string& displayUtf8) noexcept;

bool ReadLocalSlotBytes(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    size_t maxLen,
    std::vector<uint8_t>& outBytes) noexcept;

bool ReadLocalSlotBytesWithError(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    size_t maxLen,
    std::vector<uint8_t>& outBytes,
    DWORD* outWin32Error) noexcept;

void DeleteLocalSlotFiles(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW) noexcept;

std::vector<LocalSlotMetadataItem> EnumerateLocalSlotMetadata(
    const wchar_t* localRoot,
    uint64_t xuid) noexcept;

using NativeAllocUntrackedFn = void*(__cdecl*)(size_t);
using NativeFreeUntrackedFn = void(__cdecl*)(void*);

void InitializeForgeWString(ForgeWStringAbi& dst, const std::wstring& src) noexcept;

bool BuildNativeMetadataVector(
    const std::vector<LocalSlotMetadataItem>& items,
    NativeAllocUntrackedFn allocFn,
    NativeFreeUntrackedFn freeFn,
    ForgeSaveMetadataVectorAbi& outVec) noexcept;

void DestroyNativeMetadataVector(
    ForgeSaveMetadataVectorAbi& vec,
    NativeFreeUntrackedFn freeFn) noexcept;

} // namespace asar::storage
