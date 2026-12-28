#pragma once
#include "AbiContracts.h"
#include "NativePatchSet.h"
#include <string>
namespace asar::display {
inline constexpr bool IsPresetResolutionHeight(uint32_t height) noexcept {
    return height == 720 || height == 900 || height == 1080 || height == 1440 || height == 2160;
}
enum class WindowResizeStep : uint8_t { Wait, Publish, DeferToCurrentWindow, Fail };
inline constexpr bool IsDeferrableWindowResizeFault(uint32_t error) noexcept {
    return error==ERROR_NOT_SUPPORTED || error==ERROR_NOT_READY;
}
inline constexpr WindowResizeStep EvaluateWindowResizeStep(
    uint32_t windowPhase,uint32_t windowFault,
    uint32_t renderWidth,uint32_t renderHeight,uint32_t requestedHeight) noexcept
{
    if(windowPhase==4)
        return IsDeferrableWindowResizeFault(windowFault)?WindowResizeStep::DeferToCurrentWindow:WindowResizeStep::Fail;
    if(windowPhase==3 && renderWidth==requestedHeight*16/9 && renderHeight==requestedHeight)
        return WindowResizeStep::Publish;
    return WindowResizeStep::Wait;
}
}
namespace asar {
DWORD ConfigureCampaignDisplay(const DisplayOptions& options) noexcept;
DWORD PrepareCampaignDisplay(unsigned char* image, NativePatchSet& patches);
void CommitCampaignDisplay() noexcept;
void RollbackCampaignDisplay() noexcept;
void ServiceCampaignDisplay() noexcept;
DWORD RequestCampaignDisplayWindowFallback() noexcept;
std::string CampaignDisplayEvidence();
// Runtime publishes the verified native settings script on the existing UI tick.
DWORD SetCampaignDisplayScript(uintptr_t root, uintptr_t original, uint32_t length,
    const unsigned char* replacement, uint32_t replacementLength) noexcept;
}
