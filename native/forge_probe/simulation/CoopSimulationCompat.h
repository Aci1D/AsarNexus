#pragma once
#include "NativePatchSet.h"
#include <array>
#include <cstddef>
#include <cstdint>
#include <string>

// Forge 12719 <-> LocalDS 97230 simulation component & event wire alignment.
//
// Cross-build table scan across all 355 simulation vtables and events 0..89
// isolated the exact wire divergences between Forge 12719 and LocalDS 97230:
//   - object-position-component (vt 0x3872520): enc 0x20FC890 / dec 0x20FB0D0
//     version 3 -> 2; generic (entity_type == 0x1a) adds high-precision path.
//   - object-forward-and-up-component (vt 0x3872628): enc 0x20FBE70 / dec 0x20FA580
//     version 2 -> 1; generic (entity_type == 0x1a) adds high-precision path.
//   - simulation events: ev34 request_weapon_fire (extra weapon variant block),
//     ev37 weapon_reload (extra 16-bit field), ev45 weapon_pickup (extra 16-bit field).
//     (ev35 action_weapon_fire is already bit-for-bit identical between builds.)
//
// When a dedicated LocalDS coop session is active (CoopSessionPermitsDedicatedDispatch
// || CoopBridgeHasActiveEndpoint), decode calls downgrade component version to 2/1,
// encode calls copy ctx onto the stack with entity_type == 0x1a masked out (never
// mutating caller memory), and the 12719-only event version/tail sites downgrade to
// 97230 layout. Outside LocalDS coop, all calls execute natively unchanged.
namespace asar::coopSim {
inline constexpr uint32_t PosVtableRva = 0x3872520;
inline constexpr uint32_t PosEncodeSlotOffset = 0x10;
inline constexpr uint32_t PosDecodeSlotOffset = 0x18;
inline constexpr uint32_t PosEncodeRva = 0x20FC890;
inline constexpr uint32_t PosDecodeRva = 0x20FB0D0;
inline constexpr uint32_t PosDecodeTargetVersion = 2;

inline constexpr uint32_t DirVtableRva = 0x3872628;
inline constexpr uint32_t DirEncodeSlotOffset = 0x10;
inline constexpr uint32_t DirDecodeSlotOffset = 0x18;
inline constexpr uint32_t DirEncodeRva = 0x20FBE70;
inline constexpr uint32_t DirDecodeRva = 0x20FA580;
inline constexpr uint32_t DirDecodeTargetVersion = 1;

inline constexpr size_t PosContextCopyBytes = 0x50;
inline constexpr size_t DirContextCopyBytes = 0x40;
inline constexpr size_t ContextEntityTypeOffset = 0x30;
inline constexpr uint32_t GenericEntityType = 0x1a;

inline constexpr uint32_t EventVersionFnRva = 0x25FC3B0;
inline constexpr uint32_t WeaponVariantEncodeRva = 0x2298030;
inline constexpr uint32_t Ev34EncodeTailJmpRva = 0x26F532B;

inline constexpr std::array<uint32_t, 8> EventVersionCallSites{
    0x26F5A12u, // ev34 decode variant version (>= 1; keeps 0x26F5611 >= 2 intact)
    0x26F5AE3u, // ev34 compare variant version
    0x26F75CFu, // ev37 weapon_reload encode
    0x26F77AEu, // ev37 weapon_reload decode
    0x26F784Fu, // ev37 weapon_reload check
    0x26F7E4Au, // ev45 weapon_pickup encode
    0x26F7FF1u, // ev45 weapon_pickup decode
    0x26F80DDu  // ev45 weapon_pickup check
};

struct Status {
    uint32_t available;
    uint64_t posEncoded;
    uint64_t posDecoded;
    uint64_t dirEncoded;
    uint64_t dirDecoded;
    uint64_t ev34TailSkipped;
    uint64_t evVerDowngraded;
};
} // namespace asar::coopSim

namespace asar {
coopSim::Status ObserveCoopSimulationCompat() noexcept;
std::string CoopSimulationCompatEvidence();

DWORD PrepareCoopSimulationCompat(unsigned char* image, NativePatchSet& patches);
void CommitCoopSimulationCompat() noexcept;
void RollbackCoopSimulationCompat() noexcept;
} // namespace asar
