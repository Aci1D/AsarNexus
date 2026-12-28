#pragma once
#include <windows.h>
#include <array>
#include <atomic>
#include <cstdint>

namespace asar {
// The callback argument is a scalar CL flag in the version-bound Forge ABI.
// Enqueueing owns no engine object and does not start a publication barrier.
class BankPostDispatch {
    SRWLOCK queueLock = SRWLOCK_INIT;
    SRWLOCK flushLock = SRWLOCK_INIT;
    std::array<uint64_t, 16> arguments{};
    uint32_t count{};
    static inline thread_local bool flushing{};
public:
    using Callback = uint64_t(__fastcall*)(uint64_t);
    struct Operations {
        bool (*owns)(); void (*acquire)(); void (*release)();
        volatile unsigned char* (*view)(); void (*begin)(); void (*end)(); Callback post;
    };
    std::atomic<uint32_t> deferred{}, flushed{}, fallback{};
    bool enqueue(uint64_t argument) noexcept {
        AcquireSRWLockExclusive(&queueLock);
        const bool room = count < arguments.size();
        if (room) { arguments[count++] = argument; ++deferred; }
        else ++fallback;
        ReleaseSRWLockExclusive(&queueLock); return room;
    }
    uint32_t queued() noexcept {
        AcquireSRWLockShared(&queueLock); const auto n = count;
        ReleaseSRWLockShared(&queueLock); return n;
    }
    void flush(const Operations& op, bool unowned = false) {
        if (flushing || !queued()) return;
        const auto incoming = GetLastError();
        // Acquire owner before the serialization lock: an owner thread must
        // never wait on a flusher that is itself waiting for that owner.
        const bool acquired = !unowned && !op.owns();
        if (acquired) op.acquire();
        // The unowned unload job can be a dependency of the native Post that
        // already holds flushLock. Waiting here would make Post and unload wait
        // for each other. One flusher is sufficient; leave late Posts queued
        // for its next pass instead of blocking an engine worker.
        if (!TryAcquireSRWLockExclusive(&flushLock)) {
            if (acquired) op.release();
            SetLastError(incoming); return;
        }
        flushing = true;
        volatile unsigned char* view{}; unsigned char previous{}; bool viewSaved = false;
        __try {
            view = op.view();
            if (!view) __leave;
            previous = *view; viewSaved = true; *view = 1;
            // Consume before native execution. A late Post waits for the next
            // pass; after an exception the unexecuted tail remains queued.
            const auto n = queued();
            for (uint32_t i = 0; i < n; ++i) {
                AcquireSRWLockExclusive(&queueLock);
                const auto argument = arguments[0];
                for (uint32_t j = 1; j < count; ++j) arguments[j - 1] = arguments[j];
                --count; ReleaseSRWLockExclusive(&queueLock);
                op.begin();
                __try { SetLastError(incoming); op.post(argument); ++flushed; }
                __finally { op.end(); }
            }
        } __finally {
            if (viewSaved) *view = previous;
            flushing = false; ReleaseSRWLockExclusive(&flushLock);
            if (acquired) op.release(); SetLastError(incoming);
        }
    }
};
}
