#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Probe op39 action 27. The 24-byte CoopBridge command prefix is followed by a
// 72-byte W5 grant body. Upload commands append one owned snapshot.


// Upload acknowledgements retain the existing 48-byte W5 reply shape.

// Revocation has a distinct shape so an upload acknowledgement cannot be
// mistaken for proof that a revoke committed.


enum class CoopLobbyGrantScope : uint32_t {
    RoomBound = 0,
    LocalStandby = 1,
};

// A complete copy owned by the caller. CopyCoopLobbyGrant never exposes the
// module's live snapshot pointer and requires the exact active identity key.
struct CoopLobbyGrantOwned {
    uint64_t xuid, identityRevision, leaseId, monotonicDeadline;
    int32_t nonce;
    uint32_t revision;
    GUID lobbyGuid;
    uint32_t snapshotBytes;
    CoopLobbyGrantScope scope;
    unsigned char snapshot[CoopLobbyGrantMaxSnapshotBytes];
};
static_assert(sizeof(CoopLobbyGrantOwned) == 64 + CoopLobbyGrantMaxSnapshotBytes);

// Commits Upload/Revoke atomically under SRWLOCK on the IPC handler without
// waiting on the game update thread. No game or native object is touched here.
DWORD CoopLobbyGrantRequest(ProbeFrame& frame) noexcept;

// Called on the same update thread as identity refresh. current must represent
// signed-in, connected-storage-ready and identityError == ERROR_SUCCESS.
void ServiceCoopLobbyGrant(uint64_t xuid, uint64_t identityRevision, bool current) noexcept;
void RetireLocalStandbyCoopLobbyGrant() noexcept;
bool CopyCoopLobbyIdentity(uint64_t& xuid, uint64_t& identityRevision) noexcept;

// Copies an active grant only when all identity key fields match and
// currentMonotonic has not reached the captured monotonic deadline.
bool CopyCoopLobbyGrant(uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                        uint64_t currentMonotonic, CoopLobbyGrantOwned& owned) noexcept;

// Dispatcher acquisition: discover the current lease after the update thread
// has validated its native identity. The returned copy is immutable to the
// service; execution must recheck its exact keys through CopyCoopLobbyGrant.
bool CopyActiveCoopLobbyGrant(uint64_t currentMonotonic, CoopLobbyGrantOwned& owned) noexcept;
bool HasActiveCoopLobbyGrant(uint64_t currentMonotonic) noexcept;
// Pure query on the single active grant slot: true ONLY when the active grant is RoomBound.
bool HasActiveRoomCoopLobbyGrant(uint64_t currentMonotonic) noexcept;
