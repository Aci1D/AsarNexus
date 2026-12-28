#pragma once

#ifndef ASAR_HIGH_RES_FXAA_THRESHOLD
#define ASAR_HIGH_RES_FXAA_THRESHOLD 0
#endif

#include <windows.h>
#include <cstdint>
namespace asar {
class NativePatchSet;

inline constexpr uint32_t Ui4kAssetGateFnRva = 0x1cae830u;
inline constexpr uint32_t Ui4kAssetDisableFlagRva = 0x63efb35u;
inline constexpr uint32_t Ui4kAssetForceFlagRva = 0x63efb36u;
inline constexpr uint32_t WpfRequestedModeRva = 0x620c1d0u;
inline constexpr uint32_t WpfActiveModeRva = 0x488c7a0u;

struct Ui4kAssetGatePatch {
    unsigned char* image{};
    unsigned char before{};
    bool prepared{};
    bool applied{};
};

struct Ui4kAssetGateState {
    uint32_t installed;
    uint8_t beforeFlag;
    uint8_t currentFlag;
    uint8_t forceFlag;
    uint32_t wpfRequested;
    uint32_t wpfActive;
};

DWORD PrepareUi4kAssetGate(unsigned char* image, Ui4kAssetGatePatch& patch) noexcept;
bool Ui4kAssetGateUnchanged(const Ui4kAssetGatePatch& patch) noexcept;
// The bridge serializes commit and rollback while sibling threads are suspended.
DWORD CommitUi4kAssetGate(Ui4kAssetGatePatch& patch) noexcept;
DWORD RollbackUi4kAssetGate(Ui4kAssetGatePatch& patch) noexcept;
Ui4kAssetGateState ObserveUi4kAssetGate() noexcept;

DWORD PrepareHighResFxaaThreshold(unsigned char* image, NativePatchSet& patches);
void CommitHighResFxaaThreshold() noexcept;
void RollbackHighResFxaaThreshold() noexcept;
bool HasPendingGraphicsSettingsWork() noexcept;
bool ShouldNormalizeColdStartFxaa(int32_t width, int32_t aaMode) noexcept;
DWORD PrepareGraphicsSettings(unsigned char* image) noexcept;
void CommitGraphicsSettings() noexcept;
DWORD RollbackGraphicsSettings() noexcept;
void ServiceGraphicsSettings(bool onRenderFrame = false) noexcept;
DWORD RequestGraphicsResolution(uint32_t height) noexcept;
struct GraphicsResolutionState { uint32_t phase, fault, width, height; };
GraphicsResolutionState ObserveGraphicsResolution() noexcept;
struct GraphicsSettingsState { uint32_t phase, fault, deferred, completed, contextThreads; DWORD thread; };
GraphicsSettingsState ObserveGraphicsSettings() noexcept;
}
