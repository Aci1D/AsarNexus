#include "SoundTagGuard.h"

#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::sounds;

uintptr_t base{};
using Lookup = uintptr_t(__fastcall*)(const uint32_t*, uint32_t);
Lookup originalLookup{};
std::atomic<bool> installed{};
std::atomic<uint32_t> refused{}, kept{}, unreadable{};
std::atomic<uint32_t> lastHandle{UINT32_MAX}, lastIdentifier{}, lastVtable{};

bool readBytes(uintptr_t address, void* output, size_t count) noexcept {
    if (!address) return false;
    __try {
        memcpy(output, reinterpret_cast<const void*>(address), count);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template<typename T> bool read(uintptr_t address, T& value) noexcept {
    return readBytes(address, &value, sizeof(value));
}

uintptr_t nativeLookup(const uint32_t* handle, uint32_t group, bool& fault) noexcept {
    __try {
        return originalLookup(handle, group);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        fault = true;
        return 0;
    }
}

void recordRefusal(uint32_t tag, const DefinitionCheck& result) noexcept {
    ++refused;
    if (result.verdict == Verdict::Unreadable) ++unreadable;
    lastHandle.store(tag);
    lastIdentifier.store(result.identifier);
    const auto rva = result.vtable >= base ? result.vtable - base : UINTPTR_MAX;
    lastVtable.store(rva <= UINT32_MAX ? static_cast<uint32_t>(rva) : 0);
}

uintptr_t __fastcall lookup(const uint32_t* handle, uint32_t group) noexcept {
    const auto incoming = GetLastError();
    uint32_t tag = UINT32_MAX;
    uintptr_t definition{};
    DefinitionCheck result{Verdict::Mismatch};
    if (!read(reinterpret_cast<uintptr_t>(handle), tag)) {
        result.verdict = Verdict::Unreadable;
    } else if (group == SoundGroup && tag != UINT32_MAX) {
        bool fault = false;
        definition = nativeLookup(&tag, group, fault);
        if (definition) {
            result = CheckDefinition(base, tag, definition);
        } else if (!fault) {
            SetLastError(incoming);
            return 0;
        } else {
            result.verdict = Verdict::Unreadable;
        }
    }
    if (result.verdict == Verdict::Sound) {
        ++kept;
    } else {
        recordRefusal(tag, result);
        definition = 0;
    }
    SetLastError(incoming);
    return definition;
}
}

asar::sounds::DefinitionCheck asar::sounds::CheckDefinition(uintptr_t image, uint32_t tag, uintptr_t definition) noexcept {
    const auto index = static_cast<uintptr_t>(tag >> 15);
    if (!image || !definition || tag == UINT32_MAX || index >= 0x15400) return {Verdict::Mismatch};
    uintptr_t pool{}, storage{};
    uint64_t stride{};
    uint32_t rows{};
    if (!read(image + TagPoolRva, pool) || !pool ||
        !read(pool + 0x20, stride) || !read(pool + 0x4c, rows) || !read(pool + 0x58, storage) || !storage)
        return {Verdict::Unreadable};
    if (stride != RowBytes || index >= rows) return {Verdict::Mismatch};

    const auto row = storage + index * RowBytes;
    uint32_t rowHandle{}, groupName{};
    uintptr_t group{}, root{};
    if (!read(row, rowHandle) || !read(row + 0x20, group) || !read(row + 0x28, root))
        return {Verdict::Unreadable};
    if (rowHandle != tag || !group || root != definition) return {Verdict::Mismatch};
    if (!read(group + 0x0c, groupName)) return {Verdict::Unreadable};
    if (groupName != SoundGroup) return {Verdict::Mismatch};

    // The consumer can reach the second bank reference's +0x1c field.
    unsigned char rootBytes[0x70];
    if (!readBytes(definition, rootBytes, sizeof(rootBytes))) return {Verdict::Unreadable};
    DefinitionCheck result{Verdict::Mismatch};
    uint32_t rootHandle{};
    memcpy(&result.vtable, rootBytes, sizeof(result.vtable));
    memcpy(&result.identifier, rootBytes + 8, sizeof(result.identifier));
    memcpy(&rootHandle, rootBytes + 0x0c, sizeof(rootHandle));
    if (result.vtable == image + SoundVtableRva && rootHandle == tag) result.verdict = Verdict::Sound;
    return result;
}

DWORD asar::PrepareSoundTagGuard(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (originalLookup) return ERROR_ALREADY_INITIALIZED;
    constexpr unsigned char entry[]{
        0x44,0x88,0x4c,0x24,0x20,0x89,0x54,0x24,0x10,0x55,0x57,0x48,0x8d,0x6c,0x24,0xc9};
    constexpr unsigned char nativeEntry[]{
        0x40,0x55,0x57,0x48,0x83,0xec,0x48,0x4c,0x8b,0x05,0xd2,0xb9,0x21,0x04,0x8b,0xea};
    unsigned char actual[16]{};
    const auto address = reinterpret_cast<uintptr_t>(image);
    if (!readBytes(address + SoundStartRva, actual, sizeof(actual)) || memcmp(actual, entry, sizeof(entry)) ||
        !readBytes(address + LookupRva, actual, sizeof(actual)) || memcmp(actual, nativeEntry, sizeof(nativeEntry)))
        return ERROR_REVISION_MISMATCH;
    constexpr unsigned char call[]{0xe8,0x5c,0x1c,0xf6,0x01};
    static_assert(CallRva + sizeof(call) + 0x01f61c5c == LookupRva);
    if (const auto error = patches.Redirect(image + CallRva, call, reinterpret_cast<const void*>(&lookup), true))
        return error;
    base = address;
    originalLookup = reinterpret_cast<Lookup>(image + LookupRva);
    return ERROR_SUCCESS;
}

void asar::CommitSoundTagGuard() noexcept { if (originalLookup) installed.store(true); }
void asar::RollbackSoundTagGuard() noexcept {
    installed.store(false);
    base = 0;
    originalLookup = nullptr;
}

asar::sounds::Status asar::ObserveSoundTagGuard() noexcept {
    return {installed.load(), refused.load(), kept.load(), unreadable.load(),
        lastHandle.load(), lastIdentifier.load(), lastVtable.load()};
}

std::string asar::SoundTagGuardEvidence() {
    const auto status = ObserveSoundTagGuard();
    char text[320]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"refused\":%u,\"kept\":%u,\"unreadable\":%u,"
            "\"lastHandle\":\"%08X\",\"lastIdentifier\":\"%08X\",\"lastVtable\":\"+%X\"}",
            status.available, status.refused, status.kept, status.unreadable,
            status.lastHandle, status.lastIdentifier, status.lastVtable) <= 0) return "{}";
    return text;
}
