#include "FreeTypeRasterGuard.h"
#include "ForgeImageProfile.h"
#include <tlhelp32.h>
#include <array>
#include <atomic>
#include <csetjmp>
#include <cstring>
#include <memory>
#include <vector>

namespace asar {
namespace {

constexpr int FreeTypeErrCannotRenderGlyph = 0x40;

constexpr std::array<unsigned char, 5> ExpectedDecomposeCall{
    0xe8, 0xaa, 0x87, 0xfb, 0xff};
constexpr std::array<unsigned char, 17> ExpectedOverflowSite{
    0x49, 0x8d, 0x8a, 0x30, 0x05, 0x00, 0x00,
    0xba, 0x01, 0x00, 0x00, 0x00,
    0xe8, 0xc7, 0x57, 0xb8, 0xff};

using OutlineDecomposeFn = int(__fastcall*)(void* outline, const void* funcs, void* user);
using FindCellFn = unsigned char*(__fastcall*)(void* ras);
using DiagnosticsGuardQueryFn = DWORD(WINAPI*)(uint64_t* splits);

struct DecomposeFrame {
    jmp_buf jumpBuffer{};
    unsigned char* ras{};
    DecomposeFrame* previous{};
};

INIT_ONCE decomposeTlsOnce = INIT_ONCE_STATIC_INIT;
DWORD decomposeTlsIndex = TLS_OUT_OF_INDEXES;

BOOL CALLBACK InitDecomposeTls(PINIT_ONCE, PVOID, PVOID*) noexcept {
    decomposeTlsIndex = TlsAlloc();
    return decomposeTlsIndex != TLS_OUT_OF_INDEXES ? TRUE : FALSE;
}

DWORD EnsureDecomposeTlsIndex() noexcept {
    return InitOnceExecuteOnce(&decomposeTlsOnce, &InitDecomposeTls, nullptr, nullptr)
        ? decomposeTlsIndex
        : TLS_OUT_OF_INDEXES;
}

DecomposeFrame* GetCurrentDecomposeFrame() noexcept {
    const auto slot = EnsureDecomposeTlsIndex();
    return slot != TLS_OUT_OF_INDEXES
        ? static_cast<DecomposeFrame*>(TlsGetValue(slot))
        : nullptr;
}

void SetCurrentDecomposeFrame(DecomposeFrame* frame) noexcept {
    const auto slot = EnsureDecomposeTlsIndex();
    if (slot != TLS_OUT_OF_INDEXES) {
        (void)TlsSetValue(slot, frame);
    }
}

std::atomic<OutlineDecomposeFn> activeOutlineDecompose{nullptr};
std::atomic<FindCellFn> activeFindCell{nullptr};
std::atomic<uint32_t> localInstalled{0};
std::atomic<uint64_t> overflowSplits{0};
SRWLOCK startupGate = SRWLOCK_INIT;
NativePatchSet* startupPatchSet = nullptr;

bool ReadBytes(const void* address, void* out, size_t bytes) noexcept {
    SIZE_T read{};
    return ReadProcessMemory(GetCurrentProcess(), address, out, bytes, &read) && read == bytes;
}

bool IsVerifiedForgeImage(unsigned char* image) noexcept {
    if (!image) return false;
    IMAGE_DOS_HEADER dos{};
    if (!ReadBytes(image, &dos, sizeof(dos)) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew <= 0 || dos.e_lfanew > 4096) {
        return false;
    }
    IMAGE_NT_HEADERS64 nt{};
    if (!ReadBytes(image + dos.e_lfanew, &nt, sizeof(nt)) ||
        nt.Signature != IMAGE_NT_SIGNATURE ||
        nt.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        return false;
    }
    return nt.FileHeader.Machine == IMAGE_FILE_MACHINE_AMD64 &&
        nt.OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC &&
        asar::MatchesForgePeNtHeaders(&nt);
}

bool QueryDiagnosticsGuardState(uint64_t& splits) noexcept {
    splits = 0;
    const auto module = GetModuleHandleW(L"AsarNexus.Diagnostics.dll");
    if (!module) return false;
    HMODULE self{};
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
            GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&QueryDiagnosticsGuardState), &self) &&
        self == module) {
        return false;
    }
    const auto proc = reinterpret_cast<DiagnosticsGuardQueryFn>(
        GetProcAddress(module, "AsarGetFreeTypeGuardState"));
    if (!proc) return false;
    return proc(&splits) == ERROR_SUCCESS;
}

unsigned char* __fastcall HandleCellOverflow(unsigned char* ras) noexcept {
    auto* const frame = GetCurrentDecomposeFrame();
    if (frame && frame->ras == ras) {
        SetCurrentDecomposeFrame(frame->previous);
        overflowSplits.fetch_add(1, std::memory_order_relaxed);
        longjmp(frame->jumpBuffer, 1);
    }
    return ras ? *reinterpret_cast<unsigned char* const*>(ras + 0x30) : nullptr;
}

#pragma warning(push)
#pragma warning(disable : 4611)
int __fastcall GuardedOutlineDecompose(void* outline, const void* funcs, unsigned char* ras) noexcept {
    const auto decompose = activeOutlineDecompose.load(std::memory_order_acquire);
    const auto findCell = activeFindCell.load(std::memory_order_acquire);
    if (!decompose || !findCell || !ras) return FreeTypeErrCannotRenderGlyph;

    DecomposeFrame frame{};
    frame.ras = ras;
    frame.previous = GetCurrentDecomposeFrame();
    SetCurrentDecomposeFrame(&frame);

    int error = FreeTypeErrCannotRenderGlyph;
    if (setjmp(frame.jumpBuffer) == 0) {
        error = decompose(outline, funcs, ras);
        if (error == 0 &&
            *reinterpret_cast<const int32_t*>(ras + 0x28) == 0 &&
            *reinterpret_cast<const uint64_t*>(ras + 0x20) != 0) {
            auto* const cell = findCell(ras);
            if (cell) {
                *reinterpret_cast<int32_t*>(cell + 8) += *reinterpret_cast<const int32_t*>(ras + 0x20);
                *reinterpret_cast<int32_t*>(cell + 4) += *reinterpret_cast<const int32_t*>(ras + 0x24);
            }
        }
        SetCurrentDecomposeFrame(frame.previous);
    } else {
        error = FreeTypeErrCannotRenderGlyph;
    }

    // Prevent gray_convert_glyph's post-decompose tail (+0x2ED71D5) from calling
    // gray_find_cell outside our setjmp frame on either completion or overflow.
    *reinterpret_cast<uint64_t*>(ras + 0x20) = 0;
    *reinterpret_cast<int32_t*>(ras + 0x28) = 1;
    return error;
}
#pragma warning(pop)

bool RipNearPatchedSites(uintptr_t rip, const NativePatchSet& patches) noexcept {
    constexpr uintptr_t kSafetyMargin = 16;
    for (const auto& site : patches.sites) {
        const auto addr = reinterpret_cast<uintptr_t>(site.address);
        const auto start = addr >= kSafetyMargin ? addr - kSafetyMargin : 0;
        const auto end = addr + site.before.size() + kSafetyMargin;
        if (rip >= start && rip < end) return true;
    }
    return false;
}

bool SuspendSiblingsForPatch(const NativePatchSet& patches, std::vector<HANDLE>& threads) noexcept {
    threads.clear();
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snapshot == INVALID_HANDLE_VALUE) return false;
    THREADENTRY32 row{};
    row.dwSize = sizeof(row);
    const DWORD pid = GetCurrentProcessId();
    const DWORD selfTid = GetCurrentThreadId();
    bool safe = Thread32First(snapshot, &row) != FALSE;
    while (safe) {
        if (row.th32OwnerProcessID == pid && row.th32ThreadID != selfTid) {
            if (threads.size() == threads.capacity()) { safe = false; break; }
            HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, row.th32ThreadID);
            if (!thread) {
                // Thread may have exited between snapshot and OpenThread; only fail on real access errors.
                if (GetLastError() != ERROR_INVALID_PARAMETER) { safe = false; break; }
            } else {
                if (SuspendThread(thread) == static_cast<DWORD>(-1)) {
                    CloseHandle(thread);
                    safe = false;
                    break;
                }
                threads.push_back(thread);
                CONTEXT context{};
                context.ContextFlags = CONTEXT_CONTROL;
                if (!GetThreadContext(thread, &context) || RipNearPatchedSites(context.Rip, patches)) {
                    safe = false;
                    break;
                }
            }
        }
        if (!Thread32Next(snapshot, &row)) break;
    }
    CloseHandle(snapshot);
    return safe;
}

void ResumeSiblings(std::vector<HANDLE>& threads) noexcept {
    for (HANDLE thread : threads) {
        (void)ResumeThread(thread);
        CloseHandle(thread);
    }
    threads.clear();
}

} // namespace

DWORD PrepareFreeTypeRasterGuardTarget(
    const FreeTypeGuardTarget& target,
    std::span<const unsigned char> expectedDecomposeCall,
    std::span<const unsigned char> expectedOverflowSite,
    NativePatchSet& patches) noexcept {
    if (!target.decomposeCallSite || !target.cellOverflowSite ||
        !target.outlineDecompose || !target.findCell ||
        expectedDecomposeCall.size() != 5 || expectedOverflowSite.size() != 17) {
        return ERROR_INVALID_PARAMETER;
    }
    if (EnsureDecomposeTlsIndex() == TLS_OUT_OF_INDEXES) return ERROR_OUTOFMEMORY;
    if (patches.sealed()) return ERROR_INVALID_STATE;
    if (patches.Overlaps(target.cellOverflowSite, expectedOverflowSite.size()) ||
        patches.Overlaps(target.decomposeCallSite, expectedDecomposeCall.size())) {
        return ERROR_INVALID_ADDRESS;
    }
    std::array<unsigned char, 17> actualOverflow{};
    std::array<unsigned char, 5> actualDecompose{};
    if (!ReadBytes(target.cellOverflowSite, actualOverflow.data(), actualOverflow.size()) ||
        !ReadBytes(target.decomposeCallSite, actualDecompose.data(), actualDecompose.size())) {
        return ERROR_NOACCESS;
    }
    if (memcmp(actualOverflow.data(), expectedOverflowSite.data(), expectedOverflowSite.size()) != 0 ||
        memcmp(actualDecompose.data(), expectedDecomposeCall.data(), expectedDecomposeCall.size()) != 0) {
        return ERROR_REVISION_MISMATCH;
    }

    if (const auto pinError = NativePatchSet::PinModuleFor(
            reinterpret_cast<const void*>(&GuardedOutlineDecompose))) {
        return pinError;
    }

    const size_t priorSites = patches.sites.size();
    try {
        std::array<unsigned char, 14> overflowStub{0xff, 0x25, 0x00, 0x00, 0x00, 0x00};
        const auto handlerAddress = reinterpret_cast<uintptr_t>(&HandleCellOverflow);
        memcpy(overflowStub.data() + 6, &handlerAddress, sizeof(handlerAddress));
        auto* const stubEntry = patches.Emit(overflowStub);

        const auto delta = reinterpret_cast<intptr_t>(stubEntry) -
            reinterpret_cast<intptr_t>(target.cellOverflowSite + 8);
        if (delta < INT32_MIN || delta > INT32_MAX) return ERROR_ARITHMETIC_OVERFLOW;

        // Keep the return address (+8) inside gray_find_cell's .pdata range on a
        // non-epilogue NOP so Windows x64 RtlUnwindEx unwinds sub rsp,28h cleanly.
        std::vector<unsigned char> overflowAfter{
            0x4c, 0x89, 0xd1,                   // mov rcx, r10 (ras)
            0xe8, 0x00, 0x00, 0x00, 0x00,       // call stubEntry
            0x90,                               // nop (non-epilogue unwind anchor)
            0x48, 0x83, 0xc4, 0x28,             // add rsp, 28h
            0xc3,                               // ret
            0xcc, 0xcc, 0xcc                    // int3 padding
        };
        const auto rel32 = static_cast<int32_t>(delta);
        memcpy(overflowAfter.data() + 4, &rel32, sizeof(rel32));

        patches.sites.push_back(NativePatch{
            target.cellOverflowSite,
            {expectedOverflowSite.begin(), expectedOverflowSite.end()},
            std::move(overflowAfter)});

        if (const auto redirectError = patches.Redirect(
                target.decomposeCallSite,
                expectedDecomposeCall,
                reinterpret_cast<const void*>(&GuardedOutlineDecompose),
                true)) {
            patches.sites.resize(priorSites);
            return redirectError;
        }
    } catch (...) {
        patches.sites.resize(priorSites);
        return ERROR_NOT_ENOUGH_MEMORY;
    }

    activeOutlineDecompose.store(target.outlineDecompose, std::memory_order_release);
    activeFindCell.store(target.findCell, std::memory_order_release);
    return ERROR_SUCCESS;
}

DWORD InstallFreeTypeRasterGuardOnStartup() noexcept {
    auto* const image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    // Non-Forge hosts (such as AsarNexus.TestHost.exe) do not carry FreeType.
    if (!IsVerifiedForgeImage(image)) return ERROR_SUCCESS;

    AcquireSRWLockExclusive(&startupGate);
    if (localInstalled.load(std::memory_order_acquire)) {
        ReleaseSRWLockExclusive(&startupGate);
        return ERROR_SUCCESS;
    }

    DWORD result = ERROR_SUCCESS;
    try {
        auto prepared = std::make_unique<NativePatchSet>();
        result = prepared->AllocateNear(image + FreeTypeDecomposeCallRva);
        if (!result) {
            const FreeTypeGuardTarget target{
                image + FreeTypeDecomposeCallRva,
                image + FreeTypeCellOverflowRva,
                reinterpret_cast<OutlineDecomposeFn>(image + FreeTypeOutlineDecomposeRva),
                reinterpret_cast<FindCellFn>(image + FreeTypeFindCellRva)};
            result = PrepareFreeTypeRasterGuardTarget(
                target, ExpectedDecomposeCall, ExpectedOverflowSite, *prepared);
        }
        if (!result) result = prepared->Seal();
        if (!result) {
            // Pre-allocate all containers before suspending sibling threads (avoid NT heap lock deadlock).
            auto regions = prepared->ProtectionRegions({});
            std::vector<HANDLE> threads;
            threads.reserve(1024);

            bool safe = false;
            for (int attempt = 0; attempt < 5; ++attempt) {
                if (SuspendSiblingsForPatch(*prepared, threads)) {
                    safe = true;
                    break;
                }
                ResumeSiblings(threads);
                Sleep(10);
            }
            if (!safe) {
                result = ERROR_BUSY;
            } else {
                if (!prepared->Unchanged()) {
                    result = ERROR_REVISION_MISMATCH;
                } else {
                    for (auto& region : regions) {
                        if (!VirtualProtect(region.address, region.bytes, region.access, &region.previous)) {
                            result = GetLastError();
                            break;
                        }
                        region.changed = true;
                    }
                    if (!result) {
                        result = prepared->Commit();
                        if (!result) {
                            prepared->Retain();
                            localInstalled.store(1, std::memory_order_release);
                        }
                    }
                    for (auto it = regions.rbegin(); it != regions.rend(); ++it) {
                        DWORD ignored{};
                        if (it->changed) (void)VirtualProtect(it->address, it->bytes, it->previous, &ignored);
                    }
                }
                ResumeSiblings(threads);
                if (!result) startupPatchSet = prepared.release();
            }
        }
    } catch (...) {
        result = ERROR_NOT_ENOUGH_MEMORY;
    }
    ReleaseSRWLockExclusive(&startupGate);
    return result;
}

DWORD PrepareFreeTypeRasterGuard(unsigned char* image, NativePatchSet& patches) noexcept {
    uint64_t externalSplits{};
    if (localInstalled.load(std::memory_order_acquire) || QueryDiagnosticsGuardState(externalSplits)) {
        return ERROR_SUCCESS;
    }
    if (!IsVerifiedForgeImage(image)) return ERROR_REVISION_MISMATCH;
    const FreeTypeGuardTarget target{
        image + FreeTypeDecomposeCallRva,
        image + FreeTypeCellOverflowRva,
        reinterpret_cast<OutlineDecomposeFn>(image + FreeTypeOutlineDecomposeRva),
        reinterpret_cast<FindCellFn>(image + FreeTypeFindCellRva)};
    return PrepareFreeTypeRasterGuardTarget(
        target, ExpectedDecomposeCall, ExpectedOverflowSite, patches);
}

void MarkFreeTypeRasterGuardCommitted() noexcept {
    uint64_t externalSplits{};
    if (!QueryDiagnosticsGuardState(externalSplits)) {
        localInstalled.store(1, std::memory_order_release);
    }
}

FreeTypeGuardObservation ObserveFreeTypeRasterGuard() noexcept {
    uint64_t externalSplits{};
    if (QueryDiagnosticsGuardState(externalSplits)) {
        return FreeTypeGuardObservation{
            1u,
            externalSplits + overflowSplits.load(std::memory_order_relaxed)};
    }
    return FreeTypeGuardObservation{
        localInstalled.load(std::memory_order_acquire),
        overflowSplits.load(std::memory_order_relaxed)};
}

} // namespace asar
