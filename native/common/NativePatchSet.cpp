#include "NativePatchSet.h"
#include <cstring>
#include <limits>
#include <stdexcept>

namespace {
SRWLOCK gExchangeInstructionLock = SRWLOCK_INIT;

bool patchBytesEqual(const unsigned char* address, const unsigned char* expected, size_t size) noexcept {
    __try {
        return memcmp(address, expected, size) == 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool readPointerSafe(void* const* slot, void*& observed) noexcept {
    __try {
        observed = *slot;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool patchRangeWritable(const unsigned char* address, size_t size) noexcept {
    auto cursor = reinterpret_cast<uintptr_t>(address);
    const auto end = cursor + size;
    if (end < cursor) return false;
    while (cursor < end) {
        MEMORY_BASIC_INFORMATION info{};
        if (!VirtualQuery(reinterpret_cast<const void*>(cursor), &info, sizeof(info)) ||
            info.State != MEM_COMMIT || (info.Protect & PAGE_GUARD) ||
            !(info.Protect & (PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
            return false;
        cursor = reinterpret_cast<uintptr_t>(info.BaseAddress) + info.RegionSize;
    }
    return true;
}
}

DWORD asar::NativePatchSet::ExchangeInstruction(void* address, size_t bytes, uint64_t before, uint64_t after) noexcept {
    if (!address || (bytes != 2 && bytes != 8) || (reinterpret_cast<uintptr_t>(address) & (bytes - 1))) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&gExchangeInstructionLock);
    DWORD protection{};
    if (!VirtualProtect(address, bytes, PAGE_EXECUTE_READWRITE, &protection)) {
        const DWORD err = GetLastError();
        ReleaseSRWLockExclusive(&gExchangeInstructionLock);
        return err;
    }
    uint64_t observed{};
    if (bytes == 2) observed = static_cast<uint16_t>(InterlockedCompareExchange16(static_cast<volatile SHORT*>(address),
        static_cast<SHORT>(after), static_cast<SHORT>(before)));
    else observed = static_cast<uint64_t>(InterlockedCompareExchange64(static_cast<volatile LONG64*>(address),
        static_cast<LONG64>(after), static_cast<LONG64>(before)));
    DWORD error = observed == before ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
    if (!error && !FlushInstructionCache(GetCurrentProcess(), address, bytes)) error = GetLastError();
    DWORD unused{};
    if (!VirtualProtect(address, bytes, protection, &unused) && !error) error = GetLastError();
    if (error && observed == before) {
        // A flush/protection failure still owns its write. Undo it only if no
        // other writer changed the instruction; never silently lose ownership.
        DWORD writable{};
        if (VirtualProtect(address, bytes, PAGE_EXECUTE_READWRITE, &writable)) {
            if (bytes == 2) (void)InterlockedCompareExchange16(static_cast<volatile SHORT*>(address), static_cast<SHORT>(before), static_cast<SHORT>(after));
            else (void)InterlockedCompareExchange64(static_cast<volatile LONG64*>(address), static_cast<LONG64>(before), static_cast<LONG64>(after));
            (void)FlushInstructionCache(GetCurrentProcess(), address, bytes);
            (void)VirtualProtect(address, bytes, protection, &unused);
        }
    }
    ReleaseSRWLockExclusive(&gExchangeInstructionLock);
    return error;
}

asar::NativePatchSet::~NativePatchSet() {
    if (code_ && !committed_) VirtualFree(code_, 0, MEM_RELEASE);
}
DWORD asar::NativePatchSet::PinModuleFor(const void* address) noexcept {
    if (!address) return ERROR_INVALID_PARAMETER;
    HMODULE module{};
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(address), &module) ? ERROR_SUCCESS : GetLastError();
}
DWORD asar::NativePatchSet::AllocateNear(unsigned char* image) noexcept {
    if (code_) return ERROR_ALREADY_INITIALIZED;
    const auto center = reinterpret_cast<uintptr_t>(image) & ~uintptr_t(65535);
    for (uintptr_t offset = 65536; offset < 0x70000000; offset += 65536) {
        for (const auto at : {center + offset, center > offset ? center - offset : uintptr_t(0)}) {
            if (at < 65536) continue;
            code_ = static_cast<unsigned char*>(VirtualAlloc(reinterpret_cast<void*>(at), 65536,
                MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
            if (code_) return ERROR_SUCCESS;
        }
    }
    return ERROR_NOT_ENOUGH_MEMORY;
}
unsigned char* asar::NativePatchSet::Emit(std::span<const unsigned char> bytes) {
    const auto at = (used_ + 15) & ~size_t(15);
    if (!code_ || bytes.size() > 65536 - at) throw std::bad_alloc();
    memcpy(code_ + at, bytes.data(), bytes.size()); used_ = at + bytes.size();
    return code_ + at;
}
DWORD asar::NativePatchSet::Redirect(unsigned char* site, std::span<const unsigned char> expected,
    const void* destination, bool call) {
    if(!site || !destination || Overlaps(site,expected.size()))return ERROR_INVALID_PARAMETER;
    // Seal turned the stub page read-only: emitting now would fault on the write.
    if (sealed_) return ERROR_INVALID_STATE;
    if (expected.size() < 5 || expected.size() > 32 || !patchBytesEqual(site, expected.data(), expected.size()))
        return ERROR_REVISION_MISMATCH;
    // An indirect jump preserves RAX, including function return values.
    std::array<unsigned char, 14> stub{0xff,0x25,0,0,0,0};
    const auto target = reinterpret_cast<uintptr_t>(destination); memcpy(stub.data()+6,&target,8);
    try {
        auto entry = Emit(stub);
        const auto delta = reinterpret_cast<intptr_t>(entry) - reinterpret_cast<intptr_t>(site+5);
        if (delta < INT32_MIN || delta > INT32_MAX) return ERROR_ARITHMETIC_OVERFLOW;
        NativePatch patch{site, {expected.begin(),expected.end()}, std::vector<unsigned char>(expected.size(),0x90)};
        patch.after[0] = call ? 0xe8 : 0xe9;
        const auto relative = static_cast<int32_t>(delta); memcpy(patch.after.data()+1,&relative,4);
        sites.push_back(std::move(patch)); return ERROR_SUCCESS;
    } catch (...) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}
DWORD asar::NativePatchSet::Pointer(void** slot, const void* before, const void* after) {
    if(!slot || !before || !after || Overlaps(reinterpret_cast<unsigned char*>(slot),8))return ERROR_INVALID_PARAMETER;
    void* observed{};
    if (!readPointerSafe(slot, observed)) return ERROR_NOACCESS;
    if (observed != before) return ERROR_REVISION_MISMATCH;
    try {
        NativePatch p{reinterpret_cast<unsigned char*>(slot),std::vector<unsigned char>(8),std::vector<unsigned char>(8)};
        memcpy(p.before.data(),&before,8);memcpy(p.after.data(),&after,8);sites.push_back(std::move(p));return 0;
    } catch (...) {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}
DWORD asar::NativePatchSet::Seal() noexcept {
    if (!code_) return sites.empty() ? ERROR_SUCCESS : ERROR_INVALID_STATE;
    DWORD old{};
    if (!VirtualProtect(code_,65536,PAGE_EXECUTE_READ,&old) || !FlushInstructionCache(GetCurrentProcess(),code_,used_)) return GetLastError();
    // Nothing may be emitted after this: the page is read-only and execute-only now. A redirect added later would fault
    // in Emit, which is exactly how a misplaced install step crashed Forge in the main menu.
    sealed_ = true;
    return ERROR_SUCCESS;
}
bool asar::NativePatchSet::Unchanged() const noexcept {
    for (const auto& p : sites) if (!patchBytesEqual(p.address, p.before.data(), p.before.size())) return false;
    return true;
}
std::vector<asar::NativeProtectionRegion> asar::NativePatchSet::ProtectionRegions(std::span<const NativeProtectionRegion> fixed) const {
    std::vector<NativeProtectionRegion> regions(fixed.begin(), fixed.end());
    regions.reserve(regions.size() + sites.size());
    for (const auto& patch : sites)
        regions.push_back({patch.address, patch.before.size(), PAGE_EXECUTE_READWRITE, 0, false});
    return regions;
}
bool asar::NativePatchSet::Contains(uintptr_t rip) const noexcept {
    for (const auto& p : sites) if (rip >= reinterpret_cast<uintptr_t>(p.address) && rip < reinterpret_cast<uintptr_t>(p.address+p.before.size())) return true;
    return false;
}
bool asar::NativePatchSet::Overlaps(const unsigned char* address,size_t bytes) const noexcept {
    const auto at=reinterpret_cast<uintptr_t>(address);if(bytes>UINTPTR_MAX-at)return true;
    for(const auto& p:sites) {
        const auto start=reinterpret_cast<uintptr_t>(p.address);
        if(at<start+p.before.size() && start<at+bytes)return true;
    }
    return false;
}
DWORD asar::NativePatchSet::Commit() noexcept {
    if (applied_ || committed_) return ERROR_ALREADY_INITIALIZED;
    if (!Unchanged()) return ERROR_REVISION_MISMATCH;
    DWORD error{};
    for (const auto& p : sites) {
        if (!patchRangeWritable(p.address, p.after.size())) {
            error = ERROR_NOACCESS;
            break;
        }
        memcpy(p.address,p.after.data(),p.after.size());
        ++applied_;
        if (!FlushInstructionCache(GetCurrentProcess(),p.address,p.after.size())) {
            error = GetLastError();
            break;
        }
    }
    if (error) (void)Rollback();
    return error;
}
DWORD asar::NativePatchSet::Rollback() noexcept {
    if (committed_) return ERROR_INVALID_STATE;
    DWORD error{};
    while (applied_) {
        const auto& patch = sites[--applied_];
        memcpy(patch.address, patch.before.data(), patch.before.size());
        if (!FlushInstructionCache(GetCurrentProcess(), patch.address, patch.before.size())) error = GetLastError();
    }
    committed_=false; return error;
}
