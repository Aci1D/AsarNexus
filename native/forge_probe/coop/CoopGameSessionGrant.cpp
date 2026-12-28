#include "CoopGameSessionGrant.h"
#include <atomic>
#include <cstring>
#include <limits>

namespace {
constexpr uint64_t kUnixEpochFileTimeMilliseconds = 11644473600000ULL;
constexpr size_t kGrantedTupleHistoryCapacity = 16;

struct GrantedTuple {
    bool used;
    GUID gameId;
    char scid[64];
    char templateName[128];
    char sessionName[224];
};

struct Active {
    bool valid;
    uint64_t xuid, identityRevision, leaseId, monotonicDeadline;
    uint32_t revision, snapshotBytes;
    GUID gameId;
    char scid[64];
    char templateName[128];
    char sessionName[224];
    unsigned char snapshot[CoopGameSessionGrantMaxSnapshotBytes];
};

struct ObservedIdentity {
    uint64_t xuid;
    uint64_t identityRevision;
    bool current;
};

struct State {
    SRWLOCK lock = SRWLOCK_INIT;
    Active active{};
    ObservedIdentity identity{};
    uint64_t highestLeaseId{};
    GrantedTuple history[kGrantedTupleHistoryCapacity]{};
    size_t historyNext{};
    CoopGameSessionTransportStats transportStats{};
};
State state{};


uint64_t wallMilliseconds() noexcept {
    FILETIME now{};
    GetSystemTimeAsFileTime(&now);
    const auto ticks = (static_cast<uint64_t>(now.dwHighDateTime) << 32) | now.dwLowDateTime;
    const auto fileTimeMilliseconds = ticks / 10000;
    return fileTimeMilliseconds >= kUnixEpochFileTimeMilliseconds ?
        fileTimeMilliseconds - kUnixEpochFileTimeMilliseconds : 0;
}

uint64_t monotonicMilliseconds() noexcept {
    return GetTickCount64();
}

bool validGuid(const GUID& value) noexcept {
    const auto* bytes = reinterpret_cast<const unsigned char*>(&value);
    uint32_t mask{};
    for (size_t i = 0; i < sizeof(value); ++i) mask |= bytes[i];
    return mask != 0;
}

template <size_t N>
bool validBoundedAscii(const char (&buffer)[N]) noexcept {
    size_t length = 0;
    while (length < N && buffer[length] != 0) {
        const auto ch = static_cast<unsigned char>(buffer[length]);
        if (ch < 0x20 || ch >= 0x7F) return false;
        ++length;
    }
    if (length == 0 || length >= N) return false;
    for (size_t i = length; i < N; ++i) {
        if (buffer[i] != 0) return false;
    }
    return true;
}

void clearActive() noexcept {
    state.active.valid = false;
    state.active.snapshotBytes = 0;
}

void recordGrantedTuple(const CoopGameSessionGrantCommand& command) noexcept {
    for (auto& slot : state.history) {
        if (!slot.used) continue;
        if (memcmp(&slot.gameId, &command.gameId, sizeof(GUID)) == 0 &&
            _stricmp(slot.scid, command.scid) == 0 &&
            _stricmp(slot.templateName, command.templateName) == 0 &&
            _stricmp(slot.sessionName, command.sessionName) == 0)
            return;
    }
    auto& dest = state.history[state.historyNext % kGrantedTupleHistoryCapacity];
    ++state.historyNext;
    dest.used = true;
    dest.gameId = command.gameId;
    memcpy(dest.scid, command.scid, sizeof(dest.scid));
    memcpy(dest.templateName, command.templateName, sizeof(dest.templateName));
    memcpy(dest.sessionName, command.sessionName, sizeof(dest.sessionName));
}

bool identityMatches(const CoopGameSessionGrantCommand& command, uint64_t xuid,
                     uint64_t identityRevision, bool current) noexcept {
    return current && xuid && identityRevision &&
        command.xuid == xuid && command.identityRevision == identityRevision;
}

DWORD uploadError(const CoopGameSessionGrantCommand& command, bool currentIdentity,
                  uint64_t now, uint64_t monotonicDeadline) noexcept {
    if (!currentIdentity) return ERROR_NOT_READY;
    if (now >= monotonicDeadline) return ERROR_TIMEOUT;
    if (command.leaseId <= state.highestLeaseId) return ERROR_REVISION_MISMATCH;
    return ERROR_SUCCESS;
}

void writeReply(ProbeFrame& frame, const CoopGameSessionGrantCommand& command,
                uint32_t flags, DWORD error) noexcept {
    CoopGameSessionGrantReply reply{};
    reply.size = sizeof(reply);
    reply.version = CoopGameSessionGrantVersion;
    reply.error = error;
    reply.threadId = GetCurrentThreadId();
    reply.xuid = command.xuid;
    reply.identityRevision = command.identityRevision;
    reply.leaseId = command.leaseId;
    reply.action = CoopGameSessionGrantAction;
    reply.flags = flags;
    reply.revision = command.revision;
    memcpy(frame.bytes, &reply, sizeof(reply));
    frame.returned = sizeof(reply);
}

DWORD parseRequest(ProbeFrame& frame, CoopGameSessionGrantCommand& command,
                   uint64_t& monotonicDeadline) noexcept {
    if (frame.requested < CoopGameSessionGrantCommandSize) return ERROR_INVALID_PARAMETER;
    memcpy(&command, frame.bytes, sizeof(command));
    if (command.size != frame.requested || command.version != CoopGameSessionGrantVersion ||
        command.action != CoopGameSessionGrantAction)
        return ERROR_INVALID_PARAMETER;

    if (command.flags == CoopGameSessionGrantQueryFlag) {
        if (frame.requested != CoopGameSessionGrantCommandSize || command.snapshotBytes)
            return ERROR_INVALID_PARAMETER;
        return ERROR_SUCCESS;
    }

    if (command.flags == CoopGameSessionGrantObserveFlag) {
        if (frame.requested != CoopGameSessionGrantCommandSize) return ERROR_INVALID_PARAMETER;
        monotonicDeadline = monotonicMilliseconds();
        return ERROR_SUCCESS;
    }

    if (!command.xuid || !command.identityRevision || !command.leaseId)
        return ERROR_INVALID_PARAMETER;

    if (command.flags == CoopGameSessionGrantUploadFlag) {
        if (!command.snapshotBytes || command.snapshotBytes > CoopGameSessionGrantMaxSnapshotBytes ||
            !validGuid(command.gameId) ||
            !validBoundedAscii(command.scid) ||
            !validBoundedAscii(command.templateName) ||
            !validBoundedAscii(command.sessionName) ||
            frame.requested != CoopGameSessionGrantCommandSize + command.snapshotBytes)
            return ERROR_INVALID_PARAMETER;
        const auto nowWall = wallMilliseconds();
        const auto expires = command.expiresUnixMilliseconds;
        if (expires <= 0 || static_cast<uint64_t>(expires) <= nowWall ||
            static_cast<uint64_t>(expires) - nowWall > CoopGameSessionGrantMaxLifetimeMilliseconds)
            return ERROR_INVALID_PARAMETER;
        const auto now = monotonicMilliseconds();
        const auto remaining = static_cast<uint64_t>(expires) - nowWall;
        monotonicDeadline = remaining > std::numeric_limits<uint64_t>::max() - now ?
            std::numeric_limits<uint64_t>::max() : now + remaining;
        return ERROR_SUCCESS;
    }

    if (command.flags != CoopGameSessionGrantRevokeFlag ||
        frame.requested != CoopGameSessionGrantCommandSize ||
        command.revision || validGuid(command.gameId) || command.snapshotBytes ||
        command.expiresUnixMilliseconds)
        return ERROR_INVALID_PARAMETER;
    monotonicDeadline = monotonicMilliseconds();
    return ERROR_SUCCESS;
}

void copyActive(CoopGameSessionGrantOwned& owned) noexcept {
    owned = {};
    owned.xuid = state.active.xuid;
    owned.identityRevision = state.active.identityRevision;
    owned.leaseId = state.active.leaseId;
    owned.monotonicDeadline = state.active.monotonicDeadline;
    owned.revision = state.active.revision;
    owned.snapshotBytes = state.active.snapshotBytes;
    owned.gameId = state.active.gameId;
    memcpy(owned.scid, state.active.scid, sizeof(owned.scid));
    memcpy(owned.templateName, state.active.templateName, sizeof(owned.templateName));
    memcpy(owned.sessionName, state.active.sessionName, sizeof(owned.sessionName));
    memcpy(owned.snapshot, state.active.snapshot, owned.snapshotBytes);
}
} // namespace

void ServiceCoopGameSessionGrant(uint64_t xuid, uint64_t identityRevision, bool current) noexcept {
    AcquireSRWLockExclusive(&state.lock);
    state.identity.xuid = xuid;
    state.identity.identityRevision = identityRevision;
    state.identity.current = current;
    const auto now = monotonicMilliseconds();
    if (state.active.valid &&
        (now >= state.active.monotonicDeadline || !current || !xuid || !identityRevision ||
         state.active.xuid != xuid || state.active.identityRevision != identityRevision))
        clearActive();
    ReleaseSRWLockExclusive(&state.lock);
}

DWORD CoopGameSessionGrantRequest(ProbeFrame& frame) noexcept {
    CoopGameSessionGrantCommand command{};
    uint64_t monotonicDeadline{};
    if (const auto error = parseRequest(frame, command, monotonicDeadline))
        return error;

    if (command.flags == CoopGameSessionGrantQueryFlag) {
        CoopGameSessionGrantQueryReply reply{};
        reply.size = sizeof(reply);
        reply.version = CoopGameSessionGrantVersion;
        reply.threadId = GetCurrentThreadId();
        AcquireSRWLockShared(&state.lock);
        reply.highestLeaseId = state.highestLeaseId;
        if (state.active.valid && monotonicMilliseconds() < state.active.monotonicDeadline) {
            reply.activeLeaseId = state.active.leaseId;
            reply.activeXuid = state.active.xuid;
            reply.activeIdentityRevision = state.active.identityRevision;
            reply.activeGameId = state.active.gameId;
        }
        ReleaseSRWLockShared(&state.lock);
        memcpy(frame.bytes, &reply, sizeof(reply));
        frame.returned = sizeof(reply);
        return ERROR_SUCCESS;
    }

    if (command.flags == CoopGameSessionGrantObserveFlag) {
        CoopGameSessionGrantObservation obs{};
        obs.size = sizeof(obs);
        obs.version = CoopGameSessionGrantVersion;
        obs.error = ERROR_SUCCESS;
        obs.threadId = GetCurrentThreadId();
        const auto now = monotonicMilliseconds();
        AcquireSRWLockShared(&state.lock);
        const bool active = state.active.valid && now < state.active.monotonicDeadline;
        obs.active = active ? 1u : 0u;
        obs.transportReady = state.transportStats.ready;
        obs.revision = active ? state.active.revision : 0u;
        obs.snapshotBytes = active ? state.active.snapshotBytes : 0u;
        obs.xuid = active ? state.active.xuid : 0u;
        obs.identityRevision = active ? state.active.identityRevision : 0u;
        obs.leaseId = active ? state.active.leaseId : 0u;
        if (active) obs.gameId = state.active.gameId;
        obs.localListen = state.transportStats.localListen;
        obs.stop = state.transportStats.stop;
        obs.deliveryAttempt = state.transportStats.deliveryAttempt;
        obs.activeSubscriptions = state.transportStats.activeSubscriptions;
        obs.stoppedSubscriptions = state.transportStats.stoppedSubscriptions;
        obs.delivered = state.transportStats.delivered;
        obs.validationFailures = state.transportStats.validationFailures;
        obs.epochMismatches = state.transportStats.epochMismatches;
        obs.queueMismatches = state.transportStats.queueMismatches;
        obs.closeDispatched = state.transportStats.closeDispatched;
        ReleaseSRWLockShared(&state.lock);
        memcpy(frame.bytes, &obs, sizeof(obs));
        frame.returned = sizeof(obs);
        return ERROR_SUCCESS;
    }

    AcquireSRWLockExclusive(&state.lock);
    const auto now = monotonicMilliseconds();
    const bool currentIdentity = identityMatches(command, state.identity.xuid,
        state.identity.identityRevision, state.identity.current);
    DWORD error{};
    if (command.flags == CoopGameSessionGrantUploadFlag) {
        error = uploadError(command, currentIdentity, now, monotonicDeadline);
        if (error == ERROR_SUCCESS) {
            state.highestLeaseId = command.leaseId;
            state.active.valid = true;
            state.active.xuid = command.xuid;
            state.active.identityRevision = command.identityRevision;
            state.active.leaseId = command.leaseId;
            state.active.monotonicDeadline = monotonicDeadline;
            state.active.revision = command.revision;
            state.active.gameId = command.gameId;
            state.active.snapshotBytes = command.snapshotBytes;
            memcpy(state.active.scid, command.scid, sizeof(state.active.scid));
            memcpy(state.active.templateName, command.templateName, sizeof(state.active.templateName));
            memcpy(state.active.sessionName, command.sessionName, sizeof(state.active.sessionName));
            memcpy(state.active.snapshot, frame.bytes + CoopGameSessionGrantCommandSize,
                command.snapshotBytes);
            recordGrantedTuple(command);
        }
        writeReply(frame, command, CoopGameSessionGrantUploadFlag, error);
    } else {
        error = currentIdentity ? ERROR_SUCCESS : ERROR_NOT_READY;
        if (error == ERROR_SUCCESS) {
            if (command.leaseId > state.highestLeaseId)
                state.highestLeaseId = command.leaseId;
            if (state.active.valid && state.active.xuid == command.xuid &&
                state.active.identityRevision == command.identityRevision &&
                state.active.leaseId == command.leaseId)
                clearActive();
        }
        writeReply(frame, command, CoopGameSessionGrantRevokeFlag, error);
    }
    ReleaseSRWLockExclusive(&state.lock);
    return error;
}

bool CopyCoopGameSessionGrant(uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                              uint64_t currentMonotonic, CoopGameSessionGrantOwned& owned) noexcept {
    AcquireSRWLockShared(&state.lock);
    const auto matches = state.active.valid && xuid && identityRevision && leaseId &&
        state.active.xuid == xuid && state.active.identityRevision == identityRevision &&
        state.active.leaseId == leaseId &&
        currentMonotonic < state.active.monotonicDeadline;
    if (!matches) {
        ReleaseSRWLockShared(&state.lock);
        owned = {};
        return false;
    }
    copyActive(owned);
    ReleaseSRWLockShared(&state.lock);
    return true;
}

bool HasActiveCoopGameSessionGrant(uint64_t currentMonotonic) noexcept {
    AcquireSRWLockShared(&state.lock);
    const bool active = state.active.valid && currentMonotonic < state.active.monotonicDeadline;
    ReleaseSRWLockShared(&state.lock);
    return active;
}

bool CopyActiveCoopGameSessionGrant(uint64_t currentMonotonic, CoopGameSessionGrantOwned& owned) noexcept {
    AcquireSRWLockShared(&state.lock);
    if (!state.active.valid || currentMonotonic >= state.active.monotonicDeadline) {
        ReleaseSRWLockShared(&state.lock);
        owned = {};
        return false;
    }
    copyActive(owned);
    ReleaseSRWLockShared(&state.lock);
    return true;
}

bool IsLocalGrantedSessionDocumentTuple(const char* scid, const char* templateName,
                                        const char* sessionName) noexcept {
    if (!scid || !templateName || !sessionName || !scid[0] || !templateName[0] || !sessionName[0])
        return false;
    AcquireSRWLockShared(&state.lock);
    bool matched = false;
    if (state.active.valid &&
        _stricmp(state.active.scid, scid) == 0 &&
        _stricmp(state.active.templateName, templateName) == 0 &&
        _stricmp(state.active.sessionName, sessionName) == 0) {
        matched = true;
    } else {
        for (const auto& slot : state.history) {
            if (!slot.used) continue;
            if (_stricmp(slot.scid, scid) == 0 &&
                _stricmp(slot.templateName, templateName) == 0 &&
                _stricmp(slot.sessionName, sessionName) == 0) {
                matched = true;
                break;
            }
        }
    }
    ReleaseSRWLockShared(&state.lock);
    return matched;
}

bool IsLocalGrantedGameSessionId(const GUID& gameId) noexcept {
    if (!validGuid(gameId)) return false;
    AcquireSRWLockShared(&state.lock);
    bool matched = false;
    if (state.active.valid && memcmp(&state.active.gameId, &gameId, sizeof(GUID)) == 0) {
        matched = true;
    } else {
        for (const auto& slot : state.history) {
            if (slot.used && memcmp(&slot.gameId, &gameId, sizeof(GUID)) == 0) {
                matched = true;
                break;
            }
        }
    }
    ReleaseSRWLockShared(&state.lock);
    return matched;
}

void PublishCoopGameTransportStats(const CoopGameSessionTransportStats& stats) noexcept {
    AcquireSRWLockExclusive(&state.lock);
    state.transportStats = stats;
    ReleaseSRWLockExclusive(&state.lock);
}
