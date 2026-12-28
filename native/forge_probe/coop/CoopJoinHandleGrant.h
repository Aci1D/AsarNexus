#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Probe op39 action 35 (FP C1). Binds one launcher-issued join handle to the
// Party of the current lobby grant (action 27), so the native
// Lobby_RegisterJoinLobbyHandle sent by NetJoinLanSession can be answered with
// that Party. The handle is answered at most once and only while a lobby grant
// for the same identity and Party is active; lease rotation inside that Party
// is tolerated, as for the immutable hopper definition. No game or native
// object is touched; the lobby grant was identity-checked on the update thread.

enum : uint32_t {
    CoopJoinHandleNone = 0,
    CoopJoinHandleIssued = 1,
    CoopJoinHandleAnswered = 2,   // consumed; answerStatus is the local HTTP status
    CoopJoinHandleRevoked = 3,
};

struct CoopJoinHandleGrantOwned {
    uint64_t xuid, identityRevision, leaseId, monotonicDeadline;
    GUID lobbyGuid;
    unsigned char handle[16];
    uint32_t state, answerStatus, answers, reserved;
    uint64_t issuedTick, answeredTick;
    GUID targetLobbyGuid{};
};

// Issue, revoke or read on the IPC thread. Issue requires an active lobby
// grant with the same identity and Party whose lease is not older than the
// command lease, and replaces any previous handle.
DWORD CoopJoinHandleGrantRequest(ProbeFrame& frame) noexcept;

// Read-only view for routing and update-thread prechecks. True only for an
// issued, unanswered, unexpired handle equal to `handle`.
bool PeekCoopJoinHandleGrant(const unsigned char (&handle)[16], uint64_t currentMonotonic,
                             CoopJoinHandleGrantOwned& owned) noexcept;

// Single use. Marks the matching issued handle answered and returns its copy
// when xuid, identity revision and Party equal the grant.
bool ConsumeCoopJoinHandleGrant(const unsigned char (&handle)[16], uint64_t xuid,
                                uint64_t identityRevision, const GUID& lobbyGuid,
                                uint64_t currentMonotonic, CoopJoinHandleGrantOwned& owned) noexcept;

// Records the final local HTTP status of a consumed handle (diagnostic).
void NoteCoopJoinHandleAnswer(const unsigned char (&handle)[16], uint32_t status) noexcept;

// Snapshot of the current handle, whatever its state.
bool CopyCoopJoinHandleGrant(CoopJoinHandleGrantOwned& owned) noexcept;
