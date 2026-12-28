#pragma once
#include "ProbeProtocol.h"
#include <cstdint>

// FP-L W3 stage 1: atomically exchange only Dispatcher vtable slots. Original
// bodies and unwind metadata stay intact. IPC queues; Forge update applies.
// There is one safe production mode: explicit lobby command takeover for an
// owned Party. Settings, Spartan token and profile routes always stay native.
// Action 28 remains reserved for the RoomService business request mailbox.
enum : uint32_t { CoopLobbyHookOpInstall = 1, CoopLobbyHookOpUninstall = 2 };
void ServiceCoopLobbyHooks() noexcept;
DWORD CoopLobbyHookRequest(ProbeFrame& frame) noexcept;
