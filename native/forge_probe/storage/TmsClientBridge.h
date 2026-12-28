#pragma once
#include "NativePatchSet.h"
#include "ProbeProtocol.h"
#include <windows.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <span>

namespace asar::storage {

// Lock-free 2-stage main-thread coordinator for local-only co-op TMS refresh:
//   Stage 1: invoke Forge RefreshTmsMetadata(profile, 1) (0x1C58920) on main thread,
//            record refreshTickMs, and arm awaitingRemount when requested.
//   Stage 2: once kRemountDelayMs (35ms, >35x ConcRT 0x1C5CB80 parse budget) has elapsed,
//            if Forge is currently on theater_lobby, invoke goto_campaign_solo(6) (0x1DDDD50).
// Background threads only call Request(); Forge's main UI thread drains via Tick().
struct TmsMainThreadRefreshState {
    static constexpr uint32_t kRefreshBit = 1u;
    static constexpr uint32_t kRemountBit = 2u;
    static constexpr uint64_t kRemountDelayMs = 35ull;

    enum class TickOutcome : uint8_t {
        Idle = 0,
        RefreshDeferred = 1,
        Refreshed = 2,
        RemountWaiting = 3,
        RemountChecked = 4,
        Remounted = 5,
    };

    std::atomic<uint32_t> pendingMask{0};
    std::atomic<bool> awaitingRemount{false};
    std::atomic<uint64_t> refreshTickMs{0};
    std::atomic<uint32_t> refreshCount{0};
    std::atomic<uint32_t> remountCount{0};

    void Request(bool remountIfOnTheater) noexcept {
        const uint32_t bits = kRefreshBit | (remountIfOnTheater ? kRemountBit : 0u);
        pendingMask.fetch_or(bits, std::memory_order_acq_rel);
    }

    void ClearAll() noexcept {
        pendingMask.store(0u, std::memory_order_release);
        awaitingRemount.store(false, std::memory_order_release);
    }

    bool IsRefreshPending() const noexcept {
        return (pendingMask.load(std::memory_order_acquire) & kRefreshBit) != 0u;
    }

    bool IsRemountPending() const noexcept {
        return (pendingMask.load(std::memory_order_acquire) & kRemountBit) != 0u;
    }

    bool IsAwaitingRemount() const noexcept {
        return awaitingRemount.load(std::memory_order_acquire);
    }

    bool HasPendingWork() const noexcept {
        return pendingMask.load(std::memory_order_acquire) != 0u ||
            awaitingRemount.load(std::memory_order_acquire);
    }

    uint32_t RefreshCount() const noexcept {
        return refreshCount.load(std::memory_order_acquire);
    }

    uint32_t RemountCount() const noexcept {
        return remountCount.load(std::memory_order_acquire);
    }

    template <typename RefreshFn, typename RemountFn>
    TickOutcome Tick(uint64_t nowMs, RefreshFn&& refreshFn, RemountFn&& remountFn) noexcept {
        const uint32_t mask = pendingMask.exchange(0u, std::memory_order_acq_rel);
        if ((mask & kRefreshBit) != 0u) {
            if (!refreshFn()) {
                pendingMask.fetch_or(mask, std::memory_order_acq_rel);
                return TickOutcome::RefreshDeferred;
            }
            refreshCount.fetch_add(1, std::memory_order_acq_rel);
            refreshTickMs.store(nowMs, std::memory_order_release);
            if ((mask & kRemountBit) != 0u) {
                awaitingRemount.store(true, std::memory_order_release);
            }
            return TickOutcome::Refreshed;
        }
        if (!awaitingRemount.load(std::memory_order_acquire)) {
            return TickOutcome::Idle;
        }
        const uint64_t startMs = refreshTickMs.load(std::memory_order_acquire);
        if (nowMs < startMs || (nowMs - startMs) < kRemountDelayMs) {
            return TickOutcome::RemountWaiting;
        }
        awaitingRemount.store(false, std::memory_order_release);
        if (remountFn()) {
            remountCount.fetch_add(1, std::memory_order_acq_rel);
            return TickOutcome::Remounted;
        }
        return TickOutcome::RemountChecked;
    }
};

inline constexpr uint32_t kTmsAckDirtySlots = 1u << 1;
inline constexpr uint32_t kTmsAckSlotShift = 8;
inline constexpr uint32_t kTmsDirtySlotMask = 0x1Fu;

// The hook's config lock also protects these save/observe/ack fields.
struct TmsDirtySlots {
    uint32_t mask{};
    uint32_t saveCalls{};
    uint32_t slotLastDirtySaveCall[5]{};

    void MarkSaved(unsigned slot) noexcept {
        slotLastDirtySaveCall[slot] = ++saveCalls;
        mask |= 1u << slot;
    }

    void Acknowledge(uint32_t slots, uint32_t through) noexcept {
        for (unsigned slot = 0; slot < 5; ++slot) {
            const auto bit = 1u << slot;
            if ((mask & slots & bit) && slotLastDirtySaveCall[slot] <= through) mask &= ~bit;
        }
    }
};

struct TmsClientDispatchOps {
    DWORD (*configure)(
        TmsClientMode mode,
        uint64_t expectedXuid,
        std::span<const wchar_t> localRoot,
        bool triggerRecheck,
        bool clearDirtyFlags,
        void* ctx) noexcept {};
    DWORD (*forceRecheck)(bool remountIfOnTheater, void* ctx) noexcept {};
    void (*fillReply)(TmsClientEventReply& reply, uint32_t ackSlots, uint32_t through, void* ctx) noexcept {};
    void* context{};
};

inline DWORD ValidateTmsConfigureArgs(
    TmsClientMode mode,
    uint64_t expectedXuid,
    std::span<const wchar_t> localRoot,
    size_t* outRootLen = nullptr) noexcept {
    if (mode != TmsClientMode::LocalOnly || expectedXuid == 0 || localRoot.empty()) {
        return ERROR_INVALID_PARAMETER;
    }
    const size_t len = wcsnlen(localRoot.data(), localRoot.size());
    if (len == 0 || len >= 260) {
        return ERROR_INVALID_PARAMETER;
    }
    if (outRootLen) *outRootLen = len;
    return ERROR_SUCCESS;
}

inline DWORD DispatchTmsClientCommandWithOps(
    std::span<const unsigned char> input,
    std::span<unsigned char> output,
    uint32_t* writtenBytes,
    const TmsClientDispatchOps& ops) noexcept {
    if (writtenBytes) *writtenBytes = 0;
    if (input.size() < sizeof(TmsClientCommand)) {
        return ERROR_INVALID_PARAMETER;
    }
    TmsClientCommand cmd{};
    memcpy(&cmd, input.data(), sizeof(cmd));
    if (cmd.magic != TmsClientMagic || cmd.version != TmsClientVersion) {
        return ERROR_INVALID_DATA;
    }
    if (!asar::abi::IsTmsClientAction(cmd.action)) {
        return ERROR_INVALID_FUNCTION;
    }
    if (output.size() < sizeof(TmsClientEventReply)) {
        return ERROR_INVALID_PARAMETER;
    }

    TmsClientEventReply evReply{};
    if (cmd.action == static_cast<uint16_t>(TmsClientAction::ObserveEvents)) {
        const auto ackSlots = (cmd.flags >> kTmsAckSlotShift) & kTmsDirtySlotMask;
        const auto validAckFlags = kTmsAckDirtySlots | (ackSlots << kTmsAckSlotShift);
        if (cmd.flags == 0 ? cmd.waitTimeoutMs != 0 : !ackSlots || cmd.flags != validAckFlags)
            return ERROR_INVALID_PARAMETER;
        if (ops.fillReply) ops.fillReply(evReply, ackSlots, cmd.waitTimeoutMs, ops.context);
        evReply.error = ERROR_SUCCESS;
        memcpy(output.data(), &evReply, sizeof(evReply));
        if (writtenBytes) *writtenBytes = static_cast<uint32_t>(sizeof(evReply));
        return ERROR_SUCCESS;
    }

    if (cmd.action == static_cast<uint16_t>(TmsClientAction::ConfigureBridge)) {
        if (input.size() < sizeof(TmsClientConfigureCommand)) {
            return ERROR_INVALID_PARAMETER;
        }
        TmsClientConfigureCommand cfg{};
        memcpy(&cfg, input.data(), sizeof(cfg));
        const auto mode = static_cast<TmsClientMode>(cfg.mode);
        const std::span<const wchar_t> rootSpan(cfg.localRoot, 260);
        DWORD err = ValidateTmsConfigureArgs(mode, cfg.expectedXuid, rootSpan);
        if (err == ERROR_SUCCESS) {
            err = ops.configure
                ? ops.configure(mode, cfg.expectedXuid, rootSpan, (cfg.flags & 1u) != 0, (cfg.flags & 2u) != 0, ops.context)
                : ERROR_NOT_SUPPORTED;
        }
        if (ops.fillReply) ops.fillReply(evReply, 0, 0, ops.context);
        evReply.error = err;
        memcpy(output.data(), &evReply, sizeof(evReply));
        if (writtenBytes) *writtenBytes = static_cast<uint32_t>(sizeof(evReply));
        return err;
    }

    if (cmd.action == static_cast<uint16_t>(TmsClientAction::ForceRecheck)) {
        const DWORD err = ops.forceRecheck
            ? ops.forceRecheck((cmd.flags & 1u) != 0, ops.context)
            : ERROR_NOT_SUPPORTED;
        if (ops.fillReply) ops.fillReply(evReply, 0, 0, ops.context);
        evReply.error = err;
        memcpy(output.data(), &evReply, sizeof(evReply));
        if (writtenBytes) *writtenBytes = static_cast<uint32_t>(sizeof(evReply));
        return err;
    }

    return ERROR_INVALID_FUNCTION;
}

DWORD DispatchTmsClientCommand(
    std::span<const unsigned char> input,
    std::span<unsigned char> output,
    uint32_t* writtenBytes) noexcept;

DWORD TmsClientBridgeRequest(ProbeFrame& request) noexcept;
DWORD PrepareTmsClientBridge(unsigned char* image, NativePatchSet& patches) noexcept;
void CommitTmsClientBridge(unsigned char* image) noexcept;
void RollbackTmsClientBridge() noexcept;
TmsClientMode ObservedTmsClientMode() noexcept;
void ServiceTmsClientMainThread() noexcept;
}
