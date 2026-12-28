#pragma once
#include <windows.h>
#include <array>
#include <span>
#include <vector>
#include <cstdint>

namespace asar {
// Prepared before suspending threads; commit/rollback allocate nothing. All
// code writes belong to CampaignBridge's one installation transaction.
struct NativePatch {
    unsigned char* address{};
    std::vector<unsigned char> before, after;
};
struct NativeProtectionRegion {
    unsigned char* address;
    size_t bytes;
    DWORD access, previous;
    bool changed;
};
class NativePatchSet {
    unsigned char* code_{};
    size_t used_{};
    size_t applied_{};
    bool committed_{};
    bool sealed_{};
public:
    std::vector<NativePatch> sites;
    NativePatchSet() = default;
    NativePatchSet(const NativePatchSet&) = delete;
    ~NativePatchSet();
    // Installed hooks outlive injector handles. Call before suspending siblings;
    // hot FreeLibrary is unsupported, so retain the target module until exit.
    static DWORD PinModuleFor(const void* address) noexcept;
    // Aligned 2/8-byte instruction exchange. Preserves RX protection and refuses
    // external writes; useful for reversible choices after bridge publication.
    static DWORD ExchangeInstruction(void* address, size_t bytes, uint64_t before, uint64_t after) noexcept;
    DWORD AllocateNear(unsigned char* image) noexcept;
    unsigned char* Emit(std::span<const unsigned char> bytes);
    DWORD Redirect(unsigned char* site, std::span<const unsigned char> expected,
        const void* destination, bool call = false);
    DWORD Pointer(void** slot, const void* before, const void* after);
    DWORD Seal() noexcept;
    // Build before suspending siblings; no fixed limit on installed adapters.
    std::vector<NativeProtectionRegion> ProtectionRegions(std::span<const NativeProtectionRegion> fixed) const;
    // Seal makes the stub page read-only; a redirect queued after it can only be a mistake.
    bool sealed() const noexcept { return sealed_; }
    bool Unchanged() const noexcept;
    bool Contains(uintptr_t rip) const noexcept;
    bool Overlaps(const unsigned char* address,size_t bytes) const noexcept;
    DWORD Commit() noexcept;
    // Pre-publication only, with entry threads quiesced by the caller.
    // Retain seals publication and rejects subsequent byte restoration.
    DWORD Rollback() noexcept;
    void Retain() noexcept { committed_ = true; }
};
}
