#include "CoopGameConnectionHolders.h"
#include "ForgeImageProfile.h"
#include <cstring>

namespace asar::coop_game {
namespace {
constexpr uintptr_t messageTable = 0x3914E28, closeTable = 0x3914E58;
constexpr uintptr_t messageCopy = 0x25EF610, closeCopy = 0x25EF560;
constexpr uintptr_t messageCall = 0x25EFF30, closeCall = 0x25EFEB0;
constexpr uintptr_t messageDelete = 0x25EFB70, closeDelete = 0x25EFA30;
template<class T> bool Read(const void* source, T& value) noexcept {
    __try { memcpy(&value, source, sizeof(value)); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool Verify(unsigned char* base) noexcept {
    __try {
        if (!asar::VerifyForgePeHeaders(base)) return false;
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        const auto* pe = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
        if (pe->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
            pe->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            pe->OptionalHeader.AddressOfEntryPoint != 0x10EB824) return false;
        const uintptr_t tables[]{messageTable, closeTable};
        const uintptr_t methods[][3]{{messageCopy, messageCall, messageDelete},{closeCopy, closeCall, closeDelete}};
        for (size_t i = 0; i < 2; ++i)
            for (size_t j = 0; j < 3; ++j)
                if (*reinterpret_cast<const uintptr_t*>(base + tables[i] + j * 16) !=
                    reinterpret_cast<uintptr_t>(base + methods[i][j])) return false;
        constexpr unsigned char copyEntry[]{0x40,0x53,0x48,0x83,0xEC,0x20,0x48,0x8B,0xDA};
        constexpr unsigned char callEntry[]{0x48,0x83,0xC1,0x08,0xE9};
        return memcmp(base + messageCopy, copyEntry, sizeof(copyEntry)) == 0 &&
            memcmp(base + closeCopy, copyEntry, sizeof(copyEntry)) == 0 &&
            memcmp(base + messageCall, callEntry, sizeof(callEntry)) == 0 &&
            memcmp(base + closeCall, callEntry, sizeof(callEntry)) == 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
}

bool HolderApi::Initialize(void* image) noexcept {
    base_ = nullptr;
    if (!Verify(static_cast<unsigned char*>(image))) return false;
    base_ = static_cast<unsigned char*>(image);
    return true;
}
bool HolderApi::Matches(const void* holder, uintptr_t table) const noexcept {
    uintptr_t actual{};
    return base_ && holder && Read(holder, actual) && actual == reinterpret_cast<uintptr_t>(base_ + table);
}
bool HolderApi::ValidatePair(const void* message, const void* close, const GUID& gameId,
                             uint32_t epoch, Binding& binding) const noexcept {
    binding = {};
    Holder m{}, c{};
    if (!Matches(message, messageTable) || !Matches(close, closeTable) ||
        !Read(message, m) || !Read(close, c)) return false;
    Binding candidate{};
    memcpy(&candidate.weakObject, m.bytes + 8, 8);
    memcpy(&candidate.weakControl, m.bytes + 16, 8);
    memcpy(&candidate.owner, m.bytes + 24, 8);
    memcpy(&candidate.gameId, m.bytes + 32, 16);
    memcpy(&candidate.epoch, c.bytes + 32, 4);
    const GUID zero{};
    if (!candidate.weakObject || !candidate.weakControl || !candidate.owner ||
        memcmp(m.bytes + 8, c.bytes + 8, 24) != 0 ||
        memcmp(&gameId, &zero, 16) == 0 || memcmp(&gameId, &candidate.gameId, 16) != 0 ||
        epoch != candidate.epoch) return false;
    binding = candidate;
    return true;
}
bool HolderApi::Copy(const void* source, Holder& destination, uintptr_t table, uintptr_t method) const noexcept {
    // Only accept empty destination; overwriting a copied weak owner leaks it.
    const Holder empty{};
    if (memcmp(&destination, &empty, sizeof(empty)) != 0 || !Matches(source, table)) return false;
    using CopyFn = void*(__fastcall*)(const void*, void*);
    try { return reinterpret_cast<CopyFn>(base_ + method)(source, &destination) == &destination; }
    catch (...) { return false; }
}
bool HolderApi::CopyMessage(const void* source, Holder& destination) const noexcept { return Copy(source,destination,messageTable,messageCopy); }
bool HolderApi::CopyClose(const void* source, Holder& destination) const noexcept { return Copy(source,destination,closeTable,closeCopy); }
void HolderApi::Release(Holder& holder, uintptr_t table, uintptr_t method) const noexcept {
    if (!Matches(&holder, table)) return;
    using DeleteFn = void(__fastcall*)(void*,bool);
    try { reinterpret_cast<DeleteFn>(base_ + method)(&holder,false); holder = {}; } catch (...) {}
}
void HolderApi::ReleaseMessage(Holder& holder) const noexcept { Release(holder,messageTable,messageDelete); }
void HolderApi::ReleaseClose(Holder& holder) const noexcept { Release(holder,closeTable,closeDelete); }
bool HolderApi::DispatchMessage(Holder& holder, const void* message) const noexcept {
    if (!message || !Matches(&holder,messageTable)) return false;
    using CallFn = void(__fastcall*)(void*,const void*);
    try { reinterpret_cast<CallFn>(base_ + messageCall)(&holder,message); return true; } catch (...) { return false; }
}
bool HolderApi::DispatchClose(Holder& holder) const noexcept {
    if (!Matches(&holder,closeTable)) return false;
    using CallFn = void(__fastcall*)(void*);
    try { reinterpret_cast<CallFn>(base_ + closeCall)(&holder); return true; } catch (...) { return false; }
}
HolderLease::~HolderLease() noexcept {
    // Destruction rolls back references; never invoke close on an arbitrary thread.
    Cancel();
    AcquireSRWLockExclusive(&lock_);
    while (dispatchThread_ || finalizing_)
        SleepConditionVariableSRW(&drained_, &lock_, INFINITE, 0);
    const bool release = initialized_ && !finished_;
    ReleaseSRWLockExclusive(&lock_);
    if (release) {
        api_.ReleaseClose(close_);
        api_.ReleaseMessage(message_);
    }
}
bool HolderLease::Initialize(const HolderApi& api, const void* message, const void* close,
                             const GUID& gameId, uint32_t epoch, QueueContract queue) noexcept {
    // The caller publishes this lease only after initialization succeeds.
    if (!queue.isCurrent) return false;
    Binding binding{};
    bool ok = !initialized_ && !cancelled_ && api.ValidatePair(message,close,gameId,epoch,binding);
    if (ok) {
        api_ = api;
        ok = api_.CopyMessage(message,message_);
        if (ok && !api_.CopyClose(close,close_)) {
            api_.ReleaseMessage(message_);
            ok = false;
        }
        if (ok) { queue_ = queue; initialized_ = true; }
    }
    return ok;
}
bool HolderLease::Dispatch(const void* message) noexcept {
    if (!queue_.isCurrent || !queue_.isCurrent(queue_.context)) return false;
    AcquireSRWLockExclusive(&lock_);
    if (!initialized_ || cancelled_ || dispatchThread_ || finishing_) {
        ReleaseSRWLockExclusive(&lock_);
        return false;
    }
    dispatchThread_ = GetCurrentThreadId();
    ReleaseSRWLockExclusive(&lock_);
    const bool dispatched = api_.DispatchMessage(message_,message);
    AcquireSRWLockExclusive(&lock_);
    dispatchThread_ = 0;
    const bool finalize = finishing_ && !finalizing_;
    if (finalize) finalizing_ = true;
    const bool notify = notifyClose_;
    WakeAllConditionVariable(&drained_);
    ReleaseSRWLockExclusive(&lock_);
    if (finalize) Finalize(notify);
    return dispatched;
}
void HolderLease::Cancel() noexcept {
    AcquireSRWLockExclusive(&lock_);
    cancelled_ = true;
    ReleaseSRWLockExclusive(&lock_);
}
bool HolderLease::Finish(bool notifyClose) noexcept {
    if (!queue_.isCurrent || !queue_.isCurrent(queue_.context)) return false;
    AcquireSRWLockExclusive(&lock_);
    if (!initialized_) { ReleaseSRWLockExclusive(&lock_); return false; }
    if (finished_) { ReleaseSRWLockExclusive(&lock_); return true; }
    cancelled_ = true;
    if (!finishing_) { finishing_ = true; notifyClose_ = notifyClose; }
    if (dispatchThread_ == GetCurrentThreadId() || finalizing_) {
        ReleaseSRWLockExclusive(&lock_);
        return true;
    }
    while (dispatchThread_)
        SleepConditionVariableSRW(&drained_, &lock_, INFINITE, 0);
    if (finished_ || finalizing_) { ReleaseSRWLockExclusive(&lock_); return true; }
    finalizing_ = true;
    const bool notify = notifyClose_;
    ReleaseSRWLockExclusive(&lock_);
    Finalize(notify);
    return true;
}
void HolderLease::Finalize(bool notifyClose) noexcept {
    if (notifyClose) api_.DispatchClose(close_);
    api_.ReleaseClose(close_);
    api_.ReleaseMessage(message_);
    AcquireSRWLockExclusive(&lock_);
    finished_ = true;
    finalizing_ = false;
    WakeAllConditionVariable(&drained_);
    ReleaseSRWLockExclusive(&lock_);
}
bool HolderLease::Finished() const noexcept {
    AcquireSRWLockShared(&lock_);
    const bool finished = finished_;
    ReleaseSRWLockShared(&lock_);
    return finished;
}
} // namespace asar::coop_game
