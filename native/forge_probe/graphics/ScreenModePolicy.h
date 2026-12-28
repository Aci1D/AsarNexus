#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>

namespace asar::display::screen {
enum Mode : LONG { Window, FullScreen, Borderless };

struct ToggleChoice {
 Mode mode;
 bool useNativeToggle;
};

constexpr ToggleChoice ResolveToggle(Mode mode, Mode preferred, bool full) noexcept {
 if(!full)
  return {mode==Borderless ? Borderless : Window,true};
 if(mode==Borderless)
  return {Window,false};
 if(mode==Window && preferred==Borderless)
  return {Borderless,false};
 return {FullScreen,true};
}

// The follower owns the two acknowledgement fields. Requests to Forge stay in-process.
struct Shared {
 uint32_t magic=0x444d5341,version=1;
 volatile LONG64 selection=Window; // Low word is Mode, high word is the frame epoch.
 volatile LONG kind=FullScreen,requests=0;
 volatile LONG frameReady=0,frameFailed=0;
 uint64_t full=0;
 volatile LONG blocked=0;
 uint32_t reserved=0;
};
static_assert(sizeof(Shared)==48 && offsetof(Shared,selection)==8 &&
 offsetof(Shared,frameReady)==24 && offsetof(Shared,frameFailed)==28 && offsetof(Shared,full)==32);
inline Shared State;
inline std::mutex ModeLock;
inline const wchar_t* settingsFile=nullptr;
inline volatile LONG saveError{};
inline uint64_t forgeImage=0;
inline bool settingsDirty=true,requestNeeded=false;
inline LONG issued=-1;

constexpr uint32_t Toggle=0x612250,Request=0x610370,FullFlag=0x50b3c9b,PendingByte=0x50b38d0;
constexpr uint32_t TryEnter=0x6119d0;
inline void(*toggle)(void*,bool)=nullptr;
inline bool(*tryEnter)(void*)=nullptr;

inline bool forgeFull() {
 return *reinterpret_cast<const volatile unsigned char*>(forgeImage+FullFlag)!=0;
}
inline Mode Desired() {
 return static_cast<Mode>(static_cast<uint32_t>(InterlockedCompareExchange64(&State.selection,0,0)));
}
inline LONG FrameEpoch() {
 return static_cast<LONG>(static_cast<uint64_t>(State.selection)>>32);
}
constexpr bool FrameRestored(LONG epoch,LONG ready) noexcept {
 return epoch==ready;
}

inline void setMode(Mode mode,bool remember) {
 const Mode before=Desired();
 if(before==mode)return;
 if(remember && mode!=Window)State.kind=mode;
 auto epoch=static_cast<uint32_t>(FrameEpoch());
 if(before==Borderless || mode==Borderless){
  ++epoch;
  if(!epoch)++epoch;
 }
 InterlockedExchange64(&State.selection,static_cast<LONG64>(
  (static_cast<uint64_t>(epoch)<<32) | static_cast<uint32_t>(mode)));
 settingsDirty=true;
}

inline void choose(Mode mode) {
 const std::scoped_lock lock(ModeLock);
 setMode(mode,true);
 requestNeeded=true;
}

inline void service() {
 Mode mode;
 LONG kind;
 {
  const std::scoped_lock lock(ModeLock);
  mode=Desired();
  if(mode==Borderless && State.frameFailed==FrameEpoch()){
   setMode(Window,false);
   mode=Window;
   requestNeeded=true;
  }
  const bool full=mode==FullScreen;
  if(requestNeeded && (!full || FrameRestored(FrameEpoch(),State.frameReady)) &&
   !*reinterpret_cast<const volatile unsigned char*>(forgeImage+PendingByte)){
   requestNeeded=false;
   if(full!=forgeFull()){
    // A leaf exchange publishes the desired value and the pending flag in Forge's order.
    issued=full;
    reinterpret_cast<void(*)(bool)>(forgeImage+Request)(full);
    InterlockedIncrement(&State.requests);
   }
  }
  if(!settingsDirty || !settingsFile)return;
  settingsDirty=false;
  kind=State.kind;
 }
 wchar_t text[8];
 wsprintfW(text,L"%d",static_cast<int>(mode));
 if(!WritePrivateProfileStringW(L"Display",L"ScreenMode",text,settingsFile))saveError=static_cast<LONG>(GetLastError());
 wsprintfW(text,L"%d",static_cast<int>(kind));
 if(!WritePrivateProfileStringW(L"Display",L"FullScreenKind",text,settingsFile))saveError=static_cast<LONG>(GetLastError());
}

// Numeric System property. Forge's GenericValue stores its type word at +8.
inline void* GetScreenMode(void* output) {
 auto p=static_cast<unsigned char*>(output);
 *reinterpret_cast<uint64_t*>(p)=0;
 *reinterpret_cast<uint32_t*>(p+8)=0xffff0003;
 *reinterpret_cast<float*>(p)=Desired()==Borderless ? 2.0f : forgeFull() ? 1.0f : 0.0f;
 return output;
}
inline void SetScreenMode(const void* value) {
 auto p=static_cast<const unsigned char*>(value);
 const auto type=*reinterpret_cast<const uint16_t*>(p+8);
 const float mode=type==3 ? *reinterpret_cast<const float*>(p) : type==5 ? (*p ? 1.0f : 0.0f) : -1.0f;
 if(mode==0.0f || mode==1.0f || mode==2.0f)choose(static_cast<Mode>(mode));
}

inline void ForgeRequest(void* view,bool full) {
 bool apply;
 {
  const std::scoped_lock lock(ModeLock);
  const LONG previous=issued;
  issued=-1;
  if(previous==static_cast<LONG>(full)){
   // A newer choice can supersede a request already waiting in the native queue.
   apply=full==(Desired()==FullScreen);
  }else{
   const auto choice=ResolveToggle(Desired(),static_cast<Mode>(State.kind),full);
   setMode(choice.mode,true);
   apply=choice.useNativeToggle;
  }
  if(apply && full && !FrameRestored(FrameEpoch(),State.frameReady)){
   requestNeeded=true;
   apply=false;
  }
 }
 if(apply)toggle(view,full);
}

inline bool ForgeAutoFull(void* view) {
 {
  const std::scoped_lock lock(ModeLock);
  if(Desired()==Borderless || !FrameRestored(FrameEpoch(),State.frameReady)){
   InterlockedIncrement(&State.blocked);
   return false;
  }
 }
 const bool entered=tryEnter(view);
 if(entered){
  const std::scoped_lock lock(ModeLock);
  if(Desired()==Window)setMode(FullScreen,false);
  else if(Desired()==Borderless)requestNeeded=true;
 }
 return entered;
}

inline int registerProperty(uint64_t executable) {
 static constexpr char PropertyName[]="AsarDispMode";
 static_assert(sizeof(PropertyName)==sizeof("IsFullscreen"));
 auto manager=*reinterpret_cast<uint64_t*>(executable+0x6222428);
 auto typeId=*reinterpret_cast<uint32_t*>(executable+0x6417ba0);
 if(!manager || !typeId || typeId>4096)return ERROR_NOT_READY;
 auto type=*reinterpret_cast<uint64_t*>(*reinterpret_cast<uint64_t*>(manager+0x48)+typeId*8ull);
 if(!type)return ERROR_NOT_READY;
 auto begin=*reinterpret_cast<uint64_t**>(type+8),end=*reinterpret_cast<uint64_t**>(type+16);
 if(end<begin || end-begin>512)return ERROR_REVISION_MISMATCH;
 bool nativeProperty=false;
 for(auto p=begin;p!=end;++p){
  const auto name=*reinterpret_cast<const char**>(*p+8);
  if(!strcmp(name,PropertyName))
   return *reinterpret_cast<void**>(*p+0x40)==reinterpret_cast<void*>(&GetScreenMode) &&
    *reinterpret_cast<void**>(*p+0x48)==reinterpret_cast<void*>(&SetScreenMode) ? 0 : ERROR_ALREADY_EXISTS;
  if(!strcmp(name,"IsFullscreen"))
   nativeProperty=*reinterpret_cast<uint64_t*>(*p)==executable+0x38176a0 &&
    *reinterpret_cast<uint64_t*>(*p+0x40)==executable+0x1f97cb0 &&
    *reinterpret_cast<uint64_t*>(*p+0x48)==executable+0x1f97fb0;
 }
 if(!nativeProperty)return ERROR_REVISION_MISMATCH;
 const auto property=reinterpret_cast<uint64_t(*)(size_t)>(executable+0x1c8b430)(0x50);
 if(!property)return ERROR_NOT_ENOUGH_MEMORY;
 reinterpret_cast<uint64_t(*)(uint64_t,const char*,int,void*,void*)>(executable+0x1e10f60)
  (property,PropertyName,3,reinterpret_cast<void*>(GetScreenMode),reinterpret_cast<void*>(SetScreenMode));
 reinterpret_cast<void(*)(uint64_t,uint64_t)>(executable+0x1f32f50)(type,property);
 return 0;
}
}
