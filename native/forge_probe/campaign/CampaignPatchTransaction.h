#pragma once
#include "ForgeImageProfile.h"
#include <windows.h>
#include <d3d12.h>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace asar { struct MovieInput; }

namespace asar::campaign {

inline constexpr uint32_t ImageSize = asar::kForgeImageSize, ImageStamp = asar::kForgeImageTimestamp;
inline constexpr uint32_t SetNameRva = 0x11026d0, QueueMapRva = 0x59ed8c0, QueueFlagRva = 0x59b7880;
inline constexpr uint32_t CreateFileRva = 0x3284aa8, AttributesRva = 0x3284a80;
inline constexpr uint32_t ModuleErrorRva = 0xa5bcf0, DebugRva = 0x32849e0;
inline constexpr uint32_t MaterialStepRva = 0x15c755f;
inline constexpr uint32_t MaterialBankRva = 0x15c76c0, MaterialResolveRva = 0x15c7831, MaterialReloadRva = 0x15c7c93;
inline constexpr uint32_t GraphicsCreateRva = 0x157d5f0, GraphicsDeviceRva = 0x6141c40;
inline constexpr size_t DescriptorBytes = 0x1178, NameOffset = 0x1048, IdOffset = 0x114c;

using BridgeSetterFn = void(__fastcall*)(void*, const char*, bool);
using BridgeOpenFn = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, DWORD, LPCREATEFILE2_EXTENDED_PARAMETERS);
using BridgeAttributesFn = BOOL(WINAPI*)(LPCWSTR, GET_FILEEX_INFO_LEVELS, LPVOID);
using BridgeModuleErrorFn = void(__fastcall*)(void*, const unsigned char*);
using BridgeDebugFn = void(WINAPI*)(LPCSTR);
using BridgeCampaignMapFn = bool(__fastcall*)(void*, void*);
using BridgeResourceFn = bool(__fastcall*)(void*, void*, const char*);
using BridgeGraphicsCreateFn = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_GRAPHICS_PIPELINE_STATE_DESC*, REFIID, void**);
using BridgeCommittedCreateFn = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_HEAP_PROPERTIES*, D3D12_HEAP_FLAGS,
    const D3D12_RESOURCE_DESC*, D3D12_RESOURCE_STATES, const D3D12_CLEAR_VALUE*, REFIID, void**);

struct BridgeHookTargets {
    BridgeSetterFn setMap{};
    BridgeModuleErrorFn moduleError{};
    BridgeDebugFn debugMessage{};
    BridgeOpenFn openAsset{};
    BridgeAttributesFn attributesAsset{};
    BridgeCampaignMapFn campaignMap{};
    BridgeResourceFn resource{};
    bool(__fastcall* advanceMaterial)(void*){};
    void*(__fastcall* materialBank)(void*){};
    void*(__fastcall* resolveMaterialBank)(void*, uint32_t){};
    void(__fastcall* reloadMaterial)(void*){};
    BridgeCommittedCreateFn createCommitted{};
    BridgeGraphicsCreateFn createGraphics{};
};

struct BridgeOriginalSlots {
    BridgeSetterFn* setter{};
    BridgeOpenFn* open{};
    BridgeAttributesFn* attributes{};
    BridgeModuleErrorFn* moduleError{};
    BridgeDebugFn* debug{};
    BridgeCampaignMapFn* campaignMap{};
    BridgeResourceFn* resource{};
    BridgeGraphicsCreateFn* graphics{};
    BridgeCommittedCreateFn* committedCreate{};
};

struct BridgeInstallProgress {
    const char* step{"idle"};
    DWORD fault{};
    size_t patchCount{};
    size_t regionCount{};
};

struct BridgeInstallContext {
    unsigned char* image{};
    std::wstring* packageDirectory{};
    std::atomic<bool>* active{};
    std::atomic<bool>* gpuFailureGuardsInstalled{};
    BridgeHookTargets hooks{};
    BridgeOriginalSlots originals{};
    DWORD (*collectMovieInputs)(std::vector<asar::MovieInput>& out){};
    BridgeInstallProgress* progress{};
};

bool VerifyCampaignBridgeProfile(unsigned char*& outImage, std::wstring& outPackageDir);
DWORD RunCampaignBridgeInstall(const BridgeInstallContext& ctx);

} // namespace asar::campaign
