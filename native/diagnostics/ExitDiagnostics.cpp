#include "RenderDiagnostics.h"
#include <intrin.h>
#include <vector>
#include <cstring>

extern "C" void WINAPI AsarCaptureProcessExit(DWORD, const void*);
namespace {
using CrtExit = void(__cdecl*)(int);
using ProcessExit = void(WINAPI*)(UINT);
using Terminate = BOOL(WINAPI*)(HANDLE, UINT);
CrtExit crtExit{}, crtImmediate{}; ProcessExit processExit{}; Terminate originalTerminate{};
void __cdecl observeExit(int code) { AsarCaptureProcessExit(static_cast<DWORD>(code), _ReturnAddress()); crtExit(code); }
void __cdecl observeImmediate(int code) { AsarCaptureProcessExit(static_cast<DWORD>(code), _ReturnAddress()); crtImmediate(code); }
void WINAPI observeProcess(UINT code) { AsarCaptureProcessExit(code, _ReturnAddress()); processExit(code); }
BOOL WINAPI observeTerminate(HANDLE process, UINT code) {
    if (GetProcessId(process) == GetCurrentProcessId()) AsarCaptureProcessExit(code, _ReturnAddress());
    return originalTerminate(process, code);
}
struct Slot { void** address; void* before; void* after; DWORD protection; bool changed; };
}
DWORD asar::InstallExitDiagnostics() {
    const auto base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 || dos->e_lfanew > 65536) return ERROR_BAD_EXE_FORMAT;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    const auto size = nt->OptionalHeader.SizeOfImage;
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || size > 256 * 1024 * 1024) return ERROR_BAD_EXE_FORMAT;
    const auto directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!directory.Size || directory.VirtualAddress >= size || directory.Size > size - directory.VirtualAddress) return ERROR_BAD_EXE_FORMAT;
    std::vector<Slot> slots;
    const auto imports = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + directory.VirtualAddress);
    for (size_t i = 0; i < directory.Size / sizeof(*imports) && imports[i].Name; ++i) {
        if (!imports[i].OriginalFirstThunk) continue;
        for (size_t j = 0; j < 65536; ++j) {
            const auto nameAt = imports[i].OriginalFirstThunk + j * sizeof(IMAGE_THUNK_DATA64);
            const auto slotAt = imports[i].FirstThunk + j * sizeof(IMAGE_THUNK_DATA64);
            if (nameAt > size - sizeof(IMAGE_THUNK_DATA64) || slotAt > size - sizeof(IMAGE_THUNK_DATA64)) return ERROR_BAD_EXE_FORMAT;
            const auto entry = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + nameAt)->u1.AddressOfData;
            if (!entry) break;
            if (IMAGE_SNAP_BY_ORDINAL64(entry)) continue;
            if (entry > size - sizeof(IMAGE_IMPORT_BY_NAME)) return ERROR_BAD_EXE_FORMAT;
            const auto name = reinterpret_cast<const char*>(base + entry + 2);
            const auto max = (std::min<DWORD>)(size - static_cast<DWORD>(entry) - 2, 128);
            // Long C++ imports cannot match the short C/Win32 exit names.
            if (strnlen_s(name, max) == max) continue;
            auto address = reinterpret_cast<void**>(base + slotAt); void* hook{};
            if (!strcmp(name, "exit")) { if (crtExit) return ERROR_DUP_NAME; crtExit = reinterpret_cast<CrtExit>(*address); hook = reinterpret_cast<void*>(&observeExit); }
            if (!strcmp(name, "_exit")) { if (crtImmediate) return ERROR_DUP_NAME; crtImmediate = reinterpret_cast<CrtExit>(*address); hook = reinterpret_cast<void*>(&observeImmediate); }
            if (!strcmp(name, "ExitProcess")) { if (processExit) return ERROR_DUP_NAME; processExit = reinterpret_cast<ProcessExit>(*address); hook = reinterpret_cast<void*>(&observeProcess); }
            if (!strcmp(name, "TerminateProcess")) { if (originalTerminate) return ERROR_DUP_NAME; originalTerminate = reinterpret_cast<Terminate>(*address); hook = reinterpret_cast<void*>(&observeTerminate); }
            if (hook) slots.push_back({address, *address, hook, 0, false});
        }
    }
    // Companion hosts may have no termination imports in the main executable.
    // Their managed shutdown is still observed by the collector.
    if (slots.empty()) return 0;
    for (auto& slot : slots) {
        if (!VirtualProtect(slot.address, sizeof(void*), PAGE_READWRITE, &slot.protection)) {
            const auto error = GetLastError();
            for (auto& changed : slots) if (changed.changed) { DWORD ignored{}; VirtualProtect(changed.address, sizeof(void*), PAGE_READWRITE, &ignored); InterlockedExchangePointer(changed.address, changed.before); VirtualProtect(changed.address, sizeof(void*), changed.protection, &ignored); }
            return error;
        }
        InterlockedExchangePointer(slot.address, slot.after); slot.changed = true; DWORD ignored{};
        if (!VirtualProtect(slot.address, sizeof(void*), slot.protection, &ignored)) return GetLastError();
    }
    return 0;
}
