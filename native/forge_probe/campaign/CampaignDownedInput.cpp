#include "CampaignDownedInput.h"
#include "ForgeImageProfile.h"
#include "CampaignBootstrap.h"
#include "CampaignScanInput.h"
#include "CoopBridge.h"
#include "NativePatchSet.h"
#include <atomic>
#include <cstdio>
#include <cstring>
#include <intrin.h>
#include <sstream>
namespace asar {
namespace {
bool SameKey(const PhysicalInputKey& a, const PhysicalInputKey& b) noexcept {
    return a.mouse == b.mouse && a.key == b.key && a.modifier == b.modifier;
}
bool ValidReload(const DownedReloadInput& input) noexcept {
    return input.key.mouse <= 1 && input.key.key >= 0 &&
        input.key.key <= (input.key.mouse ? 6 : 111) && input.hold >= -1;
}
bool SameBinding(const InputBindingEntry& a, const InputBindingEntry& b) noexcept {
    // Forge owns all sampler state, including initialized/started/unknown.
    return a.index == b.index && a.fixed == b.fixed && a.valid == b.valid && a.hold == b.hold &&
        a.callback == b.callback && a.argument == b.argument && a.context == b.context &&
        a.keyCount == b.keyCount && a.actionCount == b.actionCount &&
        !memcmp(a.keys.data(), b.keys.data(), sizeof(a.keys)) &&
        !memcmp(a.actions.data(), b.actions.data(), sizeof(a.actions));
}
bool OwnsSlot(const InputBindingMap& map, const DownedHelpRegistration& r) noexcept {
    return map.kind == r.kind && map.count >= 0 && map.count <= 116 &&
        r.slot >= 0 && r.slot < map.count && SameBinding(map.entries[r.slot], r.registered);
}
bool OwnsBlocked(const InputBindingMap& map, const DownedHelpRegistration& r) noexcept {
    if (map.kind != r.kind || map.count < 0 || map.count > 116 || r.blockedSlot < 0 || r.blockedSlot >= map.count) return false;
    auto disabled = r.blocked; disabled.valid = 0;
    return SameBinding(map.entries[r.blockedSlot], disabled);
}
void RemoveBinding(InputBindingMap& map, DownedHelpRegistration& r) noexcept {
    if (OwnsSlot(map, r)) {
        map.entries[r.slot] = r.previous;
        if (map.count == r.slot + 1) map.count = r.slot;
    }
    // Never restore stale bytes over a record rebuilt/replaced by the engine.
    if (OwnsBlocked(map, r)) map.entries[r.blockedSlot] = r.blocked;
    r = {};
}
DWORD CheckDownedMap(const InputBindingMap& map, const DownedReloadInput& input, int& blocked, int owned = -1) noexcept {
    blocked = -1;
    if ((map.kind != 1 && map.kind != 2) || map.count < 0 || map.count > 116 ||
        (owned < 0 && map.count == 116)) return ERROR_INVALID_DATA;
    for (int i = 0; i < 116; ++i) {
        if (i == owned) continue;
        const auto& e = map.entries[i]; if (!e.valid) continue;
        if (i >= map.count || e.keyCount < 0 || e.keyCount > 4 || e.actionCount < 0 || e.actionCount > 6) return ERROR_INVALID_DATA;
        for (int j = 0; j < e.actionCount; ++j)
            if (!e.actions[j].analog && (e.actions[j].action == 48 || e.actions[j].action == 2 || e.actions[j].action == 49))
                return ERROR_NOT_SUPPORTED;
        for (int j = 0; j < e.keyCount; ++j) {
            const auto& key = e.keys[j];
            if (key.mouse != input.key.mouse || key.key != input.key.key) continue;
            // Respawn's fixed R/skip_killcam otherwise consumes Reload before
            // our action. A genuinely downed player has no killcam to skip.
            if (map.kind != 2 || blocked >= 0 || !e.fixed || e.callback || e.keyCount != 1 ||
                e.actionCount != 1 || e.actions[0].analog || e.actions[0].context != 0 ||
                e.actions[0].action != 42 || !SameKey(key, input.key)) return ERROR_ALREADY_ASSIGNED;
            blocked = i;
        }
    }
    return ERROR_SUCCESS;
}
}
DWORD FindDownedReloadInput(const InputBindingMap& map, DownedReloadInput& result) noexcept {
    if (map.kind != 5 || map.count < 0 || map.count > 116) return ERROR_INVALID_DATA;
    bool found = false;
    DownedReloadInput candidate;
    for (int i = 0; i < 116; ++i) {
        const auto& e = map.entries[i]; if (!e.valid) continue;
        if (i >= map.count || e.keyCount < 0 || e.keyCount > 4 || e.actionCount < 0 || e.actionCount > 6) return ERROR_INVALID_DATA;
        for (int j = 0; j < e.actionCount; ++j) {
            const auto& a = e.actions[j];
            if (a.analog || a.action != DownedHelpAction) continue;
            if (found || e.callback || e.keyCount != 1 || e.actionCount != 1 || a.context != 0) return ERROR_NOT_SUPPORTED;
            candidate = {e.keys[0], e.hold};
            if (!ValidReload(candidate)) return ERROR_INVALID_DATA;
            found = true;
        }
    }
    if (!found) return ERROR_NOT_FOUND;
    result = candidate; return ERROR_SUCCESS;
}
DWORD SetDownedHelpBinding(InputBindingMap& map, DownedHelpRegistration& r,
    const DownedReloadInput* input, RegisterInputBinding registrar) noexcept {
    if (!input) { RemoveBinding(map, r); return ERROR_SUCCESS; }
    if (!ValidReload(*input)) { RemoveBinding(map, r); return ERROR_INVALID_PARAMETER; }
    if (r.slot >= 0) {
        if (OwnsSlot(map, r) && (r.blockedSlot < 0 || OwnsBlocked(map, r)) &&
            SameKey(r.registered.keys[0], input->key) && r.registered.hold == input->hold) {
            int ignored{};
            const auto error = CheckDownedMap(map, *input, ignored, r.slot);
            if (!error) return ERROR_SUCCESS;
            RemoveBinding(map, r); return error;
        }
        RemoveBinding(map, r);
    }
    if (!registrar) return ERROR_INVALID_PARAMETER;
    int blocked{};
    if (const auto error = CheckDownedMap(map, *input, blocked)) return error;
    const auto next = map.count;
    const auto previous = map.entries[next];
    // fixed=1 is omitted by Forge's SaveKeyBindings exporter. This route is
    // session-only and never changes the user's profile or normal Reload.
    const auto& key = input->key;
    auto* added = registrar(&map, 2, DownedHelpAction, 0, key.mouse,
        static_cast<unsigned>(key.key), key.modifier, input->hold, 1);
    if (added != &map.entries[next] || map.count != next + 1 || !added->valid || added->index != next ||
        added->fixed != 1 || added->callback || added->hold != input->hold || added->keyCount != 1 || added->actionCount != 1 ||
        !SameKey(added->keys[0], key) || added->actions[0].context != 2 || added->actions[0].analog ||
        added->actions[0].action != DownedHelpAction) {
        map.entries[next] = previous; map.count = next; return ERROR_INVALID_DATA;
    }
    r.kind = map.kind; r.previous = previous; r.registered = *added; r.slot = next;
    if (blocked >= 0) {
        r.blockedSlot = blocked; r.blocked = map.entries[blocked];
        map.entries[blocked].valid = 0;
    }
    return ERROR_SUCCESS;
}
namespace {
constexpr std::array<size_t, 2> MapRvas{0x59915a8, 0x5996570};
unsigned char* image{};
std::atomic<bool> installed{}, bindingActive{}, skipKillcamSuspended{};
std::atomic<uint32_t> fault{}, gate{};
std::atomic<int> nativeKey{-1}, nativeMouse{-1}, nativeModifier{}, activeKind{-1}, lastSimulation{-1};
std::atomic<uint64_t> inputPasses{}, pressedSamples{}, heldSamples{}, updateCalls{};
std::array<DownedHelpRegistration, 2> registrations;
using Update = void(__fastcall*)(void*, uintptr_t);
template<class T> bool read(uintptr_t address, T& out) noexcept {
    SIZE_T got{};
    return address >= 65536 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &out, sizeof(out), &got) && got == sizeof(out);
}
bool simulationPermitted(uint32_t simulation) noexcept {
    if (simulation <= 1) return true;
    return simulation == 2 &&
        CoopBridgeHasActiveEndpoint();
}
int eligible(uintptr_t destination) {
    gate.store(1);
    if (!installed.load(std::memory_order_acquire)) return -1;
    gate.store(2);
    uint32_t index{}; uintptr_t tls{}, game{};
    if (!read(reinterpret_cast<uintptr_t>(image+0x5f1d56c), index) || index >= 64 ||
        !read(__readgsqword(0x58)+8*index, tls) || !read(tls+0x15a0, game)) return -1;
    uint32_t mode{}, simulation{}, map{}, context{}, count{}; uintptr_t active{};
    gate.store(3);
    if (!read(game+8, mode) || mode != 1 || !read(game+12, simulation)) return -1;
    lastSimulation.store(static_cast<int>(simulation), std::memory_order_relaxed);
    if (!simulationPermitted(simulation) ||
        !read(game+0x3603c, map) || !CampaignHasRoute(map) ||
        !read(reinterpret_cast<uintptr_t>(image+0x598c3fc), context) || context != 2 ||
        !read(reinterpret_cast<uintptr_t>(image+0x59b4420), count) || count != 1 ||
        !read(reinterpret_cast<uintptr_t>(image+0x59b4428), active)) return -1;
    int selected = -1;
    for (int i = 0; i < 2; ++i) if (active == reinterpret_cast<uintptr_t>(image+MapRvas[i])) selected = i;
    if (selected < 0) return -1;
    uintptr_t localInput{};
    gate.store(4);
    reinterpret_cast<void(__fastcall*)(int, uintptr_t*)>(image+0x942120)(0, &localInput);
    if (!localInput || localInput != destination) return -1;
    const auto playerIndex = reinterpret_cast<int(__fastcall*)(int)>(image+0x1318850)(0);
    gate.store(5);
    if (playerIndex == -1) return -1;
    const auto player = reinterpret_cast<uintptr_t(__fastcall*)(uint16_t)>(image+0x1337620)(static_cast<uint16_t>(playerIndex));
    int unitIndex{};
    gate.store(6);
    if (!read(player+36, unitIndex) || unitIndex == -1) return -1;
    const auto unit = reinterpret_cast<uintptr_t(__fastcall*)(int*, int)>(image+0x27f5520)(&unitIndex, 8195);
    using Predicate = bool(__fastcall*)(uintptr_t);
    gate.store(7);
    if (!unit || !reinterpret_cast<Predicate>(image+0x2882c30)(unit) || !reinterpret_cast<Predicate>(image+0x2882fb0)(unit)) return -1;
    gate.store(8); return selected;
}
void configureBindings(uintptr_t input) {
    int selected = eligible(input);
    DownedReloadInput reload;
    if (selected >= 0) {
        const auto error = FindDownedReloadInput(*reinterpret_cast<InputBindingMap*>(image+0x59a54c8), reload);
        if (error) { fault.store(error); selected = -1; }
    }
    for (int i = 0; i < 2; ++i) {
        const auto error = SetDownedHelpBinding(*reinterpret_cast<InputBindingMap*>(image+MapRvas[i]), registrations[i],
            i == selected ? &reload : nullptr, reinterpret_cast<RegisterInputBinding>(image+0x869260));
        if (error) fault.store(error);
    }
    const bool wasActive = bindingActive.load(std::memory_order_relaxed);
    const bool active = selected >= 0 && registrations[selected].slot >= 0;
    const bool skipSuspended = active && registrations[selected].blockedSlot >= 0;
    bindingActive.store(active); activeKind.store(active ? selected+1 : -1);
    skipKillcamSuspended.store(skipSuspended);
    nativeKey.store(active ? reload.key.key : -1); nativeMouse.store(active ? reload.key.mouse : -1);
    nativeModifier.store(active ? reload.key.modifier : 0);
    if (active && !wasActive) {
        char line[192]{};
        const auto length = sprintf_s(line,
            "{\"event\":\"campaign.downed-input-armed\",\"simulation\":%d,\"mapKind\":%d,\"key\":%d,\"mouse\":%d,\"skipKillcamSuspended\":%s}",
            lastSimulation.load(std::memory_order_relaxed), selected + 1,
            reload.key.key, static_cast<int>(reload.key.mouse), skipSuspended ? "true" : "false");
        if (length > 0) CampaignRecordTransition(line, static_cast<uint32_t>(length));
    }
}
void safeConfigure(uintptr_t input) noexcept {
    __try { configureBindings(input); }
    __except(EXCEPTION_EXECUTE_HANDLER) {
        fault.store(GetExceptionCode()); bindingActive.store(false);
        skipKillcamSuspended.store(false); activeKind.store(-1);
        nativeKey.store(-1); nativeMouse.store(-1); nativeModifier.store(0);
        // A failed eligibility lookup must not leave the previous frame's
        // route enabled. Each map is independent if one is being rebuilt.
        for (int i = 0; i < 2; ++i) {
            __try {
                RemoveBinding(*reinterpret_cast<InputBindingMap*>(image+MapRvas[i]), registrations[i]);
            } __except(EXCEPTION_EXECUTE_HANDLER) {}
        }
    }
}
void __fastcall update(void* stack, uintptr_t input) {
    updateCalls.fetch_add(1, std::memory_order_relaxed);
    const auto original = reinterpret_cast<Update>(image+0x872cd0);
    if (stack != image+0x59b4420) { original(stack, input); return; }
    fault.store(ERROR_SUCCESS);
    UpdateCampaignScanInput(image,input,installed.load(std::memory_order_acquire));
    safeConfigure(input);
    // Exactly one native pass: preserve priority, physical-key consumption,
    // focus/release gating, action publication and the command/request chain.
    original(stack, input);
    if (bindingActive.load()) {
        inputPasses.fetch_add(1, std::memory_order_relaxed);
        using Predicate = bool(__fastcall*)(uintptr_t);
        const auto action = input+DownedHelpAction*64;
        if (reinterpret_cast<Predicate>(image+0x941820)(action)) pressedSamples.fetch_add(1, std::memory_order_relaxed);
        if (reinterpret_cast<Predicate>(image+0x942290)(action)) heldSamples.fetch_add(1, std::memory_order_relaxed);
    }
}
}
DWORD PrepareCampaignDownedInput(unsigned char* candidate, NativePatchSet& patches) noexcept {
    if (!candidate) return ERROR_INVALID_PARAMETER;
    if (!asar::VerifyForgePeHeaders(candidate)) return ERROR_REVISION_MISMATCH;
    const auto matches = [&](size_t rva, std::initializer_list<unsigned char> bytes) { return !memcmp(candidate+rva, bytes.begin(), bytes.size()); };
    if (!matches(0x872cd0,{0x48,0x89,0x74,0x24,0x20,0x57,0x48,0x81,0xec,0xb0,0,0,0}) ||
        !matches(0x941820,{0x44,0x0f,0xb6,0x49,0x20,0x41,0xf6,0xc1,0x04,0x74,0x03,0x32,0xc0,0xc3}) ||
        !matches(0x942290,{0x44,0x0f,0xb6,0x49,0x20,0x48,0x8b,0xd1,0x41,0xf6,0xc1,0x04,0x74,0x03,0x32,0xc0}) ||
        !matches(0x869260,{0x48,0x83,0xec,0x28,0x48,0x63,0x41,0x04,0x83,0xf8,0x74,0x0f,0x8d,0xbb,0x00,0x00}) ||
        !matches(0x942120,{0x40,0x53,0x48,0x83,0xec,0x20,0x48,0x8b,0xda,0xe8,0xf2,0x31,0xf2,0xff}) ||
        !matches(0x1318850,{0x83,0xf9,0xff,0x74,0x28,0x8b,0x15,0x11,0x4d,0xc0,0x04,0x65}) ||
        !matches(0x1337620,{0x8b,0x15,0x46,0x5f,0xbe,0x04,0x65,0x48,0x8b,0x04,0x25,0x58}) ||
        !matches(0x27f5520,{0x40,0x53,0x48,0x83,0xec,0x20,0x44,0x8b,0x05,0x3f,0x80,0x72}) ||
        !matches(0x2882c30,{0x48,0x83,0xec,0x28,0x48,0x8b,0x41,0x18,0x48,0xc1,0xe8,0x29}) ||
        !matches(0x2882fb0,{0x48,0x8b,0x41,0x18,0x48,0xc1,0xe8,0x29,0xa8,0x01,0x74,0x10}) ||
        !matches(0x134a755,{0xba,0x30,0,0,0,0x48,0x8d,0x8b,0,0x0c,0,0,0xe8,0x4a,0x7c,0x5f,0xff}) ||
        !matches(0x134a807,{0x41,0x83,0x4e,0x2c,0x01})) return ERROR_REVISION_MISMATCH;
    image = candidate;
    try {
        return patches.Redirect(candidate+0x873107, std::array<unsigned char,5>{0xe8,0xc4,0xfb,0xff,0xff}, reinterpret_cast<void*>(&update), true);
    } catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}
void CommitCampaignDownedInput() noexcept { installed.store(true, std::memory_order_release); }
void RollbackCampaignDownedInput() noexcept { installed.store(false, std::memory_order_release); }
std::string CampaignDownedInputEvidence() {
    std::ostringstream out;
    out << "{\"enabled\":true,\"trial\":false,\"installed\":" << (installed.load() ? "true" : "false")
        << ",\"strategy\":\"native-reload-registration\",\"bindingSource\":\"gameplay.reload\",\"action\":" << DownedHelpAction
        << ",\"nativeKey\":" << nativeKey.load() << ",\"mouse\":" << nativeMouse.load() << ",\"modifier\":" << nativeModifier.load()
        << ",\"activeMapKind\":" << activeKind.load() << ",\"skipKillcamSuspended\":" << (skipKillcamSuspended.load() ? "true" : "false")
        << ",\"fault\":" << fault.load() << ",\"inputPasses\":" << inputPasses.load()
        << ",\"bindingActive\":" << (bindingActive.load() ? "true" : "false")
        << ",\"reloadPressedSamples\":" << pressedSamples.load() << ",\"reloadHeldSamples\":" << heldSamples.load()
        << ",\"gate\":" << gate.load() << ",\"updateCalls\":" << updateCalls.load()
        << ",\"simulation\":" << lastSimulation.load()
        << ",\"gameplayVerified\":false}"; return out.str();
}
}
