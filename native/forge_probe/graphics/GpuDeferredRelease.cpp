#include "GpuDeferredRelease.h"
#include "DisplayTiming.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <d3d12.h>
#include <intrin.h>

using asar::GpuDeferredReleaseQueue;

GpuDeferredReleaseQueue::GpuDeferredReleaseQueue(size_t maximum) noexcept
    : capacity_(std::clamp<size_t>(maximum, 1, MaxHeld)) {}

bool GpuDeferredReleaseQueue::Reset() noexcept {
    AcquireSRWLockExclusive(&lock_);
    const bool empty = state_.pending == 0;
    if (empty) {
        head_ = ready_ = tagged_ = tail_ = 0;
        stopping_ = waiting_ = false;
        state_ = {};
    }
    ReleaseSRWLockExclusive(&lock_);
    return empty;
}

bool GpuDeferredReleaseQueue::HoldOwned(IUnknown* resource) noexcept {
    if (!resource) return false;
    AcquireSRWLockExclusive(&lock_);
    const bool queued = !stopping_ && state_.pending < capacity_;
    if (queued) {
        entries_[tail_++ % capacity_] = {resource, state_.frame + Frames, 0};
        ++state_.pending;
    } else if (!stopping_) {
        ++state_.overflow;
    }
    ReleaseSRWLockExclusive(&lock_);
    // Rejected entries keep the original engine ownership and release only our extra reference.
    if (!queued) resource->Release();
    return queued;
}

void GpuDeferredReleaseQueue::StopLocked() noexcept {
    stopping_ = true;
    state_.unsafe += static_cast<uint32_t>(tail_ - ready_);
    ready_ = tagged_ = tail_;
    waiting_ = false;
}

bool GpuDeferredReleaseQueue::EndFrame(uint64_t submitted, uint64_t completed, bool fenced, uint64_t now) noexcept {
    AcquireSRWLockExclusive(&lock_);
    ++state_.frame;
    state_.fenced = fenced;
    if (fenced && !stopping_) {
        if (completed == UINT64_MAX) {
            StopLocked();
        } else if (submitted) {
            while (tagged_ != tail_) {
                auto& entry = entries_[tagged_ % capacity_];
                if (entry.retireAt > state_.frame) break;
                entry.submission = submitted;
                ++tagged_;
            }
            while (ready_ != tagged_ && entries_[ready_ % capacity_].submission <= completed) ++ready_;
            if (waiting_) state_.gpuWaitMs = std::max(state_.gpuWaitMs, now - waitStarted_);
            if (ready_ == tagged_) {
                waiting_ = false;
            } else if (!waiting_) {
                waiting_ = true;
                waitStarted_ = now;
                ++state_.gpuWaits;
            }
        }
    }
    const bool wake = ready_ != head_;
    ReleaseSRWLockExclusive(&lock_);
    return wake;
}

uint32_t GpuDeferredReleaseQueue::DrainReady() noexcept {
    uint32_t released{};
    for (;;) {
        std::array<IUnknown*, 64> batch;
        AcquireSRWLockExclusive(&lock_);
        const auto count = static_cast<size_t>(std::min<uint64_t>(ready_ - head_, batch.size()));
        for (size_t i = 0; i < count; ++i) {
            auto& entry = entries_[head_++ % capacity_];
            batch[i] = entry.resource;
            entry = {};
        }
        ReleaseSRWLockExclusive(&lock_);
        if (!count) return released;
        for (size_t i = 0; i < count; ++i) batch[i]->Release();
        AcquireSRWLockExclusive(&lock_);
        state_.released += static_cast<uint32_t>(count);
        state_.pending -= static_cast<uint32_t>(count);
        ReleaseSRWLockExclusive(&lock_);
        released += static_cast<uint32_t>(count);
    }
}

void GpuDeferredReleaseQueue::Stop() noexcept {
    AcquireSRWLockExclusive(&lock_);
    StopLocked();
    ReleaseSRWLockExclusive(&lock_);
}

asar::GpuDeferredReleaseState GpuDeferredReleaseQueue::Observe() noexcept {
    AcquireSRWLockShared(&lock_);
    const auto result = state_;
    ReleaseSRWLockShared(&lock_);
    return result;
}

namespace {
using namespace asar;
GpuDeferredReleaseQueue queue;
using Destroy = void(__fastcall*)(void*);
using FrameEnd = uint64_t(__fastcall*)(void*);
Destroy originalDestroy{};
FrameEnd originalFrameEnd{};
HANDLE wakeEvent{}, workerThread{};
ID3D12Fence* submissionFence{};
std::atomic<bool> installed{}, stopWorker{};

constexpr uint32_t DeviceRva = 0x6141c40;
constexpr size_t FenceOffset = 0x148, NextSubmissionOffset = 0x150, ResourceOffset = 0x18;
constexpr uint32_t FrameEndRva = 0x15d9b90, SubmitSignatureRva = 0x15d9b3d;
constexpr unsigned char DestroyEntry[] = {
    0x40, 0x53, 0x48, 0x83, 0xec, 0x30, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48};
constexpr unsigned char DestroyBody[] = {0x48, 0x8b, 0xd9, 0x48, 0x8d, 0x05};
constexpr unsigned char DestroyRelease[] = {
    0x48, 0x8b, 0x4b, 0x18, 0x48, 0x85, 0xc9, 0x74, 0x0f, 0x48, 0xc7, 0x43, 0x18, 0, 0, 0, 0,
    0x48, 0x8b, 0x01, 0xff, 0x50, 0x10, 0x90};
constexpr unsigned char FrameCall[] = {0x48, 0x8d, 0x0d, 0x85, 0x69, 0xc1, 0x04, 0xe8, 0xd0, 0xe8, 0x0a, 0};
constexpr unsigned char Submit[] = {0x4c, 0x8b, 0x87, 0x50, 1, 0, 0, 0x48, 0x8b, 0x97, 0x48, 1, 0, 0};
constexpr std::array<unsigned char, 16> Padding{
    0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc};

bool signaturesMatch(const unsigned char* base) noexcept {
    const auto entry = base + GpuDestroyRva;
    return !memcmp(entry, DestroyEntry, sizeof(DestroyEntry)) &&
        !memcmp(entry + 15, DestroyBody, sizeof(DestroyBody)) &&
        !memcmp(entry + 0x4b, DestroyRelease, sizeof(DestroyRelease)) &&
        !memcmp(base + GpuFrameEndCallRva - 7, FrameCall, sizeof(FrameCall)) &&
        !memcmp(base + GpuFrameEndStubRva, Padding.data(), Padding.size()) &&
        !memcmp(base + SubmitSignatureRva, Submit, sizeof(Submit));
}

void writeCode(unsigned char* address, const void* bytes, size_t size) noexcept {
    memcpy(address, bytes, size);
    FlushInstructionCache(GetCurrentProcess(), address, size);
}

void restoreFrameEnd(const GpuDeferredReleasePatch& patch) noexcept {
    writeCode(patch.image + GpuFrameEndCallRva, patch.callBefore.data(), patch.callBefore.size());
    writeCode(patch.image + GpuFrameEndStubRva, patch.stubBefore.data(), patch.stubBefore.size());
}

bool isD3d12Method(const void* address) noexcept {
    HMODULE module{};
    if (!address || !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(address), &module)) return false;
    wchar_t path[MAX_PATH]{};
    const auto length = GetModuleFileNameW(module, path, MAX_PATH);
    if (!length || length >= MAX_PATH) return false;
    const auto basename = wcsrchr(path, L'\\');
    return basename && (!_wcsicmp(basename + 1, L"d3d12.dll") || !_wcsicmp(basename + 1, L"d3d12core.dll"));
}

ID3D12Fence* acquireFence(const unsigned char* manager) noexcept {
    __try {
        auto* const device = *reinterpret_cast<void* const*>(manager);
        auto* const fence = *reinterpret_cast<ID3D12Fence* const*>(manager + FenceOffset);
        if (!device || !fence || !isD3d12Method((*reinterpret_cast<void***>(device))[10]) ||
            !isD3d12Method((*reinterpret_cast<void***>(fence))[8])) return nullptr;
        fence->AddRef();
        return fence;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

struct FenceProgress {
    uint64_t submitted{}, completed{};
    bool valid{};
};
FenceProgress readFence(const unsigned char* manager) noexcept {
    __try {
        auto* const actual = *reinterpret_cast<ID3D12Fence* const*>(manager + FenceOffset);
        if (!submissionFence || actual != submissionFence) return {};
        const auto next = *reinterpret_cast<const volatile uint64_t*>(manager + NextSubmissionOffset);
        return {next ? next - 1 : 0, submissionFence->GetCompletedValue(), true};
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return {};
    }
}

void __fastcall destroyed(void* wrapper) {
    asar::HandleGpuResourceDestroy(wrapper, originalDestroy, queue);
}

DWORD WINAPI releaseOnWake(void* wake) {
    for (;;) {
        if (WaitForSingleObject(wake, INFINITE) != WAIT_OBJECT_0) return GetLastError();
        queue.DrainReady();
        if (stopWorker.load(std::memory_order_acquire)) {
            queue.DrainReady();
            return ERROR_SUCCESS;
        }
    }
}

void emitDeferredStats() noexcept {
    static uint64_t lastFrame = UINT64_MAX;
    static uint32_t lastOverflow{};
    const auto state = asar::ObserveGpuDeferredRelease();
    if (lastFrame != UINT64_MAX && state.overflow == lastOverflow && state.frame < lastFrame + 30) return;
    lastFrame = state.frame;
    lastOverflow = state.overflow;
    LARGE_INTEGER qpc{};
    QueryPerformanceCounter(&qpc);
    char feedback[384]{}, line[704]{};
    asar::display::FormatDisplayFeedback(feedback);
    const auto length = sprintf_s(line,
        "{\"event\":\"render.gpu-deferred-stats\",\"pending\":%u,\"released\":%u,\"overflow\":%u,\"frame\":%llu,\"installed\":%u,"
        "\"fenced\":%u,\"gpuWaits\":%u,\"gpuWaitMs\":%llu,\"unsafe\":%u,\"qpc\":%lld,\"displayFeedback\":%s}",
        state.pending, state.released, state.overflow, static_cast<unsigned long long>(state.frame), state.installed,
        state.fenced, state.gpuWaits, static_cast<unsigned long long>(state.gpuWaitMs), state.unsafe, qpc.QuadPart, feedback);
    if (length <= 0) return;
    using Write = DWORD(WINAPI*)(const char*, uint32_t);
    static Write write{};
    if (!write) {
        if (const auto module = GetModuleHandleW(L"AsarNexus.Diagnostics.dll"))
            write = reinterpret_cast<Write>(GetProcAddress(module, "AsarWriteDiagnosticEvent"));
    }
    if (write) (void)write(line, static_cast<uint32_t>(length));
}

uint64_t __fastcall endFrame(void* argument) {
    const auto result = originalFrameEnd(argument);
    const auto* const manager = static_cast<unsigned char*>(argument);
    if (!submissionFence) submissionFence = acquireFence(manager);
    const auto progress = readFence(manager);
    if (queue.EndFrame(progress.submitted, progress.completed, progress.valid, GetTickCount64())) SetEvent(wakeEvent);
    emitDeferredStats();
    return result;
}

bool stopReleaseWorker() noexcept {
    queue.Stop();
    stopWorker.store(true, std::memory_order_release);
    SetEvent(wakeEvent);
    // The driver may still be inside Release. Preserve worker-owned state on timeout.
    if (WaitForSingleObject(workerThread, 5000) != WAIT_OBJECT_0) return false;
    CloseHandle(workerThread);
    CloseHandle(wakeEvent);
    workerThread = wakeEvent = nullptr;
    if (submissionFence) submissionFence->Release();
    submissionFence = nullptr;
    return true;
}
}

DWORD asar::PrepareGpuDeferredRelease(unsigned char* base, GpuDeferredReleasePatch& patch) noexcept {
    if (!base) return ERROR_INVALID_ADDRESS;
    if (installed.load() || workerThread) return ERROR_ALREADY_INITIALIZED;
    AbandonGpuDeferredRelease(patch);
    if (!signaturesMatch(base)) return ERROR_REVISION_MISMATCH;
    if (!queue.Reset()) return ERROR_BUSY;
    patch.image = base;
    auto* const relay = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!relay) return GetLastError();
    patch.trampoline = relay;
    memcpy(relay, DestroyEntry, 15);
    constexpr unsigned char jump[]{0xff, 0x25, 0, 0, 0, 0};
    memcpy(relay + 15, jump, sizeof(jump));
    const auto resume = reinterpret_cast<uintptr_t>(base + GpuDestroyRva + 15);
    memcpy(relay + 21, &resume, sizeof(resume));
    DWORD protect{};
    if (!VirtualProtect(relay, 64, PAGE_EXECUTE_READ, &protect) ||
        !FlushInstructionCache(GetCurrentProcess(), relay, 29)) return GetLastError();
    patch.wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!patch.wake) return GetLastError();
    patch.thread = CreateThread(nullptr, 0, releaseOnWake, patch.wake, CREATE_SUSPENDED, nullptr);
    if (!patch.thread) return GetLastError();
    SetThreadPriority(patch.thread, THREAD_PRIORITY_BELOW_NORMAL);
    SetThreadDescription(patch.thread, L"AsarNexus GPU releases");
    memcpy(patch.destroyBefore.data(), base + GpuDestroyRva, patch.destroyBefore.size());
    memcpy(patch.stubBefore.data(), base + GpuFrameEndStubRva, patch.stubBefore.size());
    memcpy(patch.callBefore.data(), base + GpuFrameEndCallRva, patch.callBefore.size());
    patch.fence = acquireFence(base + DeviceRva);
    patch.prepared = true;
    return ERROR_SUCCESS;
}

bool asar::GpuDeferredReleaseUnchanged(const GpuDeferredReleasePatch& patch) noexcept {
    return patch.prepared && patch.image && signaturesMatch(patch.image);
}

DWORD asar::CommitGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept {
    if (!patch.prepared || patch.installed || !patch.thread || !patch.trampoline || workerThread) return ERROR_INVALID_STATE;
    if (!GpuDeferredReleaseUnchanged(patch)) return ERROR_REVISION_MISMATCH;
    originalDestroy = reinterpret_cast<Destroy>(patch.trampoline);
    originalFrameEnd = reinterpret_cast<FrameEnd>(patch.image + FrameEndRva);
    std::array<unsigned char, 14> stub{0xff, 0x25};
    auto target = reinterpret_cast<uintptr_t>(&endFrame);
    memcpy(stub.data() + 6, &target, sizeof(target));
    writeCode(patch.image + GpuFrameEndStubRva, stub.data(), stub.size());
    const auto relative = static_cast<int32_t>(GpuFrameEndStubRva) - static_cast<int32_t>(GpuFrameEndCallRva + 5);
    writeCode(patch.image + GpuFrameEndCallRva + 1, &relative, sizeof(relative));

    std::array<unsigned char, 16> detour{0xff, 0x25};
    target = reinterpret_cast<uintptr_t>(&destroyed);
    memcpy(detour.data() + 6, &target, sizeof(target));
    detour[14] = 0x90;
    detour[15] = DestroyEntry[15];
    alignas(16) LONG64 expected[2]{};
    LONG64 low{}, high{};
    memcpy(expected, patch.destroyBefore.data(), sizeof(expected));
    memcpy(&low, detour.data(), sizeof(low));
    memcpy(&high, detour.data() + 8, sizeof(high));
    auto* const entry = patch.image + GpuDestroyRva;
    if (!InterlockedCompareExchange128(reinterpret_cast<volatile LONG64*>(entry), high, low, expected)) {
        restoreFrameEnd(patch);
        return ERROR_REVISION_MISMATCH;
    }
    FlushInstructionCache(GetCurrentProcess(), entry, detour.size());
    patch.installed = true;

    stopWorker.store(false, std::memory_order_release);
    if (ResumeThread(patch.thread) == DWORD(-1)) {
        const auto error = GetLastError();
        RollbackGpuDeferredRelease(patch);
        return error;
    }
    patch.workerStarted = true;
    workerThread = patch.thread;
    wakeEvent = patch.wake;
    submissionFence = patch.fence;
    patch.fence = nullptr;
    installed.store(true);
    return ERROR_SUCCESS;
}

DWORD asar::RollbackGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept {
    if (!patch.prepared || !patch.image) return ERROR_INVALID_STATE;
    if (!patch.installed) return ERROR_SUCCESS;
    writeCode(patch.image + GpuDestroyRva, patch.destroyBefore.data(), patch.destroyBefore.size());
    restoreFrameEnd(patch);
    patch.installed = false;
    installed.store(false);
    return ERROR_SUCCESS;
}

void asar::AbandonGpuDeferredRelease(GpuDeferredReleasePatch& patch) noexcept {
    if (patch.installed) return;
    if (patch.workerStarted) {
        (void)stopReleaseWorker();
    } else {
        if (patch.thread) {
            // A never-started worker owns no runtime resources or locks.
            TerminateThread(patch.thread, 0);
            CloseHandle(patch.thread);
        }
        if (patch.wake) CloseHandle(patch.wake);
    }
    if (patch.fence) patch.fence->Release();
    if (patch.trampoline) VirtualFree(patch.trampoline, 0, MEM_RELEASE);
    patch = {};
}

bool asar::GpuDeferredReleasePatchContains(uintptr_t base, uintptr_t rip) noexcept {
    if (rip < base) return false;
    const auto rva = rip - base;
    return (rva >= GpuDestroyRva && rva < GpuDestroyRva + 16) ||
        (rva >= GpuFrameEndCallRva && rva < GpuFrameEndCallRva + 5) ||
        (rva >= GpuFrameEndStubRva && rva < GpuFrameEndStubRva + 16);
}

asar::GpuDeferredReleaseState asar::ObserveGpuDeferredRelease() noexcept {
    auto state = queue.Observe();
    state.installed = installed.load();
    return state;
}

bool asar::ShouldDeferGpuResourceRelease(IUnknown* resource) noexcept {
    if (!resource) return false;
    ID3D12Resource* d3dResource{};
    if (FAILED(resource->QueryInterface(__uuidof(ID3D12Resource), reinterpret_cast<void**>(&d3dResource))) ||
        !d3dResource) {
        return true;
    }
    const auto flags = d3dResource->GetDesc().Flags;
    d3dResource->Release();
    return (flags & D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET) == 0;
}

void asar::HandleGpuResourceDestroy(
    void* wrapper,
    GpuResourceDestroyFn original,
    GpuDeferredReleaseQueue& target) noexcept {
    auto* const resource = wrapper
        ? *reinterpret_cast<IUnknown**>(static_cast<unsigned char*>(wrapper) + ResourceOffset)
        : nullptr;
    const bool defer = resource && ShouldDeferGpuResourceRelease(resource);
    if (defer) resource->AddRef();
    if (original) original(wrapper);
    if (defer) target.HoldOwned(resource);
}
