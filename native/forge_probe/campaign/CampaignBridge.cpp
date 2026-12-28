#include "ProbeProtocol.h"
#include "CampaignBridgeMedia.h"
#include "CampaignBridgeRelays.h"
#include "CampaignBridgeTelemetry.h"
#include "CampaignPatchTransaction.h"
#include <array>
#include <atomic>
#include <map>
#include <string>
#include <vector>

#include "BlendshapeShader.h"
#include "CampaignBootstrap.h"
#include "GpuResourceObservation.h"
#include "PipelineLibrary.h"
#include "CampaignRequestRoute.h"
#include "CampaignSpartanChoice.h"
#include "CampaignMovieRoutes.h"
#include "CampaignRegistryRoute.h"
#include "CampaignDisplay.h"
#include "PerfOverlay.h"
#include "CoopBridge.h"
#include "CampaignRequestIdentity.h"
#include "CampaignSuccessor.h"
#include "CampaignMovies.h"

namespace {
using namespace asar::campaign;

BridgeSetterFn originalSetter{};
BridgeOpenFn originalOpen{};
BridgeAttributesFn originalAttributes{};
BridgeModuleErrorFn originalModuleError{};
BridgeDebugFn originalDebug{};
BridgeCampaignMapFn originalCampaignMap{};
BridgeResourceFn originalResource{};
BridgeGraphicsCreateFn originalGraphics{};
BridgeCommittedCreateFn originalCommitted{};

unsigned char* image{};
std::wstring packageDirectory;
struct Asset { HANDLE file; uint64_t size; };
struct Route { std::string name; uint32_t id, scenarioId, mission, sublevel, next; std::vector<unsigned char> packed, source; };
std::map<std::wstring, Asset> assets;
std::vector<Route> routes;
SRWLOCK control = SRWLOCK_INIT;
std::atomic<bool> active{false}, queued{false}, gpuFailureGuardsInstalled{false};
std::atomic<uint32_t> opens{0}, resolved{0}, rejected{0}, registryRoutesBound{0};
std::atomic<uint32_t> materialSteps{0}, materialReleases{0}, materialReloads{0}, missingMaterialBanks{0};
std::atomic<uint32_t> pipelineFailures{0}, blendshapeMatches{0}, blendshapeReplacements{0}, blendshapeFailures{0};
std::atomic<uint32_t> missingTagRequests{0}, campaignRequests{0}, variantRequests{0};
AudioProbeState audioState{};
MovieProbeState movieState{};
thread_local const void* reloadBank{};
BridgeInstallProgress installProgress{};

std::wstring key(std::wstring value) {
    for (auto& ch : value) { if (ch == L'\\') ch = L'/'; if (ch >= L'A' && ch <= L'Z') ch += L'a' - L'A'; }
    const auto slash = value.find_last_of(L'/');
    const auto leaf = value.substr(slash == std::wstring::npos ? 0 : slash + 1);
    if (leaf == L"asar-campaignnormal.bin") return L"__cms__/campaign/campaignnormal.bin";
    if (leaf == L"asar-campaignarcade.bin") return L"__cms__/campaign/campaignarcade.bin";
    if (leaf == L"h5solo-campaign.pck") return L"sound/win/h5solo-campaign.pck";
    const auto movieAlias = asar::CampaignMoviePathAlias(value, packageDirectory);
    if (!movieAlias.empty()) return std::wstring(movieAlias);
    if (leaf == L"h5solo-menu.module") return L"deploy/pc/levels/h5solo-menu.module";
    for (const auto root : { L"deploy/", L"sound/", L"bink/", L"__cms__/" }) {
        const auto at = value.find(root);
        if (at != std::wstring::npos && (at == 0 || value[at - 1] == L'/')) return value.substr(at);
    }
    return value;
}

HANDLE WINAPI openAsset(LPCWSTR path, DWORD access, DWORD share, DWORD disposition, LPCREATEFILE2_EXTENDED_PARAMETERS parameters) {
    if (!path || !active.load()) return originalOpen(path, access, share, disposition, parameters);
    const auto relative = key(path);
    const auto found = assets.find(relative);
    if (found == assets.end()) {
        auto result = originalOpen(path, access, share, disposition, parameters);
        const auto error = result == INVALID_HANDLE_VALUE ? GetLastError() : 0;
        if (relative.starts_with(L"deploy/") || relative.starts_with(L"__cms__/") ||
            relative.starts_with(L"sound/") || relative.starts_with(L"bink/")) {
            RecordBridgeEvent("file.package", relative, error);
        }
        if (error && asar::IsCampaignMovie(relative)) movieState.fault.store(error);
        SetLastError(error);
        return result;
    }
    if (disposition != OPEN_EXISTING || (access & (GENERIC_WRITE | GENERIC_ALL | DELETE | FILE_WRITE_DATA | FILE_APPEND_DATA))) {
        SetLastError(ERROR_ACCESS_DENIED);
        return INVALID_HANDLE_VALUE;
    }
    const DWORD flags = parameters ? parameters->dwFileFlags : 0;
    const auto file = ReOpenFile(found->second.file, access, share, flags);
    const auto error = file == INVALID_HANDLE_VALUE ? GetLastError() : 0;
    RecordBridgeEvent("file.snapshot", relative, error);
    if (file != INVALID_HANDLE_VALUE) {
        ++opens;
        if (asar::IsCampaignMovie(relative)) ++movieState.opens;
        if (relative.ends_with(L".module")) RecordOpenedModule(relative);
    } else if (asar::IsCampaignMovie(relative)) {
        movieState.fault.store(error);
    }
    SetLastError(error);
    return file;
}

BOOL WINAPI attributesAsset(LPCWSTR path, GET_FILEEX_INFO_LEVELS level, LPVOID output) {
    if (path && output && active.load() && level == GetFileExInfoStandard) {
        const auto found = assets.find(key(path));
        if (found != assets.end()) {
            auto* info = static_cast<WIN32_FILE_ATTRIBUTE_DATA*>(output);
            ZeroMemory(info, sizeof(*info));
            info->dwFileAttributes = FILE_ATTRIBUTE_READONLY;
            info->nFileSizeLow = static_cast<DWORD>(found->second.size);
            info->nFileSizeHigh = static_cast<DWORD>(found->second.size >> 32);
            return TRUE;
        }
    }
    return originalAttributes(path, level, output);
}

void __fastcall setMap(void* descriptor, const char* name, bool reset) {
    originalSetter(descriptor, name, reset);
    if (!active.load()) return;
    const auto* actual = static_cast<char*>(descriptor) + NameOffset;
    for (const auto& route : routes) {
        if (route.name != actual) continue;
        auto* bytes = static_cast<unsigned char*>(descriptor);
        ZeroMemory(bytes, NameOffset);
        const auto size = static_cast<uint32_t>(route.packed.size());
        memcpy(bytes, &size, 4); memcpy(bytes + 8, route.packed.data(), size);
        memcpy(bytes + IdOffset, &route.id, 4); memcpy(bytes + IdOffset + 4, &route.scenarioId, 4);
        ++resolved;
        RecordBridgeEvent("map.route-resolved", std::wstring(route.name.begin(), route.name.end()));
        return;
    }
}

void __fastcall moduleError(void* module, const unsigned char* result) {
    if (result && !result[0]) {
        ++rejected;
        uint32_t code{}; memcpy(&code, result + 8, 4);
        const auto* name = static_cast<char*>(module) + 0x4228;
        const std::string text(name, strnlen_s(name, 512));
        RecordBridgeEvent("module.rejected", std::wstring(text.begin(), text.end()), code);
    }
    originalModuleError(module, result);
}

void WINAPI debugMessage(LPCSTR value) {
    if (value) { const std::string text(value, strnlen_s(value, 512)); RecordBridgeEvent("engine.debug", std::wstring(text.begin(), text.end())); }
    originalDebug(value);
}

bool __fastcall campaignMap(void* object, void* input) {
    std::array<unsigned char, asar::CampaignRequestBytes> candidate{};
    SIZE_T read{};
    if (!ReadProcessMemory(GetCurrentProcess(), input, candidate.data(), candidate.size(), &read) || read != candidate.size()) return false;
    uint32_t mode{}, mission{}, id{};
    memcpy(&mode, candidate.data(), 4); memcpy(&mission, candidate.data() + 4, 4); memcpy(&id, candidate.data() + 8, 4);
    RecordBridgeEvent("campaign.native-request-received", L"mode=" + std::to_wstring(mode) + L",mission=" + std::to_wstring(mission), id);
    if (mode != 1) return originalCampaignMap(object, input);
    for (const auto& route : routes) {
        if (route.id != id || route.mission != mission) continue;
        asar::CampaignRouteChange change{};
        if (!asar::BindCampaignRoute(candidate, route.id, route.scenarioId, route.packed, change)) {
            RecordBridgeEvent("campaign.native-route-invalid", std::wstring(route.name.begin(), route.name.end()), ERROR_INVALID_DATA);
            return false;
        }
        RecordBridgeEvent("campaign.native-route-bound", L"mapBefore=" + std::to_wstring(change.mapBefore) +
            L",scenarioBefore=" + std::to_wstring(change.scenarioBefore) + L",cacheMap=" + std::to_wstring(route.id) +
            L",cacheScenario=" + std::to_wstring(route.scenarioId) + L",nativeFieldsPreserved=1");
        const auto accepted = originalCampaignMap(object, candidate.data());
        if (accepted) {
            asar::BeginCampaignPresentation(route.id); ++campaignRequests; queued.store(true);
            RecordBridgeEvent("campaign.native-request-accepted", std::wstring(route.name.begin(), route.name.end()));
        } else {
            RecordBridgeEvent("campaign.native-request-rejected", std::wstring(route.name.begin(), route.name.end()));
        }
        char observation[768]{};
        const auto length = sprintf_s(observation,
            "{\"event\":\"campaign.request-identity\",\"tick\":%llu,\"tid\":%u,\"mode\":%u,\"missionId\":%u,\"mapId\":%u,\"descriptorMap\":%u,\"scnr\":%u,\"expectedNext\":%u,\"accepted\":%s}",
            GetTickCount64(), GetCurrentThreadId(), mode, mission, id, change.mapBefore, change.scenarioBefore,
            route.next, accepted ? "true" : "false");
        if (length > 0) CampaignRecordTransition(observation, static_cast<uint32_t>(length));
        return accepted;
    }
    RecordBridgeEvent("campaign.native-route-unresolved", L"campaign", id);
    return false;
}

bool __fastcall resource(void* object, void* output, const char* name) {
    const auto found = originalResource(object, output, name);
    if (name) { const std::string text(name, strnlen_s(name, 512)); RecordBridgeEvent(found ? "resource.native-found" : "resource.native-missing", std::wstring(text.begin(), text.end())); }
    if (found || !name) return found;
    const char* alias{};
    if (!strcmp(name, "__cms__/campaign/campaignnormal.bin")) alias = "asar-campaignnormal.bin";
    if (!strcmp(name, "__cms__/campaign/campaignarcade.bin")) alias = "asar-campaignarcade.bin";
    if (!alias) return false;
    const auto accepted = originalResource(object, output, alias);
    if (accepted) ++variantRequests;
    RecordBridgeEvent(accepted ? "campaign.variant-resolved" : "campaign.variant-rejected", std::wstring(name, name + strlen(name)));
    return accepted;
}

bool __fastcall advanceMaterial(void* currentTag) {
    reinterpret_cast<void*(__fastcall*)(void*, void*)>(image + 0x11055a0)(static_cast<unsigned char*>(currentTag) - 0x68, currentTag);
    ++materialSteps;
    return reinterpret_cast<bool(__fastcall*)(void*)>(image + 0x1105050)(currentTag);
}

void* __fastcall materialBank(void* tag) {
    auto* bank = reinterpret_cast<void*(__fastcall*)(void*)>(image + 0x15c8420)(tag);
    ++materialReleases; if (!bank) ++missingMaterialBanks;
    ObserveMaterialBank(tag, bank, 1);
    return bank;
}

void* __fastcall resolveMaterialBank(void* handle, uint32_t group) {
    auto* tag = reinterpret_cast<void*(__fastcall*)(void*, uint32_t)>(image + 0x29ee670)(handle, group);
    SIZE_T returned{}; const void* bank{};
    if (tag && ReadProcessMemory(GetCurrentProcess(), static_cast<unsigned char*>(tag) + 0x20, &bank, sizeof(bank), &returned) && returned == sizeof(bank))
        reloadBank = bank;
    if (!tag) { ++missingTagRequests; RecordBridgeEvent("resource.missing-tag", L"resolveMaterialBank"); }
    return tag;
}

void __fastcall reloadMaterial(void* tag) {
    const auto* previousBank = reloadBank; reloadBank = nullptr;
    reinterpret_cast<void(__fastcall*)(void*)>(image + 0x15c7810)(tag);
    ++materialReloads; if (!reloadBank) ++missingMaterialBanks;
    ObserveMaterialBank(tag, reloadBank, 2);
    reloadBank = previousBank;
}

HRESULT STDMETHODCALLTYPE createCommitted(ID3D12Device* device, const D3D12_HEAP_PROPERTIES* heap, D3D12_HEAP_FLAGS flags,
    const D3D12_RESOURCE_DESC* desc, D3D12_RESOURCE_STATES initial, const D3D12_CLEAR_VALUE* clear, REFIID iid, void** result) {
    return asar::ObserveCommittedResource(originalCommitted, asar::campaign::CurrentGpuCallObserver,
        device, heap, flags, desc, initial, clear, iid, result, _ReturnAddress());
}

HRESULT __fastcall createGraphics(ID3D12Device* device, const D3D12_GRAPHICS_PIPELINE_STATE_DESC* desc, REFIID iid, void** result) {
    D3D12_GRAPHICS_PIPELINE_STATE_DESC replacement{};
    const D3D12_GRAPHICS_PIPELINE_STATE_DESC* requested = desc;
    bool matched = false;
    try { requested = asar::blendshape::substitute(desc, replacement); matched = requested != desc; } catch (...) { requested = desc; }
    if (matched) ++blendshapeMatches;
    std::array<wchar_t, asar::pipelines::NameLength> pipelineName{};
    const bool cacheable = requested && asar::pipelines::Available() && asar::pipelines::MakeName(*requested, pipelineName);
    if (cacheable && asar::pipelines::Load(*requested, pipelineName.data(), iid, result)) return S_OK;
    const auto status = originalGraphics(device, requested, iid, result);
    const auto incoming = GetLastError();
    if (matched && SUCCEEDED(status)) ++blendshapeReplacements;
    if (matched && FAILED(status)) ++blendshapeFailures;
    if (cacheable && SUCCEEDED(status) && result && *result)
        asar::pipelines::Store(pipelineName.data(), *result);
    const bool failed = FAILED(status) || !result || !*result;
    if (failed) { ++pipelineFailures; RecordGameFailure(5, status); }
    ReportGraphicsCreateTelemetry(image, GraphicsCreateRva, device, desc, requested, status, matched, _ReturnAddress());
    SetLastError(incoming);
    return status;
}

DWORD collectMovieInputs(std::vector<asar::MovieInput>& out) {
    for (const auto path : asar::campaignMoviePaths) {
        const std::wstring wpath(path);
        const auto found = assets.find(wpath);
        if (found == assets.end()) continue;
        asar::MovieInput item{};
        if (const auto e = ReadMovieInputFromHandle(found->second.file, found->second.size, wpath.c_str(), item)) return e;
        out.push_back(std::move(item));
    }
    return ERROR_SUCCESS;
}

DWORD install() {
    image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    asar::SetPerfOverlayCoopQuery(&CoopBridgeHasActiveEndpoint);
    BridgeInstallContext ctx{image, &packageDirectory, &active, &gpuFailureGuardsInstalled,
        {setMap, moduleError, debugMessage, openAsset, attributesAsset, campaignMap, resource,
         advanceMaterial, materialBank, resolveMaterialBank, reloadMaterial, createCommitted, createGraphics},
        {&originalSetter, &originalOpen, &originalAttributes, &originalModuleError,
         &originalDebug, &originalCampaignMap, &originalResource, &originalGraphics, &originalCommitted},
        collectMovieInputs, &installProgress};
    return RunCampaignBridgeInstall(ctx);
}
CampaignBridgeTelemetryCounters snapshotCounters() {
    return {active.load(), queued.load(), installProgress.step, installProgress.fault,
        installProgress.patchCount, installProgress.regionCount,
        (image && queued.load()) ? static_cast<uint32_t>(image[QueueFlagRva]) : 0u,
        assets.size(), routes.size(), opens.load(), registryRoutesBound.load(), rejected.load(),
        materialSteps.load(), materialReleases.load(), materialReloads.load(), missingMaterialBanks.load(),
        pipelineFailures.load(), blendshapeMatches.load(), blendshapeReplacements.load(), blendshapeFailures.load(),
        missingTagRequests.load(), gpuFailureGuardsInstalled.load(), campaignRequests.load(), variantRequests.load(),
        audioState.phase.load(), audioState.fault.load(), audioState.result.load(), audioState.packageId.load(),
        audioState.languageResult.load(), movieState.phase.load(), movieState.fault.load(), movieState.opens.load(),
        resolved.load(), CampaignBootstrapEvidence(), UINT32_MAX};
}

DWORD request(ProbeFrame& frame) {
    auto* mod = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (frame.operation == 50 || frame.operation == 51) {
        asar::SetPerfOverlayCoopQuery(&CoopBridgeHasActiveEndpoint);
        return asar::PerfOverlayRequest(frame, mod);
    }
    if (frame.operation == 40 || frame.operation == 41) return asar::CampaignSpartanChoiceRequest(frame, mod);
    if (frame.operation == 34) {
        if (frame.requested != sizeof(asar::DisplayOptions)) return ERROR_INVALID_PARAMETER;
        asar::DisplayOptions value{}; memcpy(&value, frame.bytes, sizeof(value)); return asar::ConfigureCampaignDisplay(value);
    }
    if (frame.operation == 36) {
        if (frame.requested > 1) return ERROR_INVALID_PARAMETER;
        if (frame.requested == 1) if (const auto e = asar::RequestCampaignDisplayWindowFallback()) return e;
        const auto data = asar::CampaignDisplayEvidence(); memcpy(frame.bytes, data.data(), data.size()); frame.returned = static_cast<uint32_t>(data.size()); return 0;
    }
    if (frame.operation == 35) return CampaignBootstrapRequest(frame, mod);
    if (frame.operation == 26)
        return HandleMovieProbe(frame, active.load(), assets.contains(L"bink/cin_010_halsey_60.bk2"), originalOpen, openAsset, movieState);
    if (frame.operation == 24) {
        const auto pck = assets.find(L"sound/win/h5solo-campaign.pck");
        const auto dlg = assets.find(L"sound/win/h5solo-dialogue.bin");
        return HandleAudioProbe(frame, image, active.load(), pck == assets.end() ? INVALID_HANDLE_VALUE : pck->second.file,
            dlg == assets.end() ? INVALID_HANDLE_VALUE : dlg->second.file, dlg == assets.end() ? 0 : dlg->second.size, audioState);
    }
    if ((frame.operation >= 12 && frame.operation <= 19) || frame.operation == 30 || frame.operation == 31)
        return CampaignBootstrapRequest(frame, mod);
    if (frame.operation == 20) {
        if (!active.load() || queued.load()) return ERROR_INVALID_STATE;
        std::vector<std::string> paths;
        for (const auto& route : routes) paths.push_back("__cms__\\rtx\\" + route.name + ".mapinfo");
        return CampaignBeginRegistry(paths);
    }
    if (frame.operation == 22) {
        if (active.load()) return ERROR_ALREADY_INITIALIZED;
        if (routes.size() != 19 || assets.empty()) return ERROR_INVALID_STATE;
        std::array<asar::SuccessorRoute, 19> successors{};
        for (size_t i = 0; i < routes.size(); ++i) successors[i] = {routes[i].id, routes[i].next};
        if (!asar::ValidateSuccessors(successors)) return ERROR_INVALID_DATA;
        return install();
    }
    if (frame.operation == 11) {
        if (!active.load()) { for (const auto& item : assets) CloseHandle(item.second.file); assets.clear(); routes.clear(); }
        return 0;
    }
    if (frame.operation == 9) {
        const auto value = BuildBridgeDiagnosticsJson(image, snapshotCounters());
        if (value.size() > sizeof(frame.bytes)) return ERROR_INSUFFICIENT_BUFFER;
        memcpy(frame.bytes, value.data(), value.size()); frame.returned = static_cast<uint32_t>(value.size()); return 0;
    }
    if (active.load() && frame.operation != 8) return ERROR_ALREADY_INITIALIZED;
    if (frame.operation == 7) {
        const auto length = wcsnlen_s(frame.relative, 1024); if (!length || length == 1024 || assets.size() >= 1024) return ERROR_INVALID_PARAMETER;
        const auto relative = key(std::wstring(frame.relative, length));
        if (assets.contains(relative) || relative.find(L"..") != std::wstring::npos ||
            !(relative.starts_with(L"deploy/") || relative.starts_with(L"sound/") || relative.starts_with(L"bink/") || relative.starts_with(L"__cms__/"))) return ERROR_INVALID_NAME;
        uint64_t value{}; memcpy(&value, frame.bytes, 8); auto file = reinterpret_cast<HANDLE>(value);
        LARGE_INTEGER size{}; if (GetFileType(file) != FILE_TYPE_DISK || !GetFileSizeEx(file, &size) || size.QuadPart <= 0) return ERROR_INVALID_HANDLE;
        auto reopened = ReOpenFile(file, GENERIC_READ, FILE_SHARE_READ, FILE_FLAG_OVERLAPPED);
        if (reopened == INVALID_HANDLE_VALUE) return GetLastError(); CloseHandle(reopened);
        HANDLE held{}; if (!DuplicateHandle(GetCurrentProcess(), file, GetCurrentProcess(), &held, GENERIC_READ, FALSE, 0)) return GetLastError();
        assets.emplace(relative, Asset{held, static_cast<uint64_t>(size.QuadPart)}); frame.length = static_cast<uint64_t>(size.QuadPart); return 0;
    }
    if (frame.operation == 10) {
        if (active.load() || routes.size() >= 19 || frame.requested < 34 || frame.requested > 12288 || frame.offset != 4) return ERROR_INVALID_PARAMETER;
        uint32_t id{}, nameSize{}, packedSize{}, scenarioId{}, mission{}, sublevel{}, sourceSize{}, next{};
        memcpy(&id, frame.bytes, 4); memcpy(&nameSize, frame.bytes + 4, 4); memcpy(&packedSize, frame.bytes + 8, 4);
        memcpy(&scenarioId, frame.bytes + 12, 4); memcpy(&mission, frame.bytes + 16, 4); memcpy(&sublevel, frame.bytes + 20, 4);
        memcpy(&sourceSize, frame.bytes + 24, 4); memcpy(&next, frame.bytes + 28, 4);
        if (id <= 3 || scenarioId == UINT32_MAX || mission > 14 || sublevel > 2 || nameSize == 0 || nameSize >= 260 ||
            packedSize == 0 || packedSize > asar::RegistryModuleCapacity || sourceSize == 0 || sourceSize > asar::RegistryModuleCapacity ||
            32ull + nameSize + packedSize + sourceSize != frame.requested) return ERROR_INVALID_DATA;
        std::string name(reinterpret_cast<char*>(frame.bytes + 32), nameSize);
        if ((!name.starts_with("levels\\campaignworld") && !name.starts_with("levels\\cinematics\\cin_")) ||
            name.find("..") != std::string::npos || name.find('\0') != std::string::npos ||
            frame.bytes[frame.requested - 1] != 0 || frame.bytes[32 + nameSize + packedSize - 1] != 0) return ERROR_INVALID_NAME;
        for (const auto& route : routes) if (route.id == id || route.name == name) return ERROR_DUP_NAME;
        auto* target = frame.bytes + 32 + nameSize;
        routes.push_back(Route{name, id, scenarioId, mission, sublevel, next, {target, target + packedSize}, {target + packedSize, frame.bytes + frame.requested}});
        return 0;
    }
    if (frame.operation == 8) {
        if (routes.size() != 19 || assets.empty() || wcsnlen_s(frame.relative, 1024) >= 260) return ERROR_INVALID_STATE;
        const auto selected = NarrowUtf8(frame.relative); bool exists = false;
        for (const auto& route : routes) if (route.name == selected) exists = true;
        if (!exists) return ERROR_NOT_FOUND;
        if (!active.load() && !VerifyCampaignBridgeProfile(image, packageDirectory)) return ERROR_REVISION_MISMATCH;
        if (image[QueueFlagRva] != 0) return ERROR_BUSY;
        if (!active.load()) { if (const auto error = install()) return error; }
        if (queued.load()) return ERROR_ALREADY_INITIALIZED;
        setMap(image + QueueMapRva, selected.c_str(), true);
        queued.store(true); InterlockedExchange8(reinterpret_cast<volatile CHAR*>(image + QueueFlagRva), 1);
        RecordBridgeEvent("campaign.queue-submitted", frame.relative); return 0;
    }
    return ERROR_INVALID_FUNCTION;
}
} // namespace

DWORD CampaignRequest(ProbeFrame& frame) noexcept {
    AcquireSRWLockExclusive(&control); DWORD error{};
    try { error = request(frame); } catch (...) { error = ERROR_UNHANDLED_EXCEPTION; }
    ReleaseSRWLockExclusive(&control); return error;
}
uint32_t CampaignAcceptedRequests() noexcept { return campaignRequests.load(); }
void CampaignRecordTransition(const char* data, uint32_t bytes, const asar::CampaignObservationIdentity* identity) noexcept {
    asar::campaign::RecordBridgeTransition(data, bytes, identity);
}
uint32_t CampaignExpectedNext(uint32_t map) noexcept {
    for (const auto& route : routes) if (route.id == map) return route.next;
    return UINT32_MAX;
}
bool CampaignHasRoute(uint32_t map) noexcept {
    if (!active.load() || !registryRoutesBound.load()) return false;
    for (const auto& route : routes) if (route.id == map) return true;
    return false;
}
void CampaignObservePreload(uint32_t current) noexcept {
    if (!active.load() || !registryRoutesBound.load()) return;
    std::array<unsigned char, 0x1178> options{}; SIZE_T read{};
    if (!ReadProcessMemory(GetCurrentProcess(), image + 0x50b0810, options.data(), options.size(), &read) || read != options.size()) return;
    uint32_t target = UINT32_MAX, scnr = UINT32_MAX;
    for (const auto& route : routes) if (asar::MatchingPreload(options, route.name, route.packed, route.scenarioId, scnr)) { target = route.id; break; }
    asar::campaign::RecordPreloadState(current, CampaignExpectedNext(current), target, scnr);
}
DWORD CampaignBindRegistryRows(uintptr_t storage, uint32_t count) noexcept {
    AcquireSRWLockExclusive(&control); DWORD error{};
    try {
        if (!active.load() || !storage || count != 19 || routes.size() != 19 || registryRoutesBound.load()) error = ERROR_INVALID_STATE;
        std::array<uintptr_t, 19> rows{};
        for (size_t index = 0; !error && index < routes.size(); ++index) {
            const auto& route = routes[index];
            for (uint32_t i = 0; i < count; ++i) {
                const auto row = storage + i * asar::RegistryRowBytes; uint32_t id{}; SIZE_T bytes{};
                if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(row + 4), &id, 4, &bytes) || bytes != 4) { error = ERROR_NOACCESS; break; }
                if (id != route.id) continue;
                std::array<unsigned char, asar::RegistryRowBytes> captured{};
                if (rows[index] || !ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(row), captured.data(), captured.size(), &bytes) ||
                    bytes != captured.size() || !asar::ValidateRegistryRoute(captured, route.id, route.source, route.packed)) { error = ERROR_INVALID_DATA; break; }
                rows[index] = row;
            }
            if (!error && !rows[index]) error = ERROR_NOT_FOUND;
        }
        for (size_t index = 0; !error && index < routes.size(); ++index) {
            const auto& route = routes[index];
            auto row = std::span(reinterpret_cast<unsigned char*>(rows[index]), asar::RegistryRowBytes);
            if (!asar::BindRegistryRoute(row, route.id, route.source, route.packed) ||
                !reinterpret_cast<bool(__fastcall*)(void*)>(image + 0x1101d50)(row.data() + asar::RegistryModuleSizeOffset)) { error = ERROR_INVALID_DATA; break; }
        }
        if (!error) { registryRoutesBound.store(count); RecordBridgeEvent("campaign.registry-routes-bound", L"all-maps", count); }
    } catch (...) { error = ERROR_UNHANDLED_EXCEPTION; }
    ReleaseSRWLockExclusive(&control); return error;
}
