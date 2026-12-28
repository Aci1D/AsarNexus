#include "CampaignBootstrap.h"
#include "ForgeImageProfile.h"
#include "CampaignBootstrapInternal.h"
#include "CampaignCompletionObserver.h"
#include "CampaignEntryRoute.h"
#include "CampaignLocalEntryRouter.h"
#include "CampaignMenuGraphPatcher.h"
#include "CampaignRegistryImporter.h"
#include "CoopBridge.h"
#include "UiFontGuard.h"
#include "CampaignInterfaceProfile.h"
#include "CampaignSpartanChoice.h"
#include "GraphicsSettingsDispatch.h"
#include "AiDialogueSwitch.h"
#include "CampaignDialogueBanks.h"
#include "CampaignDisplay.h"
#include "CampaignLocalReport.h"
#include "CampaignReportCommit.h"
#include "RenderLifecycle.h"
#include "NativePatchSet.h"
#include "CampaignMenuModules.h"
#include "ScriptedSoundGuard.h"
#include "FlockGuard.h"
#include "ShieldVitalityGuard.h"
#include "CoopSimulationCompat.h"
#include "TmsClientBridge.h"
#include <atomic>
#include <map>
#include <set>
#include <sstream>
#include <vector>
#include <cstring>

namespace asar::campaign {
namespace {

unsigned char* gBase = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
std::atomic<uint32_t> gRetainFault{}, gRetainedHits{}, gRetainedRejected{}, gRetainedRebound{}, gRetainedValidated{}, gInputActions{};
uint32_t gTitlePhase{}, gControlsReady{};
std::atomic<uint32_t> gBootstrapFault{};
std::atomic<uint32_t> gReportPhase{};
std::atomic<bool> gReportCommitPending{};
uintptr_t gReportRoot{}, gReportOriginal{}, gReportNew{};
uint32_t gReportBytes{}, gReportNewBytes{};
std::vector<unsigned char> gReportBefore;
std::atomic<uint32_t> gStartPhase{}, gStartFault{};
uint64_t gTitleStable{};
asar::CampaignMenuView gOwner{};
uintptr_t gTitleRoot{}, gTitleOriginal{}, gTitleNew{};
uint32_t gTitleBytes{}, gTitleNewBytes{};
std::vector<BootstrapRoot> gRetained;
std::vector<BootstrapProof> gVersions;
uintptr_t gUnicodeType{};
std::atomic<bool> gArmed{};

void retainLoad(ProbeFrame& frame) {
    Require(!gArmed.load() && GetMenuPatchPhase() == 4);
    const auto data = BootstrapReadFrameFile(frame);
    BootstrapReader r{data};
    r.header(0x49553548);
    const auto table = BootstrapRoots();
    std::set<uint32_t> seen;
    const auto count = r.count(1, 4096);
    for (uint32_t i = 0; i < count; ++i) {
        auto proof = r.proof();
        Require(seen.insert(proof.id).second);
        const auto entry = BootstrapResolve(table, proof);
        Require(BootstrapValue<uintptr_t>(entry.row + 8) == 0, ERROR_BUSY);
        gRetained.push_back(entry);
    }
    Require(table.contains(0xd0942c43));
    gUnicodeType = BootstrapValue<uintptr_t>(table.at(0xd0942c43).root);
    const auto n = r.count(0, 8192);
    for (uint32_t i = 0; i < n; ++i) {
        const auto p = r.proof();
        Require(seen.contains(p.id) && p.id != 0xd0942c43 && BootstrapValue<uintptr_t>(table.at(p.id).root) == gUnicodeType);
        gVersions.push_back(p);
    }
    r.end();
    gArmed.store(true);
}

bool __fastcall eligibleControl(void* object, void* argument) {
    reinterpret_cast<bool(__fastcall*)(void*, void*)>(BootstrapRva(0x171cc50))(object, argument);
    return reinterpret_cast<bool(__fastcall*)()>(BootstrapRva(0x21483b0))();
}
void __fastcall executeControl(void* object, void* argument) {
    ++gInputActions;
    reinterpret_cast<void(__fastcall*)(void*, void*)>(BootstrapRva(0x17bb140))(object, argument);
}
void installControls() {
    Require(GetMenuPatchPhase() == 4 && !gControlsReady);
    auto** slots = reinterpret_cast<void**>(BootstrapRva(0x37149f0 + 0x68));
    Require(slots[0] == reinterpret_cast<void*>(BootstrapRva(0x171cc50)) && slots[1] == reinterpret_cast<void*>(BootstrapRva(0x171d030)), ERROR_REVISION_MISMATCH);
    DWORD old{}, ignored{};
    Require(VirtualProtect(slots, 16, PAGE_READWRITE, &old) != 0);
    InterlockedExchangePointer(slots, reinterpret_cast<void*>(&eligibleControl));
    InterlockedExchangePointer(slots + 1, reinterpret_cast<void*>(&executeControl));
    gControlsReady = 1;
    Require(VirtualProtect(slots, 16, old, &ignored) != 0);
}

void commitPreparedReport() {
    Require(gReportPhase.load() == 2, ERROR_NOT_READY);
    const auto report = BootstrapResolve(BootstrapRoots(), {0xf79a5480, 0x53880889f79a5480, 0x2a2a066f396f13b3});
    Require(report.root == gReportRoot && BootstrapValue<uintptr_t>(gReportRoot + 160) == gReportOriginal &&
        BootstrapValue<uint32_t>(gReportRoot + 184) == gReportBytes &&
        BootstrapMemory(gReportOriginal, gReportBytes) == gReportBefore, ERROR_REVISION_MISMATCH);
    *reinterpret_cast<uintptr_t*>(gReportRoot + 160) = gReportNew;
    *reinterpret_cast<uint32_t*>(gReportRoot + 184) = gReportNewBytes;
    gReportPhase.store(3);
}

void tick() {
    const auto menu = BootstrapInspect();
    if (gTitlePhase == 1 && menu.name == BootstrapMenuHash("off") && !menu.screen) {
        Require(menu.receiver == gOwner.receiver && BootstrapValue<uintptr_t>(gTitleRoot + 160) == gTitleOriginal && BootstrapValue<uint32_t>(gTitleRoot + 184) == gTitleBytes);
        *reinterpret_cast<uintptr_t*>(gTitleRoot + 160) = gTitleNew; *reinterpret_cast<uint32_t*>(gTitleRoot + 184) = gTitleNewBytes;
        gTitlePhase = 2; BootstrapDispatch(menu, "goto_title_screen");
    }
    if (gTitlePhase == 2) {
        if (menu.name == BootstrapMenuHash("main_menu") && menu.screen) {
            if (!gTitleStable) gTitleStable = GetTickCount64();
            if (GetTickCount64() - gTitleStable >= 1000) {
                Require(BootstrapValue<uintptr_t>(gTitleRoot + 160) == gTitleNew && BootstrapValue<uint32_t>(gTitleRoot + 184) == gTitleNewBytes);
                *reinterpret_cast<uintptr_t*>(gTitleRoot + 160) = gTitleOriginal; *reinterpret_cast<uint32_t*>(gTitleRoot + 184) = gTitleBytes;
                gTitlePhase = 3; gTitleStable = 0;
            }
        } else gTitleStable = 0;
    }
    StepMenuGraphTick(menu);
    if (gReportCommitPending.load() && gReportPhase.load() == 2 &&
        menu.name == BootstrapMenuHash("off") && !menu.screen) {
        Require(menu.receiver == gOwner.receiver && menu.definition == gOwner.definition);
        Require(BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)) == 0, ERROR_BUSY);
        commitPreparedReport();
        BootstrapDispatch(menu, "goto_main_menu");
        gReportCommitPending.store(false);
    }
}

DWORD run(ProbeFrame& frame, unsigned char* image) {
    if (gBase) Require(gBase == image); else gBase = image;
    Require(asar::VerifyForgePeHeaders(gBase), ERROR_REVISION_MISMATCH);
    Require(CampaignInterfacesMatch(gBase), ERROR_REVISION_MISMATCH);
    if (frame.operation == 35) {
        const auto table = BootstrapRoots(); Require(table.contains(0x003d87f1), ERROR_NOT_FOUND);
        const auto root = BootstrapResolve(table, {0x003d87f1, frame.offset, frame.length}).root;
        Require(BootstrapValue<uintptr_t>(root) == BootstrapRva(0x36a5f38), ERROR_REVISION_MISMATCH);
        const auto before = BootstrapValue<uintptr_t>(root + 20); const auto bytes = BootstrapValue<uint32_t>(root + 44);
        Require(bytes > 0 && bytes <= sizeof(frame.bytes));
        if (!frame.requested) { const auto source = BootstrapMemory(before, bytes); memcpy(frame.bytes, source.data(), source.size()); frame.returned = bytes; return 0; }
        return asar::SetCampaignDisplayScript(root, before, bytes, frame.bytes, frame.requested);
    }
    if (frame.operation == 12 || frame.operation == 15) {
        if (frame.operation == 15 && GetRegistryImportPhase() == 0) {
            try { tick(); } catch (const BootstrapFailure& f) { if (f.code != ERROR_RETRY) throw; }
        }
        const auto data = CampaignBootstrapEvidence();
        Require(data.size() <= sizeof(frame.bytes)); memcpy(frame.bytes, data.data(), data.size()); frame.returned = static_cast<uint32_t>(data.size()); return 0;
    }
    if (frame.operation == 13) {
        const auto menu = BootstrapInspect(); Require(menu.name == BootstrapMenuHash("title_screen") && menu.screen, ERROR_NOT_READY);
        const auto table = BootstrapRoots(); Require(table.contains(0x277a6)); gTitleRoot = table.at(0x277a6).root;
        Require(BootstrapValue<uintptr_t>(gTitleRoot) == BootstrapRva(0x36a5548), ERROR_REVISION_MISMATCH);
        gTitleOriginal = BootstrapValue<uintptr_t>(gTitleRoot + 160); gTitleBytes = BootstrapValue<uint32_t>(gTitleRoot + 184);
        Require(gTitleBytes > 0 && gTitleBytes <= sizeof(frame.bytes)); const auto data = BootstrapMemory(gTitleOriginal, gTitleBytes);
        memcpy(frame.bytes, data.data(), data.size()); frame.returned = gTitleBytes; return 0;
    }
    if (frame.operation == 14) {
        Require(!gTitlePhase && gTitleRoot && frame.requested > 0 && frame.requested <= sizeof(frame.bytes) && frame.bytes[frame.requested - 1] == 0);
        const auto menu = BootstrapInspect(); Require(menu.name == BootstrapMenuHash("title_screen") && menu.screen); gOwner = menu;
        Require(BootstrapValue<uintptr_t>(gTitleRoot + 160) == gTitleOriginal && BootstrapValue<uint32_t>(gTitleRoot + 184) == gTitleBytes);
        gTitleNew = BootstrapAllocate({frame.bytes, frame.bytes + frame.requested}); gTitleNewBytes = frame.requested;
        BootstrapDispatch(menu, "goto_main_menu_off"); gTitlePhase = 1; return 0;
    }
    if (frame.operation == 16) { Require(GetRegistryImportPhase() == 3 && !GetRegistryImportFault(), ERROR_NOT_READY); LoadMenuGraphResources(frame); return 0; }
    if (frame.operation == 17) { retainLoad(frame); return 0; }
    if (frame.operation == 18) { installControls(); return 0; }
    if (frame.operation == 30) {
        if (gReportPhase.load() == 1) {
            Require(!gReportBefore.empty() && gReportBefore.size() <= sizeof(frame.bytes));
            memcpy(frame.bytes, gReportBefore.data(), gReportBefore.size());
            frame.returned = static_cast<uint32_t>(gReportBefore.size());
            return 0;
        }
        Require(GetMenuPatchPhase() == 4 && gArmed.load() && gControlsReady && !gReportPhase.load(), ERROR_NOT_READY);
        const auto table = BootstrapRoots();
        const auto report = BootstrapResolve(table, {0xf79a5480, 0x53880889f79a5480, 0x2a2a066f396f13b3});
        const auto lua = BootstrapResolve(table, {0x5887e62f, 0xae4ff8065887e62f, 0x59fa44af7a7109e1});
        Require(BootstrapValue<uintptr_t>(report.root) == BootstrapRva(0x36a5548) && BootstrapValue<uintptr_t>(lua.root) == BootstrapRva(0x36a5f38), ERROR_REVISION_MISMATCH);
        bool reportRetained{}, luaRetained{};
        for (const auto& entry : gRetained) { reportRetained |= entry.root == report.root; luaRetained |= entry.root == lua.root; }
        Require(reportRetained && luaRetained, ERROR_NOT_READY);
        gReportRoot = report.root; gReportOriginal = BootstrapValue<uintptr_t>(gReportRoot + 160); gReportBytes = BootstrapValue<uint32_t>(gReportRoot + 184);
        Require(gReportBytes > 1 && gReportBytes <= sizeof(frame.bytes));
        gReportBefore = BootstrapMemory(gReportOriginal, gReportBytes); Require(gReportBefore.back() == 0);
        memcpy(frame.bytes, gReportBefore.data(), gReportBefore.size()); frame.returned = gReportBytes;
        gReportPhase.store(1); return 0;
    }
    if (frame.operation == 31) {
        Require(gReportPhase.load() == 1 && GetMenuPatchPhase() == 4, ERROR_NOT_READY);
        Require(frame.requested > 1 && frame.requested <= sizeof(frame.bytes) && frame.bytes[frame.requested - 1] == 0);
        Require(frame.offset == 1);
        if (TryCommitUnchangedReport(gReportBefore, {frame.bytes, frame.requested}, gReportPhase))
            return 0;
        const auto menu = BootstrapInspect(); Require(menu.name == BootstrapMenuHash("main_menu") && menu.screen, ERROR_NOT_READY);
        Require(BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)) == 0, ERROR_BUSY);
        gReportNew = BootstrapAllocate({frame.bytes, frame.bytes + frame.requested});
        gReportNewBytes = frame.requested;
        try {
            BootstrapDispatch(menu, "goto_main_menu_off");
        } catch (...) {
            VirtualFree(reinterpret_cast<void*>(gReportNew), 0, MEM_RELEASE);
            gReportNew = 0;
            gReportNewBytes = 0;
            throw;
        }
        gReportCommitPending.store(true);
        gReportPhase.store(2);
        return 0;
    }
    return ERROR_INVALID_FUNCTION;
}

} // namespace

unsigned char* BootstrapImage() noexcept { return gBase; }
uintptr_t BootstrapRva(uint32_t at) noexcept { return reinterpret_cast<uintptr_t>(gBase) + at; }
std::vector<unsigned char> BootstrapMemory(uintptr_t at, size_t size) {
    Require(size <= 16 * 1024 * 1024); std::vector<unsigned char> data(size); SIZE_T n{};
    Require(size == 0 || (at >= 65536 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(at), data.data(), size, &n) && n == size), ERROR_NOACCESS);
    return data;
}
const asar::CampaignMenuView& BootstrapOwner() noexcept { return gOwner; }
void SetBootstrapOwner(const asar::CampaignMenuView& menu) noexcept { gOwner = menu; }
BootstrapPool BootstrapQueryPool() {
    auto p = BootstrapValue<uintptr_t>(BootstrapRva(0x5f20768)); Require(p && BootstrapValue<uint64_t>(p + 0x20) == 88);
    const auto count = BootstrapValue<uint32_t>(p + 0x4c); Require(count > 0 && count <= 0x15400);
    return {BootstrapValue<uintptr_t>(p + 0x58), count};
}
std::map<uint32_t, BootstrapRoot> BootstrapRoots() {
    const auto p = BootstrapQueryPool(); const auto rows = BootstrapMemory(p.storage, p.count * 88ull);
    std::map<uint32_t, BootstrapRoot> result;
    for (uint32_t i = 0; i < p.count; ++i) {
        const auto* at = rows.data() + i * 88ull; BootstrapRoot root{};
        memcpy(&root.handle, at, 4); memcpy(&root.proof.asset, at + 16, 8); memcpy(&root.proof.checksum, at + 24, 8);
        memcpy(&root.root, at + 40, 8); memcpy(&root.proof.id, at + 76, 4); root.row = p.storage + i * 88ull;
        if (!root.root || root.proof.id == UINT32_MAX || root.handle == UINT32_MAX || (root.handle >> 15) != i) continue;
        if (BootstrapValue<uint32_t>(root.root + 8) != root.proof.id || BootstrapValue<uint32_t>(root.root + 12) != root.handle) continue;
        Require(result.emplace(root.proof.id, root).second, ERROR_DUP_NAME);
    }
    return result;
}
BootstrapRoot BootstrapResolve(const std::map<uint32_t, BootstrapRoot>& table, const BootstrapProof& proof) {
    const auto found = table.find(proof.id); Require(found != table.end(), ERROR_NOT_FOUND);
    Require(found->second.proof.asset == proof.asset && found->second.proof.checksum == proof.checksum, ERROR_REVISION_MISMATCH);
    return found->second;
}
uintptr_t BootstrapAllocate(const std::vector<unsigned char>& data) {
    if (data.empty()) return 0;
    auto* p = VirtualAlloc(nullptr, data.size(), MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE); Require(p != nullptr, ERROR_NOT_ENOUGH_MEMORY);
    memcpy(p, data.data(), data.size()); return reinterpret_cast<uintptr_t>(p);
}
std::vector<unsigned char> BootstrapReadFrameFile(ProbeFrame& frame) {
    uint64_t h{}; memcpy(&h, frame.bytes, 8); const auto handle = reinterpret_cast<HANDLE>(h); LARGE_INTEGER size{}, zero{};
    Require(GetFileType(handle) == FILE_TYPE_DISK && GetFileSizeEx(handle, &size) && size.QuadPart > 0 && size.QuadPart <= 16 * 1024 * 1024 && SetFilePointerEx(handle, zero, nullptr, FILE_BEGIN));
    std::vector<unsigned char> data(static_cast<size_t>(size.QuadPart)); DWORD n{};
    Require(ReadFile(handle, data.data(), static_cast<DWORD>(data.size()), &n, nullptr) && n == data.size()); frame.length = data.size(); return data;
}
uint32_t BootstrapRegistryPhase() noexcept { return GetRegistryImportPhase(); }
DWORD BootstrapRegistryThread() noexcept { return GetRegistryImportThread(); }
uint32_t BootstrapReportPhase() noexcept { return gReportPhase.load(); }
bool BootstrapHasRetainedAssets() noexcept { return !gRetained.empty(); }
uint32_t BootstrapObservationRetries() noexcept { return GetMenuObservationRetries(); }

} // namespace asar::campaign

DWORD asar::PrepareCampaignMenuRoute(unsigned char* image, NativePatchSet& patches) noexcept {
    if (image != asar::campaign::BootstrapImage()) return ERROR_INVALID_ADDRESS;
    try {
        if (const auto e = asar::campaign::PrepareMainMenuGraphInitHook(image, patches)) return e;
        return asar::campaign::PrepareCoopReturnDispatchHook(image, patches);
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}

std::string CampaignBootstrapEvidence() {
    using namespace asar::campaign;
    const auto modules = asar::ObserveCampaignMenuModules();
    asar::CampaignMenuView menu{}; DWORD error = gBootstrapFault.load(); bool observationPending{};
    try { if (gBase) menu = BootstrapInspect(); } catch (const BootstrapFailure& f) { if (f.code == ERROR_RETRY) observationPending = true; else error = f.code; } catch (...) { error = ERROR_UNHANDLED_EXCEPTION; }
    uint32_t postgameUi{};
    try { if (gBase) postgameUi = BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)); } catch (...) { postgameUi = 0; }
    bool screenReady = false;
    try {
        screenReady = BootstrapScreenReady(menu.screen);
    } catch (...) { screenReady = false; }
    const bool selectionAssets = asar::CampaignSelectionAssetsReady();
    std::ostringstream out;
    out << "{\"node\":" << menu.name << ",\"screen\":" << (menu.screen ? "true" : "false")
        << ",\"screenReady\":" << (screenReady ? "true" : "false")
        << ",\"menuObservationPending\":" << (observationPending ? "true" : "false")
        << ",\"menuObservationRetries\":" << GetMenuObservationRetries()
        << ",\"display\":" << asar::CampaignDisplayEvidence()
        << ",\"mainMenu\":" << (menu.name == BootstrapMenuHash("main_menu") && menu.screen ? "true" : "false")
        << ",\"titleScreen\":" << (menu.name == BootstrapMenuHash("title_screen") && menu.screen ? "true" : "false")
        << ",\"nativeCampaignControl\":true"
        << ",\"reportPhase\":" << gReportPhase.load()
        << asar::FormatCoopObservationFields(postgameUi, selectionAssets);
    AppendMenuGraphEvidence(out);
    AppendCompletionObserverEvidence(out, postgameUi);
    out << ",\"localReport\":" << asar::CampaignLocalReportEvidence()
        << ",\"titlePhase\":" << gTitlePhase << ",\"retained\":" << gRetained.size()
        << ",\"retentionHits\":" << gRetainedHits.load() << ",\"retentionValidated\":" << gRetainedValidated.load()
        << ",\"retentionRejected\":" << gRetainedRejected.load() << ",\"retentionRebound\":" << gRetainedRebound.load()
        << ",\"retentionFault\":" << gRetainFault.load()
        << ",\"menuModules\":{\"carried\":" << modules.carried << ",\"present\":" << modules.present
        << ",\"missing\":" << modules.missing << ",\"faults\":" << modules.faults << '}'
        << ",\"fontSkips\":" << asar::ObserveUiFontGuard().skipped
        << ",\"referenceRepairs\":" << asar::ObserveUiFontGuard().repaired
        << ",\"controlsReady\":" << gControlsReady << ",\"controlActions\":" << gInputActions.load();
    AppendRegistryImportEvidence(out);
    const auto graphics = asar::ObserveGraphicsSettings();
    out << ",\"graphicsSettings\":{\"phase\":" << graphics.phase << ",\"fault\":" << graphics.fault
        << ",\"deferred\":" << graphics.deferred << ",\"completed\":" << graphics.completed
        << ",\"contextTicks\":" << graphics.contextThreads << ",\"thread\":" << graphics.thread << '}'
        << ",\"startPhase\":" << gStartPhase.load() << ",\"startFault\":" << gStartFault.load()
        << ",\"campaignRequests\":" << CampaignAcceptedRequests()
        << ",\"guards\":{\"shieldVitality\":" << asar::ShieldVitalityGuardEvidence()
        << ",\"coopSimulationCompat\":" << asar::CoopSimulationCompatEvidence()
        << ",\"scriptedSound\":" << asar::ScriptedSoundGuardEvidence()
        << ",\"flock\":" << asar::FlockGuardEvidence()
        << '}' << ",\"error\":" << error << '}';
    return out.str();
}

DWORD CampaignBeginRegistry(const std::vector<std::string>& paths) noexcept {
    return asar::campaign::BeginCampaignRegistryImport(paths);
}

void __fastcall CampaignUpdateUi() {
    using namespace asar::campaign;
    asar::ServiceCampaignDialogueBanks();
    asar::ServiceAiDialogue();
    asar::ServiceCampaignSpartanChoice();
    ServiceCoopBridge();
    asar::storage::ServiceTmsClientMainThread();
    ServiceDeferredCoopReturn();
    asar::JournalCampaignAutoAdvance();
    asar::ServiceGraphicsSettings(); asar::ServiceCampaignDisplay();
    ServiceRegistryImportTick();
    const auto menuWork = GetMenuPatchPhase();
    if (GetRegistryImportPhase() == 3 && !gBootstrapFault.load() &&
        (menuWork == 1 || menuWork == 2 || gReportCommitPending.load())) {
        try { tick(); } catch (const BootstrapFailure& f) { if (f.code != ERROR_RETRY) gBootstrapFault.store(f.code); } catch (...) { gBootstrapFault.store(ERROR_UNHANDLED_EXCEPTION); }
    }
    asar::ServiceCampaignLocalReport(
        gReportPhase.load() == 3 && (CampaignAcceptedRequests() != 0 || CoopBridgeHasActiveEndpoint() || IsCoopMatchReturnLatched()),
        GetRegistryImportThread());
    reinterpret_cast<void(__fastcall*)()>(BootstrapRva(0x869460))();
    SynchronizeReportBindingTrial(); ObserveTransitionState();
    asar::JournalRenderLifecycle();
    ObserveReportWindowState(); asar::ServiceGraphicsSettings();
}

void __fastcall CampaignMarkUi() {
    using namespace asar::campaign;
    reinterpret_cast<void(__fastcall*)()>(BootstrapRva(0x29eec30))();
    if (!gArmed.load()) return;
    ++gRetainedHits;
    try {
        const auto p = BootstrapQueryPool();
        for (auto& item : gRetained) {
            try {
                Require((item.handle >> 15) < p.count && item.row == p.storage + (item.handle >> 15) * 88ull);
                Require(BootstrapValue<uint32_t>(item.row) == item.handle && BootstrapValue<uintptr_t>(item.row + 8) == 0 &&
                        BootstrapValue<uint64_t>(item.row + 16) == item.proof.asset && BootstrapValue<uint32_t>(item.row + 76) == item.proof.id);
                const auto root = BootstrapValue<uintptr_t>(item.row + 40); const auto checksum = BootstrapValue<uint64_t>(item.row + 24);
                Require(root && BootstrapValue<uint32_t>(root + 8) == item.proof.id && BootstrapValue<uint32_t>(root + 12) == item.handle);
                if (root != item.root || checksum != item.proof.checksum) {
                    bool oldVersion{}, newVersion{};
                    for (const auto& v : gVersions)
                        if (v.id == item.proof.id && v.asset == item.proof.asset) { oldVersion |= v.checksum == item.proof.checksum; newVersion |= v.checksum == checksum; }
                    Require(BootstrapValue<uintptr_t>(root) == gUnicodeType && oldVersion && newVersion, ERROR_REVISION_MISMATCH);
                    item.root = root; item.proof.checksum = checksum; ++gRetainedRebound;
                }
                auto* flags = reinterpret_cast<volatile SHORT*>(item.row + 80); const auto current = BootstrapValue<uint16_t>(item.row + 80);
                if ((current & 0xa000) == 0xa000) InterlockedAnd16(flags, static_cast<SHORT>(0x7fff));
                ++gRetainedValidated;
            } catch (...) { ++gRetainedRejected; }
        }
    } catch (const BootstrapFailure& f) { gRetainFault.store(f.code); } catch (...) { gRetainFault.store(ERROR_UNHANDLED_EXCEPTION); }
}

DWORD CampaignBootstrapRequest(ProbeFrame& frame, unsigned char* image) noexcept {
    try { return asar::campaign::run(frame, image); }
    catch (const asar::campaign::BootstrapFailure& f) { return f.code; }
    catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
}
