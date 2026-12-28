#pragma once
#include "ProbeProtocol.h"
#include <cstdint>

// In-process lobby service endpoint (FP-L). Forge's CoreLobby state machine,
// codec, nonce check and publication stay native; Asar answers only at the
// ServiceLink Dispatcher boundary (send +0x58 / listen +0x60) for lobby URIs,
// with bytes produced by the launcher's RoomService. Serviced once per native
// update from CoopBridge, with the identity observed on that same update.
//
// M1a is observation only: every update samples the CoreLobby connection
// fields read-only and records each distinct state in a bounded event ring.
bool ServiceCoopLobbyEndpoint(uint64_t xuid, uint64_t identityRevision, bool current) noexcept;

// Operation 39 action 26: read the current sample and the events after
// afterSequence. Never touches native objects on the IPC thread.


enum : uint32_t {
    CoopLobbyProviderNone = 0,
    CoopLobbyProviderCore = 1,
    CoopLobbyProviderOffline = 2,
    CoopLobbyProviderUnknown = 3,
};

DWORD CoopLobbyEndpointRequest(ProbeFrame& frame) noexcept;
