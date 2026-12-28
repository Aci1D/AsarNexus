#include "CampaignLocalEntryRouter.h"
#include "CampaignBootstrap.h"
#include "CampaignBootstrapInternal.h"
#include "CampaignEntryRoute.h"
#include "CampaignMenuGraphPatcher.h"
#include "CampaignMenuObservation.h"
#include "CampaignSelectionPolicy.h"
#include "CampaignSelectionScreen.h"
#include "CampaignSpartanChoice.h"
#include <array>
#include <atomic>
#include <bit>
#include <cstring>
#include <map>
#include <set>
#include <sstream>
#include <vector>

namespace asar::campaign {
namespace {

std::atomic<uint32_t> gMenuObservationRetries{};
std::atomic<uint32_t> gCoopViewNode{};
std::atomic<uintptr_t> gCoopViewReceiver{};

bool campaignEventSubscribed(uintptr_t bus, uint32_t event, uintptr_t receiver) {
    const auto head = BootstrapValue<uintptr_t>(bus + 8), count = BootstrapValue<uint64_t>(bus + 16);
    if (!head || !count || count >= 3000) return false;
    std::vector<uintptr_t> work{BootstrapValue<uintptr_t>(head + 8)};
    std::set<uintptr_t> visited;
    while (!work.empty()) {
        const auto at = work.back(); work.pop_back();
        if (at == head) continue;
        if (visited.size() >= 3000 || !visited.insert(at).second) return false;
        const auto row = BootstrapMemory(at, 56);
        uintptr_t left{}, right{}; uint32_t key{};
        memcpy(&left, row.data(), 8); memcpy(&right, row.data() + 16, 8); memcpy(&key, row.data() + 32, 4);
        work.push_back(left); work.push_back(right);
        if (row[25] || key != event) continue;
        uintptr_t list{}; size_t size{};
        memcpy(&list, row.data() + 40, 8); memcpy(&size, row.data() + 48, 8);
        if (!list || !size || size >= 256) return false;
        const auto links = BootstrapMemory(list, 16);
        uintptr_t cursor{}; memcpy(&cursor, links.data(), 8);
        uintptr_t previous = list; size_t n{};
        while (cursor != list) {
            if (n++ >= size) return false;
            const auto subscriber = BootstrapMemory(cursor, 40);
            uintptr_t target{}, next{}, prior{}; uint32_t type{};
            memcpy(&next, subscriber.data(), 8); memcpy(&prior, subscriber.data() + 8, 8);
            memcpy(&target, subscriber.data() + 16, 8); memcpy(&type, subscriber.data() + 24, 4);
            if (target == receiver && type == 1 && !subscriber[36]) return true;
            if (prior != previous) return false;
            previous = cursor; cursor = next;
        }
    }
    return false;
}

DWORD prepareLocalEntry(uint32_t requestedActivity, CampaignLocalEntryRoute& route, bool journal = true,
    asar::CampaignCarrierContext context = asar::CampaignCarrierContext::ForegroundMainMenu) noexcept {
    route = {}; route.requestedActivity = requestedActivity;
    if (requestedActivity != asar::CampaignActivitySolo && requestedActivity != asar::CampaignActivityCoop)
        return ERROR_INVALID_PARAMETER;
    try {
        const auto menuPhase = GetMenuPatchPhase();
        Require(menuPhase >= 4, ERROR_NOT_READY);
        const auto menu = BootstrapInspect();
        const auto mainMenuHash = BootstrapMenuHash("main_menu");
        const auto lobbyHash = BootstrapMenuHash("theater_lobby");
        asar::CampaignMenuNodeSnapshot snapshot{};
        snapshot.menuPhase = menuPhase;
        snapshot.registryPhase = BootstrapRegistryPhase();
        snapshot.retainedAssetsReady = BootstrapHasRetainedAssets();
        snapshot.hasReceiver = menu.receiver != 0;
        snapshot.nodeName = menu.name;
        snapshot.hasScreen = menu.screen != 0;
        if (menu.screen && (context == asar::CampaignCarrierContext::PostGameCoopReturn || menu.name == mainMenuHash)) {
            snapshot.screenLoadPhase = BootstrapValue<uint32_t>(menu.screen + 272);
            snapshot.hasScreenWindow = BootstrapValue<uintptr_t>(menu.screen + 480) != 0;
        }
        Require(asar::IsMenuNodeReadyForCarrier(snapshot, context, mainMenuHash, lobbyHash), ERROR_NOT_READY);
        route.receiver = menu.receiver; route.graph = menu.definition; route.nodeName = menu.name;
        route.ownerGraph = BootstrapOwner().definition;
        const auto nodes = BootstrapValue<uintptr_t>(menu.definition + 8);
        const auto count = BootstrapValue<uint32_t>(menu.definition + 24);
        route.nodeCount = count;
        Require(nodes && count > 0 && count < 128, ERROR_INVALID_DATA);
        std::vector<unsigned char> rows;
        for (uint32_t i = 0; i < count; ++i) {
            const auto node = nodes + i * 156;
            const auto from = BootstrapValue<uint32_t>(node);
            if (from != BootstrapMenuHash("any") && from != menu.name) continue;
            const auto transitions = BootstrapValue<uintptr_t>(node + 8);
            const auto n = BootstrapValue<uint32_t>(node + 24);
            if (!transitions || !n || n >= 256) continue;
            const auto part = BootstrapMemory(transitions, n * 108ull);
            rows.insert(rows.end(), part.begin(), part.end());
        }
        Require(!rows.empty(), ERROR_NOT_READY);
        const auto selected = asar::SelectCampaignCarrier(rows, requestedActivity,
            BootstrapMenuHash("goto_campaign_solo"), BootstrapMenuHash("goto_campaign_coop"), BootstrapMenuHash("theater_lobby"));
        route.soloPresent = selected.soloPresent; route.coopPresent = selected.coopPresent;
        Require(selected.found(), ERROR_NOT_FOUND);
        route.carrierActivity = selected.carrier; route.carrierEvent = selected.event; route.carrierFallback = selected.fallback;
        route.subscribed = campaignEventSubscribed(menu.bus, selected.event, menu.receiver) ? 1 : 0;
        Require(route.subscribed != 0, ERROR_NOT_READY);
        static uint32_t lastLogged{};
        const auto state = requestedActivity | (route.carrierActivity << 8) | (route.carrierFallback << 16) |
            (static_cast<uint32_t>(context) << 24);
        if (journal && state != lastLogged) {
            lastLogged = state;
            std::ostringstream out;
            out << "{\"event\":\"campaign.local-entry-route\",\"tick\":" << GetTickCount64()
                << ",\"tid\":" << GetCurrentThreadId() << ",\"requested\":" << requestedActivity
                << ",\"context\":" << static_cast<uint32_t>(context)
                << ",\"carrier\":" << route.carrierActivity << ",\"carrierEvent\":" << route.carrierEvent
                << ",\"fallback\":" << route.carrierFallback << ",\"node\":" << route.nodeName
                << ",\"receiver\":" << route.receiver << ",\"graph\":" << route.graph
                << ",\"solo\":" << route.soloPresent << ",\"coop\":" << route.coopPresent
                << ",\"subscribed\":" << route.subscribed << ",\"menuPhase\":" << menuPhase
                << ",\"registryPhase\":" << BootstrapRegistryPhase() << '}';
            const auto text = out.str();
            CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
        }
        return ERROR_SUCCESS;
    } catch (const BootstrapFailure& f) {
        static uint64_t lastFault{};
        const auto faultKey = (static_cast<uint64_t>(context) << 32) | f.code;
        if (journal && lastFault != faultKey) {
            lastFault = faultKey;
            std::ostringstream out;
            out << "{\"event\":\"campaign.local-entry-route-failed\",\"tick\":" << GetTickCount64()
                << ",\"requested\":" << requestedActivity << ",\"context\":" << static_cast<uint32_t>(context)
                << ",\"error\":" << f.code
                << ",\"solo\":" << route.soloPresent << ",\"coop\":" << route.coopPresent
                << ",\"subscribed\":" << route.subscribed << ",\"nodes\":" << route.nodeCount
                << ",\"graph\":" << route.graph << ",\"ownerGraph\":" << route.ownerGraph
                << ",\"receiver\":" << route.receiver << '}';
            const auto text = out.str();
            CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
        }
        return f.code;
    } catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
}

} // namespace

uint32_t BootstrapMenuHash(const char* text) noexcept {
    const auto length = strlen(text); uint32_t h{}; size_t at{};
    auto mix = [](uint32_t k) { return std::rotl(k * 0xcc9e2d51u, 15) * 0x1b873593u; };
    for (; at + 4 <= length; at += 4) { uint32_t k{}; memcpy(&k, text + at, 4); h = std::rotl(h ^ mix(k), 13) * 5 + 0xe6546b64u; }
    uint32_t tail{}; memcpy(&tail, text + at, length - at); if (at != length) h ^= mix(tail);
    h ^= static_cast<uint32_t>(length); h ^= h >> 16; h *= 0x85ebca6bu; h ^= h >> 13; h *= 0xc2b2ae35u; return h ^ (h >> 16);
}

std::vector<asar::CampaignMenuView> BootstrapInspectMenus(uint32_t graph, const char* event) {
    for (unsigned attempt = 0; attempt < 3; ++attempt) {
        try {
            const auto context = BootstrapValue<uintptr_t>(BootstrapRva(0x590e758));
            if (!context || BootstrapValue<uint32_t>(context + 0x600) != 2) return {};
            auto menus = asar::ObserveCampaignMenus(context + 0x2c0, BootstrapRva(0x36e95b0), graph,
                event ? BootstrapMenuHash(event) : 0, event != nullptr, BootstrapMemory);
            if (BootstrapValue<uintptr_t>(BootstrapRva(0x590e758)) != context || BootstrapValue<uint32_t>(context + 0x600) != 2)
                throw asar::MenuObservationChanged{};
            return menus;
        } catch (const asar::MenuObservationChanged&) { ++gMenuObservationRetries; }
        catch (const asar::MenuObservationInvalid&) { throw BootstrapFailure{ERROR_INVALID_DATA}; }
    }
    throw BootstrapFailure{ERROR_RETRY};
}

asar::CampaignMenuView BootstrapInspect(uint32_t graph, const char* event) {
    const auto menus = BootstrapInspectMenus(graph, event);
    Require(menus.size() <= 1);
    return menus.empty() ? asar::CampaignMenuView{} : menus.front();
}

void BootstrapDispatch(const asar::CampaignMenuView& current, const char* event) {
    const auto& owner = BootstrapOwner();
    Require(current.receiver && current.receiver == owner.receiver && current.definition == owner.definition);
    const auto nodes = BootstrapValue<uintptr_t>(current.definition + 8);
    const auto count = BootstrapValue<uint32_t>(current.definition + 24);
    Require(nodes && count > 0 && count < 128);
    unsigned matches{};
    for (uint32_t i = 0; i < count; ++i) {
        const auto node = nodes + i * 156;
        const auto from = BootstrapValue<uint32_t>(node);
        if (from != BootstrapMenuHash("any") && from != current.name) continue;
        const auto transitions = BootstrapValue<uintptr_t>(node + 8);
        const auto n = BootstrapValue<uint32_t>(node + 24);
        Require(n < 256);
        for (uint32_t j = 0; j < n; ++j)
            if (BootstrapValue<uint32_t>(transitions + j * 108) == BootstrapMenuHash(event)) ++matches;
    }
    Require(matches == 1, ERROR_NOT_FOUND);
    const unsigned char prologue[]{0x48,0x8b,0xc4,0x57,0x48,0x81,0xec,0x30,0x01,0,0};
    Require(!memcmp(BootstrapImage() + 0x1e064f0, prologue, sizeof(prologue)), ERROR_REVISION_MISMATCH);
    std::array<uint32_t, 64> argument{};
    argument[0] = BootstrapMenuHash(event);
    reinterpret_cast<void(__fastcall*)(uintptr_t, const void*, uintptr_t)>(BootstrapRva(0x1e064f0))(
        current.bus, argument.data(), current.receiver);
}

std::string LocalEntryRouteEvidence() {
    static std::string cached{"{\"present\":false}"};
    static ULONGLONG next{};
    const auto now = GetTickCount64();
    if (now < next) return cached;
    next = now + 2000;
    try {
        std::ostringstream out;
        out << "{\"present\":true,\"menuPhase\":" << GetMenuPatchPhase()
            << ",\"registryPhase\":" << BootstrapRegistryPhase()
            << ",\"ownerGraph\":" << BootstrapOwner().definition << ",\"ownerReceiver\":" << BootstrapOwner().receiver;
        struct Candidate { const char* name; uint32_t activity; asar::CampaignCarrierContext context; };
        const Candidate candidates[]{
            {"solo", asar::CampaignActivitySolo, asar::CampaignCarrierContext::ForegroundMainMenu},
            {"coop", asar::CampaignActivityCoop, asar::CampaignCarrierContext::ForegroundMainMenu},
            {"coopReturn", asar::CampaignActivityCoop, asar::CampaignCarrierContext::PostGameCoopReturn},
        };
        for (const auto& candidate : candidates) {
            CampaignLocalEntryRoute route{};
            const auto error = prepareLocalEntry(candidate.activity, route, false, candidate.context);
            out << ",\"" << candidate.name << "\":{\"error\":" << error
                << ",\"carrier\":" << route.carrierActivity << ",\"event\":" << route.carrierEvent
                << ",\"fallback\":" << route.carrierFallback << ",\"subscribed\":" << route.subscribed
                << ",\"solo\":" << route.soloPresent << ",\"coop\":" << route.coopPresent
                << ",\"node\":" << route.nodeName << ",\"graph\":" << route.graph << '}';
        }
        out << '}';
        cached = out.str();
    } catch (...) { cached = "{\"present\":false}"; }
    return cached;
}

DWORD PrepareCoopReturnRoute(CampaignLocalEntryRoute& route, bool journal) noexcept {
    return prepareLocalEntry(asar::CampaignActivityCoop, route, journal, asar::CampaignCarrierContext::PostGameCoopReturn);
}

uint32_t GetMenuObservationRetries() noexcept { return gMenuObservationRetries.load(); }

} // namespace asar::campaign

DWORD CampaignPrepareLocalEntry(uint32_t requestedActivity, CampaignLocalEntryRoute& route) noexcept {
    return asar::campaign::prepareLocalEntry(requestedActivity, route);
}
uint32_t CampaignLocalEntryNode() noexcept { return asar::campaign::gCoopViewNode.load(); }
uintptr_t CampaignLocalEntryReceiver() noexcept { return asar::campaign::gCoopViewReceiver.load(); }

bool CampaignLocalCoopViewReady() noexcept {
    using namespace asar::campaign;
    gCoopViewNode.store(0);
    gCoopViewReceiver.store(0);
    try {
        if (GetMenuPatchPhase() < 4 || !BootstrapHasRetainedAssets()) return false;
        const auto menu = BootstrapInspect();
        if (menu.name != BootstrapMenuHash("theater_lobby") || !menu.screen) return false;
        const auto data = BootstrapValue<uintptr_t>(menu.screen + 488);
        const auto ready = BootstrapValue<uint32_t>(menu.screen + 272) == 2 && BootstrapValue<uintptr_t>(menu.screen + 480) &&
            BootstrapValue<uintptr_t>(menu.screen + 472) && data && BootstrapValue<uintptr_t>(data);
        if (ready) { gCoopViewNode.store(menu.name); gCoopViewReceiver.store(menu.receiver); }
        return ready;
    } catch (...) { return false; }
}

bool CampaignShowCharacterSelection(bool show) noexcept {
    using namespace asar::campaign;
    try {
        const auto menus = BootstrapInspectMenus(0x94ca9f21, nullptr);
        const auto readHostTagId = [](uintptr_t receiver) noexcept -> uint32_t {
            try {
                // MenuGraphReceiver+0x180 -> MenuHost* (0x16E4DE4);
                // MenuHost+0x28 -> ngst tag root (0x16E3A79 / 0x16E3B7B);
                // ngst+0x08 -> tag global ID (0x5DA21966 ausar_visor_menus vs 0x357F0FEC ausar_start_menu).
                const auto parent = BootstrapValue<uintptr_t>(receiver + 0x180);
                if (!parent) return 0;
                const auto hostRoot = BootstrapValue<uintptr_t>(parent + 0x28);
                return hostRoot ? BootstrapValue<uint32_t>(hostRoot + 8) : 0;
            } catch (...) { return 0; }
        };
        std::vector<uint32_t> hostTagIds;
        hostTagIds.reserve(menus.size());
        bool visible{}, opening{}, hidden = true;
        for (const auto& menu : menus) {
            const auto hostTagId = readHostTagId(menu.receiver);
            hostTagIds.push_back(hostTagId);
            const bool isVisorHost = asar::CampaignSelectionShowHostMatches(hostTagId);
            uintptr_t window{}, lua{}, root{}, wpfs{}, render{};
            uint32_t phase{}, tagId = UINT32_MAX, group = UINT32_MAX, handle = UINT32_MAX, renderJob = UINT32_MAX;
            if (menu.name == 0x94ca9f21u && menu.node) {
                tagId = BootstrapValue<uint32_t>(menu.node + 52);
                group = BootstrapValue<uint32_t>(menu.node + 64);
                handle = BootstrapValue<uint32_t>(menu.node + 68);
            }
            if (menu.screen) {
                phase = BootstrapValue<uint32_t>(menu.screen + 272);
                window = BootstrapValue<uintptr_t>(menu.screen + 480);
                lua = BootstrapValue<uintptr_t>(menu.screen + 472);
                const auto data = BootstrapValue<uintptr_t>(menu.screen + 488);
                root = data ? BootstrapValue<uintptr_t>(data) : 0;
                wpfs = BootstrapValue<uintptr_t>(menu.screen + 640);
                render = BootstrapValue<uintptr_t>(menu.screen + 568);
                renderJob = BootstrapValue<uint32_t>(menu.screen + 768);
            }
            const auto luaStatus = asar::CampaignSelectionLuaStatus(lua);
            const bool ready = menu.name == 0x94ca9f21u && tagId == 0x0038341b && group == 0x77706673 &&
                handle != UINT32_MAX && phase >= 2 && window && lua && root && luaStatus == 2;
            if (isVisorHost) {
                visible |= ready;
                opening |= menu.name == 0x94ca9f21u;
            }
            hidden &= menu.name == 0xe95f4e95u && !menu.screen;
            static std::map<uintptr_t, std::array<uint64_t, 14>> previous;
            const std::array<uint64_t, 14> state{menu.name, menu.screen, phase, window, lua, root, tagId, group, handle, ready, wpfs, render, luaStatus, hostTagId};
            const auto found = previous.find(menu.receiver);
            if (found == previous.end() || found->second != state) {
                if (previous.size() >= 32) previous.clear();
                previous[menu.receiver] = state;
                std::ostringstream out;
                out << "{\"event\":\"campaign.character-selection-screen\",\"receiver\":" << menu.receiver
                    << ",\"hostTagId\":" << hostTagId
                    << ",\"nodeHash\":" << menu.name << ",\"screen\":" << menu.screen << ",\"loadPhase\":" << phase
                    << ",\"window\":" << window << ",\"luaEnvironment\":" << lua << ",\"bindingRoot\":" << root
                    << ",\"tagId\":" << tagId << ",\"group\":" << group << ",\"handle\":" << handle
                    << ",\"wpfsRoot\":" << wpfs << ",\"renderObject\":" << render << ",\"renderJob\":" << renderJob
                    << ",\"luaStatus\":" << luaStatus << ",\"contentReady\":" << (ready ? "true" : "false") << '}';
                const auto text = out.str();
                CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
            }
        }
        if (show && visible) return true;
        if (show && opening) return false;
        if (!show && hidden) return true;
        for (size_t i = 0; i < menus.size(); ++i) {
            const auto& menu = menus[i];
            if (show && !asar::CampaignSelectionShowHostMatches(hostTagIds[i])) continue;
            if (menu.name != (show ? 0xe95f4e95u : 0x94ca9f21u)) continue;
            std::array<uint32_t, 64> argument{};
            argument[0] = show ? 0x22aefc9f : 0x3ca73653;
            reinterpret_cast<void(__fastcall*)(uintptr_t, const void*, uintptr_t)>(BootstrapRva(0x1e064f0))(
                menu.bus, argument.data(), menu.receiver);
            if (show) break;
        }
        return false;
    } catch (...) { return false; }
}
