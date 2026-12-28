#pragma once
#include "TmsClientBridge.h"
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <span>

namespace asar::storage {

#pragma pack(push, 8)
struct ForgeStdFunctionAbi {
    void* storage[7]{};
    void* impl{};
};

struct ForgeWStringAbi {
    union {
        wchar_t inlineBuf[8]{};
        const wchar_t* ptr;
    };
    uint64_t size{};
    uint64_t capacity{7};
};

struct ForgeSaveGameMetadataAbi {
    ForgeWStringAbi name{};        // +0x00 (32B): L"thunderhead_campaign_saves/..."
    uint64_t sizeBytes{};          // +0x20
    uint64_t timestampFileTime{};  // +0x28: Windows FILETIME (100ns ticks since 1601-01-01 UTC)
    ForgeWStringAbi displayName{}; // +0x30 (32B): UTF-16 JSON metadata
    ForgeWStringAbi etag{};        // +0x50 (32B): empty SSO string
    uint64_t reserved[2]{};        // +0x70 (16B)
};

struct ForgeSaveMetadataVectorAbi {
    ForgeSaveGameMetadataAbi* begin{};
    ForgeSaveGameMetadataAbi* end{};
    ForgeSaveGameMetadataAbi* capacityEnd{};
};
#pragma pack(pop)

static_assert(sizeof(ForgeStdFunctionAbi) == 64);
static_assert(sizeof(ForgeWStringAbi) == 32);
static_assert(sizeof(ForgeSaveGameMetadataAbi) == 128);
static_assert(offsetof(ForgeSaveGameMetadataAbi, timestampFileTime) == 0x28);
static_assert(sizeof(ForgeSaveMetadataVectorAbi) == 24);

struct TmsHooksConfig {
    TmsClientMode lockedMode{TmsClientMode::Unknown};
    uint64_t expectedXuid{0};
    wchar_t localRoot[260]{};
};


bool TryNormalizeCoopSlotName(
    const wchar_t* rawName,
    int* outSlotId,
    const wchar_t** outCanonicalRelW,
    const char** outCanonicalRelA) noexcept;

DWORD ConfigureTmsHooksAndMode(
    TmsClientMode mode,
    uint64_t expectedXuid,
    std::span<const wchar_t> localRoot,
    bool triggerRecheck,
    bool clearDirtyFlags) noexcept;

DWORD PrepareTmsHooksTransaction(unsigned char* image, NativePatchSet& patches) noexcept;
void CommitTmsHooksTransaction(unsigned char* image) noexcept;
void RollbackTmsHooksTransaction() noexcept;

DWORD InvokeForceRecheckTms(bool remountIfOnTheater = false) noexcept;
void RequestProfileTmsRefresh(bool remountIfOnTheater = false) noexcept;
void ServiceTmsClientMainThread() noexcept;

void FillTmsEventReply(TmsClientEventReply& reply, uint32_t ackSlots, uint32_t through) noexcept;
TmsClientMode CurrentLockedTmsMode() noexcept;

} // namespace asar::storage
