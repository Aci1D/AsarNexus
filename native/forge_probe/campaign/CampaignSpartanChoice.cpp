#include "CampaignSpartanChoice.h"
#include "ForgeImageProfile.h"
#include "NativePatchSet.h"
#include <array>
#include <vector>
#include <cstring>
#include <cstdio>
#include <intrin.h>
#include <atomic>
#include "CampaignBootstrap.h"

namespace {
using namespace asar;
constexpr uint32_t Alloc = 0x1324ab8, Spawn = 0x1123ed8, PoolRva = 0x5f20768;
constexpr uint64_t SpawnOriginal = 0x068b000001cf840full, SpawnNop = 0x068b0000441f0f66ull;
constexpr uint32_t Character = 0xcdb3, Globals = 0x3c79d2, Generic = 0x398d;
constexpr std::array<uint32_t, 2> Rosters{0x3928e, 0x41dfaa}, Heroes{0x355cd0, 0xb7c4d415};
constexpr std::array<size_t, 2> HeroOffsets{0x8b8 + 72, 0xc10 + 72};
SRWLOCK gate = SRWLOCK_INIT;
unsigned char* base{};
SpartanChoiceOptions requested{}, latched{};
SpartanChoiceState state{};
uint32_t fault{}, roster{}, slot{255};
uint64_t revision{}, boundaryRevision{}, nextScan{}, scans{}, writes{};
bool configured{}, observing{}, boundary{}, applied{}, spawner{}, lifecycleKnown{}, restoreAtBoundary{};
uintptr_t scenarioRoot{}; uint32_t scenarioHandle{};
struct Key { uintptr_t row{}, root{}; uint32_t handle{}, gid{}; };
Key savedKey{}, heroKey{};
std::array<unsigned char, 32> saved{}, written{};
bool hasReference{};
bool nativeWindow{}, nativeHooks{};
uintptr_t selectionManager{};
uint64_t publications{}, reloads{};
uint64_t allocationEntries{}, soloEntries{};
uint32_t playerLimit{}, playerGuard{}, managerPhase{UINT32_MAX};
uint32_t playerIndex{UINT32_MAX}; uint64_t playerFlags{}; bool playerIdentified{};
std::atomic<uint64_t> heroVoices{};
std::atomic<bool> inGameSelection{};
std::atomic<bool> selectionUiMount{};
void journal() noexcept {
    static std::array<uint64_t, 18> previous{};
    const std::array<uint64_t, 18> current{revision, static_cast<uint32_t>(state), fault, roster, slot, observing,
        reloads, allocationEntries, soloEntries, publications, playerLimit, playerGuard, managerPhase, scans, writes,
        playerIndex, playerFlags, playerIdentified};
    if (current == previous) return;
    previous = current;
    char text[1024]{};
    const auto n = sprintf_s(text, "{\"event\":\"campaign.spartan-choice\",\"enabled\":%u,\"osiris\":%u,\"blueTeam\":%u,\"state\":%u,\"fault\":%u,\"roster\":%u,\"slot\":%u,\"scans\":%llu,\"writes\":%llu,\"inGameSelection\":%s,\"coopSelectionUi\":%s,\"nativeWindow\":%s,\"selectionLifetimes\":%llu,\"allocationEntries\":%llu,\"soloEntries\":%llu,\"publications\":%llu,\"playerLimit\":%u,\"playerGuard\":%u,\"managerPhase\":%u,\"playerIndex\":%u,\"playerFlags\":%llu,\"playerIdentified\":%s}",
        requested.enabled, requested.osiris, requested.blueTeam, static_cast<uint32_t>(state), fault, roster, slot, scans, writes, requested.reserved == 1 ? "true" : "false",
        requested.reserved == 2 ? "true" : "false", nativeWindow?"true":"false",reloads,allocationEntries,soloEntries,publications,playerLimit,playerGuard,managerPhase,
        playerIndex,playerFlags,playerIdentified?"true":"false");
    if (n > 0) CampaignRecordTransition(text, static_cast<uint32_t>(n));
}

bool bytes(uintptr_t at, void* out, size_t size) noexcept {
    SIZE_T n{};
    return at >= 65536 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(at), out, size, &n) && n == size;
}
template<class T> bool read(uintptr_t at, T& out) noexcept { return bytes(at, &out, sizeof(out)); }
template<class T> T field(const unsigned char* at) noexcept { T v{}; memcpy(&v, at, sizeof(v)); return v; }
uintptr_t address(uint32_t rva) noexcept { return reinterpret_cast<uintptr_t>(base) + rva; }
bool same(const Key& k) noexcept {
    uintptr_t pool{}, storage{}, root{}; uint32_t count{}, handle{}, gid{}, rootHandle{}, rootId{};
    return k.root && read(address(PoolRva), pool) && pool && read(pool + 0x58, storage) && read(pool + 0x4c, count) &&
        (k.handle >> 15) < count && k.row == storage + (k.handle >> 15) * 88ull &&
        read(k.row, handle) && handle == k.handle && read(k.row + 40, root) && root == k.root &&
        read(k.row + 76, gid) && gid == k.gid && read(root + 8, rootId) && rootId == k.gid &&
        read(root + 12, rootHandle) && rootHandle == k.handle;
}
bool writeReference(const Key& k, const std::array<unsigned char, 32>& before, const std::array<unsigned char, 32>& after) noexcept {
    std::array<unsigned char, 32> now{};
    if (!same(k) || !bytes(k.root + 0x34, now.data(), now.size()) || now != before) return false;
    __try { memcpy(reinterpret_cast<void*>(k.root + 0x34), after.data(), after.size()); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    ++writes;
    return same(k) && bytes(k.root + 0x34, now.data(), now.size()) && now == after;
}
void refuse(DWORD error) noexcept { fault = error; state = SpartanChoiceState::Refused; }
bool signatures() noexcept {
    IMAGE_DOS_HEADER dos{}; IMAGE_NT_HEADERS64 nt{};
    if (!read(address(0), dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew <= 0 || dos.e_lfanew > 4096 ||
        !read(address(static_cast<uint32_t>(dos.e_lfanew)), nt) ||
        nt.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || !MatchesForgePeNtHeaders(&nt)) return false;
    std::array<unsigned char, 24> prologue{};
    constexpr std::array<unsigned char, 24> expected{0x4c,0x8b,0xdc,0x49,0x89,0x5b,0x08,0x49,0x89,0x6b,0x10,0x49,0x89,0x73,0x20,0x57,0x41,0x56,0x41,0x57,0x48,0x83,0xec,0x50};
    uint16_t choice{}, tail{}; uint64_t spawn{}; std::array<unsigned char, 3> test{};
    return bytes(address(0x1324aa0), prologue.data(), prologue.size()) && prologue == expected &&
        read(address(Alloc), choice) && choice == 0xdb32 && read(address(Alloc + 2), tail) && tail == 0x8d49 &&
        bytes(address(Spawn - 3), test.data(), test.size()) && test == std::array<unsigned char,3>{0x45,0x85,0xe4} &&
        read(address(Spawn), spawn) && spawn == (spawner ? SpawnNop : SpawnOriginal);
}
bool restore() noexcept {
    if (!applied) return true;
    if (!signatures()) { refuse(ERROR_REVISION_MISMATCH); return false; }
    if (hasReference && same(savedKey)) {
        std::array<unsigned char,32> now{};
        if (!bytes(savedKey.root + 0x34, now.data(), now.size()) || now != written) { refuse(ERROR_INVALID_DATA); return false; }
    }
    slot = 255;
    if (spawner) {
        if (const auto e = NativePatchSet::ExchangeInstruction(base + Spawn, 8, SpawnNop, SpawnOriginal)) { refuse(e); return false; }
        spawner = false;
    }
    if (hasReference && same(savedKey) && !writeReference(savedKey, written, saved)) { refuse(ERROR_WRITE_FAULT); return false; }
    hasReference = false; savedKey = {}; heroKey = {}; applied = false;
    state = SpartanUsesInGameSelection(requested) ? SpartanChoiceState::EnabledWaiting : requested.enabled ? SpartanChoiceState::NativeDefault : SpartanChoiceState::Disabled;
    return true;
}
// Only the game's own player table is used. IDA: 133DB80 -> 655AE0,
// TLS+1560; player +24 is the object handle consumed by playerselectionmanager.
// 133FC60 creates 32 entries of 5948 bytes. +4C is an array index bound,
// not the number of campaign/local players. The manager addresses indices 0..3.
bool eligiblePlayer(uintptr_t tls, bool* published = nullptr, bool allowPublished = false) noexcept {
    uint32_t mode{}, simulation{}, count{}; uintptr_t game{}, pool{}, storage{}, stride{};
    playerGuard=1; playerLimit=0; playerIndex=UINT32_MAX; playerFlags=0; playerIdentified=false;
    if (!read(tls + 0x15a0, game) || !game || !read(game + 8, mode) || mode != 1 ||
        !read(game + 12, simulation) || simulation > 1) return false;
    playerGuard=2;
    if (!read(tls + 0x1560, pool) || !pool || !read(pool + 0x4c, count)) return false;
    playerLimit=count; playerGuard=3;
    if (count > 32 || !read(pool + 0x58, storage) || !storage ||
        !read(pool + 0x20, stride) || stride != 0x5948) return false;
    unsigned players{};
    for (uint32_t i = 0; i < count; ++i) {
        uint16_t live{}; uint32_t object{}; uint64_t flags{}, xuid{};
        if (!read(storage + i * stride, live)) return false;
        if (!live) continue;
        if (!read(storage+i*stride+8,flags)) return false;
        if (flags&2) continue; // Native 13347A0 skips players leaving the game.
        playerGuard=4;
        if (++players > 1) return false;
        playerIndex=i; playerFlags=flags; playerGuard=5;
        // 1324AA0 matches a nonzero XUID before allocation. Bit 0 is set
        // later by 1340C10, so requiring it here prevents the first spawn.
        if (i>=4) return false;
        playerGuard=8;
        if (!read(storage+i*stride+16,xuid) || !xuid) return false;
        playerIdentified=true;
        if (!read(storage + i * stride + 0x24, object)) return false;
        if (object != UINT32_MAX) { if (published) *published = true; if (!allowPublished) { playerGuard=6; return false; } }
    }
    playerGuard=players==1?0:7;
    return players == 1;
}
uintptr_t currentTls() noexcept {
    uint32_t index{}; uintptr_t tls{};
    return read(address(0x5f1d56c), index) && index < 1088 &&
        read(__readgsqword(0x58) + index * 8ull, tls) ? tls : 0;
}
bool beforeSpawn(bool* published = nullptr, bool allowPublished = false) noexcept {
    return eligiblePlayer(currentTls(), published, allowPublished);
}
bool localCampaignContext() noexcept {
    uintptr_t game{};uint32_t mode{},simulation{};
    return read(currentTls()+0x15a0,game) && game && read(game+8,mode) && mode==1 &&
        read(game+12,simulation) && simulation<=1;
}
bool coopCampaignContext() noexcept {
    uintptr_t game{};uint32_t mode{},simulation{};
    return read(currentTls()+0x15a0,game) && game && read(game+8,mode) && mode==1 &&
        read(game+12,simulation) && simulation==2;
}
struct Tags { Key character{}, globals{}, generic{}; std::array<Key,2> rosters{}, heroes{}; };
// 1127940 resolves scenario+128, the handle of its mtrd reference. Resident
// tags from a previous mission do not identify the current fireteam.
bool scenarioTeam(const Tags& tags, size_t& team) noexcept {
    uintptr_t root{}; std::array<unsigned char,32> ref{};
    if (!read(address(0x5a62538), root) || !root || !bytes(root+100, ref.data(), ref.size()) ||
        field<uint32_t>(ref.data()+24)!=0x6d747264) return false;
    for (size_t t=0;t<2;++t) {
        const auto& k=tags.rosters[t];
        if (field<uint32_t>(ref.data()+12)==k.gid && field<uint32_t>(ref.data()+28)==k.handle && same(k)) { team=t; return true; }
    }
    return false;
}
bool findTags(Tags& tags) {
    uintptr_t pool{}, storage{}; uint32_t count{}; uint64_t stride{};
    if (!read(address(PoolRva), pool) || !pool || !read(pool + 0x20, stride) || stride != 88 ||
        !read(pool + 0x4c, count) || !count || count > 0x15400 || !read(pool + 0x58, storage) || !storage) return false;
    std::vector<unsigned char> rows(count * 88ull);
    if (!bytes(storage, rows.data(), rows.size())) return false;
    ++scans;
    for (uint32_t i=0; i<count; ++i) {
        const auto* row = rows.data() + i * 88ull;
        const auto gid = field<uint32_t>(row + 76);
        Key* target{}; uint32_t group{};
        if (gid == Character) { target = &tags.character; group = 0x63686172; }
        else if (gid == Globals) { target = &tags.globals; group = 0x676c7061; }
        else if (gid == Generic) { target = &tags.generic; group = 0x62697064; }
        for (size_t t=0; t<2; ++t) {
            if (gid == Rosters[t]) { target = &tags.rosters[t]; group = 0x6d747264; }
            if (gid == Heroes[t]) { target = &tags.heroes[t]; group = 0x62697064; }
        }
        if (!target) continue;
        Key k{storage + i * 88ull, field<uintptr_t>(row + 40), field<uint32_t>(row), gid};
        if (!k.root || (k.handle >> 15) != i || !same(k)) continue;
        uintptr_t type = field<uintptr_t>(row + 32); uint32_t name{};
        if (target->root || !read(type + 12, name) || name != group) { refuse(ERROR_INVALID_DATA); return false; }
        *target = k;
    }
    return true;
}
bool referenceValid(const std::array<unsigned char,32>& ref, const Key& k) noexcept {
    const auto vtable = field<uintptr_t>(ref.data());
    return same(k) && vtable >= address(0) && vtable < address(kForgeImageSize) &&
        field<uint32_t>(ref.data()+12) == k.gid && field<uint32_t>(ref.data()+24) == 0x62697064 &&
        field<uint32_t>(ref.data()+28) == k.handle;
}
void apply(const Tags& tags, size_t team, uint32_t desired) noexcept {
    if (!signatures()) { refuse(ERROR_REVISION_MISMATCH); return; }
    std::array<unsigned char,32> hero{}, original{};
    if (desired > 0) {
        if (!tags.globals.root || !tags.character.root || !tags.generic.root || !tags.heroes[team].root) return;
        if (!bytes(tags.globals.root + HeroOffsets[team], hero.data(), hero.size()) ||
            !bytes(tags.character.root + 0x34, original.data(), original.size()) ||
            !referenceValid(hero, tags.heroes[team]) || !referenceValid(original, tags.generic) ||
            field<uintptr_t>(hero.data()) != field<uintptr_t>(original.data())) { refuse(ERROR_INVALID_DATA); return; }
    }
    // Mark ownership before the first write so rollback also covers partial failure.
    applied = true;
    if (desired > 0) {
        savedKey = tags.character; heroKey = tags.heroes[team]; saved = original; written = hero; hasReference = true;
        if (!writeReference(savedKey, saved, written)) {
            if (writeReference(savedKey, written, saved)) { hasReference = false; applied = false; }
            refuse(ERROR_WRITE_FAULT); return;
        }
        if (const auto e = NativePatchSet::ExchangeInstruction(base + Spawn, 8, SpawnOriginal, SpawnNop)) {
            if (writeReference(savedKey, written, saved)) { hasReference = false; applied = false; }
            refuse(e); return;
        }
        spawner = true;
    }
    // Selection is submitted through the manager before allocation. Keep its
    // original scan instructions; confirmed native choices are already reserved.
    slot = desired; ++writes; state = SpartanChoiceState::Applied;
}
void service(bool safe, uintptr_t root, uint32_t handle, bool published = false) {
    // Player death also clears the object handle. Only a new scenario lifetime
    // opens a choice window; respawn/revert must not consume queued settings.
    if (!lifecycleKnown) { lifecycleKnown = true; scenarioRoot = root; scenarioHandle = handle; return; }
    if (root != scenarioRoot || handle != scenarioHandle) {
        scenarioRoot = root; scenarioHandle = handle; boundary = root != 0;
        restoreAtBoundary = applied;
        latched = requested; boundaryRevision = revision; nextScan = 0; fault = 0;
        state = applied ? SpartanChoiceState::PendingRestore : (SpartanUsesInGameSelection(requested) || requested.enabled) ? SpartanChoiceState::EnabledWaiting : SpartanChoiceState::Disabled;
        // A fully retired scenario is also a safe boundary for removing our
        // previous task's code. This covers returning to menu and default teams.
        if (!root && restoreAtBoundary) {
            if (!restore()) return;
            restoreAtBoundary = false;
            if (!SpartanWantsObservation(requested)) observing = false;
        }
    }
    if (published) {
        if (boundary && (restoreAtBoundary || (!applied && !SpartanUsesInGameSelection(latched) && latched.enabled && (latched.osiris != 255 || latched.blueTeam != 255)))) refuse(ERROR_NOT_READY);
        boundary = false;
    }
    if (!boundary || !safe) return;
    if (restoreAtBoundary) {
        if (!restore()) return;
        restoreAtBoundary = false;
        state = (SpartanUsesInGameSelection(requested) || requested.enabled) ? SpartanChoiceState::EnabledWaiting : SpartanChoiceState::Disabled;
    }
    if (fault || applied || boundaryRevision != revision) return;
    if (SpartanUsesInGameSelection(latched)) return; // Original in-game selection owns the slot.
    if (!latched.enabled || (latched.osiris == 255 && latched.blueTeam == 255)) {
        state = latched.enabled ? SpartanChoiceState::NativeDefault : SpartanChoiceState::Disabled; observing = false; return;
    }
    const auto now = GetTickCount64(); if (now < nextScan) return; nextScan = now + 250;
    Tags tags; if (!findTags(tags)) return;
    size_t team{}; if (!scenarioTeam(tags,team)) return; roster = Rosters[team];
    const auto desired = team ? latched.blueTeam : latched.osiris;
    if (desired == 255) { state = SpartanChoiceState::NativeDefault; return; }
    // Like Worker hero.rs, prepare the AI definition as soon as the scenario
    // resources exist. Native hooks still gate player publication separately.
    if (!nativeHooks && !beforeSpawn()) return;
    apply(tags, team, desired);
}
uintptr_t nativeFunction(uint32_t rva) noexcept {
    return address(rva);
}
using Allocator = void(__fastcall*)(uintptr_t, unsigned char);
using Setter = unsigned char(__fastcall*)(uintptr_t,uint32_t,unsigned char,int,unsigned char);
// gate held; only a verified native selection/reset boundary may latch settings.
void beginNativeChoice(uintptr_t manager) noexcept {
    selectionManager=manager; nativeWindow=true; ++reloads;
    if (!observing && !applied) return;
    if (applied && !restore()) return;
    latched=requested; boundaryRevision=revision; nextScan=0; fault=0;
    restoreAtBoundary=false;
    state=(SpartanUsesInGameSelection(requested) || requested.enabled)?SpartanChoiceState::EnabledWaiting:SpartanChoiceState::Disabled;
    uintptr_t root{}; uint32_t handle{};
    if (read(address(0x5a62538),root) && (!root || read(root+12,handle))) {
        scenarioRoot=root; scenarioHandle=handle; lifecycleKnown=true; boundary=root!=0;
    }
}
// Entering state 1 is a real native selection lifetime, including reloading
// the same scenario. Death merely clearing player+24 is never a boundary.
uintptr_t __fastcall enterChoice(uintptr_t manager) {
    const auto incoming=GetLastError(); uint32_t phase{};
    if (localCampaignContext() && read(manager+0x34,phase)) {
        AcquireSRWLockExclusive(&gate);
        managerPhase=phase;
        if (phase==1) {
            beginNativeChoice(manager);
        } else if ((phase==0 || phase==9) && selectionManager==manager) { nativeWindow=false; boundary=false; }
        journal();
        ReleaseSRWLockExclusive(&gate);
    }
    SetLastError(incoming);
    return asar::CampaignEnterCharacterSelection(manager);
}
bool prepareNativeChoice(uintptr_t manager,bool restoring,uint32_t& desired) noexcept {
    desired=255;
    AcquireSRWLockExclusive(&gate);
    try {
        // Native restore and the Solo bypass can already have a unit. Only
        // those verified call sites permit rebuilding it via RespawnPlayerInPlace.
        if (observing && nativeWindow && selectionManager==manager && !fault && beforeSpawn(nullptr,restoring)) {
            uintptr_t root{}; uint32_t handle{};
            if (read(address(0x5a62538),root) && root && read(root+12,handle)) {
                if (root!=scenarioRoot || handle!=scenarioHandle) service(false,root,handle);
                if (restoreAtBoundary && restore()) restoreAtBoundary=false;
                if (!fault && !restoreAtBoundary) {
                    if (!applied && latched.enabled && !SpartanUsesInGameSelection(latched)) {
                        Tags tags; size_t team{};
                        if (findTags(tags) && scenarioTeam(tags,team)) {
                            roster=Rosters[team]; const auto choice=team?latched.blueTeam:latched.osiris;
                            if (choice<4) apply(tags,team,choice);
                            else state=SpartanChoiceState::NativeDefault;
                        }
                    }
                    if (applied && !fault) desired=slot;
                }
            }
        }
        journal();
    } catch (...) { refuse(ERROR_UNHANDLED_EXCEPTION); }
    ReleaseSRWLockExclusive(&gate);
    return desired<4;
}
void confirmNativeChoice(uintptr_t manager,uint32_t desired,bool restoring) {
    for (uint32_t i=0;i<4;++i) {
        const auto player=reinterpret_cast<uintptr_t(__fastcall*)(uint32_t)>(nativeFunction(0x133db80))(i);
        if (!player) continue;
        uint8_t phase{},oldSlot{}; uint32_t object{}; uint64_t flags{},xuid{};
        if (!read(player+8,flags) || (flags&2) || !read(player+16,xuid) || !xuid) continue;
        if (!read(player+0x544a,phase) || phase>4 || !read(player+0x544b,oldSlot) || !read(player+0x24,object)) continue;
        if (oldSlot==desired && phase>=3) continue;
        // 13F9EE0 -> manager vtable+32/40 accepts only states 3 and 4.
        // State 2 is a reservation: spawning with it falls back to player order.
        // A changed slot is locked (3) and the native spawn acknowledgement (4)
        // updates the controller profile and selection publication.
        reinterpret_cast<Setter>(nativeFunction(0x1326f80))(manager,i,3,static_cast<int>(desired),1);
        uint8_t actual{}; int avatar=-1;
        if (!read(player+0x544b,actual) || actual!=desired ||
            (avatar=reinterpret_cast<int(__fastcall*)(uintptr_t)>(nativeFunction(0x13f9ee0))(player))!=static_cast<int>(desired)) {
            AcquireSRWLockExclusive(&gate); refuse(ERROR_INVALID_STATE); journal(); ReleaseSRWLockExclusive(&gate);
            continue;
        }
        if (restoring && object!=UINT32_MAX && (oldSlot!=desired || phase<3)) {
            reinterpret_cast<void(__fastcall*)(uintptr_t)>(nativeFunction(0x13264a0))(player);
            uint32_t replacement{};
            if (read(player+0x24,replacement) && replacement!=UINT32_MAX && replacement!=object)
                reinterpret_cast<void(__fastcall*)(uintptr_t,uint32_t)>(nativeFunction(0x1325d90))(manager,i);
        }
        AcquireSRWLockExclusive(&gate); ++publications; ReleaseSRWLockExclusive(&gate);
        char text[256]{};
        const auto n=sprintf_s(text,"{\"event\":\"campaign.spartan-publication\",\"player\":%u,\"previousSlot\":%u,\"slot\":%u,\"previousState\":%u,\"avatar\":%d,\"restore\":%s}",
            i,oldSlot,actual,phase,avatar,restoring?"true":"false");
        if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
    }
}
void __fastcall allocateChoice(uintptr_t manager,unsigned char lock) {
    const auto incoming=GetLastError(); uint32_t desired{};
    if (localCampaignContext()) {
        AcquireSRWLockExclusive(&gate); ++allocationEntries; ReleaseSRWLockExclusive(&gate);
        if (asar::CampaignInGameSelectionRequested()) asar::CampaignPrepareCharacterSelectionAllocation(manager);
        else if (prepareNativeChoice(manager,false,desired)) confirmNativeChoice(manager,desired,false);
    }
    SetLastError(incoming);
    reinterpret_cast<Allocator>(nativeFunction(0x1324aa0))(manager,lock);
}
// 13268F0's local simulation path skips states 0 -> 1 entirely, allocates with
// lock=0 at 1326B23, then enters 9. Its guard already counted zero locked players.
// Revalidate the sole player here so death (state 3/4 with a missing unit) never
// opens a new lifetime or consumes settings queued for the next mission.
void __fastcall allocateSoloChoice(uintptr_t manager,unsigned char lock) {
    const auto incoming=GetLastError(); uint32_t desired{}; bool window{};
    if (localCampaignContext()) {
        AcquireSRWLockExclusive(&gate);
        ++allocationEntries; ++soloEntries;
        if (observing && !SpartanUsesInGameSelection(requested) && beforeSpawn(nullptr,true)) {
            for(uint32_t i=0;i<4;++i) {
                const auto player=reinterpret_cast<uintptr_t(__fastcall*)(uint32_t)>(nativeFunction(0x133db80))(i);
                uint8_t phase{};
                if (player && read(player+0x544a,phase) && phase<=2) {
                    beginNativeChoice(manager); window=true; break;
                }
            }
        }
        read(manager+0x34,managerPhase); journal();
        ReleaseSRWLockExclusive(&gate);
        // The original solo bypass may already have a default/loaded unit. The
        // existing native RespawnPlayerInPlace handles that case on this game thread.
        if (window && prepareNativeChoice(manager,true,desired)) confirmNativeChoice(manager,desired,true);
    }
    SetLastError(incoming);
    reinterpret_cast<Allocator>(nativeFunction(0x1324aa0))(manager,lock);
}
void __fastcall publishRestoredChoice(uintptr_t manager) {
    const auto incoming=GetLastError(); uint32_t desired{};
    if (localCampaignContext()) {
        if (asar::CampaignInGameSelectionRequested()) asar::CampaignPrepareCharacterSelectionAllocation(manager);
        else if (prepareNativeChoice(manager,true,desired)) confirmNativeChoice(manager,desired,true);
    }
    SetLastError(incoming);
    reinterpret_cast<void(__fastcall*)(uintptr_t)>(nativeFunction(0x1326220))(manager);
}
// Actors.cpp initializes voices after object construction. The generic
// musketeer char offers Buck/Tanaka/Vale (or Blue teammates), so it overwrites
// the hero model's correct native voice when slot zero becomes an AI. Only
// this owned char->hero substitution uses the existing model voice initializer.
void __fastcall initializeHeroVoice(uint32_t character,uint32_t unit,int* designator) {
    const auto incoming=GetLastError(); bool hero{};
    if (character==Character && localCampaignContext()) {
        const auto object=reinterpret_cast<uintptr_t(__fastcall*)(const uint32_t*,uint32_t)>(nativeFunction(0x27f5520))(&unit,8195);
        uint32_t definition{};
        AcquireSRWLockShared(&gate);
        hero=applied && hasReference && !fault && same(savedKey) && same(heroKey) && object &&
            read(object+540,definition) && definition==heroKey.handle;
        ReleaseSRWLockShared(&gate);
    }
    SetLastError(incoming);
    if (hero) {
        reinterpret_cast<unsigned char(__fastcall*)(uint32_t,unsigned char,signed char)>(nativeFunction(0x291f8f0))(unit,0,-1);
        ++heroVoices;
    } else reinterpret_cast<void(__fastcall*)(uint32_t,uint32_t,int*)>(nativeFunction(0x115ea90))(character,unit,designator);
}
// 29867D0 evaluates player_is_female for native object functions. Forge
// suppresses the profile lookup in campaign, although campaign bipeds use it
// to drive their breathing RTPC. RCX still contains the unit at this exact
// 1360FA0 call site. Let the existing evaluator read the native player profile;
// do not replace model dialogue, force a gender or change the saved profile.
bool __fastcall playerVoiceCampaignGate(uintptr_t unit) {
    const auto incoming=GetLastError();
    const auto campaign=reinterpret_cast<bool(__fastcall*)()>(nativeFunction(0x1360fa0))();
    bool result=campaign;
    if(campaign && (localCampaignContext() || coopCampaignContext())) {
        const auto player=reinterpret_cast<uintptr_t(__fastcall*)(uintptr_t)>(nativeFunction(0x27f9cc0))(unit);
        uint64_t flags{},xuid{};uint8_t phase{},choice{},voice{};
        if(player && read(player+8,flags) && !(flags&2) && read(player+16,xuid) && xuid &&
           read(player+0x544a,phase) && phase>=3 && phase<=4 && read(player+0x544b,choice) && choice<4 &&
           read(player+326,voice)) {
            result=false;
            static std::array<std::atomic<uintptr_t>, 4> previousBySlot{};
            if (asar::ObserveCampaignVoiceUnit(previousBySlot, choice, unit)) {
                char text[192]{};
                const auto n=sprintf_s(text,"{\"event\":\"campaign.player-voice\",\"slot\":%u,\"female\":%s}",choice,(voice&1)?"true":"false");
                if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
            }
        }
    }
    SetLastError(incoming);return result;
}
constexpr std::array<uint32_t,7> AllocationSites{0x13233c1,0x132343f,0x1323562,0x13238aa,0x1323908,0x13239cc,0x1326b23};
DWORD redirectCall(NativePatchSet& patches,uint32_t site,uint32_t target,const void* replacement) {
    std::array<unsigned char,5> expected{0xe8}; const auto displacement=static_cast<int32_t>(target-site-5);
    memcpy(expected.data()+1,&displacement,4); return patches.Redirect(base+site,expected,replacement,true);
}
}
DWORD asar::PrepareCampaignSpartanChoice(unsigned char* image,NativePatchSet& patches) noexcept {
    try {
        base=image;
        if (!signatures()) return ERROR_REVISION_MISMATCH;
        constexpr std::array<unsigned char,8> voiceGateContext{0x49,0x8b,0xf8,0x48,0x8b,0xf1,0x32,0xdb};
        if(memcmp(base+0x29867df,voiceGateContext.data(),voiceGateContext.size()))return ERROR_REVISION_MISMATCH;
        // Exact call targets are checked by Redirect; retain every native
        // function's prologue/unwind. This is the sole owner of shared hooks.
        for (const auto site:AllocationSites)
            if (const auto e=redirectCall(patches,site,0x1324aa0,site==0x1326b23?
                reinterpret_cast<const void*>(allocateSoloChoice):reinterpret_cast<const void*>(allocateChoice))) return e;
        if (const auto e=redirectCall(patches,0x1327138,0x1323310,reinterpret_cast<const void*>(enterChoice))) return e;
        if (const auto e=redirectCall(patches,0x132381a,0x1326220,reinterpret_cast<const void*>(publishRestoredChoice))) return e;
        if (const auto e=redirectCall(patches,0x115b105,0x115ea90,reinterpret_cast<const void*>(initializeHeroVoice))) return e;
        if (const auto e=redirectCall(patches,0x29867e7,0x1360fa0,reinterpret_cast<const void*>(playerVoiceCampaignGate))) return e;
        nativeHooks=true;
        return ERROR_SUCCESS;
    } catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
}
void asar::ServiceCampaignSpartanChoice() noexcept {
    const auto incoming = GetLastError();
    if (TryAcquireSRWLockExclusive(&gate)) {
        if (observing) {
            try {
                uintptr_t root{}; uint32_t handle{};
                bool published{}; const bool safe = beforeSpawn(&published);
                if (read(address(0x5a62538), root) && (!root || read(root + 12, handle)))
                    service(nativeHooks ? localCampaignContext() : safe, root, handle, published && !nativeHooks);
            } catch (...) { refuse(ERROR_NOT_ENOUGH_MEMORY); }
            journal();
        }
        ReleaseSRWLockExclusive(&gate);
    }
    SetLastError(incoming);
}
DWORD asar::CampaignSpartanChoiceRequest(ProbeFrame& frame, unsigned char* image) noexcept {
    AcquireSRWLockExclusive(&gate);
    DWORD error{};
    if (frame.operation == 40) {
        SpartanChoiceOptions value;
        if (frame.requested != sizeof(value)) error = ERROR_INVALID_PARAMETER;
        else {
            memcpy(&value, frame.bytes, sizeof(value));
            if (!ValidSpartanChoice(value)) error = ERROR_INVALID_PARAMETER;
            else {
                requested = value;
                inGameSelection.store(SpartanUsesInGameSelection(value));
                selectionUiMount.store(value.reserved == 1 || value.reserved == 2);
                configured = true; ++revision;
                const bool wanted = SpartanWantsObservation(value);
                // Cold disabled/default requests do not inspect image/patch/tag memory.
                if (!wanted && !applied) observing = false;
                if (wanted || applied) {
                    const bool wasObserving = observing;
                    base = image; observing = true;
                    // Observation may have stopped several tasks ago. Enabling
                    // again adopts the current lifetime, never a death window.
                    if (!lifecycleKnown || (!wasObserving && !applied)) {
                        lifecycleKnown = false; boundary = false;
                        uintptr_t root{}; uint32_t handle{};
                        if (read(address(0x5a62538), root) && (!root || read(root + 12, handle))) {
                            scenarioRoot = root; scenarioHandle = handle; lifecycleKnown = true;
                        }
                    }
                }
                state = applied ? SpartanChoiceState::PendingRestore : wanted ? SpartanChoiceState::EnabledWaiting :
                    (!SpartanUsesInGameSelection(value) && value.enabled) ? SpartanChoiceState::NativeDefault : SpartanChoiceState::Disabled;
            }
        }
    } else if (frame.operation != 41 || frame.requested) error = ERROR_INVALID_PARAMETER;
    if (!error) {
        char text[1536]{};
        const auto n = sprintf_s(text,
            "{\"version\":1,\"configured\":%s,\"enabled\":%s,\"osiris\":%u,\"blueTeam\":%u,\"state\":%u,\"fault\":%u,\"roster\":%u,\"slot\":%u,\"observing\":%s,\"scans\":%llu,\"writes\":%llu,\"inGameSelection\":%s,\"coopSelectionUi\":%s,\"nativeWindow\":%s,\"publications\":%llu,\"selectionLifetimes\":%llu,\"heroVoices\":%llu,\"allocationEntries\":%llu,\"soloEntries\":%llu,\"playerLimit\":%u,\"playerGuard\":%u,\"managerPhase\":%u,\"playerIndex\":%u,\"playerFlags\":%llu,\"playerIdentified\":%s,\"gameplayVerified\":false}",
            configured ? "true" : "false", requested.enabled ? "true" : "false", requested.osiris, requested.blueTeam,
            static_cast<uint32_t>(state), fault, roster, slot, observing ? "true" : "false", scans, writes, requested.reserved == 1 ? "true" : "false",
            requested.reserved == 2 ? "true" : "false", nativeWindow?"true":"false",publications,reloads,heroVoices.load(),allocationEntries,soloEntries,playerLimit,playerGuard,managerPhase,
            playerIndex,playerFlags,playerIdentified?"true":"false");
        if (n <= 0) error = ERROR_INVALID_DATA;
        else { memcpy(frame.bytes, text, static_cast<size_t>(n)); frame.returned = static_cast<uint32_t>(n); }
    }
    ReleaseSRWLockExclusive(&gate); return error;
}
bool asar::CampaignInGameSelectionRequested() noexcept { return inGameSelection.load(); }
bool asar::CampaignSelectionUiMountRequested() noexcept { return selectionUiMount.load(); }
void asar::CampaignApplySelectedSpartan(uint32_t selected) noexcept {
    if(selected>3 || !inGameSelection.load())return;
    AcquireSRWLockExclusive(&gate);
    try {
        // This callback runs on the selection manager thread. Adopt/restore
        // the scenario before applying, even if UI maintenance has not ticked
        // yet; otherwise the next maintenance tick can undo the new choice.
        uintptr_t root{};uint32_t handle{};
        const bool safe=beforeSpawn(nullptr,true);
        if(read(address(0x5a62538),root) && (!root || read(root+12,handle)))service(safe,root,handle);
        if(nativeWindow && boundary && SpartanUsesInGameSelection(latched) && !restoreAtBoundary && !fault && safe) {
            if(applied && slot!=selected && !restore()) { ReleaseSRWLockExclusive(&gate);return; }
            if(!applied) {
                Tags tags;size_t team{};
                if(findTags(tags) && scenarioTeam(tags,team)) {roster=Rosters[team];apply(tags,team,selected);}
            }
        }
    } catch(...) { refuse(ERROR_UNHANDLED_EXCEPTION); }
    ReleaseSRWLockExclusive(&gate);
}
