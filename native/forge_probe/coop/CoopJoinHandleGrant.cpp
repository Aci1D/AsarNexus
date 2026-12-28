#include "CoopJoinHandleGrant.h"
#include "CoopLobbyGrant.h"
#include <atomic>
#include <cstring>
#include <limits>
#include <memory>
#include <new>

namespace {
constexpr uint64_t kUnixEpochFileTimeMilliseconds = 11644473600000ULL;

SRWLOCK handleLock = SRWLOCK_INIT;
CoopJoinHandleGrantOwned handleGrant{};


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

bool nonzero(const void* value, size_t count) noexcept {
    const auto* bytes = static_cast<const unsigned char*>(value);
    unsigned char result{};
    for (size_t i = 0; i < count; ++i) result |= bytes[i];
    return result != 0;
}

bool sameGuid(const GUID& a, const GUID& b) noexcept {
    return memcmp(&a, &b, sizeof(GUID)) == 0;
}

bool isZeroGuid(const GUID& value) noexcept {
    return !nonzero(&value, sizeof(GUID));
}

// The lobby grant is the identity and Party authority. A rotated lease inside
// the same Party keeps the handle valid; a newer Party or identity does not.
bool lobbyGrantCovers(uint64_t xuid, uint64_t identityRevision, uint64_t leaseId,
                      const GUID& lobbyGuid, uint64_t now) noexcept {
    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(new (std::nothrow) CoopLobbyGrantOwned{});
    return grant && CopyActiveCoopLobbyGrant(now, *grant) &&
        grant->xuid == xuid && grant->identityRevision == identityRevision &&
        grant->leaseId >= leaseId && sameGuid(grant->lobbyGuid, lobbyGuid);
}

void fillReply(ProbeFrame& frame, DWORD error, uint32_t flags) noexcept {
    CoopJoinHandleGrantReply reply{};
    reply.size = sizeof(reply);
    reply.version = CoopJoinHandleGrantVersion;
    reply.error = error;
    reply.threadId = GetCurrentThreadId();
    reply.flags = flags;
    AcquireSRWLockShared(&handleLock);
    reply.xuid = handleGrant.xuid;
    reply.identityRevision = handleGrant.identityRevision;
    reply.leaseId = handleGrant.leaseId;
    reply.lobbyGuid = handleGrant.lobbyGuid;
    memcpy(reply.handle, handleGrant.handle, sizeof(reply.handle));
    reply.state = handleGrant.state;
    reply.answerStatus = handleGrant.answerStatus;
    reply.answers = handleGrant.answers;
    reply.issuedTick = handleGrant.issuedTick;
    reply.monotonicDeadline = handleGrant.monotonicDeadline;
    reply.answeredTick = handleGrant.answeredTick;
    reply.targetLobbyGuid = handleGrant.targetLobbyGuid;
    ReleaseSRWLockShared(&handleLock);
    memcpy(frame.bytes, &reply, sizeof(reply));
    frame.returned = sizeof(reply);
}

bool matchesIssued(const unsigned char (&handle)[16], uint64_t now) noexcept {
    return handleGrant.state == CoopJoinHandleIssued && now < handleGrant.monotonicDeadline &&
        memcmp(handleGrant.handle, handle, sizeof(handle)) == 0;
}
} // namespace

DWORD CoopJoinHandleGrantRequest(ProbeFrame& frame) noexcept {
    if (frame.requested != sizeof(CoopJoinHandleGrantCommand)) return ERROR_INVALID_PARAMETER;
    CoopJoinHandleGrantCommand command{};
    memcpy(&command, frame.bytes, sizeof(command));
    if (command.size != sizeof(command) || command.version != CoopJoinHandleGrantVersion ||
        command.action != CoopJoinHandleGrantAction || command.reserved)
        return ERROR_INVALID_PARAMETER;

    if (command.flags == CoopJoinHandleGrantReadFlag) {
        if (command.xuid || command.identityRevision || command.leaseId ||
            nonzero(&command.lobbyGuid, sizeof(GUID)) || nonzero(command.handle, sizeof(command.handle)) ||
            command.expiresUnixMilliseconds)
            return ERROR_INVALID_PARAMETER;
        if (!isZeroGuid(command.targetLobbyGuid)) {
            fillReply(frame, ERROR_INVALID_PARAMETER, command.flags);
            return ERROR_INVALID_PARAMETER;
        }
        fillReply(frame, ERROR_SUCCESS, command.flags);
        return ERROR_SUCCESS;
    }

    if (!command.xuid || !command.identityRevision || !command.leaseId ||
        !nonzero(&command.lobbyGuid, sizeof(GUID)) || !nonzero(command.handle, sizeof(command.handle)))
        return ERROR_INVALID_PARAMETER;

    if (command.flags == CoopJoinHandleGrantRevokeFlag) {
        if (command.expiresUnixMilliseconds) return ERROR_INVALID_PARAMETER;
        if (!isZeroGuid(command.targetLobbyGuid)) {
            fillReply(frame, ERROR_INVALID_PARAMETER, command.flags);
            return ERROR_INVALID_PARAMETER;
        }
        AcquireSRWLockExclusive(&handleLock);
        const bool owned = handleGrant.state != CoopJoinHandleNone &&
            handleGrant.xuid == command.xuid && handleGrant.identityRevision == command.identityRevision &&
            sameGuid(handleGrant.lobbyGuid, command.lobbyGuid) &&
            memcmp(handleGrant.handle, command.handle, sizeof(command.handle)) == 0;
        // An answered handle keeps its record; only an unanswered one is revoked.
        if (owned && handleGrant.state == CoopJoinHandleIssued) handleGrant.state = CoopJoinHandleRevoked;
        ReleaseSRWLockExclusive(&handleLock);
        fillReply(frame, owned ? ERROR_SUCCESS : ERROR_NOT_FOUND, command.flags);
        return owned ? ERROR_SUCCESS : ERROR_NOT_FOUND;
    }

    if (command.flags != CoopJoinHandleGrantIssueFlag) return ERROR_INVALID_PARAMETER;
    if (isZeroGuid(command.targetLobbyGuid) || sameGuid(command.targetLobbyGuid, command.lobbyGuid)) {
        fillReply(frame, ERROR_INVALID_PARAMETER, command.flags);
        return ERROR_INVALID_PARAMETER;
    }
    const auto nowWall = wallMilliseconds();
    const auto expires = command.expiresUnixMilliseconds;
    if (expires <= 0 || static_cast<uint64_t>(expires) <= nowWall ||
        static_cast<uint64_t>(expires) - nowWall > CoopJoinHandleGrantMaxLifetimeMilliseconds)
        return ERROR_INVALID_PARAMETER;
    const auto now = monotonicMilliseconds();
    if (!lobbyGrantCovers(command.xuid, command.identityRevision, command.leaseId,
            command.lobbyGuid, now))
        return ERROR_NOT_READY;
    const auto remaining = static_cast<uint64_t>(expires) - nowWall;
    AcquireSRWLockExclusive(&handleLock);
    handleGrant = {};
    handleGrant.xuid = command.xuid;
    handleGrant.identityRevision = command.identityRevision;
    handleGrant.leaseId = command.leaseId;
    handleGrant.monotonicDeadline = remaining > std::numeric_limits<uint64_t>::max() - now ?
        std::numeric_limits<uint64_t>::max() : now + remaining;
    handleGrant.lobbyGuid = command.lobbyGuid;
    handleGrant.targetLobbyGuid = command.targetLobbyGuid;
    memcpy(handleGrant.handle, command.handle, sizeof(handleGrant.handle));
    handleGrant.state = CoopJoinHandleIssued;
    handleGrant.issuedTick = now;
    ReleaseSRWLockExclusive(&handleLock);
    fillReply(frame, ERROR_SUCCESS, command.flags);
    return ERROR_SUCCESS;
}

bool PeekCoopJoinHandleGrant(const unsigned char (&handle)[16], uint64_t currentMonotonic,
                             CoopJoinHandleGrantOwned& owned) noexcept {
    AcquireSRWLockShared(&handleLock);
    const bool issued = matchesIssued(handle, currentMonotonic);
    owned = issued ? handleGrant : CoopJoinHandleGrantOwned{};
    ReleaseSRWLockShared(&handleLock);
    return issued;
}

bool ConsumeCoopJoinHandleGrant(const unsigned char (&handle)[16], uint64_t xuid,
                                uint64_t identityRevision, const GUID& lobbyGuid,
                                uint64_t currentMonotonic, CoopJoinHandleGrantOwned& owned) noexcept {
    AcquireSRWLockExclusive(&handleLock);
    const bool matches = matchesIssued(handle, currentMonotonic) && xuid &&
        handleGrant.xuid == xuid && handleGrant.identityRevision == identityRevision &&
        sameGuid(handleGrant.lobbyGuid, lobbyGuid);
    if (matches) {
        handleGrant.state = CoopJoinHandleAnswered;
        handleGrant.answeredTick = currentMonotonic;
        ++handleGrant.answers;
    }
    owned = matches ? handleGrant : CoopJoinHandleGrantOwned{};
    ReleaseSRWLockExclusive(&handleLock);
    return matches;
}

void NoteCoopJoinHandleAnswer(const unsigned char (&handle)[16], uint32_t status) noexcept {
    AcquireSRWLockExclusive(&handleLock);
    if (handleGrant.state == CoopJoinHandleAnswered &&
        memcmp(handleGrant.handle, handle, sizeof(handle)) == 0)
        handleGrant.answerStatus = status;
    ReleaseSRWLockExclusive(&handleLock);
}

bool CopyCoopJoinHandleGrant(CoopJoinHandleGrantOwned& owned) noexcept {
    AcquireSRWLockShared(&handleLock);
    owned = handleGrant;
    ReleaseSRWLockShared(&handleLock);
    return owned.state != CoopJoinHandleNone;
}
