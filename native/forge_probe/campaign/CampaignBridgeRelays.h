#pragma once
#include "CampaignPatchTransaction.h"
#include "GpuFailureGuards.h"
#include "NativePatchSet.h"
#include <array>
#include <string>
#include <vector>

namespace asar::campaign {

struct BridgeRelayPages {
    unsigned char* trampoline{};
    unsigned char* reporter{};
    unsigned char* material{};
    bool unwindRegistered{};
    void freeUnpublished() noexcept;
};

void EmitAbsJump64(unsigned char* at, const void* target) noexcept;

bool VerifyCampaignBridgeProfile(unsigned char*& outImage, std::wstring& outPackageDir);

DWORD PrepareBridgeRelays(
    const BridgeInstallContext& ctx,
    DWORD64 resourceBase,
    const RUNTIME_FUNCTION& resourceFrame,
    const RUNTIME_FUNCTION& timestampFrame,
    std::array<unsigned char, asar::ResourceResultBytes>& resourceJump,
    std::array<unsigned char, asar::TimestampMapResultBytes>& timestampJump,
    BridgeRelayPages& out);

bool HasOverlappingExistingBridgeSite(const unsigned char* image, const asar::NativePatchSet& patches) noexcept;

bool RipInProtectedBridgeRange(unsigned char* image, uintptr_t rip, const asar::NativePatchSet& patches) noexcept;

std::vector<asar::NativeProtectionRegion> BuildBridgeProtectionRegions(
    unsigned char* image,
    void** d3dTable,
    const asar::NativePatchSet& patches);

} // namespace asar::campaign
