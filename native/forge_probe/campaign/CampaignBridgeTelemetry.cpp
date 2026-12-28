#include "CampaignBridgeTelemetry.h"
#include <shlobj.h>
#include <objbase.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <set>
#include <sstream>
#include <vector>

#include "RenderLifecycle.h"
#include "CinematicLetterbox.h"
#include "FacialDeformation.h"
#include "BlendshapeShader.h"
#include "GpuDeferredRelease.h"
#include "MaterialPinStreaming.h"
#include "PipelineLibrary.h"
#include "SoundTagGuard.h"
#include "ScriptedSoundGuard.h"
#include "FlockGuard.h"
#include "ShieldVitalityGuard.h"
#include "CoopNetworkModuleBinding.h"
#include "CoopSimulationCompat.h"
#include "AiDialogueSwitch.h"
#include "AsyncTextureUpload.h"
#include "FreeTypeRasterGuard.h"
#include "CampaignDisplay.h"
#include "CampaignDownedInput.h"
#include "CampaignScanInput.h"
#include "CampaignSuccessor.h"
#include "CampaignMovies.h"
#include "CampaignDialogueBanks.h"
#include "CampaignRequestIdentity.h"
#include "InflateAccel.h"

namespace {

SRWLOCK gEventsLock = SRWLOCK_INIT;
std::atomic<uint32_t> gDropped{0};
std::vector<std::string> gEvents;
std::set<std::wstring> gOpenedModules;

using RecordFn = void(WINAPI*)(DWORD, DWORD);
RecordFn gRecordGame{};
asar::CaptureGraphics gCaptureGraphics{};
asar::CaptureMaterial gCaptureMaterial{};
asar::CaptureEngine gCaptureEngine{};
std::atomic<asar::CaptureGpu> gCaptureGpu{};

template<typename T>
bool readState(const void* address, T& value) noexcept {
    SIZE_T returned{};
    return ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(T), &returned) && returned == sizeof(T);
}

std::string quoteJson(const std::string& value) {
    std::string out = "\"";
    for (const auto c : value) {
        if (c == '\\' || c == '"') out += '\\';
        if (static_cast<unsigned char>(c) >= 32) out += c;
    }
    return out + "\"";
}

wchar_t* installLogDirectory() noexcept {
    wchar_t* local{};
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local))) return nullptr;
    static wchar_t directory[MAX_PATH]{};
    if (swprintf_s(directory, L"%s\\AsarNexus\\bank-probe", local) < 0) { CoTaskMemFree(local); return nullptr; }
    CoTaskMemFree(local);
    return directory;
}

std::string buildEngineStateJson(const unsigned char* image, bool queued) {
    if (!image || !queued) return "null";
    uint32_t game{}, index{}, state{}, requested{}, rootTag{};
    unsigned char* manager{};
    unsigned char* root{};
    if (!readState(image + 0x5e58dc4, game) || !readState(image + 0x4757dd0, index) ||
        !readState(image + 0x58fb848, manager) || !readState(image + 0x5a62538, root)) {
        return "null";
    }
    std::ostringstream out;
    out << "{\"gameStatus\":" << game << ",\"scenarioTagIndex\":" << index;
    if (manager && readState(manager + 0x4980, state) && readState(manager + 0x1464 + 0x1150, requested))
        out << ",\"moduleState\":" << state << ",\"requestedScenarioTagId\":" << requested;
    if (root && readState(root + 8, rootTag)) out << ",\"scenarioRootTagIdRaw\":" << rootTag;
    out << '}';
    return out.str();
}

} // namespace

namespace asar::campaign {

std::string NarrowUtf8(const std::wstring& value) {
    const auto size = WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), nullptr, 0, nullptr, nullptr);
    std::string text(size, '\0');
    WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), text.data(), size, nullptr, nullptr);
    return text;
}

void ResolveDiagnosticsCallbacks() noexcept {
    const auto diagnostics = GetModuleHandleW(L"AsarNexus.Diagnostics.dll");
    gRecordGame = reinterpret_cast<RecordFn>(GetProcAddress(diagnostics, "AsarRecordGameEvent"));
    gCaptureGraphics = reinterpret_cast<asar::CaptureGraphics>(GetProcAddress(diagnostics, "AsarCaptureGraphicsPipeline"));
    gCaptureMaterial = reinterpret_cast<asar::CaptureMaterial>(GetProcAddress(diagnostics, "AsarCaptureMaterialBank"));
    gCaptureEngine = reinterpret_cast<asar::CaptureEngine>(GetProcAddress(diagnostics, "AsarCaptureEngineEvent"));
    gCaptureGpu.store(reinterpret_cast<asar::CaptureGpu>(GetProcAddress(diagnostics, "AsarObserveGpuCall")),
        std::memory_order_release);
}

asar::CaptureGpu CurrentGpuCallObserver() noexcept {
    return gCaptureGpu.load(std::memory_order_acquire);
}

void RecordBridgeEvent(const char* kind, const std::wstring& path, DWORD error) noexcept {
    AcquireSRWLockExclusive(&gEventsLock);
    try {
        const auto data = "{\"event\":" + quoteJson(kind) + ",\"path\":" + quoteJson(NarrowUtf8(path)) +
            ",\"error\":" + std::to_string(error) + ",\"tid\":" + std::to_string(GetCurrentThreadId()) + "}";
        if (gCaptureEngine) (void)gCaptureEngine(data.data(), static_cast<uint32_t>(data.size()));
        if (gEvents.size() < 2048) gEvents.push_back(data);
        else ++gDropped;
    } catch (...) { ++gDropped; }
    ReleaseSRWLockExclusive(&gEventsLock);
}

void RecordOpenedModule(const std::wstring& relative) noexcept {
    AcquireSRWLockExclusive(&gEventsLock);
    try { gOpenedModules.insert(relative); } catch (...) {}
    ReleaseSRWLockExclusive(&gEventsLock);
}

void RecordInstallLog(const char* stage, DWORD code, bool active) noexcept {
    auto* directory = installLogDirectory();
    if (!directory) return;
    wchar_t marker[MAX_PATH]{};
    if (swprintf_s(marker, L"%s\\enable", directory) < 0) return;
    if (GetFileAttributesW(marker) == INVALID_FILE_ATTRIBUTES) return;
    char line[256]{};
    if (sprintf_s(line, "{\"event\":\"install\",\"stage\":\"%s\",\"code\":%lu,\"codeHex\":\"0x%lx\",\"active\":%u}\n",
            stage, static_cast<unsigned long>(code), static_cast<unsigned long>(code), active ? 1u : 0u) < 0) {
        return;
    }
    __try {
        wchar_t path[MAX_PATH]{};
        if (swprintf_s(path, L"%s\\install-%lu.jsonl", directory, static_cast<unsigned long>(GetCurrentProcessId())) < 0) return;
        HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return;
        DWORD written{};
        WriteFile(file, line, static_cast<DWORD>(strlen(line)), &written, nullptr);
        CloseHandle(file);
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

void RecordInstallStageFailure(const char* stage, DWORD error, size_t patches, size_t regions) noexcept {
    const auto capture = reinterpret_cast<asar::CaptureEngine>(GetProcAddress(
        GetModuleHandleW(L"AsarNexus.Diagnostics.dll"), "AsarCaptureEngineEvent"));
    char text[384]{};
    const auto count = sprintf_s(text,
        "{\"event\":\"campaign.bridge-install\",\"stage\":\"%s\",\"error\":%lu,\"patches\":%zu,\"regions\":%zu}",
        stage, static_cast<unsigned long>(error), patches, regions);
    if (capture && count > 0) (void)capture(text, static_cast<uint32_t>(count));
}

void ObserveMaterialBank(void* tag, const void* bank, uint32_t phase) noexcept {
    if (!gCaptureMaterial) return;
    const asar::MaterialObservation observation{sizeof(observation), 1, phase, 0, tag, bank};
    const auto error = gCaptureMaterial(&observation);
    if (error && error != ERROR_NOT_ENOUGH_QUOTA) RecordBridgeEvent("render.capture-failed", L"material", error);
}

void ObserveGpuDeviceInstalled(ID3D12Device* device) noexcept {
    const auto capture = CurrentGpuCallObserver();
    if (!capture) return;
    asar::GpuObservation v{sizeof(v), 1, 0, 0, S_OK, 0, device, nullptr, nullptr, 0, 0, nullptr};
    (void)capture(&v);
}

void RecordGameFailure(DWORD kind, HRESULT status) noexcept {
    if (gRecordGame) gRecordGame(kind, static_cast<DWORD>(status));
}

void ReportGraphicsCreateTelemetry(
    unsigned char* image,
    uint32_t graphicsCreateRva,
    ID3D12Device* device,
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* originalDesc,
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* requestedDesc,
    HRESULT status,
    bool matched,
    void* returnAddress) noexcept {
    const bool failed = FAILED(status);
    try {
        if (gCaptureGraphics) {
            const bool resolver = reinterpret_cast<uintptr_t>(returnAddress) ==
                reinterpret_cast<uintptr_t>(image + graphicsCreateRva + 3);
            const auto source = resolver ? reinterpret_cast<const unsigned char*>(originalDesc) - 0x20 : nullptr;
            void* auxiliary{};
            SIZE_T read{};
            if (source) ReadProcessMemory(GetCurrentProcess(), source + 0x18, &auxiliary, sizeof(auxiliary), &read);
            asar::GraphicsObservation observation{
                sizeof(observation), 1, status, matched ? asar::GraphicsObservationFlagMatched : 0u, device, requestedDesc,
                source, source ? 32u : 0u, auxiliary ? 0x4340u : 0u, auxiliary};
            const auto error = gCaptureGraphics(&observation);
            if (error && error != ERROR_NOT_ENOUGH_QUOTA) RecordBridgeEvent("render.capture-failed", L"graphics", error);
        }
        if (failed) {
            D3D12_GRAPHICS_PIPELINE_STATE_DESC observed{};
            SIZE_T read{};
            if (ReadProcessMemory(GetCurrentProcess(), requestedDesc, &observed, sizeof(observed), &read) &&
                read == sizeof(observed)) {
                const auto text = L"graphics:vs=" + std::to_wstring(observed.VS.BytecodeLength) +
                    L",ps=" + std::to_wstring(observed.PS.BytecodeLength) +
                    L",root=" + std::to_wstring(observed.pRootSignature != nullptr) +
                    L",rt=" + std::to_wstring(observed.NumRenderTargets);
                RecordBridgeEvent("render.pipeline-rejected", text, static_cast<DWORD>(status));
            } else {
                RecordBridgeEvent("render.pipeline-rejected", L"graphics:descriptor-unreadable", static_cast<DWORD>(status));
            }
        }
    } catch (...) {
        RecordBridgeEvent("render.capture-failed", L"graphics", ERROR_NOT_ENOUGH_MEMORY);
    }
}

std::string BuildBridgeDiagnosticsJson(
    const unsigned char* image,
    const CampaignBridgeTelemetryCounters& c) {
    const auto lifecycle = asar::ObserveRenderLifecycle();
    const auto letterbox = asar::ObserveCinematicLetterbox();
    const auto facial = asar::ObserveFacialDeformation();
    const auto gpuRetirement = asar::ObserveGpuDeferredRelease();
    std::ostringstream text;
    AcquireSRWLockExclusive(&gEventsLock);
    text << "{\"active\":" << (c.active ? "true" : "false") << ",\"queued\":" << (c.queued ? "true" : "false")
        << ",\"installation\":{\"stage\":\"" << (c.installStep ? c.installStep : "idle") << "\",\"fault\":" << c.installFault
        << ",\"patches\":" << c.installPatchCount << ",\"regions\":" << c.installRegionCount << '}'
        << ",\"queuePending\":" << c.queuePending
        << ",\"mappedFiles\":" << c.mappedFiles << ",\"routes\":" << c.routeCount << ",\"opens\":" << c.opens
        << ",\"registryRoutesBound\":" << c.registryRoutesBound
        << ",\"moduleOpens\":" << gOpenedModules.size() << ",\"rejectedModules\":" << c.rejected
        << ",\"materialSteps\":" << c.materialSteps
        << ",\"materialReleases\":" << c.materialReleases << ",\"materialReloads\":" << c.materialReloads
        << ",\"missingMaterialBanks\":" << c.missingMaterialBanks
        << ",\"renderLifecycle\":{\"callbacks\":" << lifecycle.callbacks << ",\"completed\":" << lifecycle.completed
        << ",\"acquired\":" << lifecycle.acquired << ",\"active\":" << lifecycle.active << ",\"pending\":" << lifecycle.pending
        << ",\"expected\":" << lifecycle.expected << ",\"published\":" << lifecycle.published << ",\"blocked\":" << lifecycle.blocked << ",\"fault\":" << lifecycle.fault
        << ",\"dependencyBatches\":" << lifecycle.dependencyBatches << ",\"dependencyKeys\":" << lifecycle.dependencyKeys
        << ",\"permitTimeout\":" << lifecycle.permitTimeout
        << ",\"referencedBankKeys\":" << lifecycle.referencedBankKeys << ",\"rootlessBankKeys\":" << lifecycle.rootlessBankKeys
        << ",\"deferred\":" << lifecycle.deferred << ",\"flushed\":" << lifecycle.flushed << ",\"fallback\":" << lifecycle.fallback
        << ",\"queuedPosts\":" << lifecycle.queued << ",\"unownedReleases\":" << lifecycle.unownedReleases << '}'
        << ",\"cinematicLetterbox\":{\"installed\":" << letterbox.installed << ",\"callbacks\":" << letterbox.callbacks
        << ",\"fills\":" << letterbox.fills << ",\"skipped\":" << letterbox.skipped << ",\"rejected\":" << letterbox.rejected << ",\"fault\":" << letterbox.fault << '}'
        << ",\"facialDeformation\":{\"installed\":" << facial.installed << ",\"allocations\":" << facial.allocations
        << ",\"callbacks\":" << facial.callbacks << ",\"draws\":" << facial.draws << ",\"vertices\":" << facial.vertices
        << ",\"skipped\":" << facial.skipped << ",\"fault\":" << facial.fault
        << ",\"pipelineChecks\":" << facial.pipelineChecks << ",\"pipelineStatus\":" << facial.pipelineStatus
        << ",\"barrierTransitions\":" << facial.barrierTransitions << '}'
        << ",\"pipelineFailures\":" << c.pipelineFailures
        << ",\"blendshape\":{\"matches\":" << c.blendshapeMatches << ",\"replacements\":" << c.blendshapeReplacements
        << ",\"failures\":" << c.blendshapeFailures << ",\"shaderBytes\":" << asar::blendshape::replacementBytes << '}'
        << ",\"missingTagRequests\":" << c.missingTagRequests
        << ",\"gpuFailureGuardsInstalled\":" << (c.gpuFailureGuardsInstalled ? "true" : "false")
        << ",\"gpuDeferredRelease\":{\"installed\":" << gpuRetirement.installed
        << ",\"pending\":" << gpuRetirement.pending
        << ",\"released\":" << gpuRetirement.released
        << ",\"overflow\":" << gpuRetirement.overflow
        << ",\"fenced\":" << gpuRetirement.fenced
        << ",\"gpuWaits\":" << gpuRetirement.gpuWaits
        << ",\"gpuWaitMs\":" << gpuRetirement.gpuWaitMs
        << ",\"unsafe\":" << gpuRetirement.unsafe
        << ",\"frame\":" << gpuRetirement.frame << '}'
        << ",\"materialPinStreaming\":" << asar::MaterialPinStreamingEvidence()
        << ",\"pipelineLibrary\":" << asar::pipelines::PipelineLibraryEvidence()
        << ",\"asyncTextureUpload\":" << asar::AsyncTextureUploadEvidence()
        << ",\"soundTagGuard\":" << asar::SoundTagGuardEvidence()
        << ",\"inflateAccel\":" << asar::InflateAccelEvidence()
        << ",\"aiDialogue\":" << asar::AiDialogueEvidence()
        << ",\"scriptedSoundGuard\":" << asar::ScriptedSoundGuardEvidence()
        << ",\"flockGuard\":" << asar::FlockGuardEvidence()
        << ",\"shieldVitalityGuard\":" << asar::ShieldVitalityGuardEvidence()
        << ",\"coopSimulationCompat\":" << asar::CoopSimulationCompatEvidence()
        << ",\"campaignRequests\":" << c.campaignRequests << ",\"variantRequests\":" << c.variantRequests
        << ",\"audio\":{\"phase\":" << c.audioPhase << ",\"fault\":" << c.audioFault << ",\"result\":" << c.audioResult
        << ",\"packageId\":" << c.audioPackage << ",\"language\":\"English(US)\",\"languageResult\":" << c.audioLanguageResult << '}'
        << ",\"movie\":{\"phase\":" << c.moviePhase << ",\"fault\":" << c.movieFault << ",\"opens\":" << c.movieOpens << '}'
        << ",\"bootstrap\":" << c.bootstrapEvidence
        << ",\"display\":" << asar::CampaignDisplayEvidence()
        << ",\"downedInputTrial\":" << asar::CampaignDownedInputEvidence()
        << ",\"squadScanInput\":" << asar::CampaignScanInputEvidence();
    asar::CoopNetworkModuleBindingStats coopModules{};
    asar::CoopNetworkModuleBindingSnapshot(coopModules);
    text << ",\"freeTypeGuard\":{\"installed\":" << asar::ObserveFreeTypeRasterGuard().installed
        << ",\"splits\":" << asar::ObserveFreeTypeRasterGuard().splits << '}'
        << ",\"coopNetworkModules\":{\"ready\":" << (asar::CoopNetworkModuleBindingReady() ? "true" : "false")
        << ",\"observed\":" << coopModules.observedCount
        << ",\"rebound\":" << coopModules.reboundCount
        << ",\"lastMapId\":" << coopModules.lastMapId
        << ",\"lastTargetSize\":" << coopModules.lastTargetSize << '}'
        << ",\"resolvedMaps\":" << c.resolvedMaps << ",\"dropped\":" << gDropped.load()
        << ",\"engine\":" << buildEngineStateJson(image, c.queued) << ",\"events\":[";
    const auto count = (std::min)(gEvents.size(), size_t(32));
    bool comma = false;
    for (size_t i = 0; i < count; ++i) {
        if (comma) text << ',';
        text << gEvents[i];
        comma = true;
    }
    text << "]}";
    gEvents.erase(gEvents.begin(), gEvents.begin() + count);
    ReleaseSRWLockExclusive(&gEventsLock);
    return text.str();
}

std::string BuildAudioStatusJson(
    uint32_t phase, uint32_t fault, uint32_t result, uint32_t packageId, uint32_t languageResult) {
    const auto dialogue = asar::ObserveCampaignDialogueBanks();
    return "{\"phase\":" + std::to_string(phase) + ",\"fault\":" + std::to_string(fault) +
        ",\"result\":" + std::to_string(result) + ",\"packageId\":" + std::to_string(packageId) +
        ",\"language\":\"English(US)\",\"languageResult\":" + std::to_string(languageResult) +
        ",\"dialogueRequired\":" + std::to_string(dialogue.required) + ",\"dialogueLoaded\":" + std::to_string(dialogue.loaded) +
        ",\"dialogueQueued\":" + std::to_string(dialogue.queued) + ",\"dialogueFailedBank\":" + std::to_string(dialogue.failedBank) + "}";
}

std::string BuildMovieStatusJson(
    uint32_t phase, uint32_t fault, uint32_t opens, uint32_t stamp, uint32_t imageBytes, uint32_t importRva) {
    return "{\"phase\":" + std::to_string(phase) + ",\"fault\":" + std::to_string(fault) +
        ",\"opens\":" + std::to_string(opens) + ",\"decoderTimestamp\":" + std::to_string(stamp) +
        ",\"decoderImageBytes\":" + std::to_string(imageBytes) + ",\"importRva\":" + std::to_string(importRva) +
        ",\"playback\":" + asar::CampaignMoviesEvidence() + "}";
}

void RecordBridgeTransition(
    const char* data, uint32_t bytes, const asar::CampaignObservationIdentity* identity) noexcept {
    const auto incoming = GetLastError();
    try {
        if (gCaptureEngine && data && bytes >= 2 && bytes <= 4096 && data[0] == '{' && data[bytes - 1] == '}') {
            static const uint64_t creation = [] {
                FILETIME created{}, exited{}, kernel{}, user{};
                return GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)
                    ? (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime : uint64_t{};
            }();
            const auto request = identity ? *identity : asar::ObserveCampaignIdentity();
            std::ostringstream out;
            out.write(data, bytes - 1);
            out << ",\"processCreation\":" << creation << ",\"observedTick\":" << GetTickCount64()
                << ",\"observerTid\":" << GetCurrentThreadId() << ",\"request\":{\"generation\":" << request.generation
                << ",\"mapId\":" << request.mapId << ",\"tick\":" << request.tick << "}}";
            const auto text = out.str();
            (void)gCaptureEngine(text.data(), static_cast<uint32_t>(text.size()));
        }
    } catch (...) {}
    SetLastError(incoming);
}

void RecordPreloadState(uint32_t current, uint32_t expectedNext, uint32_t target, uint32_t scnr) noexcept {
    const auto identity = asar::ObserveCampaignIdentity();
    const std::array<uint32_t, 4> state{current, expectedNext, target, scnr};
    static std::array<uint32_t, 4> previous{};
    static uint64_t generation{};
    if (previous == state && generation == identity.generation) return;
    previous = state; generation = identity.generation;
    std::ostringstream out;
    out << "{\"event\":\"campaign.preload-state\",\"currentMap\":" << current << ",\"expectedNext\":" << expectedNext
        << ",\"preloadMap\":" << target << ",\"scnr\":" << scnr
        << ",\"successorMatches\":" << (target != UINT32_MAX && target == expectedNext ? "true" : "false")
        << ",\"nativeFlowPreserved\":true}";
    const auto text = out.str();
    RecordBridgeTransition(text.data(), static_cast<uint32_t>(text.size()), nullptr);
}

} // namespace asar::campaign
