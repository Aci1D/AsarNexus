#include "NativeTests.h"

#include "DsPlatformValidation.h"
#include "DsProtocolTicket.h"
#include "DsSelectionObserver.h"
#include "DsTmsStorage.h"
#include "DsStreamBody.h"
#include "DsStateEvents.h"
#include "DsCampaignWonLatch.h"
#include "DsVfs.h"
#include "TmsLocalStore.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <new>
#include <fstream>
#include <memory>
#include <thread>
#include <vector>

namespace fs = std::filesystem;

namespace {
thread_local size_t failedAllocationSize{};
}

void FailAllocationOfSizeForTest(size_t size) noexcept {
    failedAllocationSize = size;
}

void* operator new(size_t size) {
    if (failedAllocationSize && failedAllocationSize == size) {
        failedAllocationSize = 0;
        throw std::bad_alloc();
    }
    if (void* block = std::malloc(size ? size : 1)) return block;
    throw std::bad_alloc();
}

void operator delete(void* block) noexcept { std::free(block); }
void operator delete(void* block, size_t) noexcept { std::free(block); }

// The VFS and selection decoder are linked unchanged. Production trace/image state belongs to the DS probe.
namespace dsprobe {
uintptr_t exeBase{};
std::atomic<uintptr_t> testSessionGsg{};
std::atomic<unsigned char> testSessionGameId{1};
std::atomic<bool> testProtocolAcceptedControl{};
char testExpectedScenario[260]{};
void setExpectedScenario(const char* scenario) noexcept { strcpy_s(testExpectedScenario, scenario); }
void log(const char*, ...) noexcept {}
DWORD testX1Error{};
wchar_t testX1Path[32768]{};
void logX1AccessFailure(const char*, DWORD error, const wchar_t* path) noexcept {
    testX1Error = error;
    wcscpy_s(testX1Path, path);
}
void readSession(uintptr_t* gsg, unsigned char id[16]) noexcept {
    *gsg = testSessionGsg;
    memset(id, 0, 16);
    id[0] = testSessionGameId;
}
void protocolAppliedState(ProtocolAppliedState* out) noexcept {
    *out = {};
    out->hasAcceptedControl = testProtocolAcceptedControl;
}
}

void TestTmsClient(const fs::path& scratch) {
    using namespace asar::storage;
    using Outcome = TmsMainThreadRefreshState::TickOutcome;
    struct MockBridge {
        uint16_t mode{}; uint64_t xuid{}; TmsDirtySlots dirty; uint32_t rechecks{}, remounts{};
        bool cfgRecheck{}, cfgClear{}, forceRemount{};
    } mock{};
    mock.dirty.MarkSaved(0);
    mock.dirty.MarkSaved(2);
    const TmsClientDispatchOps ops{
        [](TmsClientMode m, uint64_t x, std::span<const wchar_t>, bool tr, bool cl, void* c) noexcept -> DWORD {
            auto* b = static_cast<MockBridge*>(c); b->mode = static_cast<uint16_t>(m); b->xuid = x;
            b->cfgRecheck = tr; b->cfgClear = cl; if (cl) b->dirty.mask = 0; return ERROR_SUCCESS;
        },
        [](bool rm, void* c) noexcept -> DWORD {
            auto* b = static_cast<MockBridge*>(c); b->forceRemount = rm; ++b->rechecks; if (rm) ++b->remounts; return ERROR_SUCCESS;
        },
        [](TmsClientEventReply& r, uint32_t slots, uint32_t through, void* c) noexcept {
            auto* b = static_cast<MockBridge*>(c); r.mode = b->mode; r.configuredXuid = b->xuid;
            b->dirty.Acknowledge(slots, through);
            r.recheckCalls = b->rechecks; r.remountCalls = b->remounts; r.dirtySlotMask = b->dirty.mask;
            r.saveCalls = b->dirty.saveCalls;
        }, &mock};
    std::array<unsigned char, sizeof(TmsClientEventReply)> out{}; uint32_t written{};
    auto runCmd = [&](const auto& c) { return DispatchTmsClientCommandWithOps({reinterpret_cast<const unsigned char*>(&c), sizeof(c)}, out, &written, ops); };
    check(TmsClientEventReply{}.mode == 0 && asar::abi::IsTmsClientAction(3) && asar::abi::IsTmsClientAction(4) && asar::abi::IsTmsClientAction(6) &&
        !asar::abi::IsTmsClientAction(1) && !asar::abi::IsTmsClientAction(2) && !asar::abi::IsTmsClientAction(5), "op 49 actions limited to 3/4/6");
    for (uint16_t dead : {uint16_t{1}, uint16_t{2}, uint16_t{5}}) { TmsClientCommand bad{}; bad.action = dead; check(runCmd(bad) == ERROR_INVALID_FUNCTION && written == 0, "Reject removed actions 1/2/5"); }
    TmsClientConfigureCommand cfg{}; cfg.header.action = 3; cfg.expectedXuid = 405; wcscpy_s(cfg.localRoot, L"C:\\tms");
    for (uint16_t badMode : {uint16_t{0}, uint16_t{1}, uint16_t{3}}) { cfg.mode = badMode; check(runCmd(cfg) == ERROR_INVALID_PARAMETER && written == sizeof(TmsClientEventReply), "Reject invalid modes"); }
    cfg.mode = static_cast<uint16_t>(TmsClientMode::LocalOnly); cfg.expectedXuid = 0; const DWORD eXuid = runCmd(cfg);
    cfg.expectedXuid = 405; cfg.localRoot[0] = L'\0'; const DWORD eRoot = runCmd(cfg);
    wcscpy_s(cfg.localRoot, L"C:\\tms"); cfg.flags = 3u;
    check(eXuid == ERROR_INVALID_PARAMETER && eRoot == ERROR_INVALID_PARAMETER && runCmd(cfg) == ERROR_SUCCESS &&
        written == sizeof(TmsClientEventReply) && mock.mode == 2 && mock.xuid == 405 && mock.cfgRecheck && mock.cfgClear && !mock.dirty.mask, "Action 3 LocalOnly configure");
    TmsClientCommand recheck{}, obs{}; recheck.action = 4; obs.action = 6; TmsClientEventReply ev{};
    const DWORD r0 = runCmd(recheck); const bool rm0 = mock.forceRemount; recheck.flags = 1u; const DWORD r1 = runCmd(recheck);
    mock.dirty.MarkSaved(0);
    mock.dirty.MarkSaved(1);
    const DWORD o0 = runCmd(obs); memcpy(&ev, out.data(), sizeof(ev));
    const uint32_t d0 = mock.dirty.mask;
    check(r0 == ERROR_SUCCESS && !rm0 && r1 == ERROR_SUCCESS && mock.forceRemount && o0 == ERROR_SUCCESS &&
        written == sizeof(ev) && ev.dirtySlotMask == 0x3u && d0 == 0x3u && ev.remountCalls == 1u, "Actions 4 & 6");
    obs.flags = 1u;
    check(runCmd(obs) == ERROR_INVALID_PARAMETER && mock.dirty.mask == 0x3u, "Reject old destructive observation");

    mock.dirty.MarkSaved(1);
    obs.flags = kTmsAckDirtySlots | (3u << kTmsAckSlotShift);
    obs.waitTimeoutMs = ev.saveCalls;
    check(runCmd(obs) == ERROR_SUCCESS, "Acknowledge both observed slots");
    memcpy(&ev, out.data(), sizeof(ev));
    check(ev.dirtySlotMask == 2 && mock.dirty.mask == 2, "A later save survives acknowledgement of an older observation");
    obs.waitTimeoutMs = ev.saveCalls;
    check(runCmd(obs) == ERROR_SUCCESS && mock.dirty.mask == 0, "Acknowledge the latest saved sequence");

    TmsMainThreadRefreshState state{}; uint32_t rmChecks{};
    const auto okT = []() noexcept { return true; }; const auto okF = []() noexcept { return false; };
    const auto doRm = [&]() noexcept { ++rmChecks; return true; };
    state.Request(false);
    check(state.Tick(200, okF, doRm) == Outcome::RefreshDeferred && state.IsRefreshPending() && state.Tick(210, okT, doRm) == Outcome::Refreshed &&
        state.RefreshCount() == 1 && !state.IsAwaitingRemount() && state.Tick(250, okT, doRm) == Outcome::Idle, "Stage 1 defer/consume/idle");
    state.Request(true); state.Request(false);
    check(state.Tick(1000, okT, doRm) == Outcome::Refreshed && state.RefreshCount() == 2 && state.IsAwaitingRemount() &&
        state.Tick(1034, okT, doRm) == Outcome::RemountWaiting && rmChecks == 0, "Coalesced remount waits 35ms");
    state.Request(false);
    check(state.Tick(1034, okT, doRm) == Outcome::Refreshed && state.Tick(1068, okT, doRm) == Outcome::RemountWaiting &&
        state.Tick(1069, okT, doRm) == Outcome::Remounted && !state.IsAwaitingRemount() && state.RemountCount() == 1, "Follow-up resets 35ms timer & remounts");
    state.Request(true);
    check(state.Tick(2000, okT, okF) == Outcome::Refreshed && state.Tick(2035, okT, okF) == Outcome::RemountChecked &&
        !state.IsAwaitingRemount() && state.RemountCount() == 1, "Non-theater clears awaitingRemount");

    const auto store = scratch / L"tms"; constexpr wchar_t slot[] = L"Auto/Campaign.gs";
    int normSlot{}; const wchar_t* normW{}; const uint8_t first[]{1, 2, 3, 4}, second[]{9, 8, 7}; std::vector<uint8_t> data;
    check(TryNormalizeCoopSlotName(L"thunderhead_campaign_saves/Auto/Campaign.gs", &normSlot, &normW, nullptr) && normSlot == 5 &&
        std::wstring_view(normW) == slot && !TryNormalizeCoopSlotName(L"Save/progress.gs", nullptr, nullptr, nullptr) &&
        WriteLocalSlotAtomic(store.c_str(), 405, slot, first, sizeof(first), "{}"), "Normalize co-op slot & write");
    const auto file = ResolveLocalSlotDataPath(store.c_str(), 405, slot);
    {
        TestHandle reader(CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
        uint8_t old[sizeof(first)]{}; DWORD count{};
        check(static_cast<bool>(reader) && WriteLocalSlotAtomic(store.c_str(), 405, slot, second, sizeof(second), "{}") &&
            ReadFile(reader, old, sizeof(old), &count, nullptr) && count == sizeof(old) && !memcmp(old, first, sizeof(first)), "Live reader sees old payload");
    }
    check(ReadLocalSlotBytes(store.c_str(), 405, slot, 0, data) && data == std::vector<uint8_t>(std::begin(second), std::end(second)) &&
        !ReadLocalSlotBytes(store.c_str(), 406, slot, 0, data), "Replacement and user isolation");
    DWORD readError{};
    check(!ReadLocalSlotBytesWithError(store.c_str(), 405, slot, 1, data, &readError) &&
        data.empty() && readError == ERROR_INVALID_DATA, "Reject an oversized read with a precise Win32 error");
    check(ReadLocalSlotBytesWithError(store.c_str(), 405, slot, 0, data, &readError) &&
        readError == ERROR_SUCCESS && data.size() == sizeof(second), "Retry reads cleanly after the rejected size");

    constexpr uint64_t kSampleUnixSec = 1795336482ull;
    constexpr uint64_t kSampleFileTime = 134398100820000000ull;
    constexpr uint64_t kMinValidFileTime2019 = 132000000000000000ull;
    static_assert(UnixSecondsToFileTime(kSampleUnixSec) == kSampleFileTime);
    check(UnixSecondsToFileTime(kSampleUnixSec) == kSampleFileTime &&
        UnixSecondsToFileTime(kSampleUnixSec) != kSampleUnixSec,
        "UnixSecondsToFileTime converts Unix seconds to Windows FILETIME ticks");

    const auto metadata = EnumerateLocalSlotMetadata(store.c_str(), 405);
    struct TestAllocator {
        static void* __cdecl Alloc(size_t n) { return HeapAlloc(GetProcessHeap(), 0, n); }
        static void __cdecl Free(void* p) { if (p) (void)HeapFree(GetProcessHeap(), 0, p); }
    };
    ForgeSaveMetadataVectorAbi nativeVec{};
    const bool builtVec = BuildNativeMetadataVector(metadata, &TestAllocator::Alloc, &TestAllocator::Free, nativeVec);
    const bool hasOneEntry = builtVec && nativeVec.begin && nativeVec.end == nativeVec.begin + 1;
    uint64_t vecTimestamp{}, abiOffsetTimestamp{};
    if (hasOneEntry) {
        vecTimestamp = nativeVec.begin[0].timestampFileTime;
        memcpy(&abiOffsetTimestamp, reinterpret_cast<const unsigned char*>(nativeVec.begin) + 0x28, sizeof(abiOffsetTimestamp));
    }
    DestroyNativeMetadataVector(nativeVec, &TestAllocator::Free);
    check(metadata.size() == 1 && metadata[0].sizeBytes == sizeof(second) &&
        metadata[0].timestampFileTime >= kMinValidFileTime2019 && hasOneEntry &&
        vecTimestamp == metadata[0].timestampFileTime && abiOffsetTimestamp == vecTimestamp &&
        abiOffsetTimestamp >= kMinValidFileTime2019,
        "Local save metadata populates valid Windows FILETIME at ForgeSaveGameMetadataAbi + 0x28");

    const std::vector<uint8_t> allocationFixture(1733, 0x41);
    check(WriteLocalSlotAtomic(store.c_str(), 405, slot, allocationFixture.data(), allocationFixture.size(), "{}"),
        "Write allocation-failure fixture");
    std::vector<uint8_t> emptyOutput;
    DWORD before{}, after{};
    check(GetProcessHandleCount(GetCurrentProcess(), &before), "Count handles before the slot allocation failure");
    FailAllocationOfSizeForTest(allocationFixture.size());
    const bool read = ReadLocalSlotBytesWithError(store.c_str(), 405, slot, 0, emptyOutput, &readError);
    FailAllocationOfSizeForTest(0);
    check(!read && readError == ERROR_NOT_ENOUGH_MEMORY && emptyOutput.empty(), "Report the forced allocation failure");
    check(GetProcessHandleCount(GetCurrentProcess(), &after) && after == before,
        "A slot output allocation exception releases the opened file handle");
}

namespace {
void testVfs(const fs::path& scratch) {
    using namespace dsprobe::vfs;
    const auto fileAt = [](const fs::path& path, const char* content) {
        fs::create_directories(path.parent_path());
        std::ofstream file(path, std::ios::binary);
        file << content;
        check(file.good(), "Write immutable sentinel fixture");
    };
    const auto exists = [](const std::wstring& path) { return fs::exists(path); };
    const auto root = scratch / L"ds";
    VfsConfig cfg{};
    cfg.packageRoot = (root / L"runtime").wstring();
    cfg.mutableRoot = (root / L"mutable").wstring();
    cfg.overlayRoot = (root / L"overlay").wstring();
    cfg.x1Root = (root / L"x1").wstring();
    cfg.loaded = true;
    constexpr wchar_t cache[] = L"deploy\\ds\\scenario.module";
    constexpr wchar_t campaign[] = L"deploy\\any\\levels\\campaign\\mission.module";
    const auto deployed = fs::path(cfg.packageRoot) / cache;
    const auto overlay = fs::path(cfg.overlayRoot) / cache;
    const auto x1 = fs::path(cfg.x1Root) / campaign;
    fileAt(deployed, "runtime");
    fileAt(overlay, "overlay");
    fileAt(x1, "x1");
    check(resolvePath(cfg, cache, cfg.packageRoot, false, exists).tier == VfsTier::Overlay, "Overlay read precedes runtime");
    check(resolvePath(cfg, campaign, cfg.packageRoot, false, exists).tier == VfsTier::X1Mount, "X1 campaign read");
    check(resolvePath(cfg, L"original.dll", cfg.packageRoot, false, exists).tier == VfsTier::PassThrough, "Native runtime read");
    for (bool standalone : {false, true}) {
        auto active = cfg;
        active.mutableRoot = (root / (standalone ? L"standalone" : L"mutable")).wstring();
        if (standalone) { active.overlayRoot.clear(); active.x1Root.clear(); }
        for (const auto* relative : {cache, campaign, L"BootStrapLog.txt", L"ordinary.tmp"}) {
            const auto route = resolvePath(active, relative, active.packageRoot, true, exists);
            check(route.tier == VfsTier::Mutable && route.redirectedPath == (fs::path(active.mutableRoot) / relative),
                "Every package-relative file write resolves into the per-run Mutable directory");
            fileAt(route.redirectedPath, "mutable");
            check(resolvePath(active, relative, active.packageRoot, false, exists).tier == VfsTier::Mutable,
                "Mutable read sees just-written files");
        }
    }
    check(resolvePath(cfg, L"..\\outside", cfg.packageRoot, true, exists).tier == VfsTier::Denied,
        "Parent traversal denied");
    check(resolvePath(cfg, overlay.c_str(), cfg.packageRoot, true, exists).tier == VfsTier::Denied &&
        resolvePath(cfg, x1.c_str(), cfg.packageRoot, true, exists).tier == VfsTier::Denied,
        "Direct writes to read-only layers fail");
    check(resolvePath(cfg, LR"(\\.\pipe\asarnexus-ds-test)", cfg.packageRoot, true, exists).tier == VfsTier::PassThrough,
        "IPC has a physically independent route");
    for (const auto& [path, marker] : {std::pair{deployed, "runtime"}, std::pair{overlay, "overlay"}, std::pair{x1, "x1"}}) {
        std::ifstream stream(path, std::ios::binary);
        const std::string content{std::istreambuf_iterator<char>(stream), {}};
        check(content == marker, "Immutable sentinel remained byte-identical");
    }

    // Strict DsVfs parseConfigText whitelist and negative cases
    VfsConfig parsed{};
    check(parseConfigText(
        "schema_version=2\n"
        "mutable_root=C:\\ds\\mut\n"
        "package_root=C:\\ds\\pkg\n"
        "overlay_root=C:\\ds\\ov\n"
        "log_file=C:\\ds\\probe.log\n"
        "env.ASARNEXUS_DS_REPORT=1\n", &parsed) &&
        parsed.loaded && parsed.envVars.size() == 1 && parsed.envVars[0].first == L"ASARNEXUS_DS_REPORT",
        "parseConfigText accepts canonical schema_version=2 config with whitelisted keys");
    check(!parseConfigText("schema_version=99\nmutable_root=C:\\m\npackage_root=C:\\p\n", &parsed),
        "parseConfigText rejects unknown schema_version");
    check(!parseConfigText("mutable_root=C:\\m\npackage_root=C:\\p\nunknown_key=1\n", &parsed),
        "parseConfigText rejects unknown keys");
    check(!parseConfigText("mutable_root=C:\\m\nmutable_root=C:\\m2\npackage_root=C:\\p\n", &parsed),
        "parseConfigText rejects duplicate keys");
    check(!parseConfigText("mutable_root=\npackage_root=C:\\p\n", &parsed),
        "parseConfigText rejects empty values");
    check(!parseConfigText("mutable_root=C:\\m\n", &parsed),
        "parseConfigText requires package_root");
    check(!parseConfigText("package_root=C:\\p\n", &parsed),
        "parseConfigText requires mutable_root");
    check(!parseConfigText("mutable_root=C:\\m\rbad\npackage_root=C:\\p\n", &parsed),
        "parseConfigText rejects embedded CR injection");
    check(!parseConfigText("mutable_root=C:\\m\npackage_root=C:\\p\nenv.BAD-NAME=1\n", &parsed),
        "parseConfigText rejects malformed env var names");
}

void testTranslationTicket() {
    using namespace dsprobe;
    ProtocolCommandV2 frame{};
    frame.creation = 23;
    frame.pid = 42;
    frame.enabled = 1;
    frame.hostObject = 72;
    frame.sequence = 89;
    frame.gameId[0] = 1;
    frame.peerCount = 4;
    for (uint8_t i = 0; i < frame.peerCount; ++i) {
        frame.peerIpv4s[i][0] = 10;
        frame.peerIpv4s[i][3] = i + 1;
    }
    ProtocolTicket ticket{};
    uint64_t sequence{};
    const uint8_t other[]{172, 21, 4, 7}, multicast[]{224, 0, 0, 1};
    check(!TicketAllowsPeer(ticket, other, true, 13, frame.hostObject, frame.gameId), "No ticket means no translation");
    check(DecodeProtocolTicket(&frame, sizeof(frame), 23, 42, 72, frame.gameId, ticket, sequence) &&
        sequence == 89, "Decode original 80-byte DSC1 v2 ticket");
    for (const auto& peer : frame.peerIpv4s)
        check(TicketAllowsPeer(ticket, peer, false, 13, 72, frame.gameId), "Listed IPv4 allowed in exact mode");
    check(!TicketAllowsPeer(ticket, other, false, 13, 72, frame.gameId) &&
        TicketAllowsPeer(ticket, other, true, 13, 72, frame.gameId) &&
        !TicketAllowsPeer(ticket, multicast, true, 13, 72, frame.gameId), "Unicast switch applies only to IPv4 unicast");
    uint8_t wrongId[16]{};
    check(TicketAllowsPeer(ticket, other, true, 12, 72, frame.gameId) &&
        TicketAllowsPeer(ticket, other, true, 17, 72, frame.gameId) &&
        !TicketAllowsPeer(ticket, other, true, 11, 72, frame.gameId) &&
        !TicketAllowsPeer(ticket, other, true, 18, 72, frame.gameId) &&
        !TicketAllowsPeer(ticket, other, true, 14, 73, frame.gameId) &&
        !TicketAllowsPeer(ticket, other, true, 14, 72, wrongId), "Lifecycle, GSG and GameId scope translation");
    frame.reserved = 1;
    check(!DecodeProtocolTicket(&frame, sizeof(frame), 23, 42, 72, frame.gameId, ticket, sequence),
        "DSC1 reserved field is zero on the wire");
    frame.reserved = 0;
    frame.enabled = 0;
    frame.peerCount = 0;
    memset(frame.peerIpv4s, 0, sizeof(frame.peerIpv4s));
    check(DecodeProtocolTicket(&frame, sizeof(frame), 23, 42, 72, frame.gameId, ticket, sequence) &&
        !TicketAllowsPeer(ticket, other, true, 14, 72, frame.gameId), "Disabled ticket immediately blocks translation");
}

void testPlatform() {
    using namespace dsprobe;
    using namespace dsprobe::platform_wire;
    Expectation start{};
    start.count = 3;
    start.interval = 1000;
    start.activity = 1;
    start.xuids[0] = 10;
    start.xuids[1] = 20;
    start.xuids[2] = 30;
    start.starter = 10;
    strcpy_s(start.scenario, "campsite");
    auto next = start;
    next.count = 2;
    next.xuids[1] = 30;
    next.xuids[2] = 0;
    check(validRuntimeUpdateExpectation(start, next), "Running roster can shrink to a startup subset");
    check(!validRuntimeUpdateExpectation(next, start), "A later revision cannot restore a permanently removed member");
    next.xuids[1] = 40;
    check(!validRuntimeUpdateExpectation(start, next), "Running roster cannot add a new XUID");
    ProtocolAppliedState protocol{};
    HeaderV4 request{};
    request.base.version = 4;
    request.base.gsg = 19;
    request.base.gameId[0] = 1;
    request.tail.expectedProtocolEnabled = 1;
    request.tail.expectedProtocolSequence = 6;
    request.tail.expectedPeerCount = 1;
    request.tail.expectedPeerIpv4s[0][0] = 10;
    protocol.appliedSequence = 7;
    protocol.hostObject = request.base.gsg;
    protocol.gameId[0] = 1;
    protocol.enabled = 1;
    protocol.peerCount = 1;
    protocol.peerIpv4s[0][0] = 10;
    AckV4 ack{};
    fillProtocolAck(request, protocol, ack);
    check(ack.protocolMatchedFlags == 1 && ack.protocolReserved == 0 && ack.protocolSequence == 7,
        "DPA1 v4 reports the observed applied protocol");
    protocol.peerIpv4s[0][0] = 11;
    fillProtocolAck(request, protocol, ack);
    check(ack.protocolMatchedFlags == 0, "Mismatched peer never acknowledges matched protocol");
}

void testStateEventsAndWonLatch() {
    using namespace dsprobe;
    DsStateEventQueue queue;
    unsigned char gameId[16]{1};
    unsigned char body[]{0x42, 0x17};
    struct { uint64_t owner[2]; const void* data; uint32_t bytes; } blob{{}, body, sizeof(body)};
    check(queue.capture(19, gameId, reinterpret_cast<void*>(1)) == ERROR_NOACCESS,
        "The state hook capture protects the borrowed Bond blob with SEH");
    blob.bytes = kDsStateMaxBody + 1;
    check(queue.capture(19, gameId, &blob) == ERROR_INVALID_DATA && !queue.observed(19),
        "An oversized state request cannot authorize advance");
    blob.bytes = sizeof(body);
    for (unsigned i = 0; i < 8; ++i)
        check(queue.capture(19, gameId, &blob) == ERROR_SUCCESS, "An eight-slot DS state ring captures borrowed bytes");
    body[0] = 0;
    check(queue.capture(20, gameId, &blob) == ERROR_NOT_ENOUGH_QUOTA && !queue.observed(20),
        "Overflow refuses RequestState=0 without replacing the observed GSG");
    DsStateEvent event;
    unsigned char packet[kDsStateHeaderBytes + kDsStateMaxBody];
    check(queue.peek(event) && event.encode(7, 42, packet) == 50 &&
        !memcmp(packet, "DSU1\x01\x00\x30\x00", 8) && packet[8] == 7 &&
        packet[12] == 2 && packet[16] == 42 && packet[24] == 19 && packet[32] == 1 &&
        packet[48] == 0x42 && packet[49] == 0x17,
        "DSU1 snapshots the borrowed body and preserves the exact little-endian layout");
    event.size = 0;
    check(!event.encode(7, 42, packet) && queue.consumeObservation(19) && !queue.observed(19),
        "Empty frames are rejected and an accepted advance consumes its observation");
    queue.remove();
    check(queue.capture(19, gameId, &blob) == ERROR_SUCCESS, "One new event fits after dequeue");

    DsCampaignWonLatch latch;
    const DsStateGameId first{1}, second{2};
    check(!latch.observe(19, first), "A new mission starts without a completion");
    latch.latch();
    check(latch.observe(19, first) && !latch.observe(19, second), "A new MatchId clears the old completion in the same GSG");
    latch.latch();
    check(!latch.observe(20, second), "A new GSG also clears completion");
}

void testPlatformConnection() {
    using namespace dsprobe::platform_wire;
    constexpr uint64_t creation = 123;
    alignas(8) unsigned char gameSession[5520]{};
    const auto gsg = reinterpret_cast<uintptr_t>(gameSession);
    dsprobe::testSessionGsg = gsg;
    constexpr unsigned char initialSettings[]{0x0f, 0xcb, 20, 0x4a, 10, 0x0b, 0x4a, 6, 1, 0x11, 2, 0x63, 7, 0, 0, 0};
    check(dsprobe::seedPlatformCampaign(initialSettings, sizeof(initialSettings)), "Preload the selected campaign before DPC1");
    unsigned char initialWire[dsprobe::kMaximumPlatformBodyBytes];
    size_t initialSize{};
    int slot = -1;
    dsprobe::DecodedCampaignVariant options{};
    check(dsprobe::copyPlatformCampaignClientStateWire(initialWire, initialSize) && initialSize == 7 &&
        !memcmp(initialWire, initialSettings + 7, initialSize) && dsprobe::platformFrozenCampaignVariant(&options, &slot) && slot == 7,
        "The first campaign consumer sees the selected slot before any platform report");
    HeaderV4 request{};
    request.base = {0x31435044, 4, sizeof(HeaderV4), GetCurrentProcessId(), sizeof(Expectation),
        creation, gsg, 1, {1}, 1, sizeof(initialSettings)};
    Expectation intent{};
    intent.count = 2;
    intent.interval = 1000;
    intent.activity = 1;
    intent.xuids[0] = intent.starter = 10;
    intent.xuids[1] = 20;
    strcpy_s(intent.scenario, "campsite");

    const auto exercise = [&](const auto& exchange) {
        const auto name = LR"(\\.\pipe\asarnexus-platform-test-)" + std::to_wstring(GetCurrentProcessId());
        TestHandle server(CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX, PIPE_TYPE_BYTE, 1, 4096, 4096, 0, nullptr));
        check(!!server, "Create platform test pipe");
        TestHandle finished(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        check(!!finished, "Create platform test completion signal");
        TestHandle client(CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED, nullptr));
        check(!!client, "Connect platform test pipe");
        check(ConnectNamedPipe(server, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED, "Accept platform test pipe");
        std::jthread thread([&] {
            servePlatformConnection(client, creation, 50);
            SetEvent(finished);
            FlushFileBuffers(client);
            DisconnectNamedPipe(server);
        });
        const auto write = [&](const void* bytes, DWORD size) {
            DWORD written{};
            check(WriteFile(server, bytes, size, &written, nullptr) && written == size, "Send platform test bytes");
        };
        const auto read = [&](void* bytes, DWORD size) {
            DWORD got{};
            return ReadFile(server, bytes, size, &got, nullptr) && got == size;
        };
        try { exchange(write, read, finished.value, server.value); }
        catch (...) { DisconnectNamedPipe(server); throw; }
    };

    exercise([&](const auto& write, const auto& read, HANDLE, HANDLE) {
        auto invalid = request.base;
        invalid.expectationBytes = 0;
        write(&invalid, sizeof(invalid));
        AckV4 ack{};
        check(read(&ack, sizeof(ack)) && ack.base.version == 4 && ack.base.bytes == sizeof(ack) &&
            ack.base.error == ERROR_INVALID_DATA && ack.base.creation == creation &&
            ack.base.pid == GetCurrentProcessId() && ack.base.revision == request.base.revision &&
            ack.base.gsg == request.base.gsg && !memcmp(ack.base.gameId, request.base.gameId, 16),
            "Reject a recognizable invalid DPC1 v4 using a complete DPA1 v4");
    });
    exercise([&](const auto& write, const auto& read, HANDLE, HANDLE) {
        auto invalid = request.base;
        invalid.version = 3;
        invalid.bytes = sizeof(Header);
        invalid.expectationBytes = 0;
        write(&invalid, sizeof(invalid));
        Ack ack{};
        check(read(&ack, sizeof(ack)) && ack.version == 3 && ack.bytes == sizeof(ack) &&
            ack.error == ERROR_INVALID_DATA, "Reject an invalid DPC1 v3 using DPA1 v3");
    });
    exercise([&](const auto& write, const auto& read, HANDLE, HANDLE) {
        unsigned char different[sizeof(initialSettings)];
        memcpy(different, initialSettings, sizeof(different));
        different[12] = 5;
        constexpr unsigned char heartbeat = 1;
        write(&request, sizeof(request));
        write(&intent, sizeof(intent));
        write(&heartbeat, 1);
        write(different, sizeof(different));
        AckV4 ack{};
        check(read(&ack, sizeof(ack)) && ack.base.error == ERROR_REVISION_MISMATCH,
            "A late DPC1 cannot replace the selected checkpoint with Auto");
    });
    const auto configure = [&](const auto& write, const auto& read) {
        const unsigned char payload[]{1};
        write(&request, sizeof(request));
        write(&intent, sizeof(intent));
        write(payload, sizeof(payload));
        write(initialSettings, sizeof(initialSettings));
        AckV4 ack{};
        check(read(&ack, sizeof(ack)) && ack.base.error == 0, "Apply test platform configuration");
    };
    exercise([&](const auto& write, const auto& read, HANDLE finished, HANDLE) {
        configure(write, read);
        check(WaitForSingleObject(finished, 130) == WAIT_TIMEOUT, "Configured platform pipe survives idle");
        unsigned char bytes[dsprobe::kMaximumPlatformBodyBytes];
        size_t length{};
        check(dsprobe::copyPlatformBody(true, gsg, request.base.gameId, bytes, length) && length == 1,
            "Idle platform configuration remains readable");
        write(&request, 1);
        check(WaitForSingleObject(finished, 1000) == WAIT_OBJECT_0, "A partial platform header closes the pipe");
        check(!dsprobe::copyPlatformBody(true, gsg, request.base.gameId, bytes, length),
            "A partial header invalidates platform configuration");
    });
    exercise([&](const auto& write, const auto& read, HANDLE finished, HANDLE server) {
        configure(write, read);
        check(DisconnectNamedPipe(server), "Disconnect the configured test platform pipe");
        check(WaitForSingleObject(finished, 1000) == WAIT_OBJECT_0, "A real disconnect stops platform reads");
        unsigned char bytes[dsprobe::kMaximumPlatformBodyBytes];
        size_t length{};
        check(!dsprobe::copyPlatformBody(true, gsg, request.base.gameId, bytes, length),
            "A real disconnect invalidates platform configuration");
    });
    exercise([&](const auto&, const auto&, HANDLE finished, HANDLE) {
        check(WaitForSingleObject(finished, 1000) == WAIT_OBJECT_0, "An unconfigured platform pipe times out");
    });
    exercise([&](const auto& write, const auto& read, HANDLE, HANDLE server) {
        configure(write, read);
        auto rebound = request;
        rebound.base.gameId[0] = 2;
        dsprobe::testSessionGameId = 2;
        unsigned char body[dsprobe::kMaximumPlatformBodyBytes];
        size_t size{};
        constexpr unsigned char zeroId[16]{};
        check(!dsprobe::copyPlatformBody(true, gsg, zeroId, body, size) &&
            !dsprobe::copyPlatformBody(false, gsg, rebound.base.gameId, body, size),
            "A missing identity or SessionDetails cannot trigger a startup binding");
        // The native request runs before the host sends any bytes for the new GameId.
        check(dsprobe::copyPlatformBody(true, gsg, rebound.base.gameId, body, size) && size == 1 && body[0] == 1,
            "The new startup GameId gets its first heartbeat before DPC1 rebind");
        check(!dsprobe::copyPlatformBody(true, gsg, request.base.gameId, body, size) &&
            dsprobe::copyPlatformBody(false, gsg, rebound.base.gameId, body, size) && size == sizeof(initialSettings) && !memcmp(body, initialSettings, size),
            "The new identity owns SessionDetails and the previous GameId stays rejected");
        const struct { uint64_t owner[2]; const void* data; uint32_t bytes; } blob{{}, body, sizeof(initialSettings)};
        dsprobe::platformParsed(false, true, &blob, nullptr);

        constexpr unsigned char payload[]{1};
        AckV4 ack{};
        const auto publish = [&](const HeaderV4& header) {
            write(&header, sizeof(header));
            write(&intent, sizeof(intent));
            write(payload, sizeof(payload));
            write(initialSettings, sizeof(initialSettings));
            return read(&ack, sizeof(ack));
        };
        check(publish(request) && ack.base.error == ERROR_RETRY, "Delayed DPC1 for the old GameId cannot take the binding back");
        check(publish(rebound) && ack.base.error == 0 && ack.base.flags == (1 | 4),
            "Late matching DPC1 preserves the genuine parse of the new GameId's settings");

        dsprobe::testProtocolAcceptedControl = true;
        dsprobe::testSessionGameId = 3;
        auto afterArming = rebound;
        afterArming.base.gameId[0] = 3;
        check(!dsprobe::copyPlatformBody(true, gsg, afterArming.base.gameId, body, size) &&
            publish(afterArming) && ack.base.error == ERROR_REVISION_MISMATCH,
            "Once control was accepted, loss of the active protocol session cannot reopen startup rebind");

        dsprobe::testProtocolAcceptedControl = false;
        dsprobe::testSessionGameId = 1;
        configure(write, read);
        check(DisconnectNamedPipe(server), "Disconnect the startup platform fixture");
    });
    exercise([&](const auto& write, const auto& read, HANDLE, HANDLE server) {
        configure(write, read);
        unsigned char snapshot[dsprobe::kMaximumPlatformBodyBytes];
        size_t firstSize{};
        check(dsprobe::copyPlatformBody(true, gsg, request.base.gameId, snapshot, firstSize),
            "Read revision 1 heartbeat");
        auto& vault = dsprobe::globalOwnedBodyVault();
        int streamImpl{};
        void* firstBody = dsprobe::cloneBodyToProcessHeap(snapshot, firstSize);
        check(firstBody && vault.retain(&streamImpl, firstBody), "Retain the revision 1 stream body");
        auto next = request;
        next.base.revision = 2;
        auto remaining = intent;
        remaining.count = 1;
        remaining.xuids[1] = 0;
        const unsigned char payload[]{2};
        write(&next, sizeof(next));
        write(&remaining, sizeof(remaining));
        write(payload, sizeof(payload));
        write(initialSettings, sizeof(initialSettings));
        AckV4 ack{};
        check(read(&ack, sizeof(ack)) && ack.base.error == 0, "Apply revision 2 while the old response is live");
        size_t secondSize{};
        check(dsprobe::copyPlatformBody(true, gsg, request.base.gameId, snapshot, secondSize) &&
              secondSize == 1 && memcmp(snapshot, payload, 1) == 0, "Read revision 2 heartbeat");
        check(firstSize == 1 && *static_cast<const unsigned char*>(firstBody) == 1,
            "Delayed revision 1 heartbeat keeps its original bytes");

        // One-member native roster result, so only the blob correlation can
        // distinguish the delayed callback from one for the current revision.
        alignas(8) unsigned char head[0x20]{}, node[0x60]{}, roster[0x28]{};
        *reinterpret_cast<unsigned char**>(roster) = head;
        *reinterpret_cast<uint64_t*>(roster + 8) = 1;
        *reinterpret_cast<unsigned char**>(head) = node;
        head[0x19] = 1;
        *reinterpret_cast<unsigned char**>(node + 8) = head;
        *reinterpret_cast<unsigned char**>(node + 0x10) = head;
        *reinterpret_cast<uint64_t*>(node + 0x20) = 10;
        *reinterpret_cast<uint64_t*>(node + 0x28) = 10;
        node[0x42] = node[0x50] = 1;
        struct { uint64_t owner[2]; const void* data; uint32_t bytes; } blob{{}, firstBody, 1};
        const auto checkFlags = [&](uint32_t expectedFlags) {
            write(&next, sizeof(next));
            write(&remaining, sizeof(remaining));
            write(payload, sizeof(payload));
            write(initialSettings, sizeof(initialSettings));
            check(read(&ack, sizeof(ack)) && ack.base.error == 0 && (ack.base.flags & (2 | 8 | 16)) == expectedFlags,
                "Only current-revision heartbeat bytes can acknowledge parsing");
        };
        dsprobe::platformParsed(true, true, &blob, roster);
        checkFlags(0);
        blob.data = snapshot;
        dsprobe::platformParsed(true, true, &blob, roster);
        checkFlags(2);

        constexpr unsigned char nextSettings[]{0x0d, 0xcb, 20, 0x4a, 8, 0x0b, 0x4a, 4, 1, 0x11, 2, 0, 0, 0};
        auto advance = next;
        advance.base.revision = 3;
        advance.base.settingsBytes = sizeof(nextSettings);
        auto nextScene = remaining;
        nextScene.match[0] = 2;
        nextScene.mapId = 158432;
        strcpy_s(nextScene.scenario, "w3_halsey");
        const auto publishAdvance = [&] {
            constexpr unsigned char heartbeat = 3;
            write(&advance, sizeof(advance));
            write(&nextScene, sizeof(nextScene));
            write(&heartbeat, sizeof(heartbeat));
            write(nextSettings, sizeof(nextSettings));
            return read(&ack, sizeof(ack));
        };
        check(publishAdvance() && ack.base.error == ERROR_REVISION_MISMATCH,
            "A new MatchId is refused until the same GSG sends a state request");

        check(dsprobe::installStateEvents(), "Start the native state event writer");
        check(dsprobe::captureStateRequest(gsg, request.base.gameId, &blob) == ERROR_SUCCESS &&
            dsprobe::hasObservedStateRequest(gsg), "A same-GSG request authorizes one DPC1 advance");
        check(publishAdvance() && ack.base.error == 0 && ack.base.flags == 1 &&
            !dsprobe::hasObservedStateRequest(gsg) && !strcmp(dsprobe::testExpectedScenario, nextScene.scenario),
            "The new MatchId applies once, updates the expected scenario, and resets all native-consumption bits");
        check(publishAdvance() && ack.base.error == 0, "An identical same-revision retry needs no new request");

        memcpy(roster + 0x18, nextScene.match, sizeof(nextScene.match));
        memcpy(gameSession + 0x48, roster, sizeof(roster));
        constexpr unsigned char advanceHeartbeat = 3;
        blob.data = &advanceHeartbeat;
        dsprobe::platformParsed(true, true, &blob, roster);
        dsprobe::platformRosterConsumed(gsg);
        blob.data = nextSettings;
        blob.bytes = sizeof(nextSettings);
        dsprobe::platformParsed(false, true, &blob, nullptr);
        check(publishAdvance() && ack.base.flags == 0x0f, "Parsing and roster readback alone do not acknowledge settings");

        alignas(8) unsigned char parsedSettings[5200]{};
        constexpr size_t moduleGap = 568 + 0x1154;
        parsedSettings[moduleGap] = 1;
        parsedSettings[moduleGap + 1] = 2;
        memcpy(parsedSettings + 568 + 4168, nextScene.scenario, sizeof(nextScene.scenario));
        memcpy(parsedSettings + 5072, roster, sizeof(roster));
        *reinterpret_cast<uint32_t*>(parsedSettings + 5000) = nextScene.mapId;
        *reinterpret_cast<uint32_t*>(parsedSettings + 5064) = nextScene.interval;
        *reinterpret_cast<const unsigned char**>(parsedSettings + 5104) = nextScene.match;
        *reinterpret_cast<uint32_t*>(parsedSettings + 5176) = nextScene.activity;
        *reinterpret_cast<uint64_t*>(parsedSettings + 5184) = nextScene.starter;

        // The original consumer leaves four bytes untouched in the stored ModuleStack.
        auto* stored = gameSession + 120;
        memcpy(stored, parsedSettings, moduleGap);
        memcpy(stored + moduleGap + 4, parsedSettings + moduleGap + 4, sizeof(parsedSettings) - moduleGap - 4);
        auto& storedMap = *reinterpret_cast<uint32_t*>(stored + 5000);
        auto& storedScenarioFirstByte = stored[568 + 4168];
        auto* storedMatch = gameSession + 5496;
        memcpy(storedMatch, nextScene.match, sizeof(nextScene.match));

        const auto checkReadback = [&](uint32_t flags, const char* message) {
            dsprobe::platformSettingsConsumed(gsg);
            check(publishAdvance() && ack.base.error == 0 && ack.base.flags == flags, message);
        };
        storedMap ^= 1;
        checkReadback(0x0f, "Wrong native map withholds the settings-consumed bit");
        storedMap ^= 1;
        storedScenarioFirstByte ^= 1;
        checkReadback(0x0f, "Wrong native scenario withholds the settings-consumed bit");
        storedScenarioFirstByte ^= 1;
        storedMatch[0] ^= 1;
        checkReadback(0x0f, "Wrong stored MatchId withholds the settings-consumed bit");
        storedMatch[0] ^= 1;
        checkReadback(0x1f, "Native settings acknowledge despite unwritten bytes in ModuleStack");

        unsigned char wireCopy[dsprobe::kMaximumPlatformBodyBytes];
        size_t wireSize{};
        constexpr unsigned char campaignWire[]{4, 1, 0x11, 2, 0};
        check(dsprobe::copyPlatformCampaignClientStateWire(wireCopy, wireSize) &&
            wireSize == sizeof(campaignWire) && !memcmp(wireCopy, campaignWire, wireSize),
            "Copy the new campaign body out of platform-owned storage");
        check(dsprobe::platformFrozenCampaignVariant(&options, &slot) && slot == -1, "Mission advance releases the startup checkpoint variant");
        wireCopy[0] = 0;
        check(dsprobe::copyPlatformCampaignClientStateWire(wireCopy, wireSize) && wireCopy[0] == campaignWire[0],
            "Mutation of the caller's campaign bytes leaves the frozen body unchanged");
        ++advance.base.revision;
        ++nextScene.match[0];
        check(publishAdvance() && ack.base.error == ERROR_REVISION_MISMATCH,
            "Prior observation cannot authorize a second new MatchId");

        check(vault.release(&streamImpl) && vault.activeCount() == 0, "Releasing the stream drops the owned body");
        check(DisconnectNamedPipe(server), "Disconnect after the revision change");
    });
}

using namespace dsprobe::tms;
struct TmsExchange {
    unsigned calls{};
    bool failFinal{};
    bool valid{true};
    bool aborted{};
    uint32_t expectedBytes{};
};
TmsExchange exchange;

bool exchangeSave(const wchar_t*, const std::vector<uint8_t>& bytes,
    DtmsResponseHeader* response, std::vector<uint8_t>* body) noexcept {
    ++exchange.calls;
    DtmsRequestHeader request{};
    if (bytes.size() < sizeof(request)) return false;
    memcpy(&request, bytes.data(), sizeof(request));
    const auto tokenAt = sizeof(request) + request.pathBytes + request.queryBytes;
    if (bytes.size() != tokenAt + request.tokenBytes + request.payloadBytes) return false;
    const std::string_view token{reinterpret_cast<const char*>(bytes.data()) + tokenAt, request.tokenBytes};
    exchange.valid &= request.magic == kDtmsRequestMagic && request.reserved == 0;
    if (request.op == kDtmsOpAbortTx) {
        exchange.aborted = true;
        exchange.valid &= exchange.failFinal && token == "token-1" && !request.payloadBytes;
        return true;
    }
    const bool first = exchange.calls == 1;
    const bool final = exchange.expectedBytes <= kDtmsMaxChunkBytes || !first;
    exchange.valid &= request.op == kDtmsOpPutChunk && (request.flags == (final ? 1u : 0u)) &&
        request.chunkOffset == (first ? 0 : kDtmsMaxChunkBytes) &&
        request.payloadBytes == (first ? std::min(exchange.expectedBytes, kDtmsMaxChunkBytes)
            : exchange.expectedBytes - kDtmsMaxChunkBytes) &&
        token == (first ? "" : "token-1") && request.payloadBytes != 0 &&
        bytes[tokenAt + request.tokenBytes] == (first ? 0x18 : 0x69);
    response->httpStatus = final && exchange.failFinal ? 409 : 200;
    response->finalized = final && !exchange.failFinal;
    constexpr char continuation[] = R"({"continuationToken":"token-1"})";
    if (!final) body->assign(continuation, continuation + sizeof(continuation) - 1);
    return true;
}

void testServiceLinkStreamTables() {
    std::vector<uintptr_t> image(0x170000 / sizeof(uintptr_t));
    const auto base = reinterpret_cast<uintptr_t>(image.data());
    auto* refCount = image.data() + 0x164108 / sizeof(uintptr_t);
    auto* rawPtr = image.data() + 0x164140 / sizeof(uintptr_t);
    const uintptr_t refCountRvas[]{0x42E90, 0x09D20, 0x0A060, 0x17DF0};
    const struct { size_t slot; uintptr_t rva; } rawPtrRvas[]{
        {0, 0x397D0}, {1, 0x5A490}, {20, 0x597E0}, {40, 0x38A30}, {46, 0x5E000},
    };
    for (size_t i = 0; i < std::size(refCountRvas); ++i)
        refCount[i] = base + refCountRvas[i];
    for (const auto& entry : rawPtrRvas)
        rawPtr[entry.slot] = base + entry.rva;

    check(dsprobe::verifyServiceLinkStreamTables(base), "ServiceLink stream table fingerprints agree");
    for (size_t i = 0; i < std::size(refCountRvas); ++i) {
        refCount[i] = 0;
        check(!dsprobe::verifyServiceLinkStreamTables(base), "Ref_count slot drift is rejected");
        refCount[i] = base + refCountRvas[i];
    }
    for (const auto& entry : rawPtrRvas) {
        rawPtr[entry.slot] = 0;
        check(!dsprobe::verifyServiceLinkStreamTables(base), "Rawptr stream slot drift is rejected through slot 46");
        rawPtr[entry.slot] = base + entry.rva;
    }
}

struct FakeRawPtrBuffer {
    const void* const* vptr;
    unsigned reads;
};

struct FakeStreamControl {
    const void* const* vptr;
    LONG strong = 1;
    LONG weak = 1;
    void* impl;
    void* original;
    void* replacement;
    bool detached;
    bool liveDuringDestroy;
    bool rebound;
};

static_assert(offsetof(FakeStreamControl, impl) == 0x10);
constexpr size_t kFixtureBodyLength = 0x20000;

void __fastcall mockOriginalDestroy(void* control) noexcept {
    auto& ctrl = *static_cast<FakeStreamControl*>(control);
    auto& vault = dsprobe::globalOwnedBodyVault();
    ctrl.detached = vault.activeCount() == 0;
    ctrl.rebound = vault.retain(control, ctrl.replacement);
    const auto* bytes = static_cast<const unsigned char*>(ctrl.original);
    ctrl.liveDuringDestroy = HeapValidate(GetProcessHeap(), 0, bytes) &&
        bytes[0] == 0x61 && bytes[kFixtureBodyLength - 1] == 0x62;
}

void __fastcall mockUnusedStreamSlot(void*) noexcept {}

void __fastcall mockReadStream(void* impl) noexcept {
    ++static_cast<FakeRawPtrBuffer*>(impl)->reads;
}

void testOwnedStreamRefCount() {
    using namespace dsprobe;
    using HeapBody = std::unique_ptr<void, decltype(&freeProcessHeapBody)>;

    static const void* const fakeRefCountVtable[4]{
        reinterpret_cast<const void*>(&mockOriginalDestroy), reinterpret_cast<const void*>(&mockUnusedStreamSlot),
        reinterpret_cast<const void*>(&mockUnusedStreamSlot), reinterpret_cast<const void*>(&mockUnusedStreamSlot),
    };
    static const auto rawPtrSlots = [] {
        struct { const void* vtable[47]; } slots{};
        std::fill(std::begin(slots.vtable), std::end(slots.vtable), reinterpret_cast<const void*>(&mockUnusedStreamSlot));
        slots.vtable[40] = reinterpret_cast<const void*>(&mockReadStream);
        return slots;
    }();
    const auto& fakeRawPtrVtable = rawPtrSlots.vtable;
    check(bindOwnedRefCountTables(fakeRefCountVtable, fakeRawPtrVtable) &&
        bindOwnedRefCountTables(fakeRefCountVtable, fakeRawPtrVtable), "Bind the same control and stream tables twice");

    auto& vault = globalOwnedBodyVault();
    FakeRawPtrBuffer impl{fakeRawPtrVtable, 0};
    const void* wrongTable[]{reinterpret_cast<const void*>(&mockUnusedStreamSlot)};
    FakeStreamControl ctrl{fakeRefCountVtable, 1, 1, &impl};
    std::vector<unsigned char> input(kFixtureBodyLength, 0x61);
    input.back() = 0x62;
    HeapBody original(cloneBodyToProcessHeap(input.data(), input.size()), freeProcessHeapBody);
    HeapBody replacement(cloneBodyToProcessHeap("new", 3), freeProcessHeapBody);
    check(original && replacement && vault.activeCount() == 0, "Allocate both response bodies with an empty vault");

    ctrl.impl = nullptr;
    check(!retainOwnedRefCountBody(&impl, &ctrl, original.get()) && ctrl.vptr == fakeRefCountVtable,
        "A control block pointing at another impl cannot claim the body");
    ctrl.impl = &impl;
    ctrl.vptr = wrongTable;
    check(!retainOwnedRefCountBody(&impl, &ctrl, original.get()) && ctrl.vptr == wrongTable,
        "An unexpected control vtable cannot claim the body");
    ctrl.vptr = fakeRefCountVtable;
    impl.vptr = wrongTable;
    check(!retainOwnedRefCountBody(&impl, &ctrl, original.get()) && impl.vptr == wrongTable &&
        ctrl.vptr == fakeRefCountVtable && vault.activeCount() == 0 &&
        HeapValidate(GetProcessHeap(), 0, original.get()),
        "An unexpected stream vtable leaves ownership and pointers intact");

    impl.vptr = fakeRawPtrVtable;
    check(retainOwnedRefCountBody(&impl, &ctrl, original.get()), "Register the response body on the control block");
    ctrl.original = original.release();
    ctrl.replacement = replacement.get();
    check(impl.vptr == fakeRawPtrVtable && ctrl.vptr != fakeRefCountVtable &&
        ctrl.vptr[0] != fakeRefCountVtable[0] && ctrl.vptr[1] == fakeRefCountVtable[1] &&
        ctrl.vptr[2] == fakeRefCountVtable[2] && ctrl.vptr[3] == fakeRefCountVtable[3] &&
        vault.activeCount() == 1, "Only Ref_count slot 0 is replaced");
    using Slot = void (__fastcall*)(void*);
    reinterpret_cast<Slot>(impl.vptr[40])(&impl);
    check(impl.reads == 1, "Native rawptr slot 40 remains callable with CFG enabled");

    reinterpret_cast<Slot>(ctrl.vptr[0])(&ctrl);
    if (ctrl.rebound) replacement.release();
    check(ctrl.detached && ctrl.rebound && ctrl.liveDuringDestroy,
        "The old binding is detached and its bytes stay live during native destruction");
    check(!HeapValidate(GetProcessHeap(), 0, ctrl.original), "The original response body is freed after native destruction");
    auto* rebound = vault.take(&ctrl);
    check(rebound == ctrl.replacement && memcmp(rebound, "new", 3) == 0 && vault.activeCount() == 0,
        "The reentrant binding at the same address is retained intact");
    freeProcessHeapBody(rebound);
}

void testSaveChunks() {
    check(getFileErrorStatus(true, 200) == 500 && getFileErrorStatus(true, 404) == 404 &&
        getFileErrorStatus(false, 200) == 503,
        "A DTMS GET with no usable response body converts 200 to 500 and preserves 404 and 503");
    std::vector<uint8_t> save(kDtmsMaxChunkBytes + 31, 0x18);
    save[kDtmsMaxChunkBytes] = 0x69;
    std::vector<uint8_t> reply;
    for (const uint32_t size : {128u, static_cast<uint32_t>(save.size())}) {
        exchange = {.expectedBytes = size};
        const auto status = putSaveChunks(L"", "/h5localds/tms/path", {}, {}, save.data(), size,
            0, reply, nullptr, &exchangeSave);
        check(status == 200 && exchange.valid && exchange.calls == (size == 128 ? 1u : 2u) && !exchange.aborted,
            "Single and multi-chunk saves chain the real continuation token and require final confirmation");
    }
    exchange = {.failFinal = true, .expectedBytes = static_cast<uint32_t>(save.size())};
    const auto status = putSaveChunks(L"", "/h5localds/tms/path", {}, {}, save.data(), exchange.expectedBytes,
        0, reply, nullptr, &exchangeSave);
    check(status == 409 && exchange.calls == 3 && exchange.valid && exchange.aborted,
        "A later chunk failure emits AbortTx with the last active transaction token");

    wchar_t pipeName[160]{};
    check(buildPipeNameForCurrentProcess(pipeName, std::size(pipeName)) && pipeName[0] == L'\\',
        "buildPipeNameForCurrentProcess succeeds with wchar_t element count");
}

void testDtmsPipeDeadline() {
    constexpr char path[] = "/h5localds/tms/path";
    std::vector<uint8_t> request;
    check(encodeDtmsRequestFrame(kDtmsOpGetFile, 0, 0, 0, path, sizeof(path) - 1,
        nullptr, 0, nullptr, 0, nullptr, 0, &request), "Encode DTMS pipe test request");

    for (bool stallBody : {false, true}) {
        const auto name = LR"(\\.\pipe\asarnexus-dtms-test-)" + std::to_wstring(GetCurrentProcessId()) +
            (stallBody ? L"-stall" : L"-success");
        TestHandle server(CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX, PIPE_TYPE_BYTE, 1, 4096, 4096, 0, nullptr));
        TestHandle clientDone(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        check(!!server && !!clientDone, "Create DTMS test pipe and completion signal");
        bool headerSent = false;
        std::jthread peer([&] {
            if (!ConnectNamedPipe(server, nullptr) && GetLastError() != ERROR_PIPE_CONNECTED) return;
            std::array<uint8_t, 512> bytes{};
            const auto size = static_cast<DWORD>(request.size());
            DWORD got{};
            if (ReadFile(server, bytes.data(), size, &got, nullptr) &&
                got == size && memcmp(bytes.data(), request.data(), size) == 0) {
                DtmsResponseHeader header{};
                header.httpStatus = 200;
                header.bodyBytes = 3;
                DWORD written{};
                headerSent = WriteFile(server, &header, sizeof(header), &written, nullptr) && written == sizeof(header);
                if (headerSent && !stallBody)
                    WriteFile(server, "tms", 3, &written, nullptr);
                // Keep the connection open. The stalled client must return before this watchdog.
                WaitForSingleObject(clientDone, 20000);
            }
            DisconnectNamedPipe(server);
        });

        DtmsResponseHeader header{};
        std::vector<uint8_t> body;
        const auto before = GetTickCount64();
        const bool ok = pipeRoundtrip(name.c_str(), request, &header, &body);
        const auto elapsed = GetTickCount64() - before;
        SetEvent(clientDone);
        peer.join();
        check(headerSent, "DTMS peer read the request and sent its response header");
        if (stallBody) {
            check(!ok && body.empty() && getFileErrorStatus(ok, header.httpStatus) == 503 &&
                elapsed >= 14000 && elapsed < 18500, "DTMS cancels a connected stalled read under the exchange deadline");
        } else {
            check(ok && std::string_view(reinterpret_cast<const char*>(body.data()), body.size()) == "tms",
                "DTMS reads a complete header and body on an overlapped pipe");
        }
    }
}
}

int TestDsVfsIat(const fs::path& root, bool standalone) {
    using namespace dsprobe::vfs;
    try {
        VfsConfig config{};
        config.packageRoot = (root / L"runtime").wstring();
        config.mutableRoot = (root / (standalone ? L"iat-standalone" : L"iat-overlay")).wstring();
        if (!standalone) {
            config.overlayRoot = (root / L"overlay").wstring();
            config.x1Root = (root / L"x1").wstring();
        }
        config.loaded = true;
        fs::create_directory(config.mutableRoot);
        auto overlapping = config;
        overlapping.mutableRoot = config.packageRoot;
        check(!installVfs(overlapping), "Reject a Mutable root overlapping the runtime");
        overlapping.mutableRoot = (fs::path(config.mutableRoot) / L".." / L"runtime").wstring();
        check(!installVfs(overlapping), "Reject an alternate spelling of the runtime root");
        check(installVfs(config), "Install the DS VFS on the test process IAT");
        {
            TestHandle file(CreateFileW(L"win32-write.txt", GENERIC_WRITE, 0, nullptr,
                CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
            DWORD bytes{};
            check(file && WriteFile(file, "win32", 5, &bytes, nullptr) && bytes == 5, "Win32 IAT write");
        }
        FILE* crt{};
        check(_wfopen_s(&crt, L"crt-write.txt", L"wb") == 0 && crt, "CRT write open");
        const auto written = fwrite("crt", 1, 3, crt);
        const auto closed = fclose(crt);
        check(written == 3 && closed == 0, "CRT write payload");
        const auto immutable = (root / L"overlay" / L"deploy" / L"ds" / L"scenario.module").wstring();
        TestHandle denied(CreateFileW(immutable.c_str(), GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
        check(!denied && GetLastError() == ERROR_ACCESS_DENIED, "IAT denies direct immutable path writes");
        if (!standalone) {
            constexpr wchar_t route[] = L"deploy\\any\\levels\\campaign\\mission.module";
            const auto source = (fs::path(config.x1Root) / route).wstring();
            TestHandle lock(CreateFileW(source.c_str(), GENERIC_READ, 0, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
            check(static_cast<bool>(lock), "Open X1 fixture exclusively");
            TestHandle blocked(CreateFileW(route, GENERIC_READ, FILE_SHARE_READ, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
            check(!blocked && GetLastError() == ERROR_SHARING_VIOLATION, "Original IAT open error survives reporting");
            check(dsprobe::testX1Error == ERROR_SHARING_VIOLATION && source == dsprobe::testX1Path,
                "X1 IAT failure reports the actual absolute path and Win32 code");
        }
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "%s\n", error.what());
        return 1;
    }
}

void TestDsVfsAndProtocol(const fs::path& scratch, const wchar_t* image) {
    testVfs(scratch);
    const auto root = scratch / L"ds";
    for (const bool standalone : {false, true}) {
        const auto mode = standalone ? L"standalone" : L"overlay";
        auto command = std::wstring(L"\"") + image + L"\" --test-vfs-iat \"" + root.wstring() + L"\" " + mode;
        const auto workingDirectory = root / L"runtime";
        PROCESS_INFORMATION info{};
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        check(CreateProcessW(image, command.data(), nullptr, nullptr, FALSE, 0, nullptr,
            workingDirectory.c_str(), &startup, &info) != 0, "Start isolated VFS test process");
        TestHandle process(info.hProcess), thread(info.hThread);
        if (WaitForSingleObject(process, 10000) != WAIT_OBJECT_0) {
            TerminateProcess(process, 1);
            WaitForSingleObject(process, 1000);
            check(false, "VFS test process timed out");
        }
        DWORD exitCode{};
        check(GetExitCodeProcess(process, &exitCode) && exitCode == 0, "VFS test process passed");
        const auto mutableRoot = root / (standalone ? L"iat-standalone" : L"iat-overlay");
        for (const auto& [name, expected] : {std::pair{L"win32-write.txt", "win32"}, {L"crt-write.txt", "crt"}}) {
            std::ifstream written(mutableRoot / name, std::ios::binary);
            const std::string contents{std::istreambuf_iterator<char>(written), {}};
            check(contents == expected && !fs::exists(workingDirectory / name),
                "File API payload exists in Mutable and is absent from runtime");
        }
    }
    testTranslationTicket();
}

void testCampaignVariantAndSoloSelection() {
    using namespace dsprobe;
    auto pushVarUInt = [](std::vector<unsigned char>& out, uint64_t v) {
        while (v >= 0x80u) {
            out.push_back(static_cast<unsigned char>((v & 0x7Fu) | 0x80u));
            v >>= 7;
        }
        out.push_back(static_cast<unsigned char>(v));
    };
    auto wrapStruct = [&](const std::vector<unsigned char>& body) {
        std::vector<unsigned char> framed;
        pushVarUInt(framed, body.size());
        framed.insert(framed.end(), body.begin(), body.end());
        return framed;
    };
    auto zigZag32 = [](int32_t v) -> uint32_t {
        return (static_cast<uint32_t>(v) << 1) ^ static_cast<uint32_t>(v >> 31);
    };
    auto buildOption = [&](uint32_t key, bool isBool, int32_t value) {
        std::vector<unsigned char> keyBody;
        keyBody.push_back(0x10); // field 0, Int32 (16)
        pushVarUInt(keyBody, zigZag32(static_cast<int32_t>(key)));
        keyBody.push_back(0x00);
        const auto keyFramed = wrapStruct(keyBody);

        std::vector<unsigned char> valBody;
        if (isBool) {
            valBody.push_back(0x8B); // field 4, List (11)
            valBody.push_back(0x42); // packed count=1 (2<<5), Bool (2)
            valBody.push_back(static_cast<unsigned char>(value != 0 ? 1 : 0));
        } else {
            valBody.push_back(0x2B); // field 1, List (11)
            valBody.push_back(0x50); // packed count=1 (2<<5), Int32 (16)
            pushVarUInt(valBody, zigZag32(value));
        }
        valBody.push_back(0x00);
        const auto valFramed = wrapStruct(valBody);

        std::vector<unsigned char> optBody;
        optBody.push_back(0x0A); // field 0, Struct (10)
        optBody.insert(optBody.end(), keyFramed.begin(), keyFramed.end());
        optBody.push_back(0x2A); // field 1, Struct (10)
        optBody.insert(optBody.end(), valFramed.begin(), valFramed.end());
        optBody.push_back(0x00);
        return wrapStruct(optBody);
    };
    auto buildClientState = [&](const std::vector<std::vector<unsigned char>>& options) {
        std::vector<unsigned char> innerBody;
        innerBody.push_back(0x4B); // field 2, List (11)
        innerBody.push_back(0x0A); // unpacked count, Struct (10)
        pushVarUInt(innerBody, options.size());
        for (const auto& o : options) innerBody.insert(innerBody.end(), o.begin(), o.end());
        innerBody.push_back(0x00);
        const auto innerFramed = wrapStruct(innerBody);

        std::vector<unsigned char> gvoBody;
        gvoBody.push_back(0x01); // end layer 0
        gvoBody.push_back(0x0A); // layer 1 field 0, Struct (10)
        gvoBody.insert(gvoBody.end(), innerFramed.begin(), innerFramed.end());
        gvoBody.push_back(0x00);
        const auto gvoFramed = wrapStruct(gvoBody);

        std::vector<unsigned char> clientBody;
        clientBody.push_back(0x01); // end layer 0
        clientBody.push_back(0x4B); // layer 1 field 2, List (maybe<struct>)
        clientBody.push_back(0x4A); // packed count=1, Struct (10)
        clientBody.insert(clientBody.end(), gvoFramed.begin(), gvoFramed.end());
        clientBody.push_back(0x00);
        return wrapStruct(clientBody);
    };

    // Full 17-option payload (Legendary + all 16 skulls including Blue=0xE8C3F103).
    constexpr std::array<uint32_t, 16> engineSkulls{
        0xAA52E902u, 0xF439A3B8u, 0x1E5BFE8Fu, 0x8BDFFD7Au,
        0x7AD915FEu, 0xBD8B8E6Au, 0xCDB3CD41u, 0x4D6D65B2u,
        0x69BC7C5Cu, 0x1CC95B94u, 0xFE2AC615u, 0xA0CE877Fu,
        0xE21D92AEu, 0xEB5026FDu, 0x1E44B725u, 0xE8C3F103u,
    };
    std::vector<std::vector<unsigned char>> all17;
    all17.push_back(buildOption(0x59461567u, false, 3));
    for (uint32_t key : engineSkulls) all17.push_back(buildOption(key, true, 1));
    const auto all17Wire = buildClientState(all17);
    DecodedCampaignVariant decoded{};
    check(tryDecodeCampaignVariantFromClientState(all17Wire.data(), all17Wire.size(), &decoded) &&
        decoded.valid && decoded.hasOptions && decoded.difficulty == 3 &&
        decoded.skullMask == kAllKnownSkullsMask && decoded.optionCount == 17,
        "Decode all 17 Halo 5 campaign options including Blue (0xE8C3F103, bit 0x8000)");
    check(std::string_view(knownSkullOptionName(0)) == "Iron" &&
        std::string_view(knownSkullOptionName(9)) == "Blind" &&
        std::string_view(knownSkullOptionName(15)) == "Blue" &&
        knownSkullOptionName(16) == nullptr,
        "Known skull table matches canonical Halo 5 GameSkull enum order 0..15");

    // Partial selection verifies exact engine bit positions (Iron=bit0, Blind=bit9, Blue=bit15).
    std::vector<std::vector<unsigned char>> subset;
    subset.push_back(buildOption(0x59461567u, false, 2));
    subset.push_back(buildOption(0xAA52E902u, true, 1)); // Iron (0x0001)
    subset.push_back(buildOption(0x1CC95B94u, true, 1)); // Blind (0x0200)
    subset.push_back(buildOption(0xE8C3F103u, true, 1)); // Blue (0x8000)
    subset.push_back(buildOption(0xF439A3B8u, true, 0)); // BlackEye off
    const auto subsetWire = buildClientState(subset);
    check(tryDecodeCampaignVariantFromClientState(subsetWire.data(), subsetWire.size(), &decoded) &&
        decoded.valid && decoded.difficulty == 2 && decoded.skullMask == 0x8201u && decoded.optionCount == 5,
        "Decoded skullMask bits match Halo 5 engine GameSkull bit positions 1:1");

    // Reject 18 options (over cap) and unknown key.
    auto overCap = all17;
    overCap.push_back(buildOption(0x12345678u, true, 1));
    const auto overCapWire = buildClientState(overCap);
    check(!tryDecodeCampaignVariantFromClientState(overCapWire.data(), overCapWire.size(), &decoded),
        "Reject 18-option payload above 1 difficulty + 16 skulls");

    // Co-op resume slot guard (slots 5..9 or CoreSaveLocalOverride preserve save-header options).
    check(!isCoopResumeCampaignState(0xFF, true, false) &&
        !isCoopResumeCampaignState(5, true, false) &&
        !isCoopResumeCampaignState(4, false, false) &&
        isCoopResumeCampaignState(5, false, false) &&
        isCoopResumeCampaignState(9, false, false) &&
        isCoopResumeCampaignState(0xFF, true, true),
        "Co-op save resume detection protects slots 5..9 and CoreSaveLocalOverride");

    // Solo hero-flag RAII bypass guard (mgr+0x55) activates ONLY for 1-player co-op.
    uint8_t heroFlag = 0;
    {
        SoloHeroBypassGuard soloGuard(1, &heroFlag);
        check(soloGuard.applied && heroFlag == 1, "1-player co-op temporarily sets mgr+0x55 = 1");
    }
    check(heroFlag == 0, "1-player co-op restores mgr+0x55 after ReceiveRequest returns");
    {
        SoloHeroBypassGuard duoGuard(2, &heroFlag);
        check(!duoGuard.applied && heroFlag == 0, "2-4 player co-op preserves native RemainingPlayerMustSelectMainCharacter");
    }
}

void TestDsPlatformAndTms() {
    testPlatform();
    testStateEventsAndWonLatch();
    testPlatformConnection();
    testServiceLinkStreamTables();
    testOwnedStreamRefCount();
    testSaveChunks();
    testDtmsPipeDeadline();
    testCampaignVariantAndSoloSelection();
}
