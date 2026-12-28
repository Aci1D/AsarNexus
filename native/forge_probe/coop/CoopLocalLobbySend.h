#pragma once
#include "CoopLobbyOutbound.h"

// Answers recognized JoinLobbyRequest and LobbyMessage calls locally after the
// caller has crossed the explicit lobby-command authority boundary.
// When a JoinLobbyRequest arrives before RoomService has uploaded its grant for
// the new party, a pending native task is returned and completed on the Forge
// update thread once the matching grant arrives (or timed out cleanly).
bool __fastcall RespondCoopLocalLobbySend(void* context,
    const asar::lobby_outbound::Request& request,void* taskOutput) noexcept;

void ServiceCoopPendingLobbySend() noexcept;
void ResetCoopPendingLobbySend() noexcept;
