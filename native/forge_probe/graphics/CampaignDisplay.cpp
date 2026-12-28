#include "CampaignDisplay.h"
#include "GraphicsSettingsDispatch.h"
#include "DisplayTiming.h"
#include "DisplaySites.h"
#include "DisplayProfile.h"
#include "ScreenModePolicy.h"
#include <atomic>
#include <array>
#include <sstream>
#include <vector>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Foundation.h>
#include "NativeDisplayWindow.h"

namespace {
asar::DisplayOptions options;
std::atomic<uint32_t> phase{},fault{},installed{};
std::atomic<bool> windowFallback{};
uintptr_t scriptRoot{},scriptBefore{};
uint32_t scriptBytes{};
std::vector<unsigned char> script;
using namespace asar::display;
using Present = unsigned char(__fastcall*)(void*,uint32_t,void*);
Present present{};
unsigned char __fastcall presentFrame(void* renderer,uint32_t interval,void* state) {
    const auto error=GetLastError();
    if (extended(static_cast<int>(interval))) { interval=1;InterlockedIncrement(&DisplayState.presentHits); }
    SetLastError(error);const auto result=present(renderer,interval,state);const auto after=GetLastError();
    presented();SetLastError(after);return result;
}
uint64_t propertyType(uint32_t id,const char* name) {
    const auto manager=*reinterpret_cast<uint64_t*>(base()+0x6222428);
    const auto typeId=*reinterpret_cast<uint32_t*>(base()+id);
    if(!manager || typeId>4096) return 0;
    auto type=*reinterpret_cast<uint64_t*>(*reinterpret_cast<uint64_t*>(manager+0x48)+typeId*8ull);
    return type && !strcmp(*reinterpret_cast<const char**>(type+0x60),name)?type:0;
}
uint64_t property(uint64_t type,const char* name) {
    const auto begin=*reinterpret_cast<uint64_t**>(type+8),end=*reinterpret_cast<uint64_t**>(type+16);
    if(end<begin || end-begin>512) return 0;
    for(auto p=begin;p!=end;++p)if(!strcmp(*reinterpret_cast<const char**>(*p+8),name))return *p;
    return 0;
}
void initializeProperties() {
    auto type=propertyType(0x6417b24,"PlayerProfile");
    auto system=propertyType(0x6417ba0,"System");
    if(!type || !system) {fault=ERROR_NOT_READY;return;}
    auto limit=property(type,"FramerateLimit"),fov=property(type,"CampaignFieldOfView");
    if(!limit || *reinterpret_cast<uint64_t*>(limit+0x40)!=base()+0x1f81350 ||
        *reinterpret_cast<uint64_t*>(limit+0x48)!=base()+0x1f83950) {fault=ERROR_REVISION_MISMATCH;return;}
    // Check both types before publishing any new property. Existing FOV is
    // reused only if it is already this adapter's numeric property.
    if(fov && (*reinterpret_cast<void**>(fov+0x40)!=reinterpret_cast<void*>(&GetCampaignFov) ||
        *reinterpret_cast<void**>(fov+0x48)!=reinterpret_cast<void*>(&SetCampaignFov))) {fault=ERROR_ALREADY_EXISTS;return;}
    if(!property(system,"IsFullscreen")) {fault=ERROR_REVISION_MISMATCH;return;}
    const auto result=screen::registerProperty(base());if(result) {fault=static_cast<uint32_t>(result);return;}
    if(!fov) {
        fov=reinterpret_cast<uint64_t(*)(size_t)>(base()+0x1c8b430)(0x50);
        if(!fov) {fault=ERROR_NOT_ENOUGH_MEMORY;return;}
        reinterpret_cast<void(*)(uint64_t,const char*,int,int)>(base()+0x1e11050)(fov,"CampaignFieldOfView",1,3);
        *reinterpret_cast<uint64_t*>(fov)=base()+0x3842b50;
        *reinterpret_cast<void**>(fov+0x40)=reinterpret_cast<void*>(&GetCampaignFov);
        *reinterpret_cast<void**>(fov+0x48)=reinterpret_cast<void*>(&SetCampaignFov);
        reinterpret_cast<void(*)(uint64_t,uint64_t)>(base()+0x1f32f50)(type,fov);
    }
    framerateGet=reinterpret_cast<decltype(framerateGet)>(base()+0x1f81350);
    framerateSet=reinterpret_cast<decltype(framerateSet)>(base()+0x1f83950);
    *reinterpret_cast<void**>(limit+0x40)=reinterpret_cast<void*>(&GetFramerateRow);
    *reinterpret_cast<void**>(limit+0x48)=reinterpret_cast<void*>(&SetFramerateRow);
    DisplayState.property=fov;DisplayState.profileType=type;DisplayState.initThread=GetCurrentThreadId();
    *reinterpret_cast<float*>(base()+0x590e210)=DisplayState.fov;
    alignas(8) unsigned char value[16]{};
    const float setting=options.frameRate==30?2.f:options.frameRate==144?3.f:options.frameRate==180?4.f:options.frameRate==120?5.f:1.f;
    memcpy(value,&setting,4);*reinterpret_cast<uint32_t*>(value+8)=0xffff0003;
    framerateSet(nullptr,value);DisplayState.lastEnum=static_cast<uint32_t>(setting);
    screen::choose(static_cast<screen::Mode>(options.screenMode));
    wchar_t text[16];wsprintfW(text,L"%u",static_cast<unsigned>(options.fieldOfView));
    if(!WritePrivateProfileStringW(L"Campaign",L"FieldOfView",text,DisplayState.configPath))DisplayState.saveError=static_cast<LONG>(GetLastError());
    wsprintfW(text,L"%u",options.frameRate);
    if(!WritePrivateProfileStringW(L"Campaign",L"FrameRate",text,DisplayState.configPath))DisplayState.saveError=static_cast<LONG>(GetLastError());
    screen::service();
}
void initializeCaught() noexcept {
    __try { initializeProperties(); }
    __except(EXCEPTION_EXECUTE_HANDLER) {fault=GetExceptionCode();}
}
void publishScript() noexcept {
    __try {
        if(*reinterpret_cast<uintptr_t*>(scriptRoot+20)!=scriptBefore || *reinterpret_cast<uint32_t*>(scriptRoot+44)!=scriptBytes) {fault=ERROR_REVISION_MISMATCH;phase=4;return;}
        *reinterpret_cast<uintptr_t*>(scriptRoot+20)=reinterpret_cast<uintptr_t>(script.data());
        *reinterpret_cast<uint32_t*>(scriptRoot+44)=static_cast<uint32_t>(script.size());MemoryBarrier();phase=3;
    } __except(EXCEPTION_EXECUTE_HANDLER) {fault=GetExceptionCode();phase=4;}
}
}

DWORD asar::ConfigureCampaignDisplay(const DisplayOptions& value) noexcept {
    if(installed.load() || phase.load())return ERROR_ALREADY_INITIALIZED;
    if(value.magic!=0x53445341 || value.version!=DisplayProtocolVersion || value.flags>1 ||
        (value.resolutionHeight!=0 && !display::IsPresetResolutionHeight(value.resolutionHeight)) ||
        !std::isfinite(value.fieldOfView) || value.fieldOfView<60 || value.fieldOfView>120 ||
        (value.frameRate!=30 && value.frameRate!=60 && value.frameRate!=120 && value.frameRate!=144 && value.frameRate!=180) ||
        value.screenMode>2 || (value.fullScreenKind!=1 && value.fullScreenKind!=2)) return ERROR_INVALID_PARAMETER;
    options=value;if(!(options.flags&1) && options.frameRate>60)options.frameRate=60;
    return 0;
}
DWORD asar::PrepareCampaignDisplay(unsigned char* candidate,NativePatchSet& patches) {
    if(!candidate)return ERROR_INVALID_PARAMETER;
    for(const auto& function:DisplayFunctionSignatures)
        if(memcmp(candidate+function.rva,function.bytes.data(),function.bytes.size()))return ERROR_REVISION_MISMATCH;
    const bool extendRate=(options.flags&1)!=0;
    const bool adaptive=AdaptiveStepRequested(extendRate);
    if(const auto e=PrepareAdaptiveClockCalls(candidate,patches,adaptive))return e;
    image=reinterpret_cast<uintptr_t>(candidate);highFrameRate=extendRate;
    DisplayState.fov=std::floor(options.fieldOfView+0.5f);
    screen::forgeImage=image;screen::State.full=image+screen::FullFlag;
    screen::State.selection=screen::forgeFull()?screen::FullScreen:screen::Window;
    screen::State.kind=static_cast<LONG>(options.fullScreenKind);
    screen::toggle=reinterpret_cast<decltype(screen::toggle)>(candidate+screen::Toggle);
    screen::tryEnter=reinterpret_cast<decltype(screen::tryEnter)>(candidate+screen::TryEnter);
    const unsigned char toggleCall[]{0xe8,0xc2,0x22,0,0},autoCall[]{0xe8,0x2d,0x45,0,0};
    if(auto e=patches.Redirect(candidate+0x60ff89,toggleCall,reinterpret_cast<void*>(&screen::ForgeRequest),true))return e;
    if(auto e=patches.Redirect(candidate+0x60d49e,autoCall,reinterpret_cast<void*>(&screen::ForgeAutoFull),true))return e;
    constexpr unsigned char widenCall[]{0xe8,0x19,0x82,0x0a,0x00};
    forgeWiden=reinterpret_cast<decltype(forgeWiden)>(candidate+0x79a140);
    if(auto e=patches.Redirect(candidate+0x6f1f22,widenCall,reinterpret_cast<void*>(&widenedFov),true))return e;
    if(!highFrameRate)return 0;
    // Each span is a complete instruction block independently decoded in IDA.
    // The adapters account for every overwritten instruction and branch.
    for(const auto& site:DisplayClockSites)
        if(auto e=PrepareDisplayContextSite(candidate,patches,site,&AsarDisplayContext))return e;
    if(const auto e=PrepareDisplayFeedback(candidate,patches,&AsarDisplayContext))return e;
    present=reinterpret_cast<Present>(candidate+0x155ca30);
    const unsigned char presentCall[]{0xe8,0x9b,0x17,0x03,0},timerCall[]{0xe8,0xa2,0x87,0,0};
    if(auto e=patches.Redirect(candidate+0x152b290,presentCall,reinterpret_cast<void*>(&presentFrame),true))return e;
    if(auto e=patches.Redirect(candidate+0x7776c9,timerCall,reinterpret_cast<void*>(&effectTimer),true))return e;
    asar::display::clock=reinterpret_cast<decltype(asar::display::clock)>(candidate+0x681eb0);
    eventTimer=reinterpret_cast<decltype(eventTimer)>(candidate+0x77fe70);
    adaptiveStepEnabled.store(adaptive,std::memory_order_release);
    return 0;
}
void asar::CommitCampaignDisplay() noexcept {installed=1;}
void asar::RollbackCampaignDisplay() noexcept {
    installed=0;
    adaptiveStepEnabled.store(false,std::memory_order_release);
    Adaptive={};ActiveRate.store(0);AdaptiveChanges.store(0);VisualClock.clear();
    highFrameRate=false;image=0;
}
DWORD asar::SetCampaignDisplayScript(uintptr_t root,uintptr_t original,uint32_t length,
    const unsigned char* replacement,uint32_t replacementLength) noexcept {
    if(!installed || phase || !root || !original || !replacement || !length || replacementLength>65536 || !replacementLength) return ERROR_INVALID_STATE;
    try {
        // Only the identity-verified luas 003d87f1 resolved by Bootstrap calls here.
        script.assign(replacement,replacement+replacementLength);scriptRoot=root;scriptBefore=original;scriptBytes=length;phase=1;return 0;
    } catch(...) {return ERROR_NOT_ENOUGH_MEMORY;}
}
void asar::ServiceCampaignDisplay() noexcept {
    if(installed && phase==3) {
        if(windowFallback.exchange(false))screen::choose(screen::Window);
        screen::service();
    }
    if(installed && phase==5) {
        switch(asar::display::EvaluateWindowResizeStep(
            asar::window::phase.load(),
            asar::window::fault.load(),
            *reinterpret_cast<const uint32_t*>(image+0x4857610),
            *reinterpret_cast<const uint32_t*>(image+0x4857614),
            options.resolutionHeight))
        {
        case asar::display::WindowResizeStep::Wait:
            return;
        case asar::display::WindowResizeStep::Publish:
            publishScript();
            return;
        case asar::display::WindowResizeStep::DeferToCurrentWindow:
            DisplayState.saveError=static_cast<LONG>(asar::window::fault.load());
            publishScript();
            return;
        case asar::display::WindowResizeStep::Fail:
            fault=asar::window::fault.load();phase=4;
            return;
        }
        return;
    }
    if(!installed || phase!=1)return;
    phase=2;
    try {
        const auto folder=winrt::Windows::Storage::ApplicationData::Current().LocalFolder();
        const auto directory=folder.Path()+L"\\AsarNexus";
        if(!CreateDirectoryW(directory.c_str(),nullptr) && GetLastError()!=ERROR_ALREADY_EXISTS) {fault=GetLastError();phase=4;return;}
        const auto path=directory+L"\\display.ini";wcscpy_s(DisplayState.configPath,path.c_str());screen::settingsFile=DisplayState.configPath;
        // Reuse game-side choices when launcher preferences have not changed.
        // An explicit launcher edit starts a new preference generation.
        wchar_t preference[160]{},saved[160]{};
        swprintf_s(preference,L"%u/%u/%.0f/%u/%u",options.flags,options.frameRate,options.fieldOfView,options.screenMode,options.fullScreenKind);
        GetPrivateProfileStringW(L"Campaign",L"LauncherPreference",L"",saved,160,path.c_str());
        if(!wcscmp(saved,preference)) {
            const auto fov=GetPrivateProfileIntW(L"Campaign",L"FieldOfView",static_cast<INT>(options.fieldOfView),path.c_str());
            const auto rate=GetPrivateProfileIntW(L"Campaign",L"FrameRate",options.frameRate,path.c_str());
            const auto mode=GetPrivateProfileIntW(L"Display",L"ScreenMode",options.screenMode,path.c_str());
            const auto kind=GetPrivateProfileIntW(L"Display",L"FullScreenKind",options.fullScreenKind,path.c_str());
            if(fov>=60 && fov<=120)options.fieldOfView=static_cast<float>(fov);
            if(rate==30 || rate==60 || (highFrameRate && (rate==120 || rate==144 || rate==180)))options.frameRate=rate;
            if(mode<=2)options.screenMode=mode;if(kind==1 || kind==2)options.fullScreenKind=kind;
        }
        DisplayState.fov=options.fieldOfView;screen::State.kind=static_cast<LONG>(options.fullScreenKind);
        if(!WritePrivateProfileStringW(L"Campaign",L"LauncherPreference",preference,path.c_str()))DisplayState.saveError=static_cast<LONG>(GetLastError());
    } catch(...) {fault=ERROR_PATH_NOT_FOUND;phase=4;return;}
    initializeCaught();
    if(fault) {phase=4;return;}
    if(options.resolutionHeight && screen::Desired()==screen::Window) {
        // The UWP view owns CoreWindow SizeChanged, swapchain resize and input
        // coordinates. Moving ApplicationFrameWindow alone leaves those stale.
        phase=5;asar::window::resize(options.resolutionHeight);return;
    }
    publishScript();
}
DWORD asar::RequestCampaignDisplayWindowFallback() noexcept {
    if(!installed || phase!=3)return ERROR_NOT_READY;
    windowFallback=true;return 0;
}
std::string asar::CampaignDisplayEvidence() {
    char feedback[384]{};
    FormatDisplayFeedback(feedback);
    std::ostringstream out;
    out<<"{\"phase\":"<<phase.load()<<",\"fault\":"<<fault.load()<<",\"installed\":"<<installed.load()
       <<",\"highFrameRate\":"<<(highFrameRate?"true":"false")<<",\"fov\":"<<DisplayState.fov
       <<",\"frameOption\":"<<DisplayState.lastEnum<<",\"clockHits\":"<<DisplayState.clockHits
       <<",\"periodErrors\":"<<DisplayState.periodErrors
       <<",\"adaptiveEnabled\":"<<(adaptiveStepEnabled.load(std::memory_order_acquire)?"true":"false")
       <<",\"adaptiveRate\":"<<ActiveRate.load(std::memory_order_relaxed)
       <<",\"adaptiveChanges\":"<<AdaptiveChanges.load(std::memory_order_relaxed)
       <<",\"adaptiveSegments\":"<<VisualClock.segments()
       <<",\"adaptiveEvictions\":"<<VisualClock.evictions.load(std::memory_order_relaxed)
       <<",\"adaptiveResets\":"<<VisualClock.resets.load(std::memory_order_relaxed)
       <<",\"renderFeedback\":"<<feedback
       <<",\"screenMode\":"<<screen::Desired()<<",\"screenShared\":"<<reinterpret_cast<uintptr_t>(&screen::State)
       <<",\"resolutionPhase\":"<<ObserveGraphicsResolution().phase<<",\"resolutionWidth\":"<<ObserveGraphicsResolution().width
       <<",\"resolutionHeight\":"<<ObserveGraphicsResolution().height
       <<",\"windowResizePhase\":"<<asar::window::phase.load()<<",\"windowResizeFault\":"<<asar::window::fault.load()
       <<",\"saveError\":"<<DisplayState.saveError<<",\"screenSaveError\":"<<screen::saveError
       <<"}";return out.str();
}
extern "C" void AsarDisplayDispatch(asar::DisplayContext* context) noexcept {
    // Faults retain their actual SEH code. Do not return to a guessed address
    // after a partial register edit; diagnostics receive the original exception.
    asar::display::dispatch(context);
}
