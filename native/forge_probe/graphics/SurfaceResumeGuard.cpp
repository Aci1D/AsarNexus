#include "SurfaceResumeGuard.h"
#include <array>
#include <atomic>
#include <cstdio>

namespace {
using BeginFrameFn = uint8_t(__fastcall*)();

constexpr std::array<unsigned char, 5> kMainLoopCallExpected{0xe8, 0x84, 0x38, 0xf4, 0x00};
constexpr std::array<unsigned char, 5> kMainRenderCallExpected{0xe8, 0xe7, 0x9e, 0xa5, 0x00};

unsigned char* activeImage{};
BeginFrameFn originalBeginFrame{};
std::atomic<bool> guardCommitted{false};
std::atomic<bool> currentlyGuarding{false};
std::atomic<uint64_t> guardedSkips{0};
std::atomic<uint64_t> suspendStateSkips{0};
std::atomic<uint64_t> nullSurfaceSkips{0};
std::atomic<uint64_t> resumeClears{0};

template<typename T>
bool safeRead(uintptr_t address, T& out) noexcept {
    if (address < 0x10000) return false;
    SIZE_T returned{};
    return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), &out, sizeof(T), &returned) &&
        returned == sizeof(T);
}

void writeDiagEvent(const char* name, uint64_t skips) noexcept {
    using WriteDiagFn = DWORD(WINAPI*)(const char*, uint32_t);
    static std::atomic<WriteDiagFn> writer{};
    auto fn = writer.load(std::memory_order_acquire);
    if (!fn) {
        if (const auto mod = GetModuleHandleW(L"AsarNexus.Diagnostics.dll")) {
            fn = reinterpret_cast<WriteDiagFn>(GetProcAddress(mod, "AsarWriteDiagnosticEvent"));
            if (fn) writer.store(fn, std::memory_order_release);
        }
    }
    if (!fn) return;
    char line[192]{};
    const int len = sprintf_s(line, "{\"event\":\"%s\",\"skips\":%llu}", name, static_cast<unsigned long long>(skips));
    if (len > 0) (void)fn(line, static_cast<uint32_t>(len));
}

bool surfaceRowReady(uintptr_t table, uint32_t rowIndex, int32_t frameSlot) noexcept {
    if (rowIndex >= asar::RenderTargetRowCount) return false;
    const uintptr_t row = table + 8 + static_cast<uintptr_t>(asar::RenderTargetRowStride) * rowIndex;
    uint32_t flags{};
    uintptr_t slots{};
    int32_t slotCount{};
    if (!safeRead(row + 16, flags) || !safeRead(row + 64, slots) || !safeRead(row + 72, slotCount)) return false;
    if (slots < 0x10000) return false;
    const int32_t slotIdx = (flags & 0x100u) != 0 ? frameSlot : 0;
    if (slotIdx < 0 || slotCount <= 0 || slotIdx >= slotCount) return false;
    const uintptr_t surface = slots + static_cast<uintptr_t>(asar::RenderSurfaceElementStride) * slotIdx;
    uintptr_t resourcePtr{};
    return safeRead(surface + 0x10, resourcePtr) && resourcePtr >= 0x10000;
}

bool resolveTargetIndicesAndValidate(const unsigned char* image) noexcept {
    if (!image) return false;
    uintptr_t table{};
    if (!safeRead(reinterpret_cast<uintptr_t>(image + asar::RenderTargetTablePtrRva), table) || table < 0x10000) {
        return false;
    }
    int32_t frameSlot{};
    if (!safeRead(table + 8072, frameSlot) || frameSlot < 0) return false;
    if (!surfaceRowReady(table, 0, frameSlot)) return false;

    uintptr_t targetDir{};
    if (!safeRead(reinterpret_cast<uintptr_t>(image + asar::SwapChainTargetDirectoryPtrRva), targetDir) ||
        targetDir < 0x10000) {
        return false;
    }
    uint32_t cur{};
    if (!safeRead(targetDir + 32, cur) || cur >= 16) return false;
    uint32_t targetIndex{};
    if (!safeRead(targetDir + 32 + 4ULL * (cur + 1), targetIndex)) return false;
    return surfaceRowReady(table, targetIndex, frameSlot);
}

uint32_t WINAPI defaultQueryPlmSuspendState() noexcept {
    static std::atomic<asar::PlmSuspendStateQueryFn> queryFn{};
    auto fn = queryFn.load(std::memory_order_acquire);
    if (!fn) {
        if (const auto mod = GetModuleHandleW(L"AsarNexus.Diagnostics.dll")) {
            fn = reinterpret_cast<asar::PlmSuspendStateQueryFn>(
                GetProcAddress(mod, "AsarGetPlmSuspendState"));
            if (fn) queryFn.store(fn, std::memory_order_release);
        }
    }
    return fn ? fn() : 0u;
}

void WINAPI defaultClearPlmSuspendWindow() noexcept {
    static std::atomic<asar::PlmSuspendWindowClearFn> clearFn{};
    auto fn = clearFn.load(std::memory_order_acquire);
    if (!fn) {
        if (const auto mod = GetModuleHandleW(L"AsarNexus.Diagnostics.dll")) {
            fn = reinterpret_cast<asar::PlmSuspendWindowClearFn>(
                GetProcAddress(mod, "AsarClearPlmSuspendWindow"));
            if (fn) clearFn.store(fn, std::memory_order_release);
        }
    }
    if (fn) fn();
}

uint8_t __fastcall guardedBeginRenderFrame() {
    if (!guardCommitted.load(std::memory_order_acquire) || !activeImage || !originalBeginFrame) {
        return originalBeginFrame ? originalBeginFrame() : 0;
    }
    if (!asar::ShouldBeginRenderFrameSafely(activeImage, &defaultQueryPlmSuspendState, &defaultClearPlmSuspendWindow)) {
        return 0;
    }
    return originalBeginFrame();
}
} // namespace

bool asar::ShouldBeginRenderFrameSafely(
    const unsigned char* image,
    PlmSuspendStateQueryFn queryState,
    PlmSuspendWindowClearFn clearWindow) noexcept {
    const uint32_t state = queryState ? queryState() : defaultQueryPlmSuspendState();
    if (state == 1u) {
        const auto total = guardedSkips.fetch_add(1, std::memory_order_relaxed) + 1;
        suspendStateSkips.fetch_add(1, std::memory_order_relaxed);
        if (!currentlyGuarding.exchange(true, std::memory_order_acq_rel) || (total % 60u) == 0u) {
            writeDiagEvent("render.resume-surface-guarded", total);
        }
        return false;
    }
    if (!resolveTargetIndicesAndValidate(image)) {
        const auto total = guardedSkips.fetch_add(1, std::memory_order_relaxed) + 1;
        nullSurfaceSkips.fetch_add(1, std::memory_order_relaxed);
        if (!currentlyGuarding.exchange(true, std::memory_order_acq_rel) || (total % 60u) == 0u) {
            writeDiagEvent("render.resume-surface-guarded", total);
        }
        return false;
    }
    if (state == 2u) {
        if (clearWindow) clearWindow();
        else defaultClearPlmSuspendWindow();
        resumeClears.fetch_add(1, std::memory_order_relaxed);
        if (currentlyGuarding.exchange(false, std::memory_order_acq_rel)) {
            writeDiagEvent("render.resume-surface-ready", guardedSkips.load(std::memory_order_relaxed));
        }
    } else if (currentlyGuarding.exchange(false, std::memory_order_acq_rel)) {
        writeDiagEvent("render.resume-surface-ready", guardedSkips.load(std::memory_order_relaxed));
    }
    return true;
}

DWORD asar::PrepareSurfaceResumeGuard(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    activeImage = image;
    originalBeginFrame = reinterpret_cast<BeginFrameFn>(image + RenderBeginFrameRva);
    guardCommitted.store(false, std::memory_order_release);
    if (const auto e = patches.Redirect(
            image + MainLoopBeginFrameCallRva, kMainLoopCallExpected,
            reinterpret_cast<const void*>(&guardedBeginRenderFrame), true)) {
        return e;
    }
    return patches.Redirect(
        image + MainRenderBeginFrameCallRva, kMainRenderCallExpected,
        reinterpret_cast<const void*>(&guardedBeginRenderFrame), true);
}

void asar::CommitSurfaceResumeGuard() noexcept {
    guardCommitted.store(true, std::memory_order_release);
}

void asar::RollbackSurfaceResumeGuard() noexcept {
    guardCommitted.store(false, std::memory_order_release);
    activeImage = nullptr;
    originalBeginFrame = nullptr;
}

asar::SurfaceResumeStats asar::ObserveSurfaceResumeStats() noexcept {
    return {
        guardedSkips.load(std::memory_order_relaxed),
        suspendStateSkips.load(std::memory_order_relaxed),
        nullSurfaceSkips.load(std::memory_order_relaxed),
        resumeClears.load(std::memory_order_relaxed)
    };
}
