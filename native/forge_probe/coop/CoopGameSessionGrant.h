#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Probe op39 action 34 (FP C4). Authorizes one local GameConnection stream and
// carries a serialized Corinth GameSessionState Bond payload plus the
// (scid, templateName, sessionName) tuple later completed locally at C3.

struct CoopGameSessionTransportStats {
    uint32_t ready;
    uint32_t reserved;
    uint64_t localListen;
    uint64_t stop;
    uint64_t deliveryAttempt;
    uint64_t activeSubscriptions;
    uint64_t stoppedSubscriptions;
    uint64_t delivered;
    uint64_t validationFailures;
    uint64_t epochMismatches;
    uint64_t queueMismatches;
    uint64_t closeDispatched;
};

struct CoopGameSessionGrantOwned {
    uint64_t xuid, identityRevision, leaseId, monotonicDeadline;
    uint32_t revision, snapshotBytes;
    GUID gameId;
    char scid[64];
    char templateName[128];
    char sessionName[224];
    unsigned char snapshot[CoopGameSessionGrantMaxSnapshotBytes];
};

// Commits Upload/Revoke atomically under SRWLOCK on the IPC handler without
// waiting on the game update thread; Observe reads under shared SRWLOCK.
DWORD CoopGameSessionGrantRequest(ProbeFrame& frame) noexcept;

// Called once per Forge update tick from CoopBridge.
void ServiceCoopGameSessionGrant(uint64_t xuid, uint64_t identityRevision, bool current) noexcept;

// Snapshot helpers for CoopLocalGameTransport on the update thread / hook.
bool CopyCoopGameSessionGrant(uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                              uint64_t currentMonotonic, CoopGameSessionGrantOwned& owned) noexcept;
bool CopyActiveCoopGameSessionGrant(uint64_t currentMonotonic, CoopGameSessionGrantOwned& owned) noexcept;
bool HasActiveCoopGameSessionGrant(uint64_t currentMonotonic) noexcept;

// Retains granted (scid, templateName, sessionName) tuples and GameIds for the
// lifetime of the process so LeaveGameSessionDocument and Stop never leak to
// public Halo Waypoint even after Action 34 revoke during G5 teardown.
bool IsLocalGrantedSessionDocumentTuple(const char* scid, const char* templateName,
                                        const char* sessionName) noexcept;
bool IsLocalGrantedGameSessionId(const GUID& gameId) noexcept;

// Published by CoopLocalGameTransport so Observe stays decoupled.
void PublishCoopGameTransportStats(const CoopGameSessionTransportStats& stats) noexcept;
