#pragma once
#include "AbiContracts.h"

namespace asar {
inline CrashSnapshot* reserveSnapshot(Shared* data, bool exit) noexcept {
    const auto begin = exit ? ExceptionSnapshots : 0u;
    const auto end = exit ? SnapshotCapacity : ExceptionSnapshots;
    const LONG expectedStates[2]{0L, 3L};
    for (const LONG expected : expectedStates) {
        for (auto i = begin; i < end; ++i) {
            auto& slot = data->snapshots[i];
            if (InterlockedCompareExchange(&slot.state, -1, expected) != expected) continue;
            slot.sequence = InterlockedIncrement(&data->snapshotSequence);
            slot.thread = GetCurrentThreadId();
            FILETIME time{}; GetSystemTimeAsFileTime(&time);
            slot.utc = (static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
            return &slot;
        }
    }
    InterlockedIncrement(&data->snapshotsDropped); return nullptr;
}
inline void publishSnapshot(CrashSnapshot* slot) noexcept { InterlockedExchange(&slot->state, 1); }
inline bool claimSnapshot(CrashSnapshot* slot) noexcept { return InterlockedCompareExchange(&slot->state, 2, 1) == 1; }
inline void acknowledgeSnapshot(CrashSnapshot* slot) noexcept { InterlockedExchange(&slot->state, 3); }
inline bool emit(Shared* data, DWORD id, DWORD code = 0) {
    if (InterlockedCompareExchange(&data->lock, 1, 0) != 0) { InterlockedIncrement(&data->dropped); return false; }
    const LONG write = data->written, read = InterlockedCompareExchange(&data->consumed, 0, 0);
    if (static_cast<uint32_t>(write - read) >= Capacity) {
        InterlockedIncrement(&data->dropped); InterlockedExchange(&data->lock, 0); return false;
    }
    LARGE_INTEGER tick; QueryPerformanceCounter(&tick);
    data->events[static_cast<uint32_t>(write) % Capacity] = { static_cast<uint32_t>(write) + 1ull,
        static_cast<uint64_t>(tick.QuadPart), GetCurrentProcessId(), GetCurrentThreadId(), id, code };
    InterlockedExchange(&data->written, write + 1); InterlockedExchange(&data->lock, 0); return true;
}
}
