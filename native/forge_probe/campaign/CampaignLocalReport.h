#pragma once
#include <Windows.h>
#include <string>
namespace asar {
class NativePatchSet;
DWORD PrepareCampaignReportReadiness(unsigned char* image, NativePatchSet& patches) noexcept;
void ServiceCampaignLocalReport(bool connected, DWORD nativeUiThread) noexcept;
std::string CampaignLocalReportEvidence();
}
