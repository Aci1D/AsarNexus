#include "CampaignBridgeRelays.h"
#include "ForgeImageProfile.h"
#include "CampaignBridgeTelemetry.h"
#include "CampaignBootstrap.h"
#include "CampaignPregame.h"
#include "CinematicLetterbox.h"
#include "FacialDeformation.h"
#include "GpuDeferredRelease.h"
#include "RenderLifecycle.h"
#include "UiFontGuard.h"
#include <cstring>
#include <utility>

namespace asar::campaign {
namespace {

unsigned char* allocateNearbyRelay(unsigned char* image, uint32_t nearRva) noexcept {
    SYSTEM_INFO system{};
    GetSystemInfo(&system);
    const auto origin = reinterpret_cast<uintptr_t>(image + nearRva) & ~(static_cast<uintptr_t>(system.dwAllocationGranularity) - 1);
    for (uintptr_t distance = system.dwAllocationGranularity; distance < 0x70000000; distance += system.dwAllocationGranularity) {
        for (const bool above : {true, false}) {
            if (!above && origin <= distance) continue;
            const auto address = above ? origin + distance : origin - distance;
            if (address < reinterpret_cast<uintptr_t>(image)) continue;
            MEMORY_BASIC_INFORMATION info{};
            if (VirtualQuery(reinterpret_cast<void*>(address), &info, sizeof(info)) && info.State == MEM_FREE) {
                if (auto* page = static_cast<unsigned char*>(VirtualAlloc(reinterpret_cast<void*>(address), 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)))
                    return page;
            }
        }
    }
    return nullptr;
}

struct CodeRange { uint32_t rva; size_t bytes; };
constexpr CodeRange kProtectedCodeRanges[] = {
    {asar::RenderSwapRva, asar::RenderSwapBytes},
    {SetNameRva, 13},
    {asar::CinematicOverlayCallRva, 5},
    {asar::FacialAllocationCallRva, 5},
    {asar::FacialSubmitCallRva, 5},
    {asar::ResourceResultRva, asar::ResourceResultBytes},
    {asar::TimestampMapResultRva, asar::TimestampMapResultBytes},
    {ModuleErrorRva, 14},
    {MaterialBankRva, 5},
    {MaterialResolveRva, 5},
    {MaterialReloadRva, 5},
    {0x2a05ba1, 5},
    {0x2a0aa6e, 5},
    {0x8730b0, 5},
    {0x155d230, 16},
    {MaterialStepRva, 5},
};

} // namespace

void EmitAbsJump64(unsigned char* at, const void* target) noexcept {
    at[0] = 0x48; at[1] = 0xb8;
    const auto address = reinterpret_cast<uint64_t>(target);
    memcpy(at + 2, &address, 8);
    at[10] = 0xff; at[11] = 0xe0;
}

void BridgeRelayPages::freeUnpublished() noexcept {
    if (unwindRegistered && material) { asar::UnregisterGpuFailureGuardUnwind(material); unwindRegistered = false; }
    if (trampoline) { VirtualFree(trampoline, 0, MEM_RELEASE); trampoline = nullptr; }
    if (reporter) { VirtualFree(reporter, 0, MEM_RELEASE); reporter = nullptr; }
    if (material) { VirtualFree(material, 0, MEM_RELEASE); material = nullptr; }
}

bool VerifyCampaignBridgeProfile(unsigned char*& outImage, std::wstring& outPackageDir) {
    outImage = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (outPackageDir.empty()) {
        wchar_t path[32768]{};
        const auto count = GetModuleFileNameW(nullptr, path, 32768);
        if (!count || count >= 32768) return false;
        std::wstring directory(path);
        for (auto& ch : directory) {
            if (ch == L'\\') ch = L'/';
            if (ch >= L'A' && ch <= L'Z') ch += L'a' - L'A';
        }
        const auto slash = directory.find_last_of(L'/');
        if (slash == std::wstring::npos) return false;
        directory.resize(slash);
        outPackageDir = std::move(directory);
    }
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(outImage);
    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(outImage + dos->e_lfanew);
    constexpr unsigned char setter[]{0x48,0x89,0x5c,0x24,0x18,0x57,0x48,0x81,0xec,0x40,0x01,0,0};
    constexpr unsigned char queue[]{0x48,0x89,0x5c,0x24,0x10,0x48,0x89,0x6c,0x24,0x18,0x56,0x57,0x41,0x56,0x48,0x83,0xec,0x20};
    constexpr unsigned char main[]{0x40,0x53,0x48,0x83,0xec,0x30,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff,0xe8,0x1c,0x39,0xdb,0xff};
    constexpr unsigned char failure[]{0x48,0x81,0xec,0x68,0x02,0,0,0x48,0x8b,0x05,0x22,0xf8,0xd5,0x03};
    constexpr unsigned char materialTail[]{0x48,0x8d,0x4d,0x77,0xe8,0xec,0xda,0xb3,0xff,0x84,0xc0,0x74,0x21,0xe9,0x63,0xfe,0xff,0xff};
    constexpr unsigned char materialFirst[]{0x48,0x8d,0x55,0x7f,0x48,0x8d,0x4d,0x0f,0xe8,0xf7,0xe1,0xb3,0xff};
    constexpr unsigned char graphicsCall[]{0xff,0x50,0x50,0x85,0xc0,0x78,0x06,0x49,0x83,0x3e,0,0x75,0x33};
    constexpr unsigned char bankCall[]{0xe8,0x5b,0x0d,0,0}, resolveCall[]{0xe8,0x3a,0x6e,0x42,0x01}, reloadCall[]{0xe8,0x78,0xfb,0xff,0xff};
    constexpr unsigned char markFirst[]{0xe8,0x8a,0x90,0xfe,0xff}, markSecond[]{0xe8,0xbd,0x41,0xfe,0xff};
    constexpr unsigned char updateCall[]{0xe8,0xab,0x63,0xff,0xff};
    constexpr unsigned char descriptorCheck[]{0x83,0xb9,0x4c,0x11,0,0,0xff,0x0f,0x95,0xc0,0xc3};
    return asar::VerifyForgePeHeaders(outImage) &&
        nt->FileHeader.Machine == IMAGE_FILE_MACHINE_AMD64 &&
        !memcmp(outImage + SetNameRva, setter, sizeof(setter)) && !memcmp(outImage + 0x883690, queue, sizeof(queue)) &&
        !memcmp(outImage + 0xacfd60, main, sizeof(main)) && !memcmp(outImage + ModuleErrorRva, failure, sizeof(failure)) &&
        !memcmp(outImage + 0x15c755b, materialTail, sizeof(materialTail)) && !memcmp(outImage + 0x15c739c, materialFirst, sizeof(materialFirst)) &&
        !memcmp(outImage + MaterialBankRva, bankCall, sizeof(bankCall)) && !memcmp(outImage + MaterialResolveRva, resolveCall, sizeof(resolveCall)) &&
        !memcmp(outImage + MaterialReloadRva, reloadCall, sizeof(reloadCall)) &&
        !memcmp(outImage + 0x2a05ba1, markFirst, sizeof(markFirst)) && !memcmp(outImage + 0x2a0aa6e, markSecond, sizeof(markSecond)) &&
        !memcmp(outImage + 0x8730b0, updateCall, sizeof(updateCall)) &&
        !memcmp(outImage + 0x1101d50, descriptorCheck, sizeof(descriptorCheck)) &&
        !memcmp(outImage + GraphicsCreateRva, graphicsCall, sizeof(graphicsCall)) &&
        !strcmp(reinterpret_cast<char*>(outImage + 54192600), "game_start");
}

DWORD PrepareBridgeRelays(
    const BridgeInstallContext& ctx,
    DWORD64 resourceBase,
    const RUNTIME_FUNCTION& resourceFrame,
    const RUNTIME_FUNCTION& timestampFrame,
    std::array<unsigned char, asar::ResourceResultBytes>& resourceJump,
    std::array<unsigned char, asar::TimestampMapResultBytes>& timestampJump,
    BridgeRelayPages& out) {
    unsigned char* image = ctx.image;
    out.trampoline = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!out.trampoline) return GetLastError();
    memcpy(out.trampoline, image + SetNameRva, 13);
    EmitAbsJump64(out.trampoline + 13, image + SetNameRva + 13);
    out.reporter = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!out.reporter) { const auto e = GetLastError(); out.freeUnpublished(); return e; }
    memcpy(out.reporter, image + ModuleErrorRva, 7);
    out.reporter[7] = 0x48; out.reporter[8] = 0xa1;
    const auto cookie = reinterpret_cast<uint64_t>(image + ModuleErrorRva + 14 + 0x3d5f822);
    memcpy(out.reporter + 9, &cookie, 8);
    constexpr unsigned char indirect[]{0xff, 0x25, 0, 0, 0, 0};
    memcpy(out.reporter + 17, indirect, 6);
    const auto continuation = reinterpret_cast<uint64_t>(image + ModuleErrorRva + 14);
    memcpy(out.reporter + 23, &continuation, 8);
    out.material = allocateNearbyRelay(image, MaterialStepRva);
    if (!out.material) { out.freeUnpublished(); return ERROR_NOT_ENOUGH_MEMORY; }
    EmitAbsJump64(out.material, reinterpret_cast<const void*>(ctx.hooks.advanceMaterial));
    EmitAbsJump64(out.material + 16, reinterpret_cast<const void*>(ctx.hooks.materialBank));
    EmitAbsJump64(out.material + 32, reinterpret_cast<const void*>(ctx.hooks.resolveMaterialBank));
    EmitAbsJump64(out.material + 48, reinterpret_cast<const void*>(ctx.hooks.reloadMaterial));
    EmitAbsJump64(out.material + 64, reinterpret_cast<const void*>(&CampaignMarkUi));
    EmitAbsJump64(out.material + 80, reinterpret_cast<const void*>(&CampaignUpdateUi));
    EmitAbsJump64(out.material + 96, reinterpret_cast<const void*>(&asar::RenderCinematicOverlay));
    EmitAbsJump64(out.material + 112, reinterpret_cast<const void*>(&asar::AllocateFacialOutput));
    constexpr unsigned char facialArgs[]{0x4c, 0x89, 0xf1, 0x48, 0x89, 0xf2, 0x41, 0x89, 0xf8};
    memcpy(out.material + 128, facialArgs, sizeof(facialArgs));
    EmitAbsJump64(out.material + 128 + sizeof(facialArgs), reinterpret_cast<const void*>(&asar::CompleteFacialDeformation));
    if (!asar::BuildGpuFailureGuardThunks(out.material,
            reinterpret_cast<uintptr_t>(image + asar::ResourceResultRva + asar::ResourceResultBytes),
            reinterpret_cast<uintptr_t>(image + 0x157ab4d), reinterpret_cast<uintptr_t>(image + 0x2a5cb58),
            reinterpret_cast<uintptr_t>(image + asar::TimestampMapResultRva + asar::TimestampMapResultBytes),
            reinterpret_cast<uintptr_t>(image + 0x15dd267)) ||
        !asar::BuildGpuFailureGuardPatch(resourceJump.data(), resourceJump.size(), reinterpret_cast<uintptr_t>(out.material + asar::ResourceGuardOffset)) ||
        !asar::BuildGpuFailureGuardPatch(timestampJump.data(), timestampJump.size(), reinterpret_cast<uintptr_t>(out.material + asar::TimestampGuardOffset))) {
        out.freeUnpublished();
        return ERROR_INVALID_ADDRESS;
    }
    if (const auto unwind = asar::RegisterGpuFailureGuardUnwind(out.material, resourceBase, resourceFrame, timestampFrame)) {
        out.freeUnpublished();
        return unwind;
    }
    out.unwindRegistered = true;
    ResolveDiagnosticsCallbacks();
    DWORD unused{};
    if (!VirtualProtect(out.trampoline, 64, PAGE_EXECUTE_READ, &unused) ||
        !VirtualProtect(out.reporter, 64, PAGE_EXECUTE_READ, &unused) ||
        !VirtualProtect(out.material, 4096, PAGE_EXECUTE_READ, &unused)) {
        const auto e = GetLastError();
        out.freeUnpublished();
        return e;
    }
    FlushInstructionCache(GetCurrentProcess(), out.trampoline, 64);
    FlushInstructionCache(GetCurrentProcess(), out.reporter, 64);
    FlushInstructionCache(GetCurrentProcess(), out.material, asar::GpuGuardCodeBytes);
    return ERROR_SUCCESS;
}

bool HasOverlappingExistingBridgeSite(const unsigned char* image, const asar::NativePatchSet& patches) noexcept {
    const std::pair<uint32_t, size_t> existingSites[]{
        {SetNameRva,13},{ModuleErrorRva,14},{CreateFileRva,8},{AttributesRva,8},{DebugRva,8},
        {MaterialStepRva,5},{MaterialBankRva,5},{MaterialResolveRva,5},{MaterialReloadRva,5},
        {asar::PregameStatusCallRva,5},{asar::PregameStartCallRva,5},{asar::PregameStubRva,16},
        {asar::RenderSwapRva,asar::RenderSwapBytes},{asar::ResourceResultRva,asar::ResourceResultBytes},
        {asar::TimestampMapResultRva,asar::TimestampMapResultBytes},{asar::CinematicOverlayCallRva,5},
        {asar::FacialAllocationCallRva,5},{asar::FacialSubmitCallRva,5},
        {0x2a05ba1,5},{0x2a0aa6e,5},{0x8730b0,5},{0x155d230,16},{0x38f47b8,8},{0x46c0368,8},
        {asar::GpuDestroyRva,16},{asar::GpuFrameEndCallRva,5},{asar::GpuFrameEndStubRva,16},
        {asar::UiFontSetCallRva,5},{asar::UiFontCallRva,5},{asar::UiFontGraphCallRva,5},
        {asar::UiFontSetStubRva,16},{asar::UiFontStubRva,16},{asar::UiFontGraphStubRva,16}};
    for (const auto& [rva, bytes] : existingSites) {
        if (patches.Overlaps(image + rva, bytes)) return true;
    }
    return false;
}

bool RipInProtectedBridgeRange(unsigned char* image, uintptr_t rip, const asar::NativePatchSet& patches) noexcept {
    if (patches.Contains(rip) ||
        asar::CampaignPregamePatchContains(reinterpret_cast<uintptr_t>(image), rip) ||
        asar::GpuDeferredReleasePatchContains(reinterpret_cast<uintptr_t>(image), rip) ||
        asar::UiFontGuardPatchContains(reinterpret_cast<uintptr_t>(image), rip)) {
        return true;
    }
    for (const auto& range : kProtectedCodeRanges) {
        const auto start = reinterpret_cast<uintptr_t>(image + range.rva);
        if (rip >= start && rip < start + range.bytes) return true;
    }
    return false;
}

std::vector<asar::NativeProtectionRegion> BuildBridgeProtectionRegions(
    unsigned char* image,
    void** d3dTable,
    const asar::NativePatchSet& patches) {
    const auto fixedRegions = std::to_array<asar::NativeProtectionRegion>({
        {image + SetNameRva, 13, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::PregameStatusCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::PregameStartCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::PregameStubRva, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::RenderSwapRva, asar::RenderSwapBytes, PAGE_EXECUTE_READWRITE, 0, false},
        {image + 0x3284d00, sizeof(void*), PAGE_READWRITE, 0, false},
        {image + asar::ResourceResultRva, asar::ResourceResultBytes, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::TimestampMapResultRva, asar::TimestampMapResultBytes, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::CinematicOverlayCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + 0x15f1000, 4096, PAGE_EXECUTE_READWRITE, 0, false},
        {image + ModuleErrorRva, 14, PAGE_EXECUTE_READWRITE, 0, false},
        {image + (DebugRva & ~4095u), 4096, PAGE_READWRITE, 0, false},
        {image + (MaterialStepRva & ~4095u), 4096, PAGE_EXECUTE_READWRITE, 0, false},
        {reinterpret_cast<unsigned char*>(d3dTable + 10), 18 * sizeof(void*), PAGE_READWRITE, 0, false},
        {image + 0x6cb5000, 4096, PAGE_READWRITE, 0, false},
        {image + 0x2a05000, 4096, PAGE_EXECUTE_READWRITE, 0, false},
        {image + 0x2a0a000, 4096, PAGE_EXECUTE_READWRITE, 0, false},
        {image + 0x873000, 4096, PAGE_EXECUTE_READWRITE, 0, false},
        {image + 0x38f4000, 4096, PAGE_READWRITE, 0, false},
        {image + 0x46c0000, 4096, PAGE_READWRITE, 0, false},
        {image + 0x155d230, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::GpuDestroyRva, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::GpuFrameEndCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::GpuFrameEndStubRva, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontSetCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontGraphCallRva, 5, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontSetStubRva, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontStubRva, 16, PAGE_EXECUTE_READWRITE, 0, false},
        {image + asar::UiFontGraphStubRva, 16, PAGE_EXECUTE_READWRITE, 0, false}});
    return patches.ProtectionRegions(fixedRegions);
}

} // namespace asar::campaign
