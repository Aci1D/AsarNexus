#pragma once

#include "AbiContracts.h"
#include <cstring>

// The pipe thread publishes work. The update thread claims a copy and never
// holds the queue lock while calling Forge or an engine-owned destructor.
class CoopLanJoinQueue {
    enum class Pending { Idle, Staged, Processing };
    SRWLOCK lock_ = SRWLOCK_INIT;
    Pending pending_{};
    CoopLanJoinCommand command_{};
    CoopLanJoinObservation observation_{};

    static bool nonzero(const void* value, size_t size) noexcept {
        const auto bytes = static_cast<const unsigned char*>(value);
        for (size_t i = 0; i < size; ++i) if (bytes[i]) return true;
        return false;
    }

    static void reply(ProbeFrame& frame, CoopLanJoinObservation observation) noexcept {
        observation.size = sizeof(observation);
        observation.version = CoopLanJoinVersion;
        memcpy(frame.bytes, &observation, sizeof(observation));
        frame.returned = sizeof(observation);
    }

public:
    DWORD request(ProbeFrame& frame) noexcept {
        if (frame.requested != sizeof(CoopLanJoinCommand)) return ERROR_INVALID_PARAMETER;
        CoopLanJoinCommand command{};
        memcpy(&command, frame.bytes, sizeof(command));
        if (command.size != sizeof(command) || command.version != CoopLanJoinVersion ||
            command.action != CoopLanJoinAction) return ERROR_INVALID_PARAMETER;
        const bool hasParty = nonzero(&command.lobbyGuid, sizeof(GUID));
        const bool hasHandle = nonzero(command.handle, sizeof(command.handle));
        if (command.flags == CoopLanJoinFlagObserve) {
            if (command.xuid || command.identityRevision || command.leaseId || hasParty || hasHandle ||
                nonzero(command.address, sizeof(command.address))) return ERROR_INVALID_PARAMETER;
            reply(frame, snapshot());
            return ERROR_SUCCESS;
        }
        if (command.flags != CoopLanJoinFlagJoin || !command.xuid || !command.identityRevision ||
            !command.leaseId || !hasParty || !hasHandle) return ERROR_INVALID_PARAMETER;

        AcquireSRWLockExclusive(&lock_);
        if (pending_ != Pending::Idle) {
            ReleaseSRWLockExclusive(&lock_);
            return ERROR_BUSY;
        }
        command_ = command;
        CoopLanJoinObservation next{};
        next.attempts = observation_.attempts + 1;
        next.error = ERROR_IO_PENDING;
        next.xuid = command.xuid;
        next.identityRevision = command.identityRevision;
        next.leaseId = command.leaseId;
        next.lobbyGuid = command.lobbyGuid;
        next.stagedTick = GetTickCount64();
        observation_ = next;
        pending_ = Pending::Staged;
        ReleaseSRWLockExclusive(&lock_);
        reply(frame, next);
        return ERROR_IO_PENDING;
    }

    bool claim(CoopLanJoinCommand& command, CoopLanJoinObservation& observation) noexcept {
        AcquireSRWLockExclusive(&lock_);
        const bool staged = pending_ == Pending::Staged;
        if (staged) {
            pending_ = Pending::Processing;
            command = command_;
            observation = observation_;
        }
        ReleaseSRWLockExclusive(&lock_);
        return staged;
    }

    void complete(const CoopLanJoinObservation& observation) noexcept {
        AcquireSRWLockExclusive(&lock_);
        observation_ = observation;
        pending_ = Pending::Idle;
        ReleaseSRWLockExclusive(&lock_);
    }

    CoopLanJoinObservation snapshot() noexcept {
        AcquireSRWLockShared(&lock_);
        const auto copy = observation_;
        ReleaseSRWLockShared(&lock_);
        return copy;
    }

    void updateSample(const CoopLanJoinObservation& observation) noexcept {
        AcquireSRWLockExclusive(&lock_);
        if (pending_ == Pending::Idle && observation_.attempts == observation.attempts)
            observation_ = observation;
        ReleaseSRWLockExclusive(&lock_);
    }
};
