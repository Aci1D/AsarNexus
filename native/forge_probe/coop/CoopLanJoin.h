#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Probe op39 action 36 (FP C1): one native LAN join through Forge's own
// console command NetJoinLanSession(joinhandle, ip) at RVA 0x22141A0.
// The IPC thread only stages the command. The update thread performs every
// precheck read-only and then calls the command once; the native chain sets
// LAN (+1225), the LAN name and address, and sends Lobby_RegisterJoinLobbyHandle,
// which action 35 answers locally with the same Party. Nothing here writes a
// Forge field. Static basis: evidence/FP-20261114-lan-session-method-static
// and evidence/FP-20261114-c1-lan-join.

enum : uint32_t {
    CoopLanJoinStateIdle = 0,
    CoopLanJoinStateRejected = 1,   // a precheck failed; native command not called
    CoopLanJoinStateExecuted = 2,   // NetJoinLanSession returned
    CoopLanJoinStateFaulted = 3,    // NetJoinLanSession raised an exception
};

// The first failed precheck, in evaluation order.
enum : uint32_t {
    CoopLanJoinCheckNone = 0,
    CoopLanJoinCheckImage = 1,        // image profile, entry bytes, CoreLobby slots
    CoopLanJoinCheckIdentity = 2,     // update-thread identity differs from command
    CoopLanJoinCheckLobbyGrant = 3,   // no active action 27 grant for identity+Party
    CoopLanJoinCheckHandle = 4,       // no issued action 35 handle for identity+Party
    CoopLanJoinCheckSession = 5,      // 0x6418E90 == 0 or 0x50B48C4 != 0
    CoopLanJoinCheckLobby = 6,        // no CoreLobby, or read faulted
    CoopLanJoinCheckParty = 7,        // lobby+0x1D4 differs from command Party
    CoopLanJoinCheckConnected = 8,    // lobby+0x26E == 0
    CoopLanJoinCheckLan = 9,          // lobby+0x4C9 already set
    CoopLanJoinCheckPlayers = 10,     // 0x2143BA0() > 1 would open a dialog
    CoopLanJoinCheckRepeated = 11,    // already executed for this Party+generation
};


// Raw native reads on the update thread. Values are diagnostic, never written.


// Join returns ERROR_IO_PENDING after admission. Observe reports the same
// attempt and identity while queued, in flight and after completion.
DWORD CoopLanJoinRequest(ProbeFrame& frame) noexcept;

// Called once per native update from ServiceCoopBridge with the identity that
// update observed. Runs the staged command, then samples until the window ends.
void ServiceCoopLanJoin(uint64_t xuid, uint64_t identityRevision, bool current) noexcept;
