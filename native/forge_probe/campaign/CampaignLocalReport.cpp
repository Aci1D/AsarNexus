#include "CampaignLocalReport.h"
#include "ForgeImageProfile.h"
#include "CampaignLocalReportData.h"
#include "CampaignLocalReportProfile.h"
#include "CampaignBootstrap.h"
#include "NativePatchSet.h"
#include <atomic>
#include <bit>
#include <charconv>
#include <intrin.h>
#include <sstream>

// Forge 1.194.6192.2. Keep the native UI getter/timeout/confirmation paths.
// The service's campaign cache is the normal input to ExitExperienceDataContext.
namespace asar {
namespace {
using namespace campaign_report;
auto* const image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
uintptr_t at(uint32_t rva) { return reinterpret_cast<uintptr_t>(image) + rva; }
struct Failure { DWORD code; };
void require(bool ok, DWORD code = ERROR_INVALID_DATA) { if (!ok) throw Failure{code}; }
template<class T> T read(uintptr_t address) {
    T v{}; SIZE_T n{};
    require(address > 0x10000 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &v, sizeof(v), &n) && n == sizeof(v), ERROR_INVALID_ADDRESS);
    return v;
}
template<class F> F native(uint32_t rva) { return reinterpret_cast<F>(at(rva)); }
std::atomic<uint32_t> phase{}, fault{}, published{}, consumed{}, scoreBits{}, timeBits{}, playerCount{}, engineKills{}, engineDeaths{};
Guid lastPublished{};
Guid lastMission{}, lastRejected{};
uint32_t lastMap{};
uint64_t lastHistoryCount{};
uintptr_t lastReport{};
bool consumptionLogged{};
std::atomic_flag busy = ATOMIC_FLAG_INIT;
void journal(const char* event, const Snapshot* s = nullptr, DWORD error = 0) {
    std::ostringstream out; out << "{\"event\":\"" << event << "\",\"tick\":" << GetTickCount64() << ",\"tid\":" << GetCurrentThreadId();
    if (s) {
        out << ",\"match\":\"" << std::hex << s->match.low << ':' << s->match.high << std::dec << "\",\"mapId\":" << s->mapId
            << ",\"missionIndex\":" << s->missionIndex << ",\"simulation\":" << s->simulation
            << ",\"endReason\":" << s->endReason << ",\"won\":" << (s->won ? "true" : "false")
            << ",\"scoring\":" << (s->scoring ? "true" : "false")
            << ",\"seconds\":" << s->seconds << ",\"players\":[";
        for (uint32_t i = 0; i < s->playerCount; ++i) {
            if (i) out << ',';
            out << "{\"score\":" << s->players[i].score << ",\"engineKills\":" << s->players[i].engineKills
                << ",\"engineDeaths\":" << s->players[i].engineDeaths << '}';
        }
        out << ']';
    }
    out << ",\"error\":" << error << '}'; const auto text = out.str();
    CampaignRecordTransition(text.data(), static_cast<uint32_t>(text.size()));
}
struct Lock {
    struct Token { uint32_t mode{}, padding{}; uintptr_t address{}; } token;
    uintptr_t object{};
    explicit Lock(uintptr_t service) {
        object = read<uintptr_t>(service + 1064);
        require(object && read<uint32_t>(object + 48) == 1281770872, ERROR_REVISION_MISMATCH);
        native<void*(__fastcall*)(uintptr_t, Token*)>(0x9f61d0)(service + 1064, &token);
        if (token.mode != 2 || token.address != service + 1064) {
            native<void(__fastcall*)(uintptr_t, int)>(0x64d1a0)(object, 0);
            throw Failure{ERROR_REVISION_MISMATCH};
        }
    }
    Lock(const Lock&) = delete;
    ~Lock() noexcept { native<void(__fastcall*)(uintptr_t, int)>(0x64d1a0)(object, 0); }
};
Guid currentMatch(uintptr_t service = 0) {
    Guid id{};
    native<Guid*(__fastcall*)(Guid*)>(0x2146ab0)(&id);
    if (id.empty()) {
        const auto manager = native<uintptr_t(__fastcall*)()>(0x22673b0)();
        native<Guid*(__fastcall*)(uintptr_t, Guid*)>(0x22677e0)(manager, &id);
    }
    // Mirror Game_RequestExitExperience (0x135EC30): under LAN/SystemLink (*(0x641A8E0) == 2),
    // resolve matchId from session+0xA678+0x198 -> vt+0xA0, falling back to service+772.
    if (id.empty() && read<uint32_t>(at(0x641a8e0)) == 2) {
        const auto sessionContainer = read<uintptr_t>(at(0x6418e98) + 0xa8);
        (void)TryResolveLanMatchId(sessionContainer, reinterpret_cast<uintptr_t>(image), kForgeImageSize, id);
    }
    if (id.empty() && service) {
        id = read<Guid>(service + 772);
    }
    return id;
}
struct History { uintptr_t row{}; uint64_t count{}; };
History latest(uintptr_t service, Guid expected) {
    const auto range = read<Vector>(service + 512 + 24 * 3);
    require(range.end >= range.begin && range.end <= range.capacity && (range.end - range.begin) % 20 == 0 && range.end - range.begin <= 1024 * 1024);
    if (range.begin == range.end) return {};
    const auto row = range.end - 20;
    return read<Guid>(row) == expected ? History{row, (range.end - range.begin) / 20} : History{};
}
bool isScoringEnabled(uintptr_t game) {
    // game_globals +36 => GameVariantContainer::GetVariant (+4).
    const auto variant = game + 48;
    return read<uint8_t>(variant + 216368) == 3 &&
        (read<uint8_t>(variant + 154780) & 1) != 0 &&
        (read<uint8_t>(game + 426) & 12) == 0;
}
Snapshot capture(uintptr_t tls, uintptr_t game, uintptr_t service) {
    Snapshot s;
    s.match = currentMatch(service);
    s.simulation = read<uint32_t>(game + 12);
    s.mapId = read<uint32_t>(game + 0x3603c); s.missionIndex = read<uint32_t>(game + 0x36038);
    s.endRequested = read<uint8_t>(game + 0x56750) != 0; s.endReason = read<uint32_t>(game + 0x56754);
    s.won = read<uint8_t>(game + 0x56758) != 0;
    s.scoring = isScoringEnabled(game);
    s.skullMask = read<uint16_t>(game + 0x56760);
    if (s.missionIndex >= 15 || s.match.empty() || (!s.scoring && !IsCoopCompleted(s))) return s;
    Guid mirror{};
    native<Guid*(__fastcall*)(Guid*, uint32_t, Guid*)>(0xad7620)(&s.mission, s.missionIndex, &mirror);
    // Confirm the current playable map belongs to this registered mission.
    const auto missionTable = read<uintptr_t>(at(0x5eb0c88));
    require(read<uint64_t>(missionTable + 0x20) == 564 && s.missionIndex < read<uint32_t>(missionTable + 0x50));
    const auto missionRow = read<uintptr_t>(missionTable + 0x58) + 564ull * s.missionIndex;
    // importRegistry validates the order; recheck the identity before use.
    require(read<uint32_t>(missionRow + 4) == s.missionIndex && read<uint8_t>(missionRow + 0x14));
    bool mapped{};
    for (size_t i = 0; i < 3; ++i) mapped |= read<uint32_t>(missionRow + 8 + 4 * i) == s.mapId;
    require(mapped && s.mission == mirror);
    s.seconds = native<float(__fastcall*)()>(0x131d140)();
    s.difficulty = native<uint32_t(__fastcall*)()>(0x1360140)();
    const auto stats = native<uintptr_t(__fastcall*)()>(0x1369210)();
    if (!stats) return s;
    uint32_t slotLimit = 4;
    if (const auto pool = read<uintptr_t>(tls + 0x1560); pool > 0x10000) {
        const auto count = read<uint32_t>(pool + 0x4c);
        if (count > 0 && count <= 32) slotLimit = count;
    }
    for (uint32_t i = 0; i < slotLimit && s.playerCount < s.players.size(); ++i) {
        const auto player = native<uintptr_t(__fastcall*)(uint32_t)>(0x133db80)(i);
        if (!player) continue;
        // Skip departed/inactive player slots (player+8 bit 1) and empty/unterminated entries
        // so mid-match 2P-4P drop-outs never cause Valid(snapshot) to reject the whole PGCR.
        if ((read<uint64_t>(player + 8) & 2) != 0) continue;
        const auto index = native<uint32_t(__fastcall*)(uintptr_t)>(0x132c5f0)(player);
        require(static_cast<uint16_t>(index) < 32 && static_cast<uint16_t>(index) == i);
        const auto xuid = read<uint64_t>(player + 224);
        const auto name = read<std::array<wchar_t, 32>>(player + 512);
        if (!xuid || name.front() == 0 || name.back() != 0) continue;
        bool duplicate{};
        for (uint32_t j = 0; j < s.playerCount; ++j) {
            if (s.players[j].xuid == xuid) { duplicate = true; break; }
        }
        if (duplicate) continue;
        auto& p = s.players[s.playerCount++];
        p.xuid = xuid;
        const auto team = read<int8_t>(player + 195); p.team = team < 0 ? 0 : static_cast<uint16_t>(team);
        p.name = name;
        p.score = static_cast<int32_t>(native<uint32_t(__fastcall*)(uintptr_t, uint16_t)>(0x136ed40)(stats, static_cast<uint16_t>(index)));
        p.engineKills = native<uint16_t(__fastcall*)(uintptr_t, uint16_t)>(0x136ee40)(stats, static_cast<uint16_t>(index));
        p.engineDeaths = native<uint16_t(__fastcall*)(uintptr_t, uint16_t)>(0x136ee30)(stats, static_cast<uint16_t>(index));
    }
    require(s.mapId == read<uint32_t>(game + 0x3603c) && s.missionIndex == read<uint32_t>(game + 0x36038) && s.match == currentMatch(service));
    return s;
}
void freeNative(uintptr_t p) noexcept { if (p) native<void(__fastcall*)(uintptr_t)>(0x67ca10)(p); }
template<class T> T ownedValue(uintptr_t address) noexcept {
    T v{}; memcpy(&v, reinterpret_cast<const void*>(address), sizeof(v)); return v;
}
struct Owned {
    uintptr_t data{};
    Owned() {
        data = native<uintptr_t(__fastcall*)(size_t)>(0x67ca00)(416);
        require(data != 0, ERROR_NOT_ENOUGH_MEMORY);
        memset(reinterpret_cast<void*>(data), 0, 416);
        try { native<uintptr_t(__fastcall*)(uintptr_t)>(0x1cc1cb0)(data); }
        catch (...) { freeNative(data); data = 0; throw; }
    }
    explicit Owned(uintptr_t p) : data(p) {}
    Owned(const Owned&) = delete;
    ~Owned() noexcept {
        if (!data) return;
        // Exact campaign subtype cleanup used by the native service's temporaries.
        native<void(__fastcall*)(uintptr_t)>(0x232b410)(data + 320);
        if (ownedValue<uint64_t>(data + 368) >= 8) freeNative(ownedValue<uintptr_t>(data + 344));
        freeNative(ownedValue<uintptr_t>(data + 384));
        native<void(__fastcall*)(uintptr_t)>(0x13546e0)(data);
        freeNative(data);
    }
    uintptr_t release() { const auto p = data; data = 0; return p; }
};
bool publish(uintptr_t service, const Snapshot& s, History expected) {
    // Locale-independent ISO 8601 input for native TimeSpanTextBlock.
    char seconds[48]{};
    const auto text = std::to_chars(seconds, seconds + sizeof(seconds), s.seconds, std::chars_format::fixed, 3);
    require(text.ec == std::errc{});
    std::wstring duration = L"PT";
    for (auto p = seconds; p != text.ptr; ++p) duration.push_back(static_cast<wchar_t>(*p));
    duration.push_back(L'S');
    Borrowed source(s, duration);
    Owned target;
    native<uintptr_t(__fastcall*)(uintptr_t, uintptr_t)>(0x22fc890)(target.data, source.report.address());
    const auto copied = read<Vector>(target.data + 320), skulls = read<Vector>(target.data + 384);
    require(read<uint8_t>(target.data) && read<uint8_t>(target.data + 120) && read<Guid>(target.data + 88) == s.mission &&
        copied.end >= copied.begin && copied.end - copied.begin == 816ull * s.playerCount && copied.begin != source.rows[0].address());
    require(!skulls.begin || skulls.begin != reinterpret_cast<uintptr_t>(source.skulls.data()));
    for (uint32_t i = 0; i < s.playerCount; ++i) {
        const auto row = copied.begin + 816ull * i;
        require(read<uint64_t>(row + 512) == s.players[i].xuid && read<int32_t>(row + 808) == s.players[i].score);
        if (read<uint64_t>(row + 488) >= 8) require(read<uintptr_t>(row + 464) != reinterpret_cast<uintptr_t>(s.players[i].name.data()));
    }
    uintptr_t previous{};
    {
        Lock lock(service);
        const auto history = latest(service, s.match);
        if (!history.row || history.count != expected.count || read<uint32_t>(service + 788) != 3 ||
            s.match != currentMatch(service) || read<uint32_t>(at(0x6415d98)) != 4) return false;
        const auto cache = service + 64 + 64 * 3;
        uintptr_t node{};
        native<uintptr_t*(__fastcall*)(uintptr_t, uintptr_t*, const Guid*)>(0x2333b50)(cache, &node, &s.match);
        if (node != read<uintptr_t>(cache + 8)) {
            previous = read<uintptr_t>(node + 32);
            // Preserve a completed native/service report, including its richer statistics.
            if (previous && read<uint8_t>(previous) && read<uint8_t>(previous + 120) &&
                (previous != lastReport || read<uint8_t>(history.row + 16))) return false;
        }
        const auto slot = native<uintptr_t(__fastcall*)(uintptr_t, const Guid*)>(0x22fcec0)(cache, &s.match);
        require(slot && read<uintptr_t>(slot) == previous);
        lastReport = target.release();
        *reinterpret_cast<uintptr_t*>(slot) = lastReport;
        // Commit only after a complete, owned report has been inserted. This is
        // the service callback's GUID+ready publication contract, not a UI flag.
        *reinterpret_cast<uint8_t*>(history.row + 16) = 1;
        lastPublished = s.match; lastMission = s.mission; lastMap = s.mapId;
        lastHistoryCount = history.count;
    }
    Owned retired(previous);
    return true;
}
void __fastcall completeCampaignReportRequest(uintptr_t service, int activity, char success, uintptr_t message, char matchOver) {
    // 22FD040 holds the service lock here. Its failed online continuation writes
    // history ready=0 even when our completed local report is already cached.
    // Retain only our exact published generation; leave the request result and
    // the native completion/notification path unchanged.
    if (!success && activity == 3 && service == at(0x6981c80) && lastReport && !lastPublished.empty()) {
        try {
            require(read<Guid>(service + 772) == lastPublished);
            const auto history = latest(service, lastPublished);
            const auto cache = service + 64 + 64 * 3;
            uintptr_t node{};
            native<uintptr_t*(__fastcall*)(uintptr_t, uintptr_t*, const Guid*)>(0x2333b50)(cache, &node, &lastPublished);
            if (history.row && history.count == lastHistoryCount && node != read<uintptr_t>(cache + 8) &&
                read<uintptr_t>(node + 32) == lastReport && read<uint8_t>(lastReport) &&
                read<uint8_t>(lastReport + 120) && read<Guid>(lastReport + 88) == lastMission &&
                !read<uint8_t>(history.row + 16)) {
                *reinterpret_cast<uint8_t*>(history.row + 16) = 1;
                journal("campaign.local-report-history-preserved");
            }
        } catch (...) { /* Preserve the original callback on a stale generation. */ }
    }
    native<void(__fastcall*)(uintptr_t, int, char, uintptr_t, char)>(0x230e1c0)(service, activity, success, message, matchOver);
}
void tick(DWORD thread) {
    if (fault.load() || !thread || GetCurrentThreadId() != thread) return;
    if (!phase.load()) {
        require(asar::VerifyForgePeHeaders(image) && CampaignLocalReportInterfacesMatch(image), ERROR_REVISION_MISMATCH);
        require(read<uintptr_t>(at(0x6981c80)) == at(0x38ba880), ERROR_REVISION_MISMATCH);
        phase.store(1); journal("campaign.local-report-enabled");
    }
    const auto context = read<uintptr_t>(at(0x63efed8));
    if (!lastPublished.empty() && !consumptionLogged && context && read<uint32_t>(context + 4) == 3 &&
        read<Guid>(context + 8) == lastPublished && !read<uint8_t>(context) && !read<uint8_t>(context + 125) &&
        read<uint32_t>(context + 40) < read<uint32_t>(context + 44)) {
        const auto report = read<uintptr_t>(context + 32);
        if (report && read<uint8_t>(report + 120) && read<Guid>(report + 88) == lastMission) {
            const auto rows = read<Vector>(report + 320);
            if (rows.end >= rows.begin && rows.end - rows.begin == 816ull * playerCount.load() &&
                read<int32_t>(rows.begin + 808) == std::bit_cast<int32_t>(scoreBits.load())) {
                consumptionLogged = true; ++consumed; phase.store(3); journal("campaign.local-report-consumed");
            }
        }
    }
    if (read<uint32_t>(at(0x6415d98)) != 4) return;
    const auto tls = read<uintptr_t>(__readgsqword(0x58) + read<uint32_t>(at(0x5f1d56c)) * sizeof(uintptr_t));
    if (!tls) return;
    const auto game = read<uintptr_t>(tls + 0x15a0);
    if (!game || read<uint32_t>(game + 8) != 1) return;
    const auto sim = read<uint32_t>(game + 12);
    const bool endRequested = read<uint8_t>(game + 0x56750) != 0;
    const auto endReason = read<uint32_t>(game + 0x56754);
    const bool won = read<uint8_t>(game + 0x56758) != 0;
    const bool scoring = isScoringEnabled(game);
    const bool coopComplete = sim == 2 && scoring && endRequested && endReason == 5;
    if (!endRequested || (!won && !coopComplete)) return;
    const auto service = at(0x6981c80);
    const auto match = currentMatch(service);
    if (match.empty()) return;
    History history;
    { Lock lock(service); history = latest(service, match); if (read<uint32_t>(service + 788) != 3 || !history.row) return; }
    // PrepareForNewExitExperience may append the same GUID again. The native
    // history generation and map, rather than GUID alone, identify this result.
    if (match == lastPublished && lastMap == read<uint32_t>(game + 0x3603c) && history.count == lastHistoryCount) return;
    const auto snapshot = capture(tls, game, service);
    if (!Valid(snapshot)) {
        if (lastRejected != match) { lastRejected = match; journal("campaign.local-report-rejected", &snapshot, ERROR_INVALID_DATA); }
        return;
    }
    if (!publish(service, snapshot, history)) return;
    consumptionLogged = false;
    scoreBits.store(std::bit_cast<uint32_t>(snapshot.players[0].score)); timeBits.store(std::bit_cast<uint32_t>(snapshot.seconds));
    playerCount.store(snapshot.playerCount); engineKills.store(snapshot.players[0].engineKills); engineDeaths.store(snapshot.players[0].engineDeaths);
    ++published; phase.store(2); journal("campaign.local-report-published", &snapshot);
}
}
DWORD PrepareCampaignReportReadiness(unsigned char* candidate, NativePatchSet& patches) noexcept {
    if (candidate != image) return ERROR_INVALID_ADDRESS;
    // Guardians service 9EBE04 excludes only activity -1. Forge 230F910
    // additionally excludes campaign 3 before checking the native report cache.
    // Restore eligibility, retaining the lock, latest GUID and report predicate.
    constexpr std::array<unsigned char, 14> expected{0x8d,0x43,0x01,0xa9,0xfb,0xff,0xff,0xff,0x0f,0x84,0x95,0,0,0};
    auto* site = candidate + 0x230f92f;
    if (memcmp(site, expected.data(), expected.size()) || patches.Overlaps(site, expected.size())) return ERROR_REVISION_MISMATCH;
    try {
        NativePatch patch{site, {expected.begin(), expected.end()}, {expected.begin(), expected.end()}};
        patch.after[4] = 0xff; // ((activity + 1) & UINT32_MAX) == 0: only -1
        patches.sites.push_back(std::move(patch));
        // The campaign-only online continuation has committed history but has
        // not yet emitted its native completion notifications at this CALL.
        constexpr std::array<unsigned char, 5> completionCall{0xe8,0x61,0x0b,0x01,0x00};
        return patches.Redirect(candidate + 0x22fd65a, completionCall,
            reinterpret_cast<void*>(&completeCampaignReportRequest), true);
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}
void ServiceCampaignLocalReport(bool connected, DWORD nativeUiThread) noexcept {
    if (!connected || busy.test_and_set(std::memory_order_acquire)) return;
    struct Release { ~Release() { busy.clear(std::memory_order_release); } } release;
    try { tick(nativeUiThread); }
    catch (const Failure& e) { fault.store(e.code); try { journal("campaign.local-report-failed", nullptr, e.code); } catch (...) {} }
    catch (...) { fault.store(ERROR_UNHANDLED_EXCEPTION); try { journal("campaign.local-report-failed", nullptr, ERROR_UNHANDLED_EXCEPTION); } catch (...) {} }
    // Failure leaves native pending/error semantics and game/save progression intact.
}
std::string CampaignLocalReportEvidence() {
    std::ostringstream out;
    out << "{\"enabled\":true,\"phase\":" << phase.load() << ",\"fault\":" << fault.load()
        << ",\"published\":" << published.load() << ",\"consumed\":" << consumed.load() << ",\"players\":" << playerCount.load()
        << ",\"score\":" << std::bit_cast<int32_t>(scoreBits.load()) << ",\"seconds\":" << std::bit_cast<float>(timeBits.load())
        << ",\"engineKills\":" << engineKills.load() << ",\"engineDeaths\":" << engineDeaths.load() << '}';
    return out.str();
}
}
