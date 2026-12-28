#pragma once
#include "ProbeProtocol.h"
DWORD CoopBridgeRequest(ProbeFrame& frame) noexcept;
void ServiceCoopBridge() noexcept;
bool CoopBridgeHasActiveEndpoint() noexcept;
// Update thread only. Returns pending while CoreLobby is unavailable or still LAN-armed.
DWORD DisarmCoopCoreLobbyLan() noexcept;
