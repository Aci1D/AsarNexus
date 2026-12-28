#pragma once
#include "AbiContracts.h"
#include "NativePatchSet.h"
#include <windows.h>
#include <cstdint>

namespace asar {

using CoopActiveQueryFn = bool (*)() noexcept;

struct PerfTelemetrySample {
    float fps{};
    float simMs{};
    float renMs{};
    float gpuMs{};
    float serverMs{};
    bool pvs{};
    bool coopActive{};
};

struct PerfOverlayLines {
    char line1[64]{};
    char line2[128]{};
    bool hasLine2{};
};

bool ValidPerfOverlayOptions(const PerfOverlayOptions& opts) noexcept;
void SetPerfOverlayCoopQuery(CoopActiveQueryFn fn) noexcept;
DWORD ConfigurePerfOverlay(const PerfOverlayOptions& opts) noexcept;
bool ShouldTogglePerfOverlayKey(uint32_t vk) noexcept;
uint8_t CyclePerfOverlayMode() noexcept;
uint8_t CurrentPerfOverlayMode() noexcept;
void FormatPerfOverlayLines(uint8_t mode, const PerfTelemetrySample& sample, PerfOverlayLines& out) noexcept;

DWORD PreparePerfOverlay(unsigned char* image, NativePatchSet& patches) noexcept;
void CommitPerfOverlay() noexcept;
void RollbackPerfOverlay() noexcept;
DWORD PerfOverlayRequest(ProbeFrame& frame, unsigned char* image) noexcept;

// Implemented in ForgeProbe.cpp; never invoked from PerfOverlay.cpp so NativeTests links cleanly.
void EnsureCoreWindowSensors() noexcept;

} // namespace asar
