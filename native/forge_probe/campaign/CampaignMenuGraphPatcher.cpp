#include "CampaignMenuGraphPatcher.h"
#include "CampaignBootstrap.h"
#include "CampaignCompletionObserver.h"
#include "CampaignEntryRoute.h"
#include "CampaignLocalEntryRouter.h"
#include "CampaignMenuModules.h"
#include "CampaignMenuRoute.h"
#include "CampaignSelectionScreen.h"
#include "CampaignSpartanChoice.h"
#include <array>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <sstream>

namespace asar::campaign {
namespace {

using Menu = asar::CampaignMenuView;

std::atomic<uint32_t> gMenuPhase{};
std::atomic<uint32_t> gMenuRouteBindings{}, gMenuRouteFault{}, gCoopGraphInitialEventRewrites{};
char gMenuGraphText[6144]{};
std::atomic<uint32_t> gMenuGraphLength{};

struct PointerPatch { int offset, target, length; };
struct ReferencePatch { int block, offset, nameLength, optional; BootstrapProof proof; };
struct HostPatch {
    uint32_t role{}, size{};
    BootstrapProof proof{};
    std::vector<unsigned char> expected;
    std::vector<std::vector<unsigned char>> blocks;
    std::vector<PointerPatch> pointers;
    std::vector<ReferencePatch> references;
};
struct PicturePatch { BootstrapProof proof; std::string name; };
struct SelectionGraphPatch {
    BootstrapProof host, screen;
    std::vector<unsigned char> context, nodes;
    std::array<std::vector<unsigned char>, 2> routes;
    uint32_t nameLength{};
};
struct SharedHandle { uintptr_t object{}, control{}; };
struct AssetKey { uint64_t asset, checksum; uint32_t flags{}, unused{}; };
struct MemoryEdit { uintptr_t at; std::vector<unsigned char> before, after; };

std::vector<HostPatch> gHosts;
std::vector<PicturePatch> gPictures;
std::vector<SelectionGraphPatch> gSelectionGraphs;
SharedHandle gModuleOwner{};
std::array<SharedHandle, 9> gPictureOwners{};
std::array<bool, 9> gPictureRequested{};
uintptr_t gManager{}, gBackend{};
std::vector<MemoryEdit> gEdits;

std::string hex32(uint32_t value) {
    char text[9]{};
    snprintf(text, sizeof(text), "%08x", value);
    return text;
}

void captureMenuRoutes(uintptr_t definition) {
    try {
        if (!definition || gMenuGraphLength.load()) return;
        if (BootstrapValue<uint32_t>(definition) != BootstrapMenuHash("main_menu")) return;
        const auto nodes = BootstrapValue<uintptr_t>(definition + 8);
        const auto count = BootstrapValue<uint32_t>(definition + 24);
        if (!nodes || !count || count > 128) return;
        const auto coop = BootstrapMenuHash("goto_campaign_coop");
        std::string out = "{\"present\":true,\"nodes\":" + std::to_string(count) + ",\"entries\":[";
        uint32_t rows{}, coopTarget{};
        bool coopFound{};
        for (uint32_t i = 0; i < count && rows < 192; ++i) {
            const auto node = nodes + i * 156;
            const auto from = BootstrapValue<uint32_t>(node);
            const auto transitions = BootstrapValue<uintptr_t>(node + 8);
            const auto n = BootstrapValue<uint32_t>(node + 24);
            if (!transitions || !n || n > 256) continue;
            for (uint32_t j = 0; j < n && rows < 192; ++j) {
                const auto key = BootstrapValue<uint32_t>(transitions + j * 108);
                const auto target = BootstrapValue<uint32_t>(transitions + j * 108 + 4);
                if (key == coop) { coopFound = true; coopTarget = target; }
                if (rows++) out += ',';
                out += "[\"" + hex32(from) + "\",\"" + hex32(key) + "\",\"" + hex32(target) + "\"]";
            }
        }
        out += "],\"coopKey\":" + std::string(coopFound ? "true" : "false") + ",\"coopTarget\":\"" + hex32(coopTarget) + "\"}";
        if (out.size() < sizeof(gMenuGraphText)) {
            memcpy(gMenuGraphText, out.data(), out.size());
            gMenuGraphLength.store(static_cast<uint32_t>(out.size()));
        }
    } catch (...) {}
}

char __fastcall initializeCampaignMenuGraph(uintptr_t receiver, int user, int layer,
    uintptr_t parent, uintptr_t definition, int* initialEvent) {
    const auto incoming = GetLastError();
    captureMenuRoutes(definition);
    int overriddenInitialEvent{};
    if (gMenuPhase.load() >= 4 && definition) {
        try {
            if (BootstrapValue<uint32_t>(definition) == BootstrapMenuHash("main_menu")) {
                const auto nodes = BootstrapValue<uintptr_t>(definition + 8);
                const auto count = BootstrapValue<uint32_t>(definition + 24);
                Require(nodes && count > 0 && count < 128);
                uintptr_t transitions{}; uint32_t n{};
                for (uint32_t i = 0; i < count; ++i) {
                    const auto node = nodes + i * 156;
                    if (BootstrapValue<uint32_t>(node) != BootstrapMenuHash("any")) continue;
                    Require(!transitions);
                    transitions = BootstrapValue<uintptr_t>(node + 8);
                    n = BootstrapValue<uint32_t>(node + 24);
                    Require(transitions && n > 0 && n < 256);
                }
                Require(transitions);
                auto rows = BootstrapMemory(transitions, n * 108ull);
                bool changed{};
                const auto campaignEvent = BootstrapMenuHash("goto_campaign_solo");
                Require(asar::BindCampaignMenuRoute(rows, BootstrapMenuHash("goto_theater"),
                    campaignEvent, BootstrapMenuHash("theater_lobby"), changed), ERROR_REVISION_MISMATCH);
                if (changed) {
                    for (uint32_t i = 0; i < n; ++i) {
                        uint32_t key{};
                        memcpy(&key, rows.data() + i * 108, 4);
                        if (key == campaignEvent) {
                            Require(BootstrapValue<uint32_t>(transitions + i * 108) == BootstrapMenuHash("goto_theater"));
                            memcpy(reinterpret_cast<void*>(transitions + i * 108), &key, 4);
                            break;
                        }
                    }
                    ++gMenuRouteBindings;
                }
                gMenuRouteFault.store(0);
                if (initialEvent && IsManagedCoopPostGameReturnActive()) {
                    const bool pgcrVisible = BootstrapValue<uint32_t>(BootstrapRva(0x6415d98)) != 0;
                    const auto resolved = asar::ResolveCampaignGraphInitialEvent(
                        static_cast<uint32_t>(*initialEvent),
                        true,
                        gMenuPhase.load(),
                        true,
                        BootstrapMenuHash("goto_custom_game"),
                        BootstrapMenuHash("goto_campaign_coop"),
                        BootstrapMenuHash("goto_main_menu"),
                        campaignEvent,
                        pgcrVisible);
                    if (resolved != static_cast<uint32_t>(*initialEvent)) {
                        overriddenInitialEvent = static_cast<int>(resolved);
                        initialEvent = &overriddenInitialEvent;
                        ++gCoopGraphInitialEventRewrites;
                    }
                }
            }
        } catch (const BootstrapFailure& f) { gMenuRouteFault.store(f.code); }
        catch (...) { gMenuRouteFault.store(ERROR_UNHANDLED_EXCEPTION); }
    }
    SetLastError(incoming);
    using Initialize = char(__fastcall*)(uintptr_t, int, int, uintptr_t, uintptr_t, int*);
    return reinterpret_cast<Initialize>(BootstrapRva(0x16e4dc0))(receiver, user, layer, parent, definition, initialEvent);
}

bool artworkReady() {
    for (size_t i = 0; i < gPictures.size(); ++i) {
        const auto group = gPictures[i].proof.id == 0x0038341b ? 0x77706673u : gPictures[i].proof.id == 0x0038341c ? 0x6c756173u : 0x6269746du;
        AssetKey key{gPictures[i].proof.asset, gPictures[i].proof.checksum};
        if (!gPictureRequested[i]) {
            reinterpret_cast<void(__fastcall*)(uintptr_t, AssetKey*)>(BootstrapRva(0x2a0d3a0))(gManager, &key);
            reinterpret_cast<void*(__fastcall*)(uintptr_t, SharedHandle*, AssetKey*)>(BootstrapRva(0x2a078f0))(gManager, &gPictureOwners[i], &key);
            if (!gPictureOwners[i].object) return false;
            *reinterpret_cast<uint32_t*>(gPictureOwners[i].object + 0xfc) = group;
            reinterpret_cast<void(__fastcall*)(uintptr_t, SharedHandle*)>(BootstrapRva(0xa5c840))(gBackend, &gPictureOwners[i]);
            gPictureRequested[i] = true;
        }
        if (reinterpret_cast<unsigned char(__fastcall*)(uintptr_t, AssetKey*)>(BootstrapRva(0x2a075c0))(gManager, &key) != 2) return false;
        auto id = gPictures[i].proof.id; uint32_t handle = UINT32_MAX;
        reinterpret_cast<void*(__fastcall*)(uint32_t*, uint32_t, const char*, AssetKey*, uint32_t*, bool)>(BootstrapRva(0x29ef310))(
            &handle, group, gPictures[i].name.c_str(), &key, &id, false);
        Require(handle != UINT32_MAX && id == gPictures[i].proof.id);
        auto row = reinterpret_cast<uintptr_t(__fastcall*)(uint32_t*)>(BootstrapRva(0x29edcd0))(&handle);
        const auto root = BootstrapValue<uintptr_t>(row + 40);
        Require(root && BootstrapValue<uint32_t>(root + 8) == id && BootstrapValue<uint32_t>(root + 12) == handle);
        Require(BootstrapValue<uint64_t>(row + 16) == key.asset && BootstrapValue<uint64_t>(row + 24) == key.checksum);
        auto* table = BootstrapValue<void**>(BootstrapRva(0x6c0b500));
        Require(table && (handle >> 15) < 0x15400);
        const auto prior = InterlockedCompareExchangePointer(table + (handle >> 15), reinterpret_cast<void*>(root), nullptr);
        Require(!prior || prior == reinterpret_cast<void*>(root));
    }
    return true;
}

void prepareEdits() {
    const auto table = BootstrapRoots();
    if (asar::CampaignSelectionUiMountRequested()) {
        for (const auto& graph : gSelectionGraphs) {
            const auto host = BootstrapResolve(table, graph.host), screen = BootstrapResolve(table, graph.screen);
            Require(BootstrapValue<uint32_t>(host.root + 8) == graph.host.id);
            const auto n = BootstrapValue<uint32_t>(host.root + 60);
            const auto contexts = BootstrapValue<uintptr_t>(host.root + 44);
            Require(n > 0 && n < 32 && contexts);
            auto expanded = BootstrapMemory(contexts, n * 36ull);
            for (uint32_t i = 0; i < n; ++i) Require(BootstrapValue<uint32_t>(contexts + i * 36) != 0x94ca9f21, ERROR_ALREADY_EXISTS);
            auto nodes = graph.nodes, context = graph.context;
            const auto nativeNodes = BootstrapValue<uintptr_t>(contexts + 8);
            Require(nativeNodes && BootstrapValue<uint32_t>(contexts + 24) > 0);
            Require(BootstrapValue<uint32_t>(reinterpret_cast<uintptr_t>(context.data())) == 0x94ca9f21 &&
                    BootstrapValue<uint32_t>(reinterpret_cast<uintptr_t>(nodes.data()) + 156) == 0x94ca9f21);
            for (size_t i = 0; i < 2; ++i) {
                BootstrapPut<uintptr_t>(nodes, i * 156 + 8, BootstrapAllocate(graph.routes[i]));
                BootstrapPut<uintptr_t>(nodes, i * 156 + 16, BootstrapValue<uintptr_t>(nativeNodes + 16));
                BootstrapPut<uint32_t>(nodes, i * 156 + 24, 1);
                BootstrapPut<uintptr_t>(nodes, i * 156 + 108, 0);
                BootstrapPut<uintptr_t>(nodes, i * 156 + 116, BootstrapValue<uintptr_t>(nativeNodes + 116));
                for (auto offset : {40u, 72u}) {
                    const auto p = i * 156 + offset;
                    BootstrapPut<uintptr_t>(nodes, p, BootstrapRva(0x3308818)); BootstrapPut<uint32_t>(nodes, p + 8, 0);
                    BootstrapPut<uint32_t>(nodes, p + 12, UINT32_MAX); BootstrapPut<uint64_t>(nodes, p + 16, UINT64_MAX);
                    BootstrapPut<uint32_t>(nodes, p + 24, UINT32_MAX); BootstrapPut<uint32_t>(nodes, p + 28, UINT32_MAX);
                }
            }
            Require(asar::BindCampaignSelectionScreen(nodes, BootstrapRva(0x3308818), graph.nameLength, screen.proof.asset, screen.handle));
            BootstrapPut<uintptr_t>(context, 8, BootstrapAllocate(nodes));
            BootstrapPut<uintptr_t>(context, 16, BootstrapValue<uintptr_t>(contexts + 16));
            BootstrapPut<uint32_t>(context, 24, 2);
            expanded.insert(expanded.end(), context.begin(), context.end());
            auto before = BootstrapMemory(host.root + 44, 28), after = before;
            BootstrapPut<uintptr_t>(after, 0, BootstrapAllocate(expanded));
            BootstrapPut<uint32_t>(after, 16, n + 1);
            gEdits.push_back({host.root + 44, before, after});
        }
    }
    for (const auto& host : gHosts) {
        const auto live = BootstrapResolve(table, host.proof);
        if (host.role == 5) continue;
        const auto old = BootstrapMemory(live.root, host.size);
        auto blocks = host.blocks;
        if (host.role < 2) {
            const auto offset = host.role == 0 ? 20 : 160;
            const auto length = BootstrapValue<uint32_t>(live.root + offset + 24);
            Require(length == host.expected.size() && BootstrapMemory(BootstrapValue<uintptr_t>(live.root + offset), length) == host.expected, ERROR_REVISION_MISMATCH);
            blocks[0] = old;
        } else {
            memcpy(blocks[0].data(), old.data(), host.role == 4 ? 16 : 20);
        }
        std::vector<uintptr_t> addresses{live.root};
        for (size_t i = 1; i < blocks.size(); ++i) addresses.push_back(BootstrapAllocate(blocks[i]));
        for (const auto& p : host.pointers) {
            BootstrapPut<uintptr_t>(blocks[0], p.offset, p.target < 0 ? 0 : addresses[p.target]);
            memcpy(blocks[0].data() + p.offset + 8, old.data() + p.offset + 8, 8);
            if (p.length >= 0) BootstrapPut<uint32_t>(blocks[0], p.length, p.target < 0 ? 0 : static_cast<uint32_t>(blocks[p.target].size()));
        }
        for (const auto& ref : host.references) {
            auto& b = blocks[ref.block];
            BootstrapPut<uintptr_t>(b, ref.offset, BootstrapRva(0x3308818));
            BootstrapPut<uint32_t>(b, ref.offset + 8, ref.nameLength);
            if (ref.optional) { BootstrapPut<uint32_t>(b, ref.offset + 28, UINT32_MAX); }
            else {
                const auto target = BootstrapResolve(table, ref.proof);
                BootstrapPut<uint64_t>(b, ref.offset + 16, target.proof.asset);
                BootstrapPut<uint32_t>(b, ref.offset + 28, target.handle);
            }
        }
        for (size_t i = 1; i < blocks.size(); ++i)
            if (!blocks[i].empty()) memcpy(reinterpret_cast<void*>(addresses[i]), blocks[i].data(), blocks[i].size());
        gEdits.push_back({live.root, old, blocks[0]});
    }
    const auto& owner = BootstrapOwner();
    const auto nodes = BootstrapValue<uintptr_t>(owner.definition + 8);
    const auto count = BootstrapValue<uint32_t>(owner.definition + 24);
    Require(count < 128);
    unsigned matched{};
    for (uint32_t i = 0; i < count; ++i) {
        const auto node = nodes + i * 156;
        if (BootstrapValue<uint32_t>(node) != BootstrapMenuHash("any")) continue;
        const auto transitions = BootstrapValue<uintptr_t>(node + 8);
        const auto n = BootstrapValue<uint32_t>(node + 24);
        Require(n < 256);
        for (uint32_t j = 0; j < n; ++j) {
            const auto at = transitions + j * 108;
            if (BootstrapValue<uint32_t>(at) != BootstrapMenuHash("goto_theater")) continue;
            Require(BootstrapValue<uint32_t>(at + 4) == BootstrapMenuHash("theater_lobby"));
            auto old = BootstrapMemory(at, 4), replacement = old;
            BootstrapPut<uint32_t>(replacement, 0, BootstrapMenuHash("goto_campaign_solo"));
            gEdits.push_back({at, old, replacement});
            ++matched;
        }
    }
    Require(matched == 1);
}

} // namespace

uint32_t GetMenuPatchPhase() noexcept { return gMenuPhase.load(); }

void LoadMenuGraphResources(ProbeFrame& frame) {
    Require(!gMenuPhase.load());
    const auto menu = BootstrapInspect();
    Require(menu.name == BootstrapMenuHash("main_menu") && menu.screen, ERROR_NOT_READY);
    SetBootstrapOwner(menu);
    const auto data = BootstrapReadFrameFile(frame);
    BootstrapReader r{data};
    r.header(0x4e4d3548);
    const auto module = r.text(260);
    Require(module.starts_with("deploy/pc/levels/") && module.ends_with(".module") && module.find("..") == std::string::npos);
    const auto count = r.count(5, 9);
    Require(count == 5 || count == 9);
    for (uint32_t i = 0; i < count; ++i) gPictures.push_back({r.proof(), r.text(260)});
    const auto n = r.count(8, 8);
    for (uint32_t i = 0; i < n; ++i) {
        HostPatch h{}; h.role = r.get<uint32_t>(); h.proof = r.proof(); h.size = r.count(48, 4096);
        Require(h.role == i);
        h.expected = r.blob(4 * 1024 * 1024);
        const auto blocks = r.count(0, 32);
        for (uint32_t j = 0; j < blocks; ++j) h.blocks.push_back(r.blob(4 * 1024 * 1024));
        Require(i == 5 ? blocks == 0 : blocks > 0 && h.blocks[0].size() == h.size);
        const auto pointers = r.count(0, 32);
        for (uint32_t j = 0; j < pointers; ++j) {
            PointerPatch p{r.get<int>(), r.get<int>(), r.get<int>()};
            Require(p.offset >= 16 && p.offset <= static_cast<int>(h.size) - 28 && p.target >= -1 &&
                    p.target < static_cast<int>(blocks) && (p.length == -1 || p.length == p.offset + 24));
            h.pointers.push_back(p);
        }
        const auto refs = r.count(0, 128);
        for (uint32_t j = 0; j < refs; ++j) {
            ReferencePatch ref{r.get<int>(), r.get<int>(), r.get<int>(), r.get<int>(), r.proof()};
            Require(ref.block >= 0 && ref.block < static_cast<int>(blocks) && ref.offset >= 0 &&
                    ref.offset <= static_cast<int>(h.blocks[ref.block].size()) - 32 &&
                    ref.nameLength >= 0 && ref.nameLength < 2048 && ref.optional >= 0 && ref.optional <= 1);
            h.references.push_back(ref);
        }
        gHosts.push_back(std::move(h));
    }
    if (count == 9) {
        Require(r.count(2, 2) == 2);
        for (uint32_t i = 0; i < 2; ++i) {
            SelectionGraphPatch g{};
            g.host = r.proof(); g.context = r.blob(36); g.nodes = r.blob(312);
            Require(r.count(2, 2) == 2);
            for (auto& route : g.routes) route = r.blob(108);
            g.nameLength = r.count(1, 2047); g.screen = r.proof();
            Require(g.host.id == (i ? 0x357f0fecu : 0x5da21966u) && g.context.size() == 36 &&
                    g.nodes.size() == 312 && g.routes[0].size() == 108 && g.routes[1].size() == 108 && g.screen.id == 0x0038341b);
            gSelectionGraphs.push_back(std::move(g));
        }
    }
    r.end();
    gManager = BootstrapValue<uintptr_t>(BootstrapRva(0x58fb848));
    gBackend = BootstrapValue<uintptr_t>(gManager + 0x30);
    Require(BootstrapValue<uintptr_t>(gBackend) == BootstrapRva(0x33f46f0), ERROR_REVISION_MISMATCH);
    unsigned char looming{};
    const auto leaf = module.substr(module.find_last_of('/') + 1);
    const auto carry = asar::SetCampaignMenuModule(leaf.c_str());
    Require(carry == ERROR_SUCCESS, carry);
    reinterpret_cast<void*(__fastcall*)(SharedHandle*, uintptr_t*, const char*, unsigned char*)>(BootstrapRva(0x2a00d40))(
        &gModuleOwner, &gManager, leaf.c_str(), &looming);
    Require(gModuleOwner.object && gModuleOwner.control && BootstrapValue<uintptr_t>(gModuleOwner.object) == BootstrapRva(0x39cbf00));
    reinterpret_cast<void(__fastcall*)(uintptr_t, SharedHandle*)>(BootstrapRva(0xa5c940))(gBackend, &gModuleOwner);
    gMenuPhase.store(1);
}

void StepMenuGraphTick(const asar::CampaignMenuView& menu) {
    const auto phase = gMenuPhase.load();
    if (phase == 1 && artworkReady()) {
        prepareEdits();
        BootstrapDispatch(menu, "goto_main_menu_off");
        gMenuPhase.store(2);
    } else if (phase == 2 && menu.name == BootstrapMenuHash("off") && !menu.screen) {
        Require(menu.receiver == BootstrapOwner().receiver && menu.definition == BootstrapOwner().definition);
        for (const auto& edit : gEdits) Require(BootstrapMemory(edit.at, edit.before.size()) == edit.before, ERROR_REVISION_MISMATCH);
        for (const auto& edit : gEdits) memcpy(reinterpret_cast<void*>(edit.at), edit.after.data(), edit.after.size());
        gMenuPhase.store(3);
        BootstrapDispatch(menu, "goto_main_menu");
        asar::CampaignSelectionAssetsReady(!gSelectionGraphs.empty());
        gMenuPhase.store(4);
    }
}

DWORD PrepareMainMenuGraphInitHook(unsigned char* image, asar::NativePatchSet& patches) noexcept {
    const unsigned char graphCall[]{0xe8, 0x66, 0x0d, 0, 0};
    return patches.Redirect(image + 0x16e4055, graphCall, reinterpret_cast<void*>(&initializeCampaignMenuGraph), true);
}

void AppendMenuGraphEvidence(std::ostringstream& out) {
    out << ",\"menuRouteBindings\":" << gMenuRouteBindings.load()
        << ",\"menuRouteFault\":" << gMenuRouteFault.load()
        << ",\"coopGraphInitialEventRewrites\":" << gCoopGraphInitialEventRewrites.load()
        << ",\"menuGraph\":" << (gMenuGraphLength.load() ? std::string(gMenuGraphText, gMenuGraphLength.load()) : std::string("{\"present\":false}"))
        << ",\"localEntry\":" << LocalEntryRouteEvidence()
        << ",\"menuPhase\":" << gMenuPhase.load();
}

} // namespace asar::campaign
