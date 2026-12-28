#pragma once
#include "RenderDiagnostics.h"
#include <cstdint>
#include <string>

namespace asar { struct CampaignObservationIdentity; }

struct CampaignBridgeTelemetryCounters {
    bool active{};
    bool queued{};
    const char* installStep{};
    DWORD installFault{};
    size_t installPatchCount{};
    size_t installRegionCount{};
    uint32_t queuePending{};
    size_t mappedFiles{};
    size_t routeCount{};
    uint32_t opens{};
    uint32_t registryRoutesBound{};
    uint32_t rejected{};
    uint32_t materialSteps{};
    uint32_t materialReleases{};
    uint32_t materialReloads{};
    uint32_t missingMaterialBanks{};
    uint32_t pipelineFailures{};
    uint32_t blendshapeMatches{};
    uint32_t blendshapeReplacements{};
    uint32_t blendshapeFailures{};
    uint32_t missingTagRequests{};
    bool gpuFailureGuardsInstalled{};
    uint32_t campaignRequests{};
    uint32_t variantRequests{};
    uint32_t audioPhase{};
    uint32_t audioFault{};
    uint32_t audioResult{};
    uint32_t audioPackage{};
    uint32_t audioLanguageResult{};
    uint32_t moviePhase{};
    uint32_t movieFault{};
    uint32_t movieOpens{};
    uint32_t resolvedMaps{};
    std::string bootstrapEvidence;
    uint32_t expectedNextMap{UINT32_MAX};
};

namespace asar::campaign {

std::string NarrowUtf8(const std::wstring& value);
void ResolveDiagnosticsCallbacks() noexcept;
asar::CaptureGpu CurrentGpuCallObserver() noexcept;
void RecordBridgeEvent(const char* kind, const std::wstring& path, DWORD error = 0) noexcept;
void RecordOpenedModule(const std::wstring& relative) noexcept;
void RecordInstallLog(const char* stage, DWORD code, bool active) noexcept;
void RecordInstallStageFailure(const char* stage, DWORD error, size_t patches, size_t regions) noexcept;
void ObserveMaterialBank(void* tag, const void* bank, uint32_t phase) noexcept;
void ObserveGpuDeviceInstalled(ID3D12Device* device) noexcept;
void RecordGameFailure(DWORD kind, HRESULT status) noexcept;
void ReportGraphicsCreateTelemetry(
    unsigned char* image,
    uint32_t graphicsCreateRva,
    ID3D12Device* device,
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* originalDesc,
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* requestedDesc,
    HRESULT status,
    bool matched,
    void* returnAddress) noexcept;

std::string BuildBridgeDiagnosticsJson(
    const unsigned char* image,
    const CampaignBridgeTelemetryCounters& counters);
std::string BuildAudioStatusJson(
    uint32_t phase,
    uint32_t fault,
    uint32_t result,
    uint32_t packageId,
    uint32_t languageResult);
std::string BuildMovieStatusJson(
    uint32_t phase,
    uint32_t fault,
    uint32_t opens,
    uint32_t stamp,
    uint32_t imageBytes,
    uint32_t importRva);

void RecordBridgeTransition(
    const char* data,
    uint32_t bytes,
    const asar::CampaignObservationIdentity* identity) noexcept;

void RecordPreloadState(uint32_t current, uint32_t expectedNext, uint32_t target, uint32_t scnr) noexcept;

} // namespace asar::campaign
