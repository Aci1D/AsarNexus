#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <string>

// At 0x949C29 the native instance walk runs first. Definition pins at
// 0x5A3C720 then contribute bounded material, bitmap or render-model keys.
// Forge's worker resolves their dependencies and schedules the requests.
namespace asar::pinstreaming {
inline constexpr uint32_t PinnedObjectsRva = 0xA48EF0;
inline constexpr uint32_t PinnedObjectsCallRva = 0x949C29;
inline constexpr uint32_t AddMaterialRva = 0x2A19930;
inline constexpr uint32_t PinLockRva = 0x5A3C718;
inline constexpr uint32_t PinMapRva = 0x5A3C720;
inline constexpr uint32_t LockSharedRva = 0xA3A530;
inline constexpr uint32_t UnlockRva = 0x64E280;
inline constexpr uint32_t TagPoolRva = 0x5F20768;
inline constexpr uint32_t FastTagTableRva = 0x6C0B500u;
inline constexpr uint32_t TagGroupsBeginRva = 0x6CB5650u;
inline constexpr uint32_t TagGroupsEndRva = 0x6CB5658u;
inline constexpr uint32_t TagGroupStride = 0x650u;
inline constexpr size_t MaxTagGroups = 512u;
inline constexpr unsigned MaxGroupParentDepth = 8u;
inline constexpr uint32_t ObjectGroup = 0x6F626A65u;
inline constexpr uint32_t EnumObjectVariantMaterialsRva = 0x6DC1C0u;
inline constexpr unsigned char EnumObjectVariantMaterialsPrologue[] = {
    0x48, 0x8b, 0xc4, 0x4c, 0x89, 0x40, 0x18, 0x57, 0x48, 0x83, 0xec, 0x70, 0x48, 0xc7, 0x40, 0xa8};
inline constexpr uint32_t RowBytes = 88;
inline constexpr uint32_t MaxRows = 0x15400u;
// 'mat ' as Forge stores a tag group's name (+0xC of the group a pool row
// points to at +0x20).
inline constexpr uint32_t MaterialGroup = 0x6D617420;
inline constexpr size_t MaxExpandedCandidates = 1024u;
// Corrupt or hostile map/row data must not spin the game thread.
inline constexpr unsigned WalkLimit = 4096;

constexpr uint32_t Magic = 0x534d5041;  // 'APMS'
constexpr uint32_t Version = 1;

// Read-only observation for the launcher and tools; the game thread only ever
// increments these with InterlockedIncrement.
struct State {
    uint32_t magic{Magic}, version{Version}, bytes{sizeof(State)}, installed{};
    uint32_t reserved{}, lastPins{}, addedLast{}, pinGeneration{};
    uint64_t frames{}, added{}, examined{}, notMaterial{}, notLoaded{},
        overflows{}, walkStops{}, reportFrame{};
    uint32_t lastTags[8]{};
};
static_assert(sizeof(State) < 4096);
}
namespace asar {
// Registers the redirect on Forge's pinned-object walk inside the caller's
// installation transaction.  Returns a Win32 error code; ERROR_SUCCESS when
// the site was verified and queued.
DWORD PrepareMaterialPinStreaming(unsigned char* image, NativePatchSet& patches);
// Mark the module live / uninstalled around the transaction's commit.
void CommitMaterialPinStreaming() noexcept;
void RollbackMaterialPinStreaming() noexcept;
pinstreaming::State ObserveMaterialPinStreaming() noexcept;
// A JSON object for the probe's status document.
std::string MaterialPinStreamingEvidence();

}
