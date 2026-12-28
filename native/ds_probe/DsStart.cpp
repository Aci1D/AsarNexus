// Start module: everything the proven research combination did to make a LAN
// LocalDS host one campaign mission, and nothing else. Ported from
// _cleanup/l3-experimental-20261111/Halo5-re-coop/tools/localds-scenario/LocalDS.ScenarioMultiBase.cpp and
// .../localds-matchingress/LocalDS.MatchIngress.cpp (mode 0, session mode 1); their
// ~20 diagnostic breakpoints, IAT observers and schema capture are left out.
//
// 1. Scenario launch: the first entry of the launch update 0xDEE760 (main
//    thread) sets campaign mode 0xE8C4B0 and queues the scenario 0xE8B9F0,
//    then runs the original. One-shot INT3, byte restored on first hit.
// 2. Local session input: for every new GSG the MatchId slot (+0x1468) gets a
//    fresh heap MatchId and MatchSettings session mode (+0x78+0x1438) is 1,
//    the local branch. Same values and cadence as the research Rearm thread.
// 3. Campaign input: the campaign settings consumer 0x2825620 receives the
//    native CampaignClientState for the mission whose map id matches, built by
//    the engine's own constructors and Bonded helpers. Unlike the research
//    adapter, attempts made before the mission registry is ready do not count
//    toward the construction limit.
#include "DsProbe.h"
#include "DsSelectionObserver.h"
#include <cstring>

namespace dsprobe {
namespace {

constexpr uintptr_t kLaunchUpdateRva = 0xDEE760;
constexpr unsigned char kLaunchUpdateBytes[] = {0x40, 0x53, 0x48, 0x83, 0xec, 0x30, 0x48, 0xc7};
constexpr uintptr_t kSetCampaignModeRva = 0xE8C4B0, kQueueScenarioRva = 0xE8B9F0;
constexpr unsigned char kSetCampaignModeBytes[] = {0x48, 0x83, 0xec, 0x28, 0x48, 0x8d, 0x0d};
constexpr unsigned char kQueueScenarioBytes[] = {0x48, 0x81, 0xec, 0x48, 0x01, 0x00, 0x00};

constexpr uintptr_t kCampaignSettingsRva = 0x2825620, kCampaignSettingsResumeRva = 0x282562B;
constexpr unsigned char kCampaignSettingsBytes[11] = {0x40, 0x53, 0x56, 0x57, 0x48, 0x81, 0xec, 0x80, 0x01, 0x00, 0x00};
constexpr uintptr_t kApplyCampaignRva = 0x2824300, kApplyCampaignResumeRva = 0x282430C;
constexpr unsigned char kApplyCampaignBytes[12] = {0x40, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57};
constexpr size_t kSettingsMode = 5176, kSettingsCampaign = 5200;   // MatchSettings +0x1438, +0x1450

// Native campaign state construction, as used by the research campaign input.
constexpr uintptr_t kMissionMapIdRva = 0xF06BD0, kStateCtorRva = 0x21F0E20, kStateDtorRva = 0x21F1580;
constexpr uintptr_t kCreateBondedIatRva = 0x36F0608;   // NetProtocolCpp BondHelpers<CampaignClientState>::CreateBonded
constexpr uintptr_t kBondedCopyRva = 0x2155F50, kBondedCopyDtorRva = 0x217B540, kBondedDtorRva = 0x23C3D30;
constexpr uintptr_t kAllocRva = 0xC1B4C0, kFreeRva = 0xC1BF50, kHolderCtorRva = 0x2841960, kHolderDtorRva = 0x217C4B0;
constexpr uintptr_t kOptsCleanupSiteRva = 0x21F15FB, kOptsDtorRva = 0x217B5D0, kOptsSizedFreeRva = 0x2B32614;
constexpr unsigned char kOptsCleanupSiteBytes[] = {
    0x48, 0x8b, 0x7b, 0x40, 0x48, 0x85, 0xff, 0x74, 0x1b, 0x48, 0x8b, 0xcf,
    0xe8, 0xc4, 0x9f, 0xf8, 0xff, 0x90, 0xba, 0x60, 0x00, 0x00, 0x00, 0x48,
    0x8b, 0xcf, 0xe8, 0xfa, 0x0f, 0x94, 0x00, 0x90, 0x48, 0x89, 0x73, 0x40};
// Synchronous variant load hook inside applyCampaign -> 0x28237E0 -> 0x12DBE20 before 0x214F520.
// Replaces the racy post-applyCampaign 0x139CC60 async loop.
constexpr uintptr_t kLoadVariantRva = 0x12DBE20, kLoadVariantResumeRva = 0x12DBE2F;
constexpr unsigned char kLoadVariantBytes[15] = {
    0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x6c, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18};
constexpr uintptr_t kSetDifficultyRva = 0x130A7D0;
constexpr unsigned char kSetDifficultyBytes[] = {
    0x0f, 0xb6, 0x81, 0x4c, 0xa2, 0x02, 0x00, 0x48, 0x85, 0xc0, 0x74, 0x0a};
constexpr uintptr_t kSetSkullRva = 0x135B5F0;
constexpr unsigned char kSetSkullBytes[] = {
    0x0f, 0xb6, 0x81, 0x4c, 0xa2, 0x02, 0x00, 0x48, 0x83, 0xe8, 0x02, 0x0f};
constexpr size_t kVariantTypeOffset = 216368;       // c_game_variant discriminator (3 == campaign)
constexpr size_t kVariantArcadeFlagOffset = 154780; // bit 0 == Score Attack (campaignarcade.bin)

constexpr size_t kMatchIdSlot = 0x1468, kSessionSettings = 0x78, kSessionMode = 0x1438;
constexpr unsigned char kMatchId[16] = {'A', 'S', 'A', 'R', 'N', 'E', 'X', 'U', 'S', '0', '0', '0', '0', '0', '0', '1'};
constexpr LONG kConstructLimit = 16;

using Unary = uint64_t (*)(void*);
using Binary = uint64_t (*)(void*, void*);
using DeserializeCampaignStateFn = bool (*)(const unsigned char*, size_t, void*);
using CampaignSettingsFn = uint64_t (*)(uint64_t, uint64_t, uint64_t);
using ApplyCampaignFn = uint64_t (*)(uint64_t, uint64_t, uint8_t*);
using LoadVariantFn = uint8_t (*)(const char*, int32_t*, uint8_t*);
using SetDifficultyFn = uint64_t (*)(uint8_t*, int32_t);
using SetSkullFn = uint16_t (*)(uint8_t*, uint8_t, uint8_t);

constexpr const char* kDeserializeCampaignStateExport =
    "?DeserializeBondMessage@?$BondHelpers@UCampaignClientState@LobbyService@NetProtocol@i343@@UCompactBinaryTraits@34@@NetProtocol@i343@@SA_NPEBE_KPEAUCampaignClientState@LobbyService@23@@Z";

char scenarioName[256]{};
uint32_t targetMapId{};
bool omitSessionMode{};
bool omitMatchId{};
bool omitCampaign{};
bool omitQueue{};
volatile LONG launchSeen{}, constructAttempts{}, unresolvedLogs{};
CampaignSettingsFn campaignSettingsOriginal{};
ApplyCampaignFn applyCampaignOriginal{};
LoadVariantFn loadVariantOriginal{};
thread_local bool gInApplyCampaign{};
thread_local bool gApplyCampaignResumingSave{};
thread_local uint8_t gApplyCampaignSlotId{0xFF};

uint64_t launchHook(uint64_t argument) {
    reinterpret_cast<uint64_t (*)()>(exeBase + kSetCampaignModeRva)();
    if(!omitQueue)reinterpret_cast<uint64_t (*)(const char*)>(exeBase + kQueueScenarioRva)(scenarioName);
    log("start scenario queued name=%s tid=%lu", scenarioName, GetCurrentThreadId());
    return reinterpret_cast<uint64_t (*)(uint64_t)>(exeBase + kLaunchUpdateRva)(argument);
}

int resolveMission() noexcept {
    int mission = -1;
    for (int i = 0; i < 64; i++) {
        const auto map = reinterpret_cast<uint32_t (*)(uint32_t)>(exeBase + kMissionMapIdRva)(i);
        if (map == targetMapId) {
            if (mission != -1) return -2;
            mission = i;
        }
    }
    return mission;
}

void writeDefaultVariantDefinition(uint8_t* state) noexcept {
    // 0x12DBE20 constructs native campaign type 2 for this variant name.
    uint64_t defCap{};
    memcpy(&defCap, state + 40, 8);
    char* dst = defCap > 15 ? *reinterpret_cast<char**>(state + 16) : reinterpret_cast<char*>(state + 16);
    if (dst) {
        memcpy(dst, "campaign", 9);
        const uint64_t variantLength = 8;
        memcpy(state + 32, &variantLength, 8);
        state[48] = 1;
    }
}

void normalizeCampaignState(uint8_t* state, const char* tag) noexcept {
    if (!state) return;
    uint64_t defLen{}, zoneLen{}, saveOverrideLen{};
    void* optsPtr{};
    memcpy(&defLen, state + 32, 8);
    memcpy(&optsPtr, state + 64, 8);
    memcpy(&zoneLen, state + 0x68, 8);
    memcpy(&saveOverrideLen, state + 0xa8, 8);
    if (defLen == 0) {
        writeDefaultVariantDefinition(state);
    }
    if (zoneLen == 0) state[0x78] = 0;
    if (saveOverrideLen == 0) state[0xb8] = 0;
    bool clearedDefaultOpts = false;
    if (optsPtr && bytesMatch(kOptsCleanupSiteRva, kOptsCleanupSiteBytes, sizeof(kOptsCleanupSiteBytes))) {
        // Release GameVariantOptions so the engine takes its offline CMS path.
        // loadVariantHook consumes the checkpoint or applies fresh options synchronously.
        reinterpret_cast<void (*)(void*)>(exeBase + kOptsDtorRva)(optsPtr);
        reinterpret_cast<void (*)(void*, size_t)>(exeBase + kOptsSizedFreeRva)(optsPtr, 0x60);
        optsPtr = nullptr;
        memcpy(state + 64, &optsPtr, 8);
        clearedDefaultOpts = true;
    }
    log("%s normalized origDefLen=%llu present=%u zonePresent=%u savePresent=%u clearedOpts=%d optsRemaining=%d",
        tag, static_cast<unsigned long long>(defLen), static_cast<unsigned>(state[48]),
        static_cast<unsigned>(state[0x78]), static_cast<unsigned>(state[0xb8]),
        clearedDefaultOpts ? 1 : 0, optsPtr ? 1 : 0);
}

// Returns true when the holder was published into settings+0x1450.
bool publishCampaign(uint64_t matchSettings, int mission) noexcept {
    alignas(16) uint8_t state[192]{}, bonded[96]{}, copy[96]{};
    bool published = false;
    reinterpret_cast<Unary>(exeBase + kStateCtorRva)(state);
    unsigned char wire[kMaximumPlatformBodyBytes]; size_t wireLen{};
    bool usedPlatformWire = false;
    if (copyPlatformCampaignClientStateWire(wire, wireLen)) {
        usedPlatformWire = true;
        const HMODULE netProto = GetModuleHandleW(L"NetProtocolCpp_release.dll");
        const auto deserialize = netProto
            ? reinterpret_cast<DeserializeCampaignStateFn>(GetProcAddress(netProto, kDeserializeCampaignStateExport))
            : nullptr;
        if (!deserialize || !deserialize(wire, wireLen, state)) {
            log("start campaign wire deserialize failed len=%zu netProto=%p", wireLen, netProto);
            reinterpret_cast<Unary>(exeBase + kStateDtorRva)(state);
            return false;
        }
        normalizeCampaignState(state, "start campaign wire");
    } else {
        memcpy(state, &mission, 4);
        state[4] = 0;
        writeDefaultVariantDefinition(state);
    }
    auto create = *reinterpret_cast<Binary*>(exeBase + kCreateBondedIatRva);
    create(bonded, state);
    reinterpret_cast<Binary>(exeBase + kBondedCopyRva)(copy, bonded);
    // Native 0x20-byte optional holder owns a native 0x60-byte bonded copy.
    const auto holder = reinterpret_cast<uint64_t (*)(size_t)>(exeBase + kAllocRva)(32);
    if (holder) {
        memset(reinterpret_cast<void*>(holder), 0, 32);
        reinterpret_cast<Binary>(exeBase + kHolderCtorRva)(reinterpret_cast<void*>(holder), copy);
        const uint64_t payload = *reinterpret_cast<uint64_t*>(holder + 8);
        if (payload) {
            *reinterpret_cast<uint64_t*>(matchSettings + kSettingsCampaign) = holder;
            published = true;
            if (usedPlatformWire) {
                log("start campaign published native Bond CampaignClientState len=%zu", wireLen);
            }
        } else {
            reinterpret_cast<Unary>(exeBase + kHolderDtorRva)(reinterpret_cast<void*>(holder));
            reinterpret_cast<void (*)(void*)>(exeBase + kFreeRva)(reinterpret_cast<void*>(holder));
        }
    }
    reinterpret_cast<Unary>(exeBase + kBondedCopyDtorRva)(copy);
    reinterpret_cast<Unary>(exeBase + kBondedDtorRva)(bonded);
    reinterpret_cast<Unary>(exeBase + kStateDtorRva)(state);
    return published;
}

uint64_t campaignSettingsHook(uint64_t output, uint64_t root, uint64_t matchSettings) {
    if (matchSettings && !omitCampaign) {
        const uint32_t sessionMode = *reinterpret_cast<uint32_t*>(matchSettings + kSettingsMode);
        const uint64_t campaign = *reinterpret_cast<uint64_t*>(matchSettings + kSettingsCampaign);
        if (sessionMode == 1 && !campaign) {
            const int mission = resolveMission();
            if (mission < 0) {
                // The mission registry fills in during early start-up; not an attempt.
                if (InterlockedIncrement(&unresolvedLogs) <= 32)
                    log("start campaign registry not ready mapId=%u result=%d tid=%lu", targetMapId, mission, GetCurrentThreadId());
            } else if (InterlockedIncrement(&constructAttempts) <= kConstructLimit) {
                const bool published = publishCampaign(matchSettings, mission);
                log("start campaign input mapId=%u mission=%d published=%d settings=%p tid=%lu",
                    targetMapId, mission, published, reinterpret_cast<void*>(matchSettings), GetCurrentThreadId());
            }
        }
    }
    return campaignSettingsOriginal(output, root, matchSettings);
}

uint8_t loadVariantHook(const char* name, int32_t* outType, uint8_t* outVariant) {
    if (!gInApplyCampaign || !outType || !outVariant)
        return loadVariantOriginal(name, outType, outVariant);
    DecodedCampaignVariant variant{};
    int resumeSlot = -1;
    const bool frozen = platformFrozenCampaignVariant(&variant, &resumeSlot);
    if (gApplyCampaignResumingSave && resumeSlot >= 0) {
        if (resumeSlot != gApplyCampaignSlotId) return 0;
        const bool loaded = loadVariantOriginal("asarnexus_resume", outType, outVariant) &&
            *outType == 1 && outVariant[kVariantTypeOffset] == 3;
        log("load campaign variant checkpoint slot=%d loaded=%d", resumeSlot, loaded ? 1 : 0);
        return loaded ? 1 : 0;
    }
    const uint8_t ok = loadVariantOriginal(name, outType, outVariant);
    if (!ok) return ok;
    // ds+0x12DBE20 sets *outType = 1 for campaign CMS ("campaign", "campaignnormal", "campaignarcade")
    // and outVariant[216368] == 3 for c_game_engine_campaign_variant (*outType == 3 is MP).
    if (*outType != 1 || outVariant[kVariantTypeOffset] != 3) return ok;
    if (!frozen || !variant.hasOptions || variant.difficulty > 3) {
        return ok;
    }
    const auto setDifficulty = reinterpret_cast<SetDifficultyFn>(exeBase + kSetDifficultyRva);
    const auto setSkull = reinterpret_cast<SetSkullFn>(exeBase + kSetSkullRva);
    setDifficulty(outVariant, static_cast<int32_t>(variant.difficulty));
    for (uint8_t bit = 0; bit < kKnownSkullCount; ++bit) {
        const uint8_t enabled = (variant.skullMask & (1u << bit)) != 0 ? 1u : 0u;
        setSkull(outVariant, bit, enabled);
    }
    log("load campaign variant applied-sync name=%s difficulty=%u skullMask=0x%04x arcade=%u resuming=%d slot=%u",
        name ? name : "", variant.difficulty, variant.skullMask,
        static_cast<unsigned>(outVariant[kVariantArcadeFlagOffset] & 1u),
        gApplyCampaignResumingSave ? 1 : 0, static_cast<unsigned>(gApplyCampaignSlotId));
    return ok;
}

uint64_t applyCampaignHook(uint64_t output, uint64_t root, uint8_t* state) {
    if (state) {
        normalizeCampaignState(state, "apply campaign state");
    }
    bool resumingSave = false;
    uint8_t slotId = 0xFF;
    if (state) {
        slotId = state[0x48];
        const bool slotMissing = state[0x49] != 0;
        const bool hasLocalOverride = state[0xB8] != 0;
        resumingSave = isCoopResumeCampaignState(slotId, slotMissing, hasLocalOverride);
    }
    struct ApplyScope {
        bool prevIn{}, prevResume{};
        uint8_t prevSlot{};
        ApplyScope(bool resume, uint8_t slot) noexcept
            : prevIn(gInApplyCampaign), prevResume(gApplyCampaignResumingSave), prevSlot(gApplyCampaignSlotId) {
            gInApplyCampaign = true;
            gApplyCampaignResumingSave = resume;
            gApplyCampaignSlotId = slot;
        }
        ~ApplyScope() noexcept {
            gInApplyCampaign = prevIn;
            gApplyCampaignResumingSave = prevResume;
            gApplyCampaignSlotId = prevSlot;
        }
    } scope(resumingSave, slotId);
    return applyCampaignOriginal(output, root, state);
}

LONG CALLBACK onBreakpoint(EXCEPTION_POINTERS* e) {
    if (e->ExceptionRecord->ExceptionCode != EXCEPTION_BREAKPOINT) return EXCEPTION_CONTINUE_SEARCH;
    const auto at = reinterpret_cast<uintptr_t>(e->ExceptionRecord->ExceptionAddress);
    if (at == exeBase + kLaunchUpdateRva) {
        if (InterlockedCompareExchange(&launchSeen, 1, 0) == 0) {
            if (!writeCodeByte(at, kLaunchUpdateBytes[0])) return EXCEPTION_CONTINUE_SEARCH;
            e->ContextRecord->Rip = reinterpret_cast<DWORD64>(&launchHook);
        } else {
            e->ContextRecord->Rip = at;   // the first hit is restoring the byte
        }
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (at == exeBase + kCampaignSettingsRva) {
        e->ContextRecord->Rip = reinterpret_cast<DWORD64>(&campaignSettingsHook);
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (at == exeBase + kApplyCampaignRva) {
        e->ContextRecord->Rip = reinterpret_cast<DWORD64>(&applyCampaignHook);
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (at == exeBase + kLoadVariantRva) {
        e->ContextRecord->Rip = reinterpret_cast<DWORD64>(&loadVariantHook);
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

bool tryApplySessionInput(uintptr_t gsg, uintptr_t& last, void*& allocatedMatchId,
    bool& appliedMatchId, bool& isNewGsg, uint32_t& prevMode, bool& appliedMode) noexcept {
    __try {
        if (*reinterpret_cast<const uintptr_t*>(gsg) != exeBase + kGsgVtableRva) return false;
        auto* slot = reinterpret_cast<volatile LONG64*>(gsg + kMatchIdSlot);
        if (!omitMatchId && *slot == 0) {
            // The engine frees the buffer on session teardown; only populate when null so
            // an engine-assigned MatchId is never overwritten.
            void* matchId = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(kMatchId));
            if (matchId) {
                memcpy(matchId, kMatchId, sizeof(kMatchId));
                if (InterlockedCompareExchange64(slot, static_cast<LONG64>(reinterpret_cast<uintptr_t>(matchId)), 0) == 0) {
                    allocatedMatchId = matchId;
                    isNewGsg = (gsg != last);
                    appliedMatchId = true;
                    last = gsg;
                } else {
                    HeapFree(GetProcessHeap(), 0, matchId);
                }
            }
        } else if (gsg != last) {
            last = gsg;
        }
        auto* mode = reinterpret_cast<uint32_t*>(gsg + kSessionSettings + kSessionMode);
        if (!omitSessionMode && *mode != 1) {
            prevMode = *mode;
            *mode = 1;
            appliedMode = true;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Same writes as the research Rearm thread (mode 0, session mode 1).
DWORD WINAPI sessionInput(void*) {
    uintptr_t last{};
    for (;;) {
        Sleep(100);
        uintptr_t gsg{};
        unsigned char id[16];
        readSession(&gsg, id);
        if (!gsg || gsg == ~uintptr_t{}) continue;
        void* allocatedMatchId{};
        bool appliedMatchId = false;
        bool isNewGsg = false;
        uint32_t prevMode{};
        bool appliedMode = false;
        if (!tryApplySessionInput(gsg, last, allocatedMatchId, appliedMatchId, isNewGsg, prevMode, appliedMode))
            continue;
        if (appliedMatchId)
            log("start session gsg=%p new=%d matchId=%p", reinterpret_cast<void*>(gsg), isNewGsg ? 1 : 0, allocatedMatchId);
        if (appliedMode)
            log("start session mode %u -> 1 gsg=%p", prevMode, reinterpret_cast<void*>(gsg));
    }
}

void* makeTrampoline(const unsigned char* prologue, size_t length, uintptr_t resumeRva) noexcept {
    auto* code = static_cast<unsigned char*>(VirtualAlloc(nullptr, 32, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!code) return nullptr;
    memcpy(code, prologue, length);
    code[length] = 0xFF; code[length + 1] = 0x25; memset(code + length + 2, 0, 4);
    const uint64_t resume = exeBase + resumeRva;
    memcpy(code + length + 6, &resume, 8);
    DWORD old{};
    if (!VirtualProtect(code, 32, PAGE_EXECUTE_READ, &old)) return nullptr;
    FlushInstructionCache(GetCurrentProcess(), code, 32);
    return code;
}

} // namespace

bool installStart(const char* scenario, uint32_t mapId) noexcept {
    // Explicit O3 candidate only. Defaults stay on the accepted baseline until
    // the final fifteen-scene gate; never infer this from a live game state.
    char omission[32]{};GetEnvironmentVariableA("ASARNEXUS_DS_START_OMIT",omission,sizeof(omission));
    if(omission[0]&&strcmp(omission,"session-mode")&&strcmp(omission,"match-id")&&
        strcmp(omission,"campaign-holder")&&strcmp(omission,"scenario-queue")){log("start refused: unknown omission");return false;}
    omitSessionMode=!strcmp(omission,"session-mode");
    omitMatchId=!strcmp(omission,"match-id");
    omitCampaign=!strcmp(omission,"campaign-holder");omitQueue=!strcmp(omission,"scenario-queue");
    log("start candidate omitSessionMode=%d omitMatchId=%d omitCampaign=%d omitQueue=%d",omitSessionMode,omitMatchId,omitCampaign,omitQueue);
    strncpy_s(scenarioName, scenario, _TRUNCATE);
    targetMapId = mapId;
    struct Guard { uintptr_t rva; const unsigned char* bytes; size_t length; };
    static const unsigned char kMissionMapIdBytes[] = {0x40, 0x57, 0x48, 0x83, 0xec, 0x50};
    static const unsigned char kStateCtorBytes[] = {0x48, 0x83, 0xec, 0x18, 0x48, 0xc7};
    static const unsigned char kHolderCtorBytes[] = {0x48, 0x89, 0x5c, 0x24, 0x10, 0x48};
    static const unsigned char kBondedCopyBytes[] = {0x48, 0x89, 0x5c, 0x24, 0x10, 0x48};
    static const unsigned char kBondedCopyDtorBytes[] = {0x40, 0x53, 0x48, 0x83, 0xec, 0x40};
    static const unsigned char kBondedDtorBytes[] = {0x40, 0x53, 0x48, 0x83, 0xec, 0x40};
    static const unsigned char kStateDtorBytes[] = {0x40, 0x57, 0x48, 0x83, 0xec, 0x30};
    static const unsigned char kFreeBytes[] = {0x48, 0x85, 0xc9, 0x74, 0x17, 0x48};
    static const unsigned char kAllocBytes[] = {0x40, 0x53, 0x48, 0x83, 0xec, 0x20};
    static const unsigned char kHolderDtorBytes[] = {0x40, 0x57, 0x48, 0x83, 0xec, 0x30};
    const Guard guards[] = {
        {kLaunchUpdateRva, kLaunchUpdateBytes, sizeof(kLaunchUpdateBytes)},
        {kSetCampaignModeRva, kSetCampaignModeBytes, sizeof(kSetCampaignModeBytes)},
        {kQueueScenarioRva, kQueueScenarioBytes, sizeof(kQueueScenarioBytes)},
        {kCampaignSettingsRva, kCampaignSettingsBytes, sizeof(kCampaignSettingsBytes)},
        {kApplyCampaignRva, kApplyCampaignBytes, sizeof(kApplyCampaignBytes)},
        {kMissionMapIdRva, kMissionMapIdBytes, sizeof(kMissionMapIdBytes)},
        {kStateCtorRva, kStateCtorBytes, sizeof(kStateCtorBytes)},
        {kHolderCtorRva, kHolderCtorBytes, sizeof(kHolderCtorBytes)},
        {kBondedCopyRva, kBondedCopyBytes, sizeof(kBondedCopyBytes)},
        {kBondedCopyDtorRva, kBondedCopyDtorBytes, sizeof(kBondedCopyDtorBytes)},
        {kBondedDtorRva, kBondedDtorBytes, sizeof(kBondedDtorBytes)},
        {kStateDtorRva, kStateDtorBytes, sizeof(kStateDtorBytes)},
        {kFreeRva, kFreeBytes, sizeof(kFreeBytes)},
        {kAllocRva, kAllocBytes, sizeof(kAllocBytes)},
        {kHolderDtorRva, kHolderDtorBytes, sizeof(kHolderDtorBytes)},
        {kLoadVariantRva, kLoadVariantBytes, sizeof(kLoadVariantBytes)},
        {kSetDifficultyRva, kSetDifficultyBytes, sizeof(kSetDifficultyBytes)},
        {kSetSkullRva, kSetSkullBytes, sizeof(kSetSkullBytes)},
    };
    for (const auto& guard : guards)
        if (!bytesMatch(guard.rva, guard.bytes, guard.length)) { log("start refused: entry mismatch at 0x%llx", guard.rva); return false; }

    campaignSettingsOriginal = reinterpret_cast<CampaignSettingsFn>(
        makeTrampoline(kCampaignSettingsBytes, sizeof(kCampaignSettingsBytes), kCampaignSettingsResumeRva));
    applyCampaignOriginal = reinterpret_cast<ApplyCampaignFn>(
        makeTrampoline(kApplyCampaignBytes, sizeof(kApplyCampaignBytes), kApplyCampaignResumeRva));
    loadVariantOriginal = reinterpret_cast<LoadVariantFn>(
        makeTrampoline(kLoadVariantBytes, sizeof(kLoadVariantBytes), kLoadVariantResumeRva));
    if (!campaignSettingsOriginal || !applyCampaignOriginal || !loadVariantOriginal) return false;

    if (!AddVectoredExceptionHandler(1, onBreakpoint)) return false;
    if (!writeCodeByte(exeBase + kCampaignSettingsRva, 0xCC) ||
        !writeCodeByte(exeBase + kApplyCampaignRva, 0xCC) ||
        !writeCodeByte(exeBase + kLoadVariantRva, 0xCC) ||
        !writeCodeByte(exeBase + kLaunchUpdateRva, 0xCC)) {
        log("start refused: breakpoint write failed");
        return false;
    }
    const HANDLE thread = CreateThread(nullptr, 0, sessionInput, nullptr, 0, nullptr);
    if (!thread) { log("start refused: session thread"); return false; }
    CloseHandle(thread);
    log("start armed scenario=%s mapId=%u", scenarioName, targetMapId);
    return true;
}

} // namespace dsprobe
