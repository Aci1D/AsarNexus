#include "CoopLobbyGrant.h"
#include <atomic>
#include <cstring>
#include <limits>

namespace {
constexpr uint64_t kUnixEpochFileTimeMilliseconds = 11644473600000ULL;

struct Active {
    bool valid;
    uint64_t xuid, identityRevision, leaseId, monotonicDeadline;
    int32_t nonce;
    uint32_t revision;
    GUID lobbyGuid;
    uint32_t snapshotBytes;
    CoopLobbyGrantScope scope;
    unsigned char snapshot[CoopLobbyGrantMaxSnapshotBytes];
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

uint32_t nonzeroBytes(const void* value, size_t count) noexcept {
    const auto* bytes = static_cast<const unsigned char*>(value);
    uint32_t result{};
    for (size_t i = 0; i < count; ++i) result |= bytes[i];
    return result;
}

bool validGuid(const GUID& value) noexcept {
    return nonzeroBytes(&value, sizeof(value)) != 0;
}

bool isUploadFlag(uint32_t flags) noexcept {
    return flags == CoopLobbyGrantUploadFlag || flags == CoopLobbyGrantLocalStandbyFlag;
}

CoopLobbyGrantScope scopeFromFlags(uint32_t flags) noexcept {
    return flags == CoopLobbyGrantLocalStandbyFlag
        ? CoopLobbyGrantScope::LocalStandby
        : CoopLobbyGrantScope::RoomBound;
}

void clearActive() noexcept {
    state.active.valid = false;
    state.active.snapshotBytes = 0;
}

bool identityMatches(const CoopLobbyGrantCommand& command, uint64_t xuid,
                     uint64_t identityRevision, bool current) noexcept {
    return current && xuid && identityRevision &&
        command.xuid == xuid && command.identityRevision == identityRevision;
}

DWORD uploadError(const CoopLobbyGrantCommand& command, CoopLobbyGrantScope scope,
                  const unsigned char* incomingSnapshot, bool currentIdentity,
                  uint64_t now, uint64_t monotonicDeadline) noexcept {
    if (!currentIdentity) return ERROR_NOT_READY;
    if (now >= monotonicDeadline) return ERROR_TIMEOUT;
    // Lease IDs are process-session high-water marks. A committed upload or
    // revoke therefore makes every equal or older upload ambiguous and unsafe.
    if (command.leaseId <= state.highestLeaseId) return ERROR_REVISION_MISMATCH;
    // FT-CL-06: The active RoomBound grant already holds the revision and body
    // needed to validate renewals, including changed bytes at UINT32_MAX.
    const auto& active = state.active;
    if (scope == CoopLobbyGrantScope::RoomBound && active.valid && now < active.monotonicDeadline &&
        active.scope == scope && active.xuid == command.xuid && active.identityRevision == command.identityRevision &&
        memcmp(&active.lobbyGuid, &command.lobbyGuid, sizeof(GUID)) == 0) {
        if (command.revision < active.revision)
            return ERROR_REVISION_MISMATCH;
        if (command.revision == active.revision &&
            (command.snapshotBytes != active.snapshotBytes ||
             memcmp(incomingSnapshot, active.snapshot, command.snapshotBytes) != 0))
            return ERROR_REVISION_MISMATCH;
    }
    return ERROR_SUCCESS;
}

void writeUploadReply(ProbeFrame& frame, const CoopLobbyGrantCommand& command,
                      DWORD error) noexcept {
    CoopLobbyGrantUploadReply reply{};
    reply.size = sizeof(reply);
    reply.version = CoopLobbyGrantVersion;
    reply.error = error;
    reply.threadId = GetCurrentThreadId();
    reply.xuid = command.xuid;
    reply.identityRevision = command.identityRevision;
    reply.leaseId = command.leaseId;
    reply.nonce = command.nonce;
    reply.revision = command.revision;
    memcpy(frame.bytes, &reply, sizeof(reply));
    frame.returned = sizeof(reply);
}

void writeRevokeReply(ProbeFrame& frame, const CoopLobbyGrantCommand& command,
                      DWORD error) noexcept {
    CoopLobbyGrantRevokeReply reply{};
    reply.size = sizeof(reply);
    reply.version = CoopLobbyGrantVersion;
    reply.error = error;
    reply.threadId = GetCurrentThreadId();
    reply.xuid = command.xuid;
    reply.identityRevision = command.identityRevision;
    reply.leaseId = command.leaseId;
    reply.action = CoopLobbyGrantAction;
    reply.flags = CoopLobbyGrantRevokeFlag;
    memcpy(frame.bytes, &reply, sizeof(reply));
    frame.returned = sizeof(reply);
}

DWORD parseRequest(ProbeFrame& frame, CoopLobbyGrantCommand& command,
                   uint64_t& monotonicDeadline) noexcept {
    if (frame.requested < CoopLobbyGrantCommandSize) return ERROR_INVALID_PARAMETER;
    memcpy(&command, frame.bytes, sizeof(command));
    if (command.size != frame.requested || command.version != CoopLobbyGrantVersion ||
        command.action != CoopLobbyGrantAction || command.reserved || command.after)
        return ERROR_INVALID_PARAMETER;

    if (command.flags == CoopLobbyGrantQueryFlag) {
        if (frame.requested != CoopLobbyGrantCommandSize ||
            command.bodySize != CoopLobbyGrantHeaderSize || command.snapshotBytes || command.reserved2)
            return ERROR_INVALID_PARAMETER;
        return ERROR_SUCCESS;
    }

    if (!command.xuid || !command.identityRevision || !command.leaseId)
        return ERROR_INVALID_PARAMETER;

    if (isUploadFlag(command.flags)) {
        if (!command.snapshotBytes || command.snapshotBytes > CoopLobbyGrantMaxSnapshotBytes ||
            command.reserved2 || !validGuid(command.lobbyGuid) ||
            command.bodySize != CoopLobbyGrantHeaderSize + command.snapshotBytes ||
            frame.requested != CoopLobbyGrantCommandSize + command.snapshotBytes)
            return ERROR_INVALID_PARAMETER;
        const auto nowWall = wallMilliseconds();
        const auto expires = command.expiresUnixMilliseconds;
        if (expires <= 0 || static_cast<uint64_t>(expires) <= nowWall ||
            static_cast<uint64_t>(expires) - nowWall > CoopLobbyGrantMaxLifetimeMilliseconds)
            return ERROR_INVALID_PARAMETER;
        const auto now = monotonicMilliseconds();
        const auto remaining = static_cast<uint64_t>(expires) - nowWall;
        monotonicDeadline = remaining > std::numeric_limits<uint64_t>::max() - now ?
            std::numeric_limits<uint64_t>::max() : now + remaining;
        return ERROR_SUCCESS;
    }

    if (command.flags != CoopLobbyGrantRevokeFlag ||
        command.bodySize != CoopLobbyGrantHeaderSize ||
        frame.requested != CoopLobbyGrantCommandSize || command.nonce ||
        command.revision || validGuid(command.lobbyGuid) || command.snapshotBytes ||
        command.reserved2 || command.expiresUnixMilliseconds)
        return ERROR_INVALID_PARAMETER;
    monotonicDeadline = monotonicMilliseconds();
    return ERROR_SUCCESS;
}
} // namespace

void ServiceCoopLobbyGrant(uint64_t xuid, uint64_t identityRevision, bool current) noexcept {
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

DWORD CoopLobbyGrantRequest(ProbeFrame& frame) noexcept {
    CoopLobbyGrantCommand command{};
    uint64_t monotonicDeadline{};
    if (const auto error = parseRequest(frame, command, monotonicDeadline))
        return error;

    if (command.flags == CoopLobbyGrantQueryFlag) {
        CoopLobbyGrantQueryReply reply{};
        frame.offset = 0;
        reply.size = sizeof(reply);
        reply.version = CoopLobbyGrantVersion;
        reply.threadId = GetCurrentThreadId();
        AcquireSRWLockShared(&state.lock);
        reply.highestLeaseId = state.highestLeaseId;
        if (state.active.valid && monotonicMilliseconds() < state.active.monotonicDeadline) {
            reply.activeLeaseId = state.active.leaseId;
            reply.activeXuid = state.active.xuid;
            reply.activeIdentityRevision = state.active.identityRevision;
            reply.activeNonce = state.active.nonce;
            reply.activeRevision = state.active.revision;
            reply.activeLobbyGuid = state.active.lobbyGuid;
            frame.offset = state.active.scope == CoopLobbyGrantScope::LocalStandby ? CoopLobbyGrantLocalStandbyFlag : 0u;
        }
        ReleaseSRWLockShared(&state.lock);
        memcpy(frame.bytes, &reply, sizeof(reply));
        frame.returned = sizeof(reply);
        return ERROR_SUCCESS;
    }

    AcquireSRWLockExclusive(&state.lock);
    const auto now = monotonicMilliseconds();
    const bool currentIdentity = identityMatches(command, state.identity.xuid,
        state.identity.identityRevision, state.identity.current);
    DWORD error{};
    if (isUploadFlag(command.flags)) {
        const auto scope = scopeFromFlags(command.flags);
        const auto* incomingSnapshot = frame.bytes + CoopLobbyGrantCommandSize;
        error = uploadError(command, scope, incomingSnapshot, currentIdentity, now, monotonicDeadline);
        if (error == ERROR_SUCCESS) {
            state.highestLeaseId = command.leaseId;
            state.active.valid = true;
            state.active.xuid = command.xuid;
            state.active.identityRevision = command.identityRevision;
            state.active.leaseId = command.leaseId;
            state.active.monotonicDeadline = monotonicDeadline;
            state.active.nonce = command.nonce;
            state.active.revision = command.revision;
            state.active.lobbyGuid = command.lobbyGuid;
            state.active.snapshotBytes = command.snapshotBytes;
            state.active.scope = scope;
            memcpy(state.active.snapshot, incomingSnapshot, command.snapshotBytes);

        }
        writeUploadReply(frame, command, error);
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
        writeRevokeReply(frame, command, error);
    }
    ReleaseSRWLockExclusive(&state.lock);
    return error;
}

namespace {
void copyActive(CoopLobbyGrantOwned& owned) noexcept {
    owned = {};
    owned.xuid = state.active.xuid;
    owned.identityRevision = state.active.identityRevision;
    owned.leaseId = state.active.leaseId;
    owned.monotonicDeadline = state.active.monotonicDeadline;
    owned.nonce = state.active.nonce;
    owned.revision = state.active.revision;
    owned.lobbyGuid = state.active.lobbyGuid;
    owned.snapshotBytes = state.active.snapshotBytes;
    owned.scope = state.active.scope;
    memcpy(owned.snapshot, state.active.snapshot, owned.snapshotBytes);
}
}

bool CopyCoopLobbyIdentity(uint64_t& xuid, uint64_t& identityRevision) noexcept {
    AcquireSRWLockShared(&state.lock);
    const auto identity = state.identity;
    ReleaseSRWLockShared(&state.lock);
    xuid = identity.current ? identity.xuid : 0;
    identityRevision = identity.current ? identity.identityRevision : 0;
    return xuid && identityRevision;
}

bool CopyCoopLobbyGrant(uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                        uint64_t currentMonotonic, CoopLobbyGrantOwned& owned) noexcept {
    AcquireSRWLockShared(&state.lock);
    const auto matches = state.active.valid && xuid && identityRevision && leaseId &&
        state.active.xuid == xuid && state.active.identityRevision == identityRevision &&
        state.active.leaseId == leaseId;
    if (!matches || currentMonotonic >= state.active.monotonicDeadline) {
        ReleaseSRWLockShared(&state.lock);
        owned = {};
        return false;
    }
    copyActive(owned);
    ReleaseSRWLockShared(&state.lock);
    return true;
}

bool HasActiveCoopLobbyGrant(uint64_t currentMonotonic) noexcept {
    AcquireSRWLockShared(&state.lock);
    const bool active = state.active.valid && currentMonotonic < state.active.monotonicDeadline;
    ReleaseSRWLockShared(&state.lock);
    return active;
}

void RetireLocalStandbyCoopLobbyGrant() noexcept {
    AcquireSRWLockExclusive(&state.lock);
    if (state.active.valid && state.active.scope == CoopLobbyGrantScope::LocalStandby)
        clearActive();
    ReleaseSRWLockExclusive(&state.lock);
}

bool HasActiveRoomCoopLobbyGrant(uint64_t currentMonotonic) noexcept {
    AcquireSRWLockShared(&state.lock);
    const bool active = state.active.valid &&
        currentMonotonic < state.active.monotonicDeadline &&
        state.active.scope == CoopLobbyGrantScope::RoomBound;
    ReleaseSRWLockShared(&state.lock);
    return active;
}

bool CopyActiveCoopLobbyGrant(uint64_t currentMonotonic, CoopLobbyGrantOwned& owned) noexcept {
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
