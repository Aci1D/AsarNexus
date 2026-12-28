#include "CampaignSpartanChoice.h"
#include "CampaignSelectionPolicy.h"
#include "CampaignBootstrap.h"
#include "NativePatchSet.h"
#include <atomic>
#include <array>
#include <cstdio>
#include <intrin.h>
#include <map>
#include <mutex>
#include <vector>

namespace {
unsigned char* image{};
std::atomic<bool> assets{};
using Entry=uintptr_t(__fastcall*)(uintptr_t);
std::atomic<bool> showing{};
std::mutex luaMutex;
std::map<uintptr_t,uint32_t> luaStates;
thread_local uintptr_t initializingSelection{};
thread_local bool gLoadingSelectionLuaTag{};
thread_local bool gPostUpdateSelectionVisible{};
void luaStatus(uintptr_t environment,uint32_t state) noexcept {
    try {
        std::lock_guard lock(luaMutex);
        if(!state){luaStates.erase(environment);return;}
        if(luaStates.size()>=32 && !luaStates.contains(environment))luaStates.clear();
        luaStates[environment]=state;
    }catch(...){}
}
void journal(uint32_t state,bool localEnabled,bool coopUiEnabled,bool observed) noexcept {
    static std::array<uint32_t,4> previous{UINT32_MAX,UINT32_MAX,UINT32_MAX,UINT32_MAX};
    const std::array<uint32_t,4> current{state,localEnabled,coopUiEnabled,observed};
    if(current==previous)return;previous=current;
    char text[256]{};
    const auto n=sprintf_s(text,
        "{\"event\":\"campaign.character-selection\",\"state\":%u,\"localEnabled\":%s,\"coopUiEnabled\":%s,\"screenObserved\":%s}",
        state,localEnabled?"true":"false",coopUiEnabled?"true":"false",observed?"true":"false");
    if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
}
template<class T>T get(uintptr_t at) noexcept { T v{};SIZE_T n{};if(at>=65536)ReadProcessMemory(GetCurrentProcess(),reinterpret_cast<void*>(at),&v,sizeof(v),&n);return n==sizeof(v)?v:T{}; }
uintptr_t at(uint32_t r) noexcept {return reinterpret_cast<uintptr_t>(image)+r;}
uintptr_t function(uint32_t r) noexcept {
    return at(r);
}
uintptr_t tls() noexcept {
    const auto i=get<uint32_t>(at(0x5f1d56c));return i<1088?get<uintptr_t>(__readgsqword(0x58)+i*8ull):0;
}
bool __fastcall loadSelectionLua(uintptr_t environment,uintptr_t tag) {
    const bool isSelectionTag = get<uint32_t>(tag + 8) == 0x0038341cu;
    const bool previous = gLoadingSelectionLuaTag;
    gLoadingSelectionLuaTag = isSelectionTag;
    struct Restore { bool previous; ~Restore() { gLoadingSelectionLuaTag = previous; } } restore{previous};
    const auto result=reinterpret_cast<bool(__fastcall*)(uintptr_t,uintptr_t)>(function(0x16eb860))(environment,tag);
    const auto error=GetLastError();
    luaStatus(environment,isSelectionTag?(result?1u:4u):0u);
    SetLastError(error);return result;
}
int __fastcall loadSelectionLuaBuffer(uintptr_t state, const char* buffer, size_t size, const char* name) {
    const auto original = reinterpret_cast<int(__fastcall*)(uintptr_t, const char*, size_t, const char*)>(function(0x7d7180));
    const auto incomingError = GetLastError();
    DWORD resultError{};
    const auto result = asar::LoadCharacterSelectionLuaBuffer(gLoadingSelectionLuaTag, buffer, size, [&](const char* selected) {
        SetLastError(incomingError);
        const auto loaded = original(state, selected, size, name);
        resultError = GetLastError();
        return loaded;
    });
    SetLastError(resultError);
    return result;
}
uintptr_t __fastcall initializeSelectionLua(uintptr_t environment) {
    const auto previous=initializingSelection;
    initializingSelection=asar::CampaignSelectionLuaStatus(environment)?environment:0;
    struct Restore {uintptr_t previous;~Restore(){initializingSelection=previous;}} restore{previous};
    return reinterpret_cast<uintptr_t(__fastcall*)(uintptr_t)>(function(0x16ec6f0))(environment);
}
bool __fastcall initializeSelectionCall(uintptr_t environment,int args,int results) {
    const auto result=reinterpret_cast<bool(__fastcall*)(uintptr_t,int,int)>(function(0x16ecdb0))(environment,args,results);
    const auto error=GetLastError();
    if(initializingSelection==environment)luaStatus(environment,result?2u:3u);
    SetLastError(error);return result;
}
const char* __fastcall selectionLuaError(uintptr_t state,uintptr_t slot,size_t* length) {
    const auto result=reinterpret_cast<const char*(__fastcall*)(uintptr_t,uintptr_t,size_t*)>(function(0x7cdec0))(state,slot,length);
    const auto error=GetLastError();
    // Forge formats this message and then discards it in a disabled native
    // logger. Retain it before its protected-call handler pops the Lua error.
    if(initializingSelection && state==get<uintptr_t>(initializingSelection+120) && result) {
        char text[2304]{};size_t n{};
        const char prefix[]="{\"event\":\"campaign.character-selection-lua-error\",\"message\":\"";
        memcpy(text,prefix,sizeof(prefix)-1);n=sizeof(prefix)-1;
        for(size_t i=0;i<512;++i) {
            const auto c=get<uint8_t>(reinterpret_cast<uintptr_t>(result)+i);if(!c)break;
            if(c=='"' || c=='\\'){text[n++]='\\';text[n++]=static_cast<char>(c);}
            else if(c<32){text[n++]=' ';}
            else text[n++]=static_cast<char>(c);
        }
        text[n++]='"';text[n++]='}';CampaignRecordTransition(text,static_cast<uint32_t>(n));
    }
    SetLastError(error);return result;
}
bool selectionScreen(uintptr_t screen) noexcept {
    const auto node=get<uintptr_t>(screen+248);
    return node && get<uint32_t>(node)==0x94ca9f21 && get<uint32_t>(node+52)==0x0038341b;
}
void setSelectionShowing(bool value) noexcept {
    showing.store(value, std::memory_order_release);
}
bool selectionManagerActive() noexcept {
    const auto manager = reinterpret_cast<uintptr_t(__fastcall*)()>(function(0x1324c80))();
    if (manager < 65536) return false;
    const auto vt = get<uintptr_t>(manager);
    const auto fn = vt >= 65536 ? get<uintptr_t>(vt + 0x118) : 0;
    return fn >= 65536 && reinterpret_cast<bool(__fastcall*)(uintptr_t)>(fn)(manager);
}
bool selectionKeyboardActive() noexcept {
    const bool assetsReady = assets.load(std::memory_order_acquire);
    const bool isShowing = showing.load(std::memory_order_acquire);
    const bool uiMountRequested = asar::CampaignSelectionUiMountRequested();
    if (!asar::ShouldAllowSelectionKeyboardUi(assetsReady, isShowing, uiMountRequested, true)) return false;
    return asar::ShouldAllowSelectionKeyboardUi(assetsReady, isShowing, uiMountRequested, selectionManagerActive());
}
// KeyboardUiTranslator (0x1C87EB0) calls 0x1DDBD50(user) at 0x1C8847A and
// early-exits when both 0x1DDBD50(user) != 0 and a networked session is active,
// dropping all keyboard->UI nav during co-op character_select. Return 0 while
// PlayerSelectionManager::vt+0x118 (0x1326810) reports active selection.
int __fastcall selectionKeyboardUiGate(int user) {
    const DWORD error = GetLastError();
    const bool allowKeyboardUi = selectionKeyboardActive();
    SetLastError(error);
    if (allowKeyboardUi) return 0;
    return reinterpret_cast<int(__fastcall*)(int)>(function(0x1ddbd50))(user);
}
// c_ui_input_manager::push_event (0x1C904E0) calls 0x6E5D80(userCtx, gamepad) at
// 0x1C90648; when it returns true (networked session && gamepad inactive),
// 0x1C90651..0x1C90665 drops buttonId 0..3 (Enter/NumpadEnter = 0, Escape = 1)
// and 8..11 before dispatching to c_wpf_screen::handle_input (0x160C820).
bool __fastcall selectionNetworkedButtonBlockGate(uintptr_t userCtx, uintptr_t gamepad) {
    const DWORD error = GetLastError();
    const bool allowKeyboardUi = selectionKeyboardActive();
    SetLastError(error);
    if (allowKeyboardUi) return false;
    return reinterpret_cast<bool(__fastcall*)(uintptr_t, uintptr_t)>(function(0x6e5d80))(userCtx, gamepad);
}
void __fastcall drawSelection(uintptr_t screen,uintptr_t renderContext,uint32_t pass,uintptr_t viewport,uintptr_t target,const uint32_t* flags) {
    reinterpret_cast<void(__fastcall*)(uintptr_t,uintptr_t,uint32_t,uintptr_t,uintptr_t,const uint32_t*)>(function(0x160ec90))(screen,renderContext,pass,viewport,target,flags);
    const auto error=GetLastError();
    static std::atomic<uintptr_t> previous{};
    if(selectionScreen(screen) && previous.exchange(screen)!=screen) {
        char text[256]{};const auto n=sprintf_s(text,"{\"event\":\"campaign.character-selection-draw\",\"screen\":%llu,\"flags\":%u,\"renderJob\":%u}",
            static_cast<unsigned long long>(screen),flags?*flags:0,get<uint32_t>(screen+768));
        if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
    }
    SetLastError(error);
}
uintptr_t __fastcall inputSelection(uintptr_t screen,uintptr_t input) {
    if (!selectionScreen(screen) || input < 65536) {
        return reinterpret_cast<uintptr_t(__fastcall*)(uintptr_t,uintptr_t)>(function(0x160c820))(screen,input);
    }
    auto event = get<asar::SelectionUiInputEvent>(input);
    const bool remapped = asar::RemapSelectionHorizontalInput(event);
    const auto result=reinterpret_cast<uintptr_t(__fastcall*)(uintptr_t,uintptr_t)>(function(0x160c820))(
        screen, remapped ? reinterpret_cast<uintptr_t>(&event) : input);
    const auto error=GetLastError();
    if(event.eventType!=19 && event.eventType!=20 && !(event.eventType == 13 && event.buttonId == 30)) {
        char text[280]{};
        const auto n=sprintf_s(
            text,
            "{\"event\":\"campaign.character-selection-input\",\"screen\":%llu,\"action\":%u,\"button\":%u,\"accepted\":%s}",
            static_cast<unsigned long long>(screen),
            event.eventType,
            event.buttonId,
            (result&255)?"true":"false");
        if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
    }
    SetLastError(error);return result;
}
// Do not turn a solo session into a network session. Only the selection
// manager call site receives the extra applicability result.
// Networked co-op (game+12 == 2) and EnableCoopSelectionUi (reserved == 2) must
// never enter localCampaign() so RequestPlayerSelectionDataChange stays native.
bool localCampaign() noexcept {
    if(!assets.load() || !asar::CampaignInGameSelectionRequested())return false;
    const auto t=tls(),game=get<uintptr_t>(t+0x15a0),pool=get<uintptr_t>(t+0x1560);
    if(!game || !pool || get<uint32_t>(game+8)!=1 || get<uint32_t>(game+12)>1)return false;
    const auto count=get<uint32_t>(pool+0x4c);const auto stride=get<uintptr_t>(pool+0x20),rows=get<uintptr_t>(pool+0x58);
    if(!rows || count>32 || stride!=0x5948)return false;
    unsigned live{};
    for(uint32_t i=0;i<count;++i) {
        const auto player=rows+i*stride;
        if(!get<uint16_t>(player) || (get<uint64_t>(player+8)&2))continue;
        if(i>=4 || !get<uint64_t>(player+16))return false;
        ++live;
    }
    return live==1;
}
bool __fastcall selectionApplicable() noexcept {
    return localCampaign() || reinterpret_cast<bool(__fastcall*)()>(function(0x1361050))();
}
bool __fastcall selectionVisible(uintptr_t manager) noexcept {
    if(localCampaign() && get<uint32_t>(manager+0x48)==1 && !get<uint8_t>(manager+0x65))return get<uint32_t>(manager+0x34)!=4;
    return reinterpret_cast<bool(__fastcall*)(uintptr_t)>(function(0x1326830))(manager);
}
char __fastcall requestSelection(uintptr_t manager,uint32_t user,const uint8_t* choice) {
    if(!localCampaign() || reinterpret_cast<bool(__fastcall*)()>(function(0x1361050))())
        return reinterpret_cast<char(__fastcall*)(uintptr_t,uint32_t,const uint8_t*)>(function(0x1326070))(manager,user,choice);
    // The Lua binding uses this virtual (manager+0x48). Forge's implementation
    // only submits a client-to-host network message (1361310/2135F760). Solo is
    // authoritative: publish through the same native host function used by
    // AssignHighlights, including its PlayerSelectionData/UI notifications.
    const auto phase=get<uint32_t>(manager+0x34);
    if(!choice || user>=4 || phase<3 || phase>5 || choice[0]<1 || choice[0]>2 || choice[1]>=4 || get<uint8_t>(manager+0x65))return false;
    for(uint32_t i=0;i<4;++i) {
        const auto player=reinterpret_cast<uintptr_t(__fastcall*)(uint32_t)>(function(0x133db80))(i);
        if(!player || (get<uint64_t>(player+8)&2) || !get<uint64_t>(player+16))continue;
        const auto state=get<uint8_t>(player+0x544a),slot=get<uint8_t>(player+0x544b);
        if(state<1 || state>2)return false;
        if(state==2 && choice[0]!=1)return false;
        if(state==1 && choice[0]==1 && slot==choice[1])return false;
        const auto result=reinterpret_cast<char(__fastcall*)(uintptr_t,uint32_t,uint8_t,int,bool)>(function(0x1326f80))(manager,i,choice[0],choice[1],true);
        char text[320]{};
        const auto n=sprintf_s(text,"{\"event\":\"campaign.character-selection-submit\",\"phase\":%u,\"player\":%u,\"requestedState\":%u,\"requestedSlot\":%u,\"state\":%u,\"slot\":%u}",
            phase,i,choice[0],choice[1],get<uint8_t>(player+0x544a),get<uint8_t>(player+0x544b));
        if(n>0)CampaignRecordTransition(text,static_cast<uint32_t>(n));
        return result;
    }
    return false;
}
uintptr_t __fastcall enterState(uintptr_t manager) {
    // State 3 normally takes an additional one-player shortcut. State 4 has
    // the same native UI setup without that shortcut; preserve the real state
    // exposed to the original Lua and restore it before returning.
    if(localCampaign() && get<uint32_t>(manager+0x34)==3 && get<uint32_t>(manager+0x48)==1 && !get<uint8_t>(manager+0x65)) {
        *reinterpret_cast<uint32_t*>(manager+0x34)=4;
        const auto result=reinterpret_cast<Entry>(function(0x1323310))(manager);
        if(get<uint32_t>(manager+0x34)==4) {
            *reinterpret_cast<uint32_t*>(manager+0x34)=3;
            // State 4 deliberately suppresses 1326830, so its native entry
            // omits the selection pause. Restore the state-3 side effect only
            // after the borrowed entry has returned. Native states 8/10 clear
            // this same reason through the existing selectionVisible hooks.
            if(selectionVisible(manager))
                reinterpret_cast<uintptr_t(__fastcall*)(bool,int)>(function(0x131aa10))(true,10);
        }
        return result;
    }
    return reinterpret_cast<Entry>(function(0x1323310))(manager);
}
void prepareAllocation(uintptr_t) {
    // The native allocator preserves confirmed selections (player +544A,
    // states 2..4). Apply the AI hero adaptation before allocation publishes
    // the selected roster, never after updateSelection has left state 7.
    if(localCampaign()) {
        for(uint32_t i=0;i<4;++i) {
            const auto player=reinterpret_cast<uintptr_t(__fastcall*)(uint32_t)>(function(0x133db80))(i);
            if(!player || (get<uint64_t>(player+8)&2) || !get<uint64_t>(player+16))continue;
            const auto state=get<uint8_t>(player+0x544a),slot=get<uint8_t>(player+0x544b);
            if(state>=2 && state<=4 && slot<4)asar::CampaignApplySelectedSpartan(slot);
        }
    }
}
void __fastcall updateSelection(uintptr_t manager) {
    const bool soloEnabled=localCampaign();
    if (!soloEnabled) {
        reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x1323770))(manager);
        return;
    }
    const auto state=get<uint32_t>(manager+0x34);
    // Native parent update resets this flag every tick. Set it before the
    // ready/countdown predicates run, allowing an AI to occupy the hero slot.
    if (!get<uint8_t>(manager+0x65) && state>=3 && state<=7)
        *reinterpret_cast<uint8_t*>(manager+0x55)=1;
    if(state==1 && get<uint32_t>(manager+0x48)==1 && !get<uint8_t>(manager+0x65) &&
       !get<uint32_t>(manager+0x50) && reinterpret_cast<bool(__fastcall*)(uintptr_t)>(function(0x13257b0))(manager)) {
        reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x1326360))(manager);
        const auto vt=get<uintptr_t>(manager);
        reinterpret_cast<void(__fastcall*)(uintptr_t,uint32_t)>(get<uintptr_t>(vt+0x120))(manager,3);
    } else {
        reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x1323770))(manager);
    }
    const auto current=get<uint32_t>(manager+0x34);
    const bool choosing = asar::CampaignSelectionVisible(current, get<uint8_t>(manager+0x65) != 0);
    bool observed{};
    if(choosing) {
        // In Solo the unoccupied main hero remains an AI squad member.
        *reinterpret_cast<uint8_t*>(manager+0x55)=1;
        // Observe on every tick: hosts can be rebuilt while loading a level.
        // Keep a hide obligation even while an asynchronous show is pending.
        setSelectionShowing(true);
        observed=CampaignShowCharacterSelection(true);
    } else if(showing.load(std::memory_order_acquire)) {
        if(CampaignShowCharacterSelection(false))setSelectionShowing(false);
    }
    journal(current, true, false, observed);
}

bool localPlayerSpawned() noexcept {
    const auto t = tls();
    if (!t) return false;
    const auto localUsers = get<uintptr_t>(t + 0x1530);
    const auto pool = get<uintptr_t>(t + 0x1560);
    if (!localUsers || !pool) return false;
    const auto datum = get<int32_t>(localUsers);
    if (datum == -1) return false;
    const auto idx = static_cast<uint16_t>(datum);
    const auto count = get<uint32_t>(pool + 0x4c);
    const auto stride = get<uintptr_t>(pool + 0x20);
    const auto rows = get<uintptr_t>(pool + 0x58);
    if (!rows || stride != 0x5948 || idx >= count || count > 32) return false;
    return get<uint8_t>(rows + static_cast<uintptr_t>(idx) * stride + 0x544a) == 4;
}

// Forge's PostWorldUIRender (0x15CF050) inverted X1 0x718E80 by running
// cinematic_render_fade (0x07290D0) after WPF buckets (4, 1) and (5, 1) on RT 5,
// painting opaque black over character_select. Restore exact X1 order in
// campaign only (0x1360FA0() != 0); pass through untouched outside campaign.
void __fastcall renderPostWorldUiFadeEarly() {
    reinterpret_cast<void(__fastcall*)()>(function(0x6e6a00))();
    const DWORD error = GetLastError();
    if (reinterpret_cast<bool(__fastcall*)()>(function(0x1360fa0))()) {
        reinterpret_cast<void(__fastcall*)()>(function(0x13a98c0))();
        if (const auto composer = reinterpret_cast<uintptr_t(__fastcall*)()>(function(0x727f90))())
            reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x7290d0))(composer);
        uint64_t viewport{};
        memcpy(&viewport, image + 0x61e6a94, sizeof(viewport));
        reinterpret_cast<void(__fastcall*)(uint64_t, uint64_t)>(function(0x152a3d0))(viewport, viewport);
    }
    SetLastError(error);
}

void __fastcall renderPostWorldUiFadeLate(uintptr_t composerGlobals) {
    const DWORD error = GetLastError();
    if (reinterpret_cast<bool(__fastcall*)()>(function(0x1360fa0))()) {
        SetLastError(error);
        return;
    }
    SetLastError(error);
    reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x7290d0))(composerGlobals);
}

bool __fastcall syncCoopSelectionVisibility(int user, int hideState) {
    if (hideState != 0 && gPostUpdateSelectionVisible) {
        const DWORD error = GetLastError();
        const bool suppress = asar::ShouldSuppressNativeSelectionHide(
            hideState,
            true,
            localCampaign(),
            assets.load(),
            asar::CampaignSelectionUiMountRequested(),
            reinterpret_cast<bool(__fastcall*)()>(function(0x1361050))());
        SetLastError(error);
        if (suppress) return false;
    }
    return reinterpret_cast<bool(__fastcall*)(int, int)>(function(0x1ddf970))(user, hideState);
}

void __fastcall postUpdateSelection(uintptr_t manager) {
    const DWORD preError = GetLastError();
    const bool solo = localCampaign();
    const bool coopUiEnabled = !solo && assets.load() && asar::CampaignSelectionUiMountRequested() &&
        reinterpret_cast<bool(__fastcall*)()>(function(0x1361050))();
    const bool visibleBefore = coopUiEnabled && asar::CampaignSelectionVisible(
        get<uint32_t>(manager + 0x34), get<uint8_t>(manager + 0x65) != 0, localPlayerSpawned());
    {
        const bool previousVisible = gPostUpdateSelectionVisible;
        gPostUpdateSelectionVisible = visibleBefore;
        struct Restore { bool previous; ~Restore() { gPostUpdateSelectionVisible = previous; } } restore{previousVisible};
        SetLastError(preError);
        reinterpret_cast<void(__fastcall*)(uintptr_t)>(function(0x1325590))(manager);
    }
    const DWORD lastError = GetLastError();
    if (!solo) {
        // The DS owns the replicated selection state and hero constraint.
        const auto current = get<uint32_t>(manager + 0x34);
        const bool resuming = get<uint8_t>(manager + 0x65) != 0;
        const bool spawned = localPlayerSpawned();
        bool observed = false;
        if (coopUiEnabled && asar::CampaignSelectionVisible(current, resuming, spawned)) {
            setSelectionShowing(true);
            observed = CampaignShowCharacterSelection(true);
        } else if (showing.load(std::memory_order_acquire) && CampaignShowCharacterSelection(false)) {
            setSelectionShowing(false);
        }
        if (coopUiEnabled || showing.load(std::memory_order_acquire)) journal(current, false, coopUiEnabled, observed);
    }
    SetLastError(lastError);
}
DWORD call(asar::NativePatchSet& p,uint32_t site,uint32_t target,const void* replacement) {
    std::array<unsigned char,5> bytes{0xe8};const auto delta=static_cast<int32_t>(target-site-5);memcpy(bytes.data()+1,&delta,4);
    return p.Redirect(image+site,bytes,replacement,true);
}
}
void asar::CampaignSelectionAssetsReady(bool ready) noexcept {assets.store(ready);}
bool asar::CampaignSelectionAssetsReady() noexcept {return assets.load();}
uintptr_t asar::CampaignEnterCharacterSelection(uintptr_t manager) {return enterState(manager);}
void asar::CampaignPrepareCharacterSelectionAllocation(uintptr_t manager) {prepareAllocation(manager);}
uint32_t asar::CampaignSelectionLuaStatus(uintptr_t environment) noexcept {
    try {std::lock_guard lock(luaMutex);const auto found=luaStates.find(environment);return found==luaStates.end()?0:found->second;}catch(...){return 0;}
}
DWORD asar::PrepareCampaignCharacterSelection(unsigned char* base,NativePatchSet& patches) noexcept {
    try {
        image=base;
        if(auto e=patches.Pointer(reinterpret_cast<void**>(base+0x35bfee8),base+0x1326070,reinterpret_cast<void*>(requestSelection)))return e;
        if(auto e=patches.Pointer(reinterpret_cast<void**>(base+0x36a4728),base+0x160ec90,reinterpret_cast<void*>(drawSelection)))return e;
        if(auto e=patches.Pointer(reinterpret_cast<void**>(base+0x36a4710),base+0x160c820,reinterpret_cast<void*>(inputSelection)))return e;
        if(auto e=call(patches,0x160d4b0,0x16eb860,reinterpret_cast<void*>(loadSelectionLua)))return e;
        if (auto e = call(patches, 0x16eb669, 0x7d7180, reinterpret_cast<void*>(loadSelectionLuaBuffer))) return e;
        if(auto e=call(patches,0x160d4c0,0x16ec6f0,reinterpret_cast<void*>(initializeSelectionLua)))return e;
        if(auto e=call(patches,0x16ec798,0x16ecdb0,reinterpret_cast<void*>(initializeSelectionCall)))return e;
        if(auto e=call(patches,0x16ecdf0,0x7cdec0,reinterpret_cast<void*>(selectionLuaError)))return e;
        // SpartanChoice owns the shared state entry and allocator CALLs;
        // it dispatches to this adapter only for the in-game selector.
        const std::array<unsigned char,9> prologue{0x40,0x57,0x48,0x83,0xec,0x30,0x8b,0x41,0x34};
        if(memcmp(base+0x1323310,prologue.data(),prologue.size()))return ERROR_REVISION_MISMATCH;
        if(auto e=call(patches,0x1326af6,0x1361050,reinterpret_cast<void*>(selectionApplicable)))return e;
        if(auto e=call(patches,0x1326e9c,0x1323770,reinterpret_cast<void*>(updateSelection)))return e;
        if (auto e = call(patches, 0x1326f21, 0x1325590, reinterpret_cast<void*>(postUpdateSelection))) return e;
        if (auto e = call(patches, 0x132561b, 0x1ddf970, reinterpret_cast<void*>(syncCoopSelectionVisibility))) return e;
        if (auto e = call(patches, 0x15cf20b, 0x6e6a00, reinterpret_cast<void*>(renderPostWorldUiFadeEarly))) return e;
        if (auto e = call(patches, 0x15cf255, 0x7290d0, reinterpret_cast<void*>(renderPostWorldUiFadeLate))) return e;
        if (auto e = call(patches, 0x1c8847a, 0x1ddbd50, reinterpret_cast<void*>(selectionKeyboardUiGate))) return e;
        if (auto e = call(patches, 0x1c90648, 0x6e5d80, reinterpret_cast<void*>(selectionNetworkedButtonBlockGate))) return e;
        for(auto site:{0x1323407u,0x1323459u,0x132356au})if(auto e=call(patches,site,0x1326830,reinterpret_cast<void*>(selectionVisible)))return e;
        return ERROR_SUCCESS;
    }catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
