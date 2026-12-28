#pragma once

#include "AbiContracts.h"
#include <array>

// CoopBridge serializes these operations under its publication lock.
class CoopBridgeQueue {
    std::array<CoopBridgeCommand, 16> commands_{};
    CoopBridgeCommand pendingRelease_{};
    std::array<CoopBridgeEvent, 64> events_{};
    size_t head_{}, count_{};
    uint64_t generation_{}, sequence_{};

    CoopBridgeCommand& at(size_t index) noexcept { return commands_[(head_ + index) % commands_.size()]; }

public:
    DWORD submit(const CoopBridgeCommand& command) noexcept {
        if (command.action == 4) {
            for (size_t i = 0; i < count_; ++i) {
                const auto& queued = at(i);
                if (queued.action != 2 || queued.instanceGeneration != command.instanceGeneration ||
                    queued.generation != command.generation || queued.activationNonce != command.activationNonce) continue;
                for (size_t j = i + 1; j < count_; ++j) at(j - 1) = at(j);
                --count_;
                return ERROR_SUCCESS;
            }
            return ERROR_NOT_FOUND;
        }
        if (count_ == commands_.size()) return ERROR_BUSY;
        if (command.action == 2 && command.generation <= generation_) return ERROR_REVISION_MISMATCH;
        at(count_++) = command;
        if (command.action == 2) generation_ = command.generation;
        return ERROR_SUCCESS;
    }

    bool take(CoopBridgeCommand& command) noexcept {
        if (pendingRelease_.action) {
            command = pendingRelease_;
            pendingRelease_ = {};
            return true;
        }
        if (!count_) return false;
        command = at(0);
        head_ = (head_ + 1) % commands_.size();
        --count_;
        return true;
    }

    void complete(const CoopBridgeCommand& command, CoopBridgeEvent event) noexcept {
        // A missing CoreLobby or temporary route gate keeps cleanup in flight.
        if (command.action == 3 && (event.error == ERROR_NOT_READY || event.error == ERROR_RETRY)) {
            pendingRelease_ = command;
            return;
        }
        event.sequence = ++sequence_;
        event.instanceGeneration = command.instanceGeneration;
        event.generation = command.generation;
        event.activationNonce = command.activationNonce;
        event.action = command.action;
        event.threadId = GetCurrentThreadId();
        events_[(sequence_ - 1) % events_.size()] = event;
    }

    DWORD observe(uint64_t after, CoopBridgeObservation& observation) const noexcept {
        observation.sequence = sequence_;
        observation.commandGeneration = generation_;
        observation.eventCount = 0;
        if (after > sequence_) return ERROR_INVALID_PARAMETER;
        const auto first = sequence_ >= events_.size() ? sequence_ - events_.size() + 1 : 1;
        const bool missed = after < first - 1;
        for (auto current = missed ? first : after + 1;
             current <= sequence_ && observation.eventCount < std::size(observation.events); ++current) {
            observation.events[observation.eventCount++] = events_[(current - 1) % events_.size()];
        }
        return missed ? ERROR_MORE_DATA : ERROR_SUCCESS;
    }
};
