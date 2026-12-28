// Crypto module: Forge 12719 and LocalDS derive the default transport key from
// different public inputs. During the native default-key derivation only, the
// DS sees Forge's inputs (AUSAR / FORK / 2828345 / 12719); SHA256, AES-GCM and
// the key setter stay native. Ported unchanged from
// _cleanup/l3-experimental-20261111/Halo5-re-coop/tools/localds-scenario/LocalDS.DefaultCryptoR217.h. The
// breakpoints are removed after 20 seconds.
#include "DsProbe.h"
#include <intrin.h>
#include <cstring>

namespace dsprobe {
namespace {

DWORD derivationTid{};
uint64_t transport{};
volatile LONG success{};

struct Point { uintptr_t rva; unsigned char bytes[10]; unsigned size; };
Point points[] = {
    {0x2818615, {0x48, 0xb8, 0x11, 0x8b, 0x4d, 0x90, 0x80, 0x14, 0xc3, 0x86}, 10},
    {0x2818652, {0xe8, 0x59, 0x26, 0x41, 0xfe}, 5},
    {0x2818669, {0xe8, 0x42, 0x26, 0x41, 0xfe}, 5},
    {0x2818680, {0xe8, 0x1b, 0x26, 0x41, 0xfe}, 5},
    {0x281868e, {0xe8, 0x0d, 0x26, 0x41, 0xfe}, 5},
    {0x28186a5, {0xe8, 0x46, 0x25, 0x41, 0xfe}, 5},
    {0x28186c1, {0xe8, 0x7a, 0x25, 0x41, 0xfe}, 5},
    {0x24f1dd6, {0x79, 0x50}, 2},
};

bool patch(const Point& p, unsigned char expected, unsigned char value) noexcept {
    auto* at = reinterpret_cast<char*>(exeBase + p.rva);
    DWORD old{}, unused{};
    if (!VirtualProtect(at, 1, PAGE_EXECUTE_READWRITE, &old)) return false;
    const bool ok = _InterlockedCompareExchange8(at, static_cast<char>(value), static_cast<char>(expected)) == static_cast<char>(expected);
    FlushInstructionCache(GetCurrentProcess(), at, 1);
    VirtualProtect(at, 1, old, &unused);
    return ok;
}

void restore() noexcept { for (const auto& p : points) patch(p, 0xcc, p.bytes[0]); }

LONG CALLBACK onBreakpoint(EXCEPTION_POINTERS* e) {
    if (e->ExceptionRecord->ExceptionCode != EXCEPTION_BREAKPOINT) return EXCEPTION_CONTINUE_SEARCH;
    auto* c = e->ContextRecord;
    for (const auto& p : points) {
        if (e->ExceptionRecord->ExceptionAddress != reinterpret_cast<void*>(exeBase + p.rva)) continue;
        if (p.rva == 0x24f1dd6) {
            uint64_t caller{};
            ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(c->Rsp + 0x58), &caller, 8, nullptr);
            const bool match = c->Rbx == transport && (c->Rdi & 255) == 0 && GetCurrentThreadId() == derivationTid &&
                               caller == exeBase + 0x281877c;
            log("crypto native-setter-result status=%08x slot=%u callerRva=%llx matchedDefault=%u",
                static_cast<unsigned>(c->Rax), static_cast<unsigned>(c->Rdi) & 255, caller - exeBase, match);
            if (match && !(c->EFlags & 0x80)) InterlockedExchange(&success, 1);
            c->Rip = exeBase + ((c->EFlags & 0x80) ? 0x24f1dd8 : 0x24f1e28);
            return EXCEPTION_CONTINUE_EXECUTION;
        }
        const bool builtin = c->R15 == exeBase + 0x3c4f1a8 && (c->R13 & 255) == 0;
        if (p.rva == 0x2818615) {
            if (builtin && !InterlockedCompareExchange(&success, 0, 0)) {
                derivationTid = GetCurrentThreadId();
                transport = c->R12;
                c->Rax = 0x20a932f3a0855914ull;
                log("crypto default-inputs-begin tid=%lu transport=%p", derivationTid, reinterpret_cast<void*>(transport));
            } else {
                c->Rax = 0x86c31480904d8b11ull;
            }
            c->Rip = exeBase + p.rva + p.size;
            return EXCEPTION_CONTINUE_EXECUTION;
        }
        const bool adapt = builtin && c->R12 == transport && GetCurrentThreadId() == derivationTid &&
                           !InterlockedCompareExchange(&success, 0, 0);
        if (adapt) {
            if (p.rva == 0x2818652 || p.rva == 0x2818669) c->Rax = reinterpret_cast<uint64_t>("AUSAR");
            else if (p.rva == 0x2818680 || p.rva == 0x281868e) c->Rax = reinterpret_cast<uint64_t>("FORK");
            else c->Rax = p.rva == 0x28186a5 ? 2828345 : 12719;
            c->Rip = exeBase + p.rva + p.size;
        } else {
            // Replay the original CALL with its original target and return address.
            int32_t relative{};
            memcpy(&relative, p.bytes + 1, 4);
            c->Rsp -= 8;
            *reinterpret_cast<uint64_t*>(c->Rsp) = exeBase + p.rva + 5;
            c->Rip = exeBase + p.rva + 5 + relative;
        }
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

DWORD WINAPI cleanup(void*) {
    Sleep(20000);
    restore();
    log("crypto restored nativeDefaultInstalled=%ld", success);
    return 0;
}

} // namespace

bool installCrypto() noexcept {
    for (const auto& p : points)
        if (!bytesMatch(p.rva, p.bytes, p.size)) { log("crypto refused guard rva=%llx", p.rva); return false; }
    if (!AddVectoredExceptionHandler(1, onBreakpoint)) return false;
    for (const auto& p : points)
        if (!patch(p, p.bytes[0], 0xcc)) { restore(); return false; }
    const HANDLE thread = CreateThread(nullptr, 0, cleanup, nullptr, 0, nullptr);
    if (!thread) { restore(); return false; }
    CloseHandle(thread);
    log("crypto armed native-default-only");
    return true;
}

} // namespace dsprobe
