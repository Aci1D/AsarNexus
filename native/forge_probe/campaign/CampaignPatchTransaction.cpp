#include "CampaignPatchTransaction.h"
#include "CampaignBridgeRelays.h"
#include "CampaignBridgeTelemetry.h"
#include <tlhelp32.h>
#include <array>
#include <cstring>
#include <utility>

#include "GpuFailureGuards.h"
#include "RenderLifecycle.h"
#include "CinematicLetterbox.h"
#include "FacialDeformation.h"
#include "GraphicsSettingsDispatch.h"
#include "CampaignBootstrap.h"
#include "CampaignLocalReport.h"
#include "CampaignPregame.h"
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
#include "UiFontGuard.h"
#include "FreeTypeRasterGuard.h"
#include "CampaignSpartanChoice.h"
#include "InflateAccel.h"
#include "CampaignMovies.h"
#include "CampaignMenuModules.h"
#include "CampaignDisplay.h"
#include "PerfOverlay.h"
#include "SurfaceResumeGuard.h"
#include "CampaignDownedInput.h"
#include "CampaignScanInput.h"
#include "CoopHandoffObserver.h"
#include "CoopSessionDocumentBoundary.h"
#include "TmsClientBridge.h"

namespace asar::campaign {
namespace {
struct RenderCall { uint32_t rva, thunkOffset; };
constexpr RenderCall renderCalls[]{{0x72925d, 96}, {0x15f166f, 112}, {0x15f167e, 128}};
template<class Visitor> void visitRenderCalls(Visitor&& visit) {
    for (const auto& call : renderCalls) visit(call.rva, call.thunkOffset);
}


template<typename T>
bool readMem(const void* address, T& value) noexcept {
    SIZE_T returned{};
    return ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(T), &returned) && returned == sizeof(T);
}

struct AdapterStageEntry {
    const char* step;
    DWORD (*prepare)(const BridgeInstallContext& ctx, asar::NativePatchSet& patches);
    void (*commit)();
    void (*rollback)();
};

template<DWORD(*Fn)(unsigned char*, asar::NativePatchSet&)>
DWORD wrapStdPrepare(const BridgeInstallContext& ctx, asar::NativePatchSet& patches) { return Fn(ctx.image, patches); }
template<DWORD(*Fn)(unsigned char*)>
DWORD wrapImgPrepare(const BridgeInstallContext& ctx, asar::NativePatchSet&) { return Fn(ctx.image); }
DWORD prepareMoviesStage(const BridgeInstallContext& ctx, asar::NativePatchSet& patches) {
    std::vector<asar::MovieInput> inputs;
    if (const auto e = ctx.collectMovieInputs(inputs)) return e;
    return asar::PrepareCampaignMovies(ctx.image, inputs, patches);
}

// Table-driven adapter prepare/commit/rollback list (R5 appends TmsClientBridge here).
constexpr AdapterStageEntry kPatchAdapters[] = {
    {"prepare-tms-bridge", wrapStdPrepare<asar::storage::PrepareTmsClientBridge>, nullptr, asar::storage::RollbackTmsClientBridge},
    {"prepare-display", wrapStdPrepare<asar::PrepareCampaignDisplay>, nullptr, asar::RollbackCampaignDisplay},
#if ASAR_HIGH_RES_FXAA_THRESHOLD
    {"prepare-high-res-fxaa-threshold", wrapStdPrepare<asar::PrepareHighResFxaaThreshold>, asar::CommitHighResFxaaThreshold, asar::RollbackHighResFxaaThreshold},
#endif
    {"prepare-display", wrapStdPrepare<asar::PrepareSurfaceResumeGuard>, asar::CommitSurfaceResumeGuard, asar::RollbackSurfaceResumeGuard},
    {"prepare-display", wrapStdPrepare<asar::PrepareMaterialPinStreaming>, asar::CommitMaterialPinStreaming, asar::RollbackMaterialPinStreaming},
#if ASAR_ASYNC_TEXTURE_UPLOAD
    {"prepare-display", wrapStdPrepare<asar::PrepareAsyncTextureUpload>, asar::CommitAsyncTextureUpload, asar::RollbackAsyncTextureUpload},
#endif
    {"prepare-display", wrapStdPrepare<asar::PreparePerfOverlay>, asar::CommitPerfOverlay, asar::RollbackPerfOverlay},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignDownedInput>, asar::CommitCampaignDownedInput, asar::RollbackCampaignDownedInput},
    {"prepare-input-menu", wrapImgPrepare<asar::PrepareCampaignScanInput>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignMenuModules>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignSpartanChoice>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignCharacterSelection>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignCompletionObservation>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignMenuRoute>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignReportReadiness>, nullptr, nullptr},
    {"prepare-input-menu", wrapStdPrepare<asar::PrepareCampaignAutoAdvance>, nullptr, nullptr},
    {"prepare-movies", prepareMoviesStage, nullptr, nullptr},
    {"prepare-sound-guard", wrapStdPrepare<asar::PrepareSoundTagGuard>, asar::CommitSoundTagGuard, asar::RollbackSoundTagGuard},
    {"prepare-scripted-sound-guard", wrapStdPrepare<asar::PrepareScriptedSoundGuard>, asar::CommitScriptedSoundGuard, asar::RollbackScriptedSoundGuard},
    {"prepare-flock-guard", wrapStdPrepare<asar::PrepareFlockGuard>, asar::CommitFlockGuard, asar::RollbackFlockGuard},
    {"prepare-shield-vitality-guard", wrapStdPrepare<asar::PrepareShieldVitalityGuard>, asar::CommitShieldVitalityGuard, asar::RollbackShieldVitalityGuard},
    {"prepare-inflate", wrapStdPrepare<asar::PrepareInflateAccel>, asar::CommitInflateAccel, asar::RollbackInflateAccel},
    {"prepare-ai-dialogue", wrapImgPrepare<asar::PrepareAiDialogue>, nullptr, asar::RollbackAiDialogue},
    {"prepare-ai-voice-selection", [](const BridgeInstallContext& c, asar::NativePatchSet& p) -> DWORD { return asar::PrepareAiVoiceSelection(c.image, p); }, nullptr, nullptr},
    {"prepare-coop-session-observers", wrapStdPrepare<PrepareCoopHandoffObserver>, nullptr, nullptr},
    {"prepare-coop-network-module-binding", wrapStdPrepare<asar::PrepareCoopNetworkModuleBinding>, asar::CommitCoopNetworkModuleBinding, asar::RollbackCoopNetworkModuleBinding},
    {"prepare-coop-simulation-compat", wrapStdPrepare<asar::PrepareCoopSimulationCompat>, asar::CommitCoopSimulationCompat, asar::RollbackCoopSimulationCompat},
    {"prepare-freetype-guard", [](const BridgeInstallContext& c, asar::NativePatchSet& p) -> DWORD { return asar::PrepareFreeTypeRasterGuard(c.image, p); }, nullptr, nullptr},
    // R5 slot: TmsClientBridge registers here in one row.
};

void rollbackPreparedAdapters(size_t preparedCount) noexcept {
    for (size_t i = preparedCount; i > 0; --i) {
        if (kPatchAdapters[i - 1].rollback) kPatchAdapters[i - 1].rollback();
    }
}

struct SavedBytePatch {
    uint32_t rva{};
    size_t size{};
    std::array<unsigned char, 16> before{};
    void capture(const unsigned char* image, uint32_t at, size_t n) noexcept {
        rva = at; size = n; memcpy(before.data(), image + at, n);
    }
    void restore(unsigned char* image) const noexcept {
        memcpy(image + rva, before.data(), size);
        FlushInstructionCache(GetCurrentProcess(), image + rva, size);
    }
};

bool suspendSiblingThreads(unsigned char* image, const asar::NativePatchSet& displayPatches, std::vector<HANDLE>& threads) noexcept {
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snapshot == INVALID_HANDLE_VALUE) return false;
    THREADENTRY32 row{}; row.dwSize = sizeof(row);
    bool safe = Thread32First(snapshot, &row) != 0;
    while (safe) {
        if (row.th32OwnerProcessID == GetCurrentProcessId() && row.th32ThreadID != GetCurrentThreadId()) {
            if (threads.size() == 1024) { safe = false; break; }
            HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, row.th32ThreadID);
            if (!thread || SuspendThread(thread) == static_cast<DWORD>(-1)) { if (thread) CloseHandle(thread); safe = false; break; }
            threads.push_back(thread);
            CONTEXT context{}; context.ContextFlags = CONTEXT_CONTROL;
            if (!GetThreadContext(thread, &context) || RipInProtectedBridgeRange(image, context.Rip, displayPatches)) {
                safe = false; break;
            }
        }
        if (!Thread32Next(snapshot, &row)) break;
    }
    CloseHandle(snapshot);
    return safe;
}

} // namespace

DWORD RunCampaignBridgeInstall(const BridgeInstallContext& ctx) {
    unsigned char* image = ctx.image;
    auto& prog = *ctx.progress;
    prog = {"profile", 0, 0, 0};
    const auto stage = [&](DWORD code) {
        prog.fault = code;
        RecordInstallLog(prog.step, code, ctx.active->load());
        RecordInstallStageFailure(prog.step, code, prog.patchCount, prog.regionCount);
        return code;
    };
    wchar_t dred[2]{};
    if (GetEnvironmentVariableW(L"ASARNEXUS_ENABLE_DRED", dred, 2) == 1 && dred[0] == L'1') {
        if (const auto diagnostics = GetModuleHandleW(L"AsarNexus.Diagnostics.dll")) {
            using EnableDred = HRESULT(WINAPI*)();
            if (const auto enable = reinterpret_cast<EnableDred>(GetProcAddress(diagnostics, "AsarEnableDeviceRemovedExtendedData")))
                (void)enable();
        }
    }
    if (!ctx.packageDirectory || !VerifyCampaignBridgeProfile(image, *ctx.packageDirectory))
        return stage(ERROR_REVISION_MISMATCH);
    asar::GpuFailureGuardProfile guardProfile{};
    if (const auto guards = asar::PrepareGpuFailureGuards(image, guardProfile)) return stage(guards);
    DWORD64 resourceBase{}, timestampBase{};
    const auto* resourceFrame = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(image + asar::ResourceResultRva), &resourceBase, nullptr);
    const auto* timestampFrame = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(image + asar::TimestampMapResultRva), &timestampBase, nullptr);
    if (!resourceFrame || !timestampFrame || resourceBase != reinterpret_cast<DWORD64>(image) || timestampBase != resourceBase ||
        resourceFrame->BeginAddress != 0x157a930 || resourceFrame->EndAddress != 0x157ab82 || resourceFrame->UnwindData != 0x4023ad0 ||
        timestampFrame->BeginAddress != 0x15dd1a4 || timestampFrame->EndAddress != 0x15dd282 || timestampFrame->UnwindData != 0x4032a14) {
        return stage(ERROR_REVISION_MISMATCH);
    }
    if (const auto lifecycle = asar::PrepareRenderLifecycle(image)) return stage(lifecycle);

    size_t preparedAdapters = 0;
    struct PreparedAdaptersGuard {
        std::atomic<bool>* active{};
        size_t& count;
        ~PreparedAdaptersGuard() {
            if (active->load()) return;
            rollbackPreparedAdapters(count);
        }
    } adaptersGuard{ctx.active, preparedAdapters};

    asar::NativePatchSet displayPatches;
    if (const auto e = displayPatches.AllocateNear(image)) return stage(e);
    for (const auto& entry : kPatchAdapters) {
        prog.step = entry.step;
        if (const auto e = entry.prepare(ctx, displayPatches)) return stage(e);
        ++preparedAdapters;
    }
    prog.patchCount = displayPatches.sites.size();
    prog.step = "seal-adapters";
    if (const auto e = displayPatches.Seal()) return stage(e);
    prog.step = "prepare-engine-hooks";
    asar::PregamePatch pregamePatch;
    if (const auto e = asar::PrepareCampaignPregame(image, pregamePatch)) return stage(e);
    {
        if (const auto e = asar::PrepareCinematicLetterbox(image)) return stage(e);
    }
    {
        if (const auto e = asar::PrepareFacialDeformation(image)) return stage(e);
    }
    asar::GpuDeferredReleasePatch gpuReleasePatch;
    if (const auto e = asar::PrepareGpuDeferredRelease(image, gpuReleasePatch)) {
        asar::AbandonGpuDeferredRelease(gpuReleasePatch); return stage(e);
    }
    struct GpuReleaseGuard {
        asar::GpuDeferredReleasePatch* patch{};
        bool keep{};
        ~GpuReleaseGuard() { if (patch && !keep) asar::AbandonGpuDeferredRelease(*patch); }
    } gpuReleaseGuard{&gpuReleasePatch};
    asar::UiFontGuardPatch uiFontPatch;
    if (const auto e = asar::PrepareUiFontGuard(image, uiFontPatch)) return stage(e);
    asar::Ui4kAssetGatePatch ui4kGatePatch;
    prog.step = "prepare-ui-4k-asset-gate";
    if (const auto e = asar::PrepareUi4kAssetGate(image, ui4kGatePatch)) return stage(e);
    prog.step = "prepare-engine-hooks";

    if (HasOverlappingExistingBridgeSite(image, displayPatches)) return stage(ERROR_INVALID_ADDRESS);
    if (*reinterpret_cast<void**>(image + 0x38f47b8) != image + 0x25101b0 ||
        *reinterpret_cast<void**>(image + 0x46c0368) != image + 0x1104ca0) {
        return stage(ERROR_REVISION_MISMATCH);
    }
    ID3D12Device* device{}; void** table{}; BridgeGraphicsCreateFn graphics{}; BridgeCommittedCreateFn committedCreate{};
    if (!readMem(image + GraphicsDeviceRva, device) || !device || !readMem(device, table) || !table ||
        !readMem(table + 10, graphics) || !graphics || !readMem(table + 27, committedCreate) || !committedCreate) {
        return stage(ERROR_NOT_READY);
    }
    for (const void* fn : {reinterpret_cast<const void*>(graphics), reinterpret_cast<const void*>(committedCreate)}) {
        MEMORY_BASIC_INFORMATION method{};
        if (!VirtualQuery(fn, &method, sizeof(method)) || method.State != MEM_COMMIT ||
            !(method.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY))) {
            return ERROR_INVALID_ADDRESS;
        }
    }
    std::array<unsigned char, asar::ResourceResultBytes> resourceJump{};
    std::array<unsigned char, asar::TimestampMapResultBytes> timestampJump{};
    BridgeRelayPages relays{};
    if (const auto e = PrepareBridgeRelays(ctx, resourceBase, *resourceFrame, *timestampFrame, resourceJump, timestampJump, relays))
        return stage(e);

    asar::RenderSwapPatch swapPatch;
    if (const auto e = asar::PrepareRenderSwapPatch(image, swapPatch)) { relays.freeUnpublished(); return stage(e); }
    auto regions = BuildBridgeProtectionRegions(image, table, displayPatches);
    prog.regionCount = regions.size();
    std::vector<HANDLE> threads; threads.reserve(1024);

    if (const auto e = asar::PrepareGraphicsSettings(image)) { relays.freeUnpublished(); return stage(e); }
    if (const auto e = asar::pipelines::PreparePipelineLibrary(image)) {
        const auto ev = asar::pipelines::PipelineLibraryEvidence();
        RecordBridgeEvent("render.pipeline-library-unavailable", std::wstring(ev.begin(), ev.end()), e);
    }

    // Prepare the existing hook pages before suspension. The UI asset flag is
    // outside this list and uses its existing writable data protection.
    prog.step = "protect-hooks";
    DWORD result = ERROR_SUCCESS;
    for (auto& region : regions) {
        if (!region.address) continue;
        if (!VirtualProtect(region.address, region.bytes, region.access, &region.previous)) {
            result = GetLastError();
            break;
        }
        region.changed = true;
    }
    if (!result) {
        prog.step = "commit-hooks";
        const bool siblingsSuspended = suspendSiblingThreads(image, displayPatches, threads);
        if (!siblingsSuspended) result = ERROR_BUSY;
    }

    bool committed = false;
    bool rolledBackInTransaction = false;
    DWORD rollbackGpuDeferredErr{}, rollbackUi4kGateErr{}, rollbackUiFontErr{}, rollbackPregameErr{}, rollbackLifecycleErr{}, rollbackSwapErr{};
    if (!result && (!asar::GpuFailureGuardsUnchanged(image, guardProfile) || !asar::RenderLifecycleUnchanged(swapPatch) ||
        !asar::CampaignPregameUnchanged(pregamePatch) || !asar::GpuDeferredReleaseUnchanged(gpuReleasePatch) ||
        !asar::UiFontGuardUnchanged(uiFontPatch) || !asar::Ui4kAssetGateUnchanged(ui4kGatePatch) ||
        !displayPatches.Unchanged())) {
        result = ERROR_REVISION_MISMATCH;
    }
    if (!result) {
        *ctx.originals.graphics = graphics;
        *ctx.originals.committedCreate = committedCreate;
        if (InterlockedCompareExchangePointer(table + 10, reinterpret_cast<void*>(ctx.hooks.createGraphics), reinterpret_cast<void*>(graphics)) != reinterpret_cast<void*>(graphics)) {
            result = ERROR_RETRY;
        } else if (InterlockedCompareExchangePointer(table + 27, reinterpret_cast<void*>(ctx.hooks.createCommitted), reinterpret_cast<void*>(committedCreate)) != reinterpret_cast<void*>(committedCreate)) {
            InterlockedCompareExchangePointer(table + 10, reinterpret_cast<void*>(graphics), reinterpret_cast<void*>(ctx.hooks.createGraphics));
            result = ERROR_RETRY;
        }
        if (!result) {
            // Stack-allocated capture array: zero heap allocations or lock acquisitions while sibling threads are suspended.
            constexpr std::pair<uint32_t, size_t> coreSites[]{
                {asar::ResourceResultRva, asar::ResourceResultBytes}, {asar::TimestampMapResultRva, asar::TimestampMapResultBytes},
                {SetNameRva, 13}, {ModuleErrorRva, 14}, {MaterialStepRva, 5}, {MaterialBankRva, 5},
                {MaterialResolveRva, 5}, {MaterialReloadRva, 5}, {0x2a05ba1, 5}, {0x2a0aa6e, 5}, {0x8730b0, 5}};
            std::array<SavedBytePatch, std::size(coreSites) + std::size(renderCalls)> savedSites{};
            size_t savedSiteCount = 0;
            for (const auto& [rva, sz] : coreSites) { savedSites[savedSiteCount++].capture(image, rva, sz); }
            visitRenderCalls([&](uint32_t rva, uint32_t) {
                savedSites[savedSiteCount++].capture(image, rva, 5);
            });
            *ctx.originals.open = *reinterpret_cast<BridgeOpenFn*>(image + CreateFileRva);
            *ctx.originals.attributes = *reinterpret_cast<BridgeAttributesFn*>(image + AttributesRva);
            *ctx.originals.debug = *reinterpret_cast<BridgeDebugFn*>(image + DebugRva);
            void* campaignMapBefore = *reinterpret_cast<void**>(image + 0x38f47b8);
            void* resourceBeforePtr = *reinterpret_cast<void**>(image + 0x46c0368);
            *ctx.originals.campaignMap = reinterpret_cast<BridgeCampaignMapFn>(image + 0x25101b0);
            *ctx.originals.resource = reinterpret_cast<BridgeResourceFn>(image + 0x1104ca0);
            *ctx.originals.setter = reinterpret_cast<BridgeSetterFn>(relays.trampoline);
            *ctx.originals.moduleError = reinterpret_cast<BridgeModuleErrorFn>(relays.reporter);

            memcpy(image + asar::ResourceResultRva, resourceJump.data(), resourceJump.size());
            memcpy(image + asar::TimestampMapResultRva, timestampJump.data(), timestampJump.size());
            EmitAbsJump64(image + SetNameRva, reinterpret_cast<const void*>(ctx.hooks.setMap));
            image[SetNameRva + 12] = 0x90;
            EmitAbsJump64(image + ModuleErrorRva, reinterpret_cast<const void*>(ctx.hooks.moduleError));
            image[ModuleErrorRva + 12] = image[ModuleErrorRva + 13] = 0x90;
            const auto patchCall = [&](uint32_t rva, uint32_t offset) {
                const auto disp = static_cast<int32_t>(reinterpret_cast<intptr_t>(relays.material + offset) - reinterpret_cast<intptr_t>(image + rva + 5));
                image[rva] = 0xe8; memcpy(image + rva + 1, &disp, 4);
                FlushInstructionCache(GetCurrentProcess(), image + rva, 5);
            };
            patchCall(MaterialStepRva, 0);
            for (const auto [rva, offset] : {std::pair{MaterialBankRva, 16u}, std::pair{MaterialResolveRva, 32u},
                std::pair{MaterialReloadRva, 48u}, std::pair{0x2a05ba1u, 64u}, std::pair{0x2a0aa6eu, 64u}, std::pair{0x8730b0u, 80u}}) {
                patchCall(rva, offset);
            }
            visitRenderCalls(patchCall);
            InterlockedExchangePointer(reinterpret_cast<void**>(image + CreateFileRva), reinterpret_cast<void*>(ctx.hooks.openAsset));
            InterlockedExchangePointer(reinterpret_cast<void**>(image + AttributesRva), reinterpret_cast<void*>(ctx.hooks.attributesAsset));
            InterlockedExchangePointer(reinterpret_cast<void**>(image + DebugRva), reinterpret_cast<void*>(ctx.hooks.debugMessage));
            InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x38f47b8), reinterpret_cast<void*>(ctx.hooks.campaignMap));
            InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x46c0368), reinterpret_cast<void*>(ctx.hooks.resource));

            asar::CommitRenderSwapPatch(swapPatch);
            asar::CommitRenderLifecycle();
            asar::CommitCampaignPregame(pregamePatch);
            asar::CommitCinematicLetterbox();
            asar::CommitFacialDeformation();
            result = displayPatches.Commit();
            if (!result) result = asar::CommitUiFontGuard(uiFontPatch);
            if (!result) result = asar::CommitUi4kAssetGate(ui4kGatePatch);
            if (!result) result = asar::CommitGpuDeferredRelease(gpuReleasePatch);
            if (!result) {
                asar::CommitGraphicsSettings();
                for (const auto& entry : kPatchAdapters) if (entry.commit) entry.commit();
                asar::storage::CommitTmsClientBridge(image);
                asar::CommitCampaignDisplay();
                for (size_t i = 0; i < savedSiteCount; ++i)
                    FlushInstructionCache(GetCurrentProcess(), image + savedSites[i].rva, savedSites[i].size);
                ctx.gpuFailureGuardsInstalled->store(true);
                committed = true; ctx.active->store(true);
                gpuReleaseGuard.keep = true;
                displayPatches.Retain();
            } else {
                rolledBackInTransaction = true;
                // PreparedAdaptersGuard clears adapter state after sibling threads resume.
                rollbackGpuDeferredErr = asar::RollbackGpuDeferredRelease(gpuReleasePatch);
                rollbackUi4kGateErr = asar::RollbackUi4kAssetGate(ui4kGatePatch);
                rollbackUiFontErr = asar::RollbackUiFontGuard(uiFontPatch);
                (void)displayPatches.Rollback();
                asar::RollbackFacialDeformation();
                asar::RollbackCinematicLetterbox();
                rollbackPregameErr = asar::RollbackCampaignPregame(pregamePatch);
                rollbackLifecycleErr = asar::RollbackRenderLifecycle();
                rollbackSwapErr = asar::RollbackRenderSwapPatch(swapPatch);
                for (size_t i = 0; i < savedSiteCount; ++i) savedSites[i].restore(image);
                InterlockedExchangePointer(reinterpret_cast<void**>(image + CreateFileRva), reinterpret_cast<void*>(*ctx.originals.open));
                InterlockedExchangePointer(reinterpret_cast<void**>(image + AttributesRva), reinterpret_cast<void*>(*ctx.originals.attributes));
                InterlockedExchangePointer(reinterpret_cast<void**>(image + DebugRva), reinterpret_cast<void*>(*ctx.originals.debug));
                InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x38f47b8), campaignMapBefore);
                InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x46c0368), resourceBeforePtr);
                InterlockedCompareExchangePointer(table + 27, reinterpret_cast<void*>(committedCreate), reinterpret_cast<void*>(ctx.hooks.createCommitted));
                InterlockedCompareExchangePointer(table + 10, reinterpret_cast<void*>(graphics), reinterpret_cast<void*>(ctx.hooks.createGraphics));
                ctx.gpuFailureGuardsInstalled->store(false);
            }
        }
    }
    for (const auto thread : threads) { ResumeThread(thread); CloseHandle(thread); }
    DWORD protectRestoreError = 0;
    for (auto it = regions.rbegin(); it != regions.rend(); ++it) {
        DWORD unused{};
        if (it->changed && !VirtualProtect(it->address, it->bytes, it->previous, &unused)) protectRestoreError = GetLastError();
    }
    if (protectRestoreError) {
        RecordBridgeEvent("render.hook-protect-restore-failed", L"win32=" + std::to_wstring(protectRestoreError) +
            (committed ? L",hooks-remain-installed" : L",install-failed"));
    }
    if (!committed) {
        if (const auto e = asar::RollbackGraphicsSettings())
            RecordBridgeEvent("render.graphics-settings-rollback-failed", L"win32=" + std::to_wstring(e));
    }
    if (rolledBackInTransaction) {
        if (rollbackGpuDeferredErr) RecordBridgeEvent("render.gpu-deferred-rollback-failed", L"win32=" + std::to_wstring(rollbackGpuDeferredErr));
        if (rollbackUi4kGateErr) RecordBridgeEvent("render.ui-4k-asset-gate-rollback-failed", L"win32=" + std::to_wstring(rollbackUi4kGateErr));
        if (rollbackUiFontErr) RecordBridgeEvent("render.ui-font-guard-rollback-failed", L"win32=" + std::to_wstring(rollbackUiFontErr));
        if (rollbackPregameErr) RecordBridgeEvent("render.pregame-rollback-failed", L"win32=" + std::to_wstring(rollbackPregameErr));
        if (rollbackLifecycleErr) RecordBridgeEvent("render.lifecycle-rollback-failed", L"win32=" + std::to_wstring(rollbackLifecycleErr));
        if (rollbackSwapErr) RecordBridgeEvent("render.swap-rollback-failed", L"win32=" + std::to_wstring(rollbackSwapErr));
        RecordBridgeEvent("render.hook-install-rolled-back", L"win32=" + std::to_wstring(result));
    }
    if (committed) {
        const auto gate = asar::ObserveUi4kAssetGate();
        if (gate.installed) {
            RecordBridgeEvent("render.ui-4k-asset-gate", L"before=" + std::to_wstring(gate.beforeFlag) +
                L",after=" + std::to_wstring(gate.currentFlag) + L",force=" + std::to_wstring(gate.forceFlag) +
                L",wpfReq=" + std::to_wstring(gate.wpfRequested) + L",wpfCur=" + std::to_wstring(gate.wpfActive));
        } else {
            RecordBridgeEvent("render.ui-4k-asset-gate", L"readback=unavailable", ERROR_NOACCESS);
        }
        asar::CommitAiDialogue(true);
        asar::MarkFreeTypeRasterGuardCommitted();
        // Start the cache writer after sibling threads have resumed.
        asar::pipelines::CommitPipelineLibrary();
        asar::EnsureCoreWindowSensors();
        ObserveGpuDeviceInstalled(device);
        RecordBridgeEvent("render.gpu-failure-guards-installed", L"committed-resource,timestamp-readback");
    } else {
        asar::pipelines::RollbackPipelineLibrary();
        asar::AbandonGpuDeferredRelease(gpuReleasePatch);
        relays.freeUnpublished();
    }
    return stage(result);
}

} // namespace asar::campaign
