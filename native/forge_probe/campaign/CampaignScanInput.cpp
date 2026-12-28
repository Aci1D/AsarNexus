#include "CampaignScanInput.h"
#include "CampaignBootstrap.h"
#include "CoopBridge.h"
#include <atomic>
#include <cstring>
#include <intrin.h>
#include <sstream>
namespace asar {
namespace {
constexpr size_t Gameplay = 0x59a54c8, Vehicle = 0x59aa490;
bool same(const InputBindingEntry& a, const InputBindingEntry& b) noexcept {
    return a.index == b.index && a.fixed == b.fixed && a.valid == b.valid && a.hold == b.hold &&
        a.callback == b.callback && a.argument == b.argument && a.context == b.context &&
        a.keyCount == b.keyCount && a.actionCount == b.actionCount &&
        !memcmp(a.keys.data(),b.keys.data(),sizeof(a.keys)) && !memcmp(a.actions.data(),b.actions.data(),sizeof(a.actions));
}
bool owns(const InputBindingMap& map, const CampaignScanRegistration& r) noexcept {
    return map.kind == 5 && map.count >= 0 && map.count <= 116 && r.slot >= 0 &&
        r.slot < map.count && same(map.entries[r.slot],r.registered);
}
void remove(InputBindingMap& map, CampaignScanRegistration& r) noexcept {
    if (owns(map,r)) {
        map.entries[r.slot] = r.previous;
        if (map.count == r.slot+1) map.count = r.slot;
    }
    r = {};
}
DWORD find(const InputBindingMap& map, int kind, int action, int& slot) noexcept {
    slot = -1;
    if (map.kind != kind || map.count < 0 || map.count > 116) return ERROR_INVALID_DATA;
    for (int i = 0; i < 116; ++i) {
        const auto& e = map.entries[i]; if (!e.valid) continue;
        if (i >= map.count || e.keyCount < 0 || e.keyCount > 4 || e.actionCount < 0 || e.actionCount > 6) return ERROR_INVALID_DATA;
        for (int j = 0; j < e.actionCount; ++j) if (!e.actions[j].analog && e.actions[j].action == action) {
            if (slot >= 0 || e.callback || e.keyCount != 1 || e.actionCount != 1 || e.actions[0].context != 0 ||
                e.keys[0].mouse > 1 || e.keys[0].key < 0 || e.keys[0].key > (e.keys[0].mouse ? 6 : 111) || e.hold < -1)
                return ERROR_NOT_SUPPORTED;
            slot = i;
        }
    }
    return ERROR_SUCCESS;
}
bool sameInput(const InputBindingEntry& a, const InputBindingEntry& b) noexcept {
    return a.hold == b.hold && a.keys[0].mouse == b.keys[0].mouse && a.keys[0].key == b.keys[0].key &&
        a.keys[0].modifier == b.keys[0].modifier;
}
CampaignScanRegistration registration;
std::atomic<uint32_t> fault{};
std::atomic<bool> active{}, added{};
std::atomic<int> squadKey{-1}, scanKey{-1}, lastSimulation{-1};
std::atomic<uint64_t> updates{};
template<class T> bool read(uintptr_t address, T& out) noexcept {
    SIZE_T got{};
    return address >= 65536 &&
        ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &out, sizeof(out), &got) &&
        got == sizeof(out);
}
bool simulationPermitted(uint32_t simulation) noexcept {
    if (simulation <= 1) return true;
    return simulation == 2 &&
        CoopBridgeHasActiveEndpoint();
}
bool eligible(unsigned char* image, uintptr_t input, bool enabled) {
    if (!enabled || !image) return false;
    uint32_t index{}; uintptr_t tls{}, game{};
    if (!read(reinterpret_cast<uintptr_t>(image + 0x5f1d56c), index) || index >= 64 ||
        !read(__readgsqword(0x58) + 8 * index, tls) || !tls ||
        !read(tls + 0x15a0, game) || !game) return false;
    uint32_t mode{}, simulation{}, map{}, context{};
    int stackCount{};
    uintptr_t activeMap{};
    if (!read(game + 8, mode) || mode != 1 || !read(game + 12, simulation)) return false;
    lastSimulation.store(static_cast<int>(simulation), std::memory_order_relaxed);
    if (!simulationPermitted(simulation) || !read(game + 0x3603c, map) || !CampaignHasRoute(map)) return false;
    // Native generic context0 and Spartan context5 both use Gameplay. Menus,
    // downed/respawn and higher-priority UI stacks must retain native routing.
    if (!read(reinterpret_cast<uintptr_t>(image + 0x598c3fc), context) || (context != 0 && context != 5) ||
        !read(reinterpret_cast<uintptr_t>(image + 0x59b4420), stackCount) || stackCount != 1 ||
        !read(reinterpret_cast<uintptr_t>(image + 0x59b4428), activeMap) ||
        activeMap != reinterpret_cast<uintptr_t>(image + Gameplay)) return false;
    uintptr_t local{};
    reinterpret_cast<void(__fastcall*)(int, uintptr_t*)>(image + 0x942120)(0, &local);
    return local && local == input;
}
void update(unsigned char* image, uintptr_t input, bool enabled) {
    auto& gameplay = *reinterpret_cast<InputBindingMap*>(image+Gameplay);
    auto& vehicle = *reinterpret_cast<InputBindingMap*>(image+Vehicle);
    const auto permitted = eligible(image,input,enabled);
    const auto error = MaintainCampaignScanBinding(gameplay,vehicle,permitted,registration,
        reinterpret_cast<RegisterScanBinding>(image+0x869260));
    fault.store(error); active.store(permitted && !error); added.store(owns(gameplay,registration));
    int squad{-1}, scan{-1};
    squadKey.store(!find(gameplay,5,38,squad) && squad >= 0 ? gameplay.entries[squad].keys[0].key : -1);
    scanKey.store(!find(gameplay,5,18,scan) && scan >= 0 ? gameplay.entries[scan].keys[0].key : -1);
}
}
DWORD MaintainCampaignScanBinding(InputBindingMap& gameplay, const InputBindingMap& vehicle, bool enabled,
    CampaignScanRegistration& r, RegisterScanBinding registrar) noexcept {
    if (!enabled) { remove(gameplay,r); return ERROR_SUCCESS; }
    int existing{-1}, source{-1};
    auto error = find(gameplay,5,18,existing);
    if (error) { remove(gameplay,r); return error; }
    // A profile-provided tracking entry is authoritative, including custom
    // on-foot/vehicle differences. Never replace or duplicate it.
    if (existing >= 0 && !owns(gameplay,r)) { r = {}; return ERROR_SUCCESS; }
    error = find(vehicle,6,18,source);
    if (error || source < 0) { remove(gameplay,r); return error ? error : ERROR_NOT_FOUND; }
    const auto& binding = vehicle.entries[source];
    const bool owned = owns(gameplay,r);
    for (int i = 0; i < gameplay.count; ++i) {
        if (owned && i == r.slot) continue;
        const auto& e = gameplay.entries[i]; if (!e.valid) continue;
        for (int j = 0; j < e.keyCount; ++j)
            if (e.keys[j].mouse == binding.keys[0].mouse && e.keys[j].key == binding.keys[0].key) {
                remove(gameplay,r);
                return ERROR_ALREADY_ASSIGNED;
            }
    }
    if (owned && sameInput(gameplay.entries[r.slot],binding)) return ERROR_SUCCESS;
    remove(gameplay,r);
    if (gameplay.count == 116) return ERROR_INSUFFICIENT_BUFFER;
    if (!registrar) return ERROR_INVALID_PARAMETER;
    const auto next = gameplay.count; const auto before = gameplay.entries[next]; const auto& key = binding.keys[0];
    auto* result = registrar(&gameplay,0,18,0,key.mouse,static_cast<unsigned>(key.key),key.modifier,binding.hold,1);
    if (result != &gameplay.entries[next] || gameplay.count != next+1 || !result->valid || result->fixed != 1 ||
        result->index != next || result->callback || result->keyCount != 1 || result->actionCount != 1 ||
        result->actions[0].context != 0 || result->actions[0].analog || result->actions[0].action != 18 || !sameInput(*result,binding)) {
        gameplay.entries[next] = before; gameplay.count = next; return ERROR_INVALID_DATA;
    }
    r.slot = next; r.previous = before; r.registered = *result; return ERROR_SUCCESS;
}
DWORD PrepareCampaignScanInput(unsigned char* image) noexcept {
    if (!image) return ERROR_INVALID_PARAMETER;
    // PE identity, registrar, input getter and keyboard call are checked by the
    // adjoining downed input prepare in the same installation transaction.
    const unsigned char query[]{0xba,0x12,0,0,0,0x48,0x8d,0x8b,0x80,0x04,0,0,0xe8,0x22,0x79,0x5f,0xff};
    const unsigned char command[]{0x41,0x81,0x4e,0x2c,0,0,0,0x04};
    return !memcmp(image+0x134aa7d,query,sizeof(query)) && !memcmp(image+0x134aac0,command,sizeof(command))
        ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
}
void UpdateCampaignScanInput(unsigned char* image, uintptr_t input, bool enabled) noexcept {
    updates.fetch_add(1,std::memory_order_relaxed);
    __try { update(image,input,enabled); }
    __except(EXCEPTION_EXECUTE_HANDLER) {
        fault.store(GetExceptionCode()); active.store(false); added.store(false); squadKey.store(-1); scanKey.store(-1);
        __try { remove(*reinterpret_cast<InputBindingMap*>(image+Gameplay),registration); }
        __except(EXCEPTION_EXECUTE_HANDLER) {}
    }
}
std::string CampaignScanInputEvidence() {
    std::ostringstream out;
    out << "{\"source\":\"native-profile\",\"fallback\":\"vehicle.spartan_tracking\",\"active\":" << (active.load()?"true":"false")
        << ",\"temporaryScanAdded\":" << (added.load()?"true":"false") << ",\"squadAction\":38,\"scanAction\":18,\"squadNativeKey\":"
        << squadKey.load() << ",\"scanNativeKey\":" << scanKey.load() << ",\"fault\":" << fault.load()
        << ",\"updates\":" << updates.load() << ",\"simulation\":" << lastSimulation.load()
        << ",\"gameplayVerified\":false}"; return out.str();
}
}
