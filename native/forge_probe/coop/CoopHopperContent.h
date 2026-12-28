#pragma once
#include "CoopLobbyRoute.h"
#include "CoopPreLobbyWire.h"

// FP-1A.1 local hopper definition, merged unchanged from the offline-checked
// candidate (evidence/FP-20261113-lobby/CoopHopperContent.candidate.h). The
// framed bytes are 208 B and were accepted by the original NetProtocol reader
// (hopper-definition-vector.json). Changing any field changes the length and
// needs a new vector and reader check.
//
// Local custom-session catalog content. This is not a campaign variant or an
// Xbox matchmaking hopper; campaign start still uses its own accepted config.
namespace asar::hopper_content {
inline constexpr const char* Identity = asar::lobby_route::LocalHopperId;
inline constexpr size_t DefinitionBytes = 208;

inline std::vector<uint8_t> EncodeDefinition() {
    using namespace asar::prelobby_wire;
    BondV2StructBuilder value;
    value.WriteString(0, Identity);
    value.WriteWString(4, L"AsarNexus Local Custom");
    value.WriteWString(5, L"Local custom sessions; no Xbox matchmaking");
    value.WriteString(7, "Custom");
    value.WriteBool(9, true);
    value.WriteInt32(10, 1);
    value.WriteInt32(11, 1);
    value.WriteInt32(12, 1);
    value.WriteInt32(13, 4);
    value.WriteInt32(14, 70);
    value.WriteInt32(15, 30);
    value.WriteInt32(16, 120);
    return value.Finish();
}
}
