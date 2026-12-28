#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>

namespace asar::coop_game {

// Separate from Party holders: GameConnection message callbacks return void.
// Calls report only dispatch, never native acceptance or connection completion.
struct alignas(16) Holder { unsigned char bytes[64]{}; };
static_assert(sizeof(Holder) == 64);
struct Binding {
    void* weakObject{};
    void* weakControl{};
    void* owner{};
    GUID gameId{};
    uint32_t epoch{};
};

class HolderApi final {
public:
    // No loader, allocation, or process discovery. Verifies the supplied image.
    bool Initialize(void* forgeImage) noexcept;
    bool ValidatePair(const void* message, const void* close,
                      const GUID& gameId, uint32_t epoch, Binding& binding) const noexcept;
    bool CopyMessage(const void* source, Holder& destination) const noexcept;
    bool CopyClose(const void* source, Holder& destination) const noexcept;
    bool DispatchMessage(Holder& holder, const void* transportMessagePair) const noexcept;
    bool DispatchClose(Holder& holder) const noexcept;
    void ReleaseMessage(Holder& holder) const noexcept;
    void ReleaseClose(Holder& holder) const noexcept;
private:
    bool Matches(const void* holder, uintptr_t vtable) const noexcept;
    bool Copy(const void* source, Holder& destination, uintptr_t table, uintptr_t method) const noexcept;
    void Release(Holder& holder, uintptr_t table, uintptr_t method) const noexcept;
    unsigned char* base_{};
};

// Cancellation is thread safe. Dispatch and Finish run on the verified native
// queue; the external owner must outlive its callbacks. No task is created here.
struct QueueContract {
    void* context{};
    bool (*isCurrent)(void* context) noexcept{};
};
class HolderLease final {
public:
    HolderLease() noexcept = default;
    ~HolderLease() noexcept;
    HolderLease(const HolderLease&) = delete;
    HolderLease& operator=(const HolderLease&) = delete;
    bool Initialize(const HolderApi& api, const void* message, const void* close,
                    const GUID& gameId, uint32_t epoch, QueueContract queue) noexcept;
    bool Dispatch(const void* transportMessagePair) noexcept;
    void Cancel() noexcept;
    // Unreturned Listen rollback uses notifyClose=false. First decision wins.
    bool Finish(bool notifyClose) noexcept;
    bool Finished() const noexcept;
private:
    void Finalize(bool notifyClose) noexcept;
    Holder message_{}, close_{};
    HolderApi api_{};
    QueueContract queue_{};
    mutable SRWLOCK lock_ = SRWLOCK_INIT;
    CONDITION_VARIABLE drained_ = CONDITION_VARIABLE_INIT;
    DWORD dispatchThread_{};
    bool initialized_{}, cancelled_{}, finishing_{}, finalizing_{}, finished_{};
    bool notifyClose_{};
    unsigned char reserved_[14]{};
};

// HolderApi is the ABI adapter. Its caller owns serialization, queue dispatch,
// cancellation/draining and close-once rules before releasing these buffers.
} // namespace asar::coop_game
