#pragma once
#include <windows.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include "DisplayContext.h"
#include "DisplaySites.h"
#include <cmath>
#include <intrin.h>
#include <limits>
namespace asar::display {
struct DisplayValues {
 float fov=78; volatile LONG fovReads=0,fovWrites=0,presentHits=0;
 uint64_t property=0,profileType=0;uint32_t initThread=0,lastEnum=0;
 volatile LONG saveError=0,clockHits=0;uint32_t lastMicroseconds=0;
 wchar_t configPath[32768]{};
 volatile LONG periodWrites=0,periodErrors=0,cinematicHits=0;
};
inline DisplayValues DisplayState;
inline bool highFrameRate=false;
// Frame pacing for the launcher's 120/144/180 FPS options. Forge's metronome paces the main loop, but the render thread
// draws at its own rate (GPU load, G-Sync, driver frame caps) and drops main-loop frames it cannot draw in time; the
// next picture then advances two steps at once, which shows as small jumps while turning. The main loop therefore
// waits until the frame before the one it just finished has been presented, so it never runs ahead of the screen.
// If presentation stalls (loading, minimised), the wait gives up after 20 ms and pauses pacing for a quarter of a second.
struct FramePacing{volatile LONG64 presents=0;int64_t produced=0;uint64_t resumeAt=0;volatile LONG waits=0,timeouts=0;};
inline FramePacing Pacing;
inline uint64_t(*clock)()=nullptr;
inline void presented(){InterlockedIncrement64(&Pacing.presents);WakeByAddressAll(const_cast<LONG64*>(&Pacing.presents));}
inline bool pace(){
 auto&p=Pacing;LONG64 shown=p.presents;p.produced=p.produced+1>shown?p.produced+1:shown;
 if(shown>=p.produced-1)return false;
 auto now=GetTickCount64();if(now<p.resumeAt){p.produced=shown+1;return false;}
 LARGE_INTEGER frequency{},start{},current{};QueryPerformanceFrequency(&frequency);QueryPerformanceCounter(&start);InterlockedIncrement(&p.waits);
 while(shown<p.produced-1){
  QueryPerformanceCounter(&current);
  if((current.QuadPart-start.QuadPart)*50>=frequency.QuadPart){p.resumeAt=now+250;p.produced=shown+1;InterlockedIncrement(&p.timeouts);break;}
  WaitOnAddress(const_cast<LONG64*>(&p.presents),&shown,sizeof(shown),1);shown=p.presents;
 }
 return true;
}
// Forge stores FramerateLimit as 1 = 60 FPS and 2 = 30 FPS; the launcher adds 3 = 144, 4 = 180 and 5 = 120. The menu
// script saves its 1-based row as the value, so the rows list the rates in ascending order and the property maps them.
constexpr int RowLimits[]={0,2,1,5,3,4},LimitRows[]={0,2,1,4,5,3};
inline bool extended(int option){return highFrameRate && option>=3 && option<=5;}
constexpr int OptionRate(int option) noexcept {
 switch(option) {
 case 2: return 30;
 case 3: return 144;
 case 4: return 180;
 case 5: return 120;
 default: return 60;
 }
}
constexpr uint64_t SimulationPeriod(int option, int mode, bool extensionEnabled) noexcept {
 if(mode==0 && extensionEnabled && option>=3 && option<=5)
  return 1'000'000 / static_cast<uint64_t>(OptionRate(option));
 return mode==1 && option==2 ? 33333 : 16666;
}

inline constexpr int Rates120[]{60, 90, 120}, Rates144[]{60, 72, 90, 120, 144}, Rates180[]{60, 90, 120, 144, 180};
constexpr std::span<const int> AdaptiveRates(int option) noexcept {
 switch(option) {
 case 3: return Rates144;
 case 4: return Rates180;
 case 5: return Rates120;
 default: return {};
 }
}
struct AdaptiveSampleInput {
 uint64_t nowUs;
 int64_t presents;
 int32_t elapsedTicks;
 uint32_t pacingTimeouts;
 int option, mode;
 float workMs;
};
struct AdaptiveStepPolicy {
 static constexpr uint64_t WindowUs=500'000, WarmupUs=1'000'000, MaxWindowUs=750'000, LongPauseUs=2'000'000;
 static constexpr uint64_t ProbeUs=4'000'000, StableUs=6'000'000, FirstBackoffUs=5'000'000, MaxBackoffUs=30'000'000;
 uint64_t windowUs=0, readyAtUs=0, promotedAtUs=0, backoffUs=0, retryAtUs=0, stableUs=0;
 int64_t windowPresents=0;
 uint32_t windowTimeouts=0, windowSteps=0, changes=0;
 size_t index=0;
 int lastOption=0, lastElapsed=-1, lowStreak=0, highStreak=0;
 double lowFpsSum=0;
 bool inCinematic=false, probing=false, warming=false;

 void beginWindow(const AdaptiveSampleInput& in) noexcept {
  windowUs=in.nowUs;windowPresents=in.presents;windowTimeouts=in.pacingTimeouts;windowSteps=0;
 }
 int Update(const AdaptiveSampleInput& in) noexcept {
  const auto rates=AdaptiveRates(in.option);
  if(rates.empty()){lastOption=0;return OptionRate(in.option);}
  const bool rewound=in.elapsedTicks>=0 && lastElapsed>=0 && in.elapsedTicks<lastElapsed;
  const bool clockRewound=in.nowUs<windowUs;
  const auto span=clockRewound ? 0 : in.nowUs-windowUs;
  const bool reset=in.option!=lastOption || rewound || (!inCinematic && in.mode==0 && span>LongPauseUs);
  if(reset){
   const auto previousChanges=changes;
   *this={};changes=previousChanges;
   lastOption=in.option;index=rates.size()-1;
  }
  if(in.elapsedTicks>=0)lastElapsed=in.elapsedTicks;
  const int active=rates[index];
  if(reset || clockRewound || inCinematic || in.mode!=0){
   beginWindow(in);
   lowStreak=highStreak=0;lowFpsSum=0;stableUs=0;
   if(clockRewound){probing=false;retryAtUs=in.nowUs+backoffUs;}
   warming=true;readyAtUs=in.nowUs+WarmupUs;inCinematic=in.mode!=0;
   return active;
  }
  if(warming){
   beginWindow(in);
   warming=in.nowUs<readyAtUs;
   return active;
  }
  ++windowSteps;
  if(span<WindowUs)return active;
  const auto steps=windowSteps;
  const auto presents=in.presents-windowPresents;
  const bool dirty=span>MaxWindowUs || in.pacingTimeouts!=windowTimeouts || presents<(steps+1)/2;
  beginWindow(in);
  if(dirty){lowStreak=highStreak=0;lowFpsSum=0;stableUs=0;return active;}

  const double fps=static_cast<double>(std::min<int64_t>(steps,presents))*1e6/static_cast<double>(span);
  const bool full=fps>=active*0.98;
  stableUs=probing && full ? stableUs+span : 0;
  if(stableUs>=StableUs){backoffUs=retryAtUs=0;probing=false;}
  if(fps<active*0.95){
   highStreak=0;lowFpsSum+=fps;
   if(++lowStreak<3)return active;
   const double safe=lowFpsSum/lowStreak*0.96;
   lowStreak=0;lowFpsSum=0;
   if(index==0)return active;
   do {--index;} while(index>0 && rates[index]>safe);
   if(probing && in.nowUs-promotedAtUs<ProbeUs){
    backoffUs=backoffUs ? std::min(backoffUs*2,MaxBackoffUs) : FirstBackoffUs;
    retryAtUs=in.nowUs+backoffUs;
   }
   probing=false;++changes;
  }else{
   lowStreak=0;lowFpsSum=0;
   if(!full || index+1==rates.size() || in.nowUs<retryAtUs ||
      (in.workMs>=0 && in.workMs>(1000.0/rates[index+1])*0.85)){
    highStreak=0;
   }else if(++highStreak==5){
    ++index;++changes;highStreak=0;stableUs=0;probing=true;promotedAtUs=in.nowUs;
   }
  }
  return rates[index];
 }
};
inline AdaptiveStepPolicy Adaptive;
inline std::atomic<bool> adaptiveStepEnabled{false};
inline std::atomic<int> ActiveRate{0};
inline std::atomic<uint32_t> AdaptiveChanges{0};

struct ClockSegment { int64_t startTick; double startSeconds; float secPerTick; };
#pragma warning(push)
#pragma warning(disable: 4324) // Intentional cache-line padding isolates the writer and publication.
class PiecewiseClock {
 struct Slot {
  std::atomic<int64_t> tick{0};
  std::atomic<double> seconds{0};
  std::atomic<float> step{0};
  ClockSegment load() const noexcept {
   return {tick.load(std::memory_order_relaxed),seconds.load(std::memory_order_relaxed),step.load(std::memory_order_relaxed)};
  }
  void store(ClockSegment segment) noexcept {
   tick.store(segment.startTick,std::memory_order_relaxed);
   seconds.store(segment.startSeconds,std::memory_order_relaxed);
   step.store(segment.secPerTick,std::memory_order_relaxed);
  }
 };
 static_assert(std::atomic<int64_t>::is_always_lock_free && std::atomic<double>::is_always_lock_free &&
               std::atomic<float>::is_always_lock_free && std::atomic<DWORD>::is_always_lock_free);
 static double convert(ClockSegment segment,double ticks) noexcept {
  return segment.startSeconds+(ticks-static_cast<double>(segment.startTick))*segment.secPerTick;
 }
public:
 static constexpr uint32_t kCapacity=256;
private:
 struct alignas(64) Publication {
  std::atomic<uint64_t> seq{0}, total{0};
  Slot latest;
 } published;
 static_assert(sizeof(Publication)==64);
 std::array<Slot,kCapacity-1> history{};
 alignas(64) std::atomic<DWORD> writer{0};
 int32_t lastElapsed=-1;
 float lastStep=0;
 void beginWrite() noexcept {
  published.seq.fetch_add(1,std::memory_order_relaxed);
  // Pair with the reader's acquire fence if it observes any new payload word.
  std::atomic_thread_fence(std::memory_order_release);
 }
 void endWrite() noexcept {published.seq.fetch_add(1,std::memory_order_release);}
public:
 alignas(64) std::atomic<uint32_t> adds{0};
 std::atomic<uint32_t> resets{0}, evictions{0};
 uint64_t sequence() const noexcept {return published.seq.load(std::memory_order_acquire);}
 uint32_t segments() const noexcept {
  return static_cast<uint32_t>(std::min<uint64_t>(published.total.load(std::memory_order_relaxed),kCapacity));
 }
 void noteStep(int32_t elapsed,float secPerTick) noexcept {
  if(elapsed<0 || !std::isfinite(secPerTick) || secPerTick<=0)return;
  const auto thread=GetCurrentThreadId();
  auto owner=writer.load(std::memory_order_relaxed);
  if(owner!=thread && (owner || !writer.compare_exchange_strong(owner,thread,std::memory_order_relaxed)))return;
  if(elapsed>=lastElapsed && secPerTick==lastStep){lastElapsed=elapsed;return;}

  const auto total=published.total.load(std::memory_order_relaxed);
  beginWrite();
  if(!total || elapsed<lastElapsed){
   published.latest.store({elapsed,static_cast<double>(elapsed)*secPerTick,secPerTick});
   published.total.store(1,std::memory_order_relaxed);
   if(total)resets.fetch_add(1,std::memory_order_relaxed);
  }else{
   const auto previous=published.latest.load();
   history[(total-1)%history.size()].store(previous);
   published.latest.store({elapsed,convert(previous,elapsed),secPerTick});
   published.total.store(total+1,std::memory_order_relaxed);
   if(total>=kCapacity)evictions.fetch_add(1,std::memory_order_relaxed);
   adds.fetch_add(1,std::memory_order_relaxed);
  }
  lastElapsed=elapsed;lastStep=secPerTick;
  endWrite();
 }
 float toSeconds(double ticks,float fallbackStep) const noexcept {
  for(int attempt=0;attempt<8;++attempt){
   const auto before=sequence();
   if(before&1){_mm_pause();continue;}
   const auto total=published.total.load(std::memory_order_relaxed);
   auto segment=published.latest.load();
   if(total>1 && ticks<static_cast<double>(segment.startTick)){
    uint64_t lo=total>kCapacity ? total-kCapacity : 0,hi=total-1;
    while(lo+1<hi){
     const auto mid=lo+(hi-lo)/2;
     if(ticks<static_cast<double>(history[mid%history.size()].tick.load(std::memory_order_relaxed)))hi=mid;
     else lo=mid;
    }
    segment=history[lo%history.size()].load();
   }
   std::atomic_thread_fence(std::memory_order_acquire);
   if(before==published.seq.load(std::memory_order_relaxed)){
    if(total)return static_cast<float>(convert(segment,ticks));
    break;
   }
  }
  return static_cast<float>(ticks*fallbackStep);
 }
 // Called by the installation transaction while the time adapters are unpublished.
 void clear() noexcept {
  published.total.store(0,std::memory_order_relaxed);published.latest.store({});
  for(auto& entry:history)entry.store({});
  published.seq.store(0,std::memory_order_relaxed);writer.store(0,std::memory_order_relaxed);
  lastElapsed=-1;lastStep=0;adds.store(0);resets.store(0);evictions.store(0);
 }
};
#pragma warning(pop)
inline PiecewiseClock VisualClock;
inline double RoundSimulationTicks(double ticks, bool useFixedStep) noexcept {
 return useFixedStep && ticks>=0 && ticks<INT32_MAX ? std::floor(ticks+0.5) : ticks;
}
constexpr uint32_t PeriodTable=0x3425078,MetronomeMode=0x5eb08b4;
constexpr uint32_t FullScreenFlag=0x50b3c9b;
inline float mapped(float value,const int* table){if(!std::isfinite(value) || value<1 || value>5)return value;int n=static_cast<int>(value);return value==static_cast<float>(n)?static_cast<float>(table[n]):value;}
inline void*(*framerateGet)(void*,void*)=nullptr;
inline void(*framerateSet)(void*,const void*)=nullptr;
inline void* GetFramerateRow(void* self,void* output){auto result=framerateGet(self,output);*static_cast<float*>(output)=mapped(*static_cast<float*>(output),LimitRows);return result;}
inline void SetFramerateRow(void* self,const void* value){
 unsigned char copy[12];memcpy(copy,value,sizeof(copy));const auto row=*reinterpret_cast<float*>(copy);
 if(*reinterpret_cast<uint16_t*>(copy+8)!=3 || !std::isfinite(row) || row<1 || row>(highFrameRate?5:2) || row!=std::floor(row))return;
 *reinterpret_cast<float*>(copy)=mapped(row,RowLimits);framerateSet(self,copy);
 const auto option=static_cast<int>(*reinterpret_cast<float*>(copy));DisplayState.lastEnum=static_cast<uint32_t>(option);
 wchar_t text[16];wsprintfW(text,L"%u",option==2?30u:option==3?144u:option==4?180u:option==5?120u:60u);
 if(DisplayState.configPath[0])DisplayState.saveError=WritePrivateProfileStringW(L"Campaign",L"FrameRate",text,DisplayState.configPath)?0:static_cast<LONG>(GetLastError());
}
inline uint64_t image=0;
inline uint64_t base(){return image;}

inline constexpr float QualityBudget60Hz = 16.667f;
inline constexpr uint32_t RenderFrameOption = 0x614194c;
inline int renderFrameOption() noexcept {
 return *reinterpret_cast<const volatile int32_t*>(base()+RenderFrameOption);
}

struct RenderFeedbackStats {
 std::atomic<int> frameOption{};
 std::atomic<float> throttleBudgetMs{};
 std::atomic<float> cpuThrottleMin{std::numeric_limits<float>::infinity()};
 std::atomic<float> gpuThrottleMin{std::numeric_limits<float>::infinity()};
 std::atomic<uint32_t> gpuQueueDepthMax{};
 std::atomic<uint64_t> throttleSamples{}, texDowngradeCalls{}, texDowngradeHits{};
 static_assert(std::atomic<int>::is_always_lock_free && std::atomic<float>::is_always_lock_free &&
               std::atomic<uint32_t>::is_always_lock_free && std::atomic<uint64_t>::is_always_lock_free);

 void sampleThrottle(float cpu, float gpu, uint32_t depth) noexcept {
  const auto recordMin=[](std::atomic<float>& minimum, float value) {
   if(!std::isfinite(value))return;
   auto previous=minimum.load(std::memory_order_relaxed);
   while(value<previous && !minimum.compare_exchange_weak(previous,value,std::memory_order_relaxed)){}
  };
  recordMin(cpuThrottleMin,cpu);
  recordMin(gpuThrottleMin,gpu);
  auto previous=gpuQueueDepthMax.load(std::memory_order_relaxed);
  while(depth>previous && !gpuQueueDepthMax.compare_exchange_weak(previous,depth,std::memory_order_relaxed)){}
  throttleSamples.fetch_add(1,std::memory_order_relaxed);
 }
};
inline RenderFeedbackStats RenderFeedback;
inline void ApplyRenderThrottleBudget(DisplayContext& context) noexcept {
 const auto option=static_cast<int>(context.R14);
 RenderFeedback.frameOption.store(option,std::memory_order_relaxed);
 // XMM10 is the native quality budget. The metronome owns the frame period.
 if(extended(option)){
  memcpy(&context.Xmm10.Low,&QualityBudget60Hz,sizeof(QualityBudget60Hz));
  RenderFeedback.throttleBudgetMs.store(QualityBudget60Hz,std::memory_order_relaxed);
 }
}
inline void FormatDisplayFeedback(char (&json)[384]) noexcept {
 constexpr auto relaxed=std::memory_order_relaxed;
 const auto cpu=RenderFeedback.cpuThrottleMin.load(relaxed),gpu=RenderFeedback.gpuThrottleMin.load(relaxed);
 sprintf_s(json,
  "{\"frameOption\":%d,\"throttleBudgetMs\":%.3f,\"throttleSamples\":%llu,\"cpuThrottleMin\":%.6g,\"gpuThrottleMin\":%.6g,"
  "\"gpuQueueDepthMax\":%u,\"texDowngradeCalls\":%llu,\"texDowngradeHits\":%llu}",
  RenderFeedback.frameOption.load(relaxed),RenderFeedback.throttleBudgetMs.load(relaxed),
  RenderFeedback.throttleSamples.load(relaxed),std::isfinite(cpu)?cpu:0.0f,std::isfinite(gpu)?gpu:0.0f,
  RenderFeedback.gpuQueueDepthMax.load(relaxed),
  RenderFeedback.texDowngradeCalls.load(relaxed),RenderFeedback.texDowngradeHits.load(relaxed));
}

struct FeedbackCadence {
 uint64_t lastUs{};
 uint32_t remainder{};
 int option{};

 int advance(int optionNow, uint64_t nowUs) noexcept {
  constexpr uint64_t resumeGapUs=250'000;
  const auto elapsed=nowUs-lastUs;
  if(optionNow!=option || nowUs<lastUs || elapsed>resumeGapUs){
   *this={nowUs,0,optionNow};
   return 1;
  }
  lastUs=nowUs;
  // Integer remainder retains the exact 60 Hz phase between real render calls.
  const auto units=elapsed*60+remainder;
  remainder=static_cast<uint32_t>(units%1'000'000);
  return static_cast<int>(units/1'000'000);
 }
};
inline int feedbackSteps(FeedbackCadence& cadence) noexcept {
 const auto option=renderFrameOption();
 if(!extended(option)){
  cadence={};
  return 1;
 }
 return cadence.advance(option,clock());
}
inline void __fastcall lightBudgetFeedback(int count) noexcept {
 static thread_local FeedbackCadence cadence;
 const auto native=reinterpret_cast<void(__fastcall*)(int)>(base()+LightFeedbackCall.target);
 for(auto steps=feedbackSteps(cadence);steps>0;--steps)native(count);
}
inline void __fastcall shadowBudgetFeedback(int count,float multiplier) noexcept {
 static thread_local FeedbackCadence cadence;
 const auto native=reinterpret_cast<void(__fastcall*)(int,float)>(base()+ShadowFeedbackCall.target);
 for(auto steps=feedbackSteps(cadence);steps>0;--steps)native(count,multiplier);
}
inline unsigned char __fastcall observeTextureDowngrade(void* stream) noexcept {
 const auto native=reinterpret_cast<unsigned char(__fastcall*)(void*)>(base()+TextureDowngradeCall.target);
 RenderFeedback.texDowngradeCalls.fetch_add(1,std::memory_order_relaxed);
 const auto result=native(stream);
 if(result)RenderFeedback.texDowngradeHits.fetch_add(1,std::memory_order_relaxed);
 return result;
}
inline DWORD PrepareDisplayFeedback(unsigned char* candidate, NativePatchSet& patches, void (*dispatchEntry)()) {
 if(const auto error=PrepareDisplayContextSite(candidate,patches,ThrottleSample,dispatchEntry))return error;
 if(const auto error=patches.Redirect(candidate+LightFeedbackCall.rva,LightFeedbackCall.expected,
    reinterpret_cast<const void*>(&lightBudgetFeedback),true))return error;
 if(const auto error=patches.Redirect(candidate+ShadowFeedbackCall.rva,ShadowFeedbackCall.expected,
    reinterpret_cast<const void*>(&shadowBudgetFeedback),true))return error;
 return patches.Redirect(candidate+TextureDowngradeCall.rva,TextureDowngradeCall.expected,
    reinterpret_cast<const void*>(&observeTextureDowngrade),true);
}
// This thread's game_time block (ticks per second as a word at +4, seconds per tick at +8) and the cinematic clock
// Forge's show update reads (0x728430 -> +0x2C2B8 by 0x727FD0: elapsed ticks at +8, show index word at +0xC, -1 when
// no show runs, frames per second at +0x20); nullptr when this thread has none.
inline unsigned char* forgeTime(){
 auto slots=reinterpret_cast<uint64_t*>(__readgsqword(0x58));if(!slots)return nullptr;
 auto slot=slots[*reinterpret_cast<uint32_t*>(base()+0x5f1d56c)];if(!slot)return nullptr;
 auto time=*reinterpret_cast<unsigned char**>(slot+0x1538);return time && *time?time:nullptr;
}
inline unsigned char* forgeShowClock(){
 auto slots=reinterpret_cast<uint64_t*>(__readgsqword(0x58));if(!slots)return nullptr;
 auto slot=slots[*reinterpret_cast<uint32_t*>(base()+0x5f1d56c)];if(!slot)return nullptr;
 auto shows=*reinterpret_cast<unsigned char**>(slot+0x1c8);return shows?shows+0x2c2b8:nullptr;
}
inline unsigned char*(*gameTime)()=forgeTime;
inline unsigned char*(*showClock)()=forgeShowClock;
inline int ticksPerSecond(const unsigned char* time){return time?*reinterpret_cast<const int16_t*>(time+4):0;}
constexpr uint32_t ForgeGameSeconds=0x131a770, ForgeTickSeconds=0x131a220;
inline int32_t elapsedTicks(const unsigned char* time) noexcept {return *reinterpret_cast<const int32_t*>(time+0xc);}
inline float secondsPerTick(const unsigned char* time) noexcept {return *reinterpret_cast<const float*>(time+8);}
inline float shaderSeconds() noexcept {
 if(const auto time=gameTime())return VisualClock.toSeconds(static_cast<float>(elapsedTicks(time)),secondsPerTick(time));
 return reinterpret_cast<float(*)()>(base()+ForgeGameSeconds)();
}
inline float renderSeconds(float ticks) noexcept {
 if(const auto time=gameTime())return VisualClock.toSeconds(ticks,secondsPerTick(time));
 return reinterpret_cast<float(*)(float)>(base()+ForgeTickSeconds)(ticks);
}
inline bool AdaptiveStepRequested(bool extensionEnabled) noexcept {
 wchar_t value[2]{};
 return extensionEnabled && GetEnvironmentVariableW(L"ASARNEXUS_ADAPTIVE_STEP",value,2)==1 && value[0]==L'1';
}
struct AdaptiveClockCall {uint32_t rva,target;std::array<unsigned char,5> expected;};
inline constexpr AdaptiveClockCall AdaptiveClockCalls[]{
 {0x156e819,ForgeGameSeconds,{0xe8,0x52,0xbf,0xda,0xff}},
 {0x76a7cc,ForgeTickSeconds,{0xe8,0x4f,0xfa,0xba,0x00}},
 {0x7a1dc2,ForgeTickSeconds,{0xe8,0x59,0x84,0xb7,0x00}},
 {0x15e25cf,ForgeGameSeconds,{0xe8,0x9c,0x81,0xd3,0xff}},
 {0x1564032,ForgeGameSeconds,{0xe8,0x39,0x67,0xdb,0xff}},
 {0x158b843,ForgeGameSeconds,{0xe8,0x28,0xef,0xd8,0xff}},
 {0x15e2950,ForgeTickSeconds,{0xe8,0xcb,0x78,0xd3,0xff}},
};
inline DWORD PrepareAdaptiveClockCalls(unsigned char* candidate,NativePatchSet& patches,bool enabled) {
 if(!enabled)return ERROR_SUCCESS;
 for(const auto& site:AdaptiveClockCalls){
  std::array<unsigned char,5> actual{};
  if(!ReadProcessMemory(GetCurrentProcess(),candidate+site.rva,actual.data(),actual.size(),nullptr) ||
     actual!=site.expected || actual[0]!=0xe8)return ERROR_REVISION_MISMATCH;
  int32_t relative;memcpy(&relative,actual.data()+1,sizeof(relative));
  if(static_cast<int64_t>(site.rva)+static_cast<int64_t>(actual.size())+relative!=site.target)
   return ERROR_REVISION_MISMATCH;
 }
 for(const auto& site:AdaptiveClockCalls){
  const auto hook=site.target==ForgeGameSeconds ? reinterpret_cast<const void*>(&shaderSeconds) :
                                                 reinterpret_cast<const void*>(&renderSeconds);
  if(const auto error=patches.Redirect(candidate+site.rva,site.expected,hook,true))return error;
 }
 return ERROR_SUCCESS;
}
inline float AdaptiveWorkMs() noexcept {
 // Only the GPU query result excludes CPU pacing and Present wall-clock time.
 __try {
  const float ms=*reinterpret_cast<const volatile float*>(base()+0x6075f98);
  return std::isfinite(ms) && ms>=0 && ms<1000 ? ms : -1.0f;
 } __except(EXCEPTION_EXECUTE_HANDLER) {
  return -1.0f;
 }
}
// Preserve durations expressed in native play (60 Hz) or cinematic (30 Hz) ticks.
constexpr int ScaleNativeTicks(int count, int ticks, int mode) noexcept {
 const int native=mode==1 ? 30 : 60;
 if(ticks<=native || count<=0)return count;
 const auto scaled=(static_cast<int64_t>(count)*ticks+native-1)/native;
 return static_cast<int>(std::min<int64_t>(scaled,INT32_MAX));
}
inline int nativeTicks(int count,int ticks){
 return ScaleNativeTicks(count,ticks,*reinterpret_cast<const int*>(base()+MetronomeMode));
}
// Audio carries sub-millisecond time between samples of the same show's position.
struct ShowTiming {
 uint64_t synced=0;
 int32_t heard=0;
 double carry=0;
};
inline thread_local ShowTiming Show;
// Forge packs each event's start and end waits into two 14-bit fields.
constexpr int ShowEvents=(0x2b450-0x1f450)/0x18;
struct EventWaits{uint32_t rest[ShowEvents][2]{};bool any=false;volatile LONG capped=0;};
inline thread_local EventWaits Waits;
inline uint32_t* showEvent(unsigned char* shows,uint64_t state){
 auto first=reinterpret_cast<uint64_t>(shows+0x1f450);if(state<first || (state-first)%0x18 || (state-first)/0x18>=ShowEvents)return nullptr;
 return Waits.rest[(state-first)/0x18];
}
constexpr uint32_t MaxEventWait=0x3fff;
constexpr uint32_t StoreEventWait(uint32_t ticks,uint32_t& remaining) noexcept {
 if(static_cast<int32_t>(ticks)<0){remaining=0;return ticks;}
 const auto stored=std::min(ticks,MaxEventWait);
 remaining=ticks-stored;
 return stored;
}
constexpr uint32_t RefillEventWait(uint32_t ticks,uint32_t& remaining) noexcept {
 const auto moved=std::min(MaxEventWait-ticks,remaining);
 remaining-=moved;
 return ticks+moved;
}
inline uint32_t capWait(uint64_t state,int field,uint32_t ticks){
 auto shown=showClock();auto rest=shown?showEvent(shown-0x2c2b8,state):nullptr;
 uint32_t spare{};
 auto& remaining=rest?rest[field]:spare;
 const auto stored=StoreEventWait(ticks,remaining);
 if(remaining){
  Waits.any=Waits.any || rest!=nullptr;
  InterlockedIncrement(&Waits.capped);
 }
 return stored;
}
inline uint32_t waitField(uint32_t value,int field){return field?value>>18:value>>4&MaxEventWait;}
inline uint32_t withWait(uint32_t value,int field,uint32_t ticks){return field?(value&0x3ffff)|ticks<<18:(value&~0x3fff0u)|ticks<<4;}
inline void refillEvents(unsigned char* shows){
 if(!Waits.any)return;
 const int count=*reinterpret_cast<const int32_t*>(shows+0x2b450);
 bool any=false;
 for(int i=0;i<ShowEvents;++i)for(int field:{0,1}){
  auto& rest=Waits.rest[i][field];if(!rest)continue;
  auto& state=*reinterpret_cast<uint32_t*>(shows+0x1f450+i*0x18);
  const uint32_t left=waitField(state,field);
  if(i>=count || !(state&(field?8:4)) || !left){rest=0;continue;}
  state=withWait(state,field,RefillEventWait(left,rest));
  any=any || rest!=0;
 }
 Waits.any=any;
}
inline void* GetCampaignFov(void*,void* output){
 auto p=(unsigned char*)output;
 // Match the native scalar getter's new GenericValue initialization.
 *(uint64_t*)p=0;*(uint32_t*)(p+8)=0xffff0003;
 *(float*)p=DisplayState.fov;InterlockedIncrement(&DisplayState.fovReads);return output;
}
inline void SetCampaignFov(void*,const void* value){
 if(*reinterpret_cast<const uint16_t*>(static_cast<const unsigned char*>(value)+8)!=3)return;
 float f=*(const float*)value;if(!std::isfinite(f))return;
 f=floorf(f+0.5f);if(f<60)f=60;if(f>120)f=120;
 DisplayState.fov=f;*(float*)(base()+0x590e210)=f;
 InterlockedIncrement(&DisplayState.fovWrites);
 wchar_t text[16];wsprintfW(text,L"%u",(unsigned)f);
 DisplayState.saveError=WritePrivateProfileStringW(L"Campaign",L"FieldOfView",text,DisplayState.configPath)?0:(LONG)GetLastError();
}
// The period table is read-only data; the page is writable only for the 8-byte store. On failure the entry keeps
// its value and Forge keeps its own rate.
inline bool writePeriod(uint64_t* entry,uint64_t period){
 DWORD old=0,unused=0;if(!VirtualProtect(entry,8,PAGE_READWRITE,&old))return false;
 InterlockedExchange64(reinterpret_cast<volatile LONG64*>(entry),static_cast<LONG64>(period));return VirtualProtect(entry,8,old,&unused)!=0;
}
// Quantize only the event timer. Effect movement still receives the native simulation step.
constexpr uint32_t EffectStep=0x597a1d4;
struct EffectClock {
 double pendingSteps=0;
 float timerStep=1.0f/60;
};
inline EffectClock Effects;
inline float AdvanceEffectTimer(EffectClock& state,bool fixedRate,float tick) noexcept {
 if(!fixedRate || !(tick>0 && tick<1)){
  state.pendingSteps=0;
  return tick;
 }
 state.pendingSteps+=static_cast<double>(tick)*60;
 // The native tick is a float. Allow its rounding error at a whole 60 Hz boundary.
 constexpr auto tickTolerance=4*std::numeric_limits<float>::epsilon();
 const auto complete=std::floor(state.pendingSteps+tickTolerance);
 state.pendingSteps=std::max(0.0,state.pendingSteps-complete);
 return static_cast<float>(complete/60);
}
inline bool(*eventTimer)(uint32_t,float)=nullptr;
inline bool effectTimer(uint32_t effect,float){return eventTimer(effect,Effects.timerStep);}

// Sample the engine's effect below the tangent asymptote, then project onto the requested FOV.
constexpr float WidenSafe=1.4835299f,WidenLowest=0.017453292f,WidenWidest=2.6179938f;
inline float(*forgeWiden)(int,void*,void*,float)=nullptr;
inline float widenedFov(int player,void* observer,void* effects,float fov){
 if(!forgeWiden)return fov;
 if(!(fov>WidenSafe))return forgeWiden(player,observer,effects,fov);
 const auto reference=forgeWiden(player,observer,effects,WidenSafe);
 return std::clamp((reference/WidenSafe)*fov,WidenLowest,WidenWidest);
}
// Not in Forge's own full screen (window or borderless, composed by DWM): any wait for presentation made the main loop
// and the render thread take turns, so the main loop only waits for the render thread to take the last frame it
// published. Frame owner 4's manager keeps the index published at +0xA8 and the index taken at +0xAC. Unpaced, the main
// loop ran ahead of a slow render thread after every load and published frames that were never drawn; Forge then cycled
// a fourth game-state copy, and a frame drawn from it after it sat unused for 10-20 ticks showed the screen fade of that
// many ticks earlier (the picture flickered darker while it faded in at 180, never at 60, where steps equal frames).
// The wait gives up after 20 ms (loading) and then pauses for a quarter of a second.
constexpr uint32_t FrameOwnerRva=0x5903280, FramePublishedOffset=0xa8, FrameTakenOffset=0xac;
struct FollowClock{volatile LONG follows=0,timeouts=0;volatile LONG64 resumeAt=0;};
inline FollowClock Follow;
inline bool follow(){
 if(!image)return false;
 const auto read=[&](int32_t& published,int32_t& taken){
  published=*reinterpret_cast<const volatile int32_t*>(base()+FrameOwnerRva+FramePublishedOffset);
  taken=*reinterpret_cast<const volatile int32_t*>(base()+FrameOwnerRva+FrameTakenOffset);
 };
 int32_t published{},taken{};read(published,taken);
 if(published==-1 || published==taken)return false;
 const auto now=static_cast<int64_t>(GetTickCount64());
 if(now<static_cast<int64_t>(InterlockedCompareExchange64(&Follow.resumeAt,0,0)))return false;
 LARGE_INTEGER frequency{},start{},current{};
 QueryPerformanceFrequency(&frequency);QueryPerformanceCounter(&start);
 InterlockedIncrement(&Follow.follows);
 for(;;){
  SwitchToThread();
  read(published,taken);
  if(published==-1 || published==taken)return true;
  QueryPerformanceCounter(&current);
  if((current.QuadPart-start.QuadPart)*50>=frequency.QuadPart){
   InterlockedExchange64(&Follow.resumeAt,now+250);InterlockedIncrement(&Follow.timeouts);return true;
  }
 }
}
inline void dispatch(DisplayContext* c){
 auto a=c->Rip;auto&s=DisplayState;
 if(a==base()+ThrottleBudgetSite){
  ApplyRenderThrottleBudget(*c);
  c->Rdi=(uint64_t)(int64_t)*(int32_t*)(c->Rcx+8);c->Rcx=DisplayStack(*c)+0xd0;c->Rip=a+12;return;
 }
 if(a==base()+ThrottleSampleSite){
  const auto* timer=reinterpret_cast<const unsigned char*>(c->Rbx);
  if(extended(renderFrameOption()) && c->Rbx==*reinterpret_cast<const uintptr_t*>(base()+0x6075f70)){
   RenderFeedback.sampleThrottle(*reinterpret_cast<const float*>(timer+0x14),
    *reinterpret_cast<const float*>(timer+0x18),*reinterpret_cast<const uint32_t*>(timer+0x2c));
  }
  c->Rax=static_cast<uint64_t>(*reinterpret_cast<const int32_t*>(timer+0x128));
  c->Rip=a+7;return;
 }
 if(a==base()+0x155f483){
  // Original cmp/jg assumes that every value above 1 means 30 FPS.
  int option=*(int*)(c->Rcx+0xac);
  if(extended(option)){*(unsigned char*)(base()+0x614168a)=0;c->Rip=base()+0x155f4f1;}
  else c->Rip=base()+(option>1?0x155f4ea:0x155f48c);
  // Both original paths overwrite flags before using them.
  return;
 }
 if(a==base()+0xad5217){
  // The metronome step has just read its period (RDI) from the table. The table follows the option here, once per
  // step on the main loop's thread; a changed entry applies to this step's wait and from the next step to the
  // simulation. Forced 30 Hz steps (33333 without the table) keep their period.
  int option=*(int*)(base()+0x614194c),mode=*(int*)(base()+MetronomeMode);
  uint64_t wanted[]={SimulationPeriod(option,0,highFrameRate),SimulationPeriod(option,1,highFrameRate)};
  if(adaptiveStepEnabled.load(std::memory_order_acquire)){
   if(extended(option)){
    const auto time=gameTime();
    const auto timeouts=static_cast<uint32_t>(ReadNoFence(&Pacing.timeouts))+static_cast<uint32_t>(ReadNoFence(&Follow.timeouts));
    const auto playRate=Adaptive.Update({c->Rax,ReadNoFence64(&Pacing.presents),time ? elapsedTicks(time) : -1,
                                         timeouts,option,mode,AdaptiveWorkMs()});
    // The policy remembers the play rate through cinematics. Only the play row uses it.
    wanted[0]=1'000'000/static_cast<uint64_t>(playRate);
    if(AdaptiveChanges.load(std::memory_order_relaxed)!=Adaptive.changes)
     AdaptiveChanges.store(Adaptive.changes,std::memory_order_relaxed);
   }else Adaptive.lastOption=0;
   const auto rate=static_cast<int>(1'000'000/wanted[mode==1]);
   if(ActiveRate.load(std::memory_order_relaxed)!=rate)ActiveRate.store(rate,std::memory_order_release);
  }
  for(int m=0;m<2;++m){
   auto entry=reinterpret_cast<uint64_t*>(base()+PeriodTable+16*m);
   const auto previous=*entry;
   if(previous==wanted[m])continue;
   if(!writePeriod(entry,wanted[m])){InterlockedIncrement(&s.periodErrors);continue;}
   if(m==mode && c->Rdi==previous && previous!=33333)c->Rdi=wanted[m];
   InterlockedIncrement(&s.periodWrites);
  }
  if(extended(option) && (mode==0 || mode==1) && c->Rdi==wanted[mode]){
   s.lastMicroseconds=(uint32_t)c->Rdi;InterlockedIncrement(&s.clockHits);
   // RAX holds the metronome's current time; refresh it after waiting so its deadline and elapsed time stay real.
   if(*(volatile unsigned char*)(base()+FullScreenFlag)) { if(pace() && clock)c->Rax=clock(); }
   // A window or borderless swap cannot be waited for without making the two threads take turns; the render thread
   // taking the published frame is what the main loop must not run ahead of.
   else if(follow() && clock)c->Rax=clock();
  }
  c->Rcx=__readgsqword(0x58);c->Rip=a+9;return;
 }
 if(a==base()+0x131aed2){
  // Ticks this step = truncated (rate x speed x elapsed + carried remainder), with the remainder carried on. With one
  // tick per frame the sum hovers around 1, so truncation turns a frame that came a little early into 0 ticks and the
  // next into 2, and an input press seen in the empty step can be lost (Shift). The extended options round instead:
  // the carried remainder stays within half a tick either way, so game time keeps the wall clock.
  double ticks;memcpy(&ticks,&c->Xmm1.Low,8);
  int option=*(int*)(base()+0x614194c);
  ticks=RoundSimulationTicks(ticks,extended(option));
  c->R8=static_cast<uint32_t>(_mm_cvttsd_si32(_mm_set_sd(ticks)));
  const auto time=reinterpret_cast<const unsigned char*>(c->Rdx);
  if(adaptiveStepEnabled.load(std::memory_order_acquire) && time)
   VisualClock.noteStep(elapsedTicks(time),secondsPerTick(time));
  if(!(c->Rsi&0xff)){
   const auto limit=static_cast<int32_t>(c->Rcx);
   c->Rcx=static_cast<uint32_t>(nativeTicks(limit,ticksPerSecond(time)));
  }
  if(auto shown=showClock())refillEvents(shown-0x2c2b8);
  c->Rip=a+5;return;
 }
 if(a==base()+0x776edb){
  // movss [0x597A1D4],xmm6: xmm6 stays the tick's length for the rest of the update.
  float tick;memcpy(&tick,&c->Xmm6.Low,4);*(float*)(base()+EffectStep)=tick;Effects.timerStep=AdvanceEffectTimer(Effects,extended(*(int*)(base()+0x614194c)),tick);
  c->Rip=a+8;return;
 }
 if(a==base()+0x71cfa6){
  // Forge advances a cinematic only while the simulation runs 30 ticks per second; the launcher's cinematics
  // run at their own rate in the cinematic mode. Play keeps the original test, so other rates still skip as before.
  int ticks=(int)(uint32_t)c->Rax;bool play=ticks==30 || (ticks>0 && *(int*)(base()+MetronomeMode)==1);
  if(ticks!=30)InterlockedIncrement(&s.cinematicHits);
  // Both targets overwrite the flags before reading them.
  c->Rip=play?a+9:base()+0x71d4c0;return;
 }
 if(a==base()+0x71ce94){
  // cmp byte [rsi+34h],1 / jne: a type 1 show without flag 8 of +0x38 gets frame fraction 0 (0x71CEA4). XMM2 is the
  // floored frame, EDX the same as an integer.
  auto show=reinterpret_cast<const unsigned char*>(c->Rsi);bool type=show[0x34]==1;
  auto time=gameTime();int rate=ticksPerSecond(time);
  if(type && !((*reinterpret_cast<const uint32_t*>(show+0x38)>>8)&1) && rate>30){
   float fraction=0;
   if(auto shown=showClock();shown && *reinterpret_cast<const int16_t*>(shown+0xc)!=-1){
    float frame=static_cast<float>(*reinterpret_cast<const int32_t*>(shown+8))**reinterpret_cast<const float*>(time+8)**reinterpret_cast<const float*>(shown+0x20);
    fraction=frame-static_cast<float>(static_cast<int32_t>(c->Rdx));fraction=fraction>0?fraction<0.999f?fraction:0.999f:0;
   }
   memcpy(&c->Xmm2.Low,&fraction,4);c->Rip=base()+0x71ceb4;return;
  }
  // Only the jne reads these flags.
  c->EFlags=type?c->EFlags|0x40:c->EFlags&~uint64_t(0x40);c->Rip=type?a+6:base()+0x71cea9;return;
 }
 if(a==base()+0x71cb4f){
  // A show with a sound advances by the sound's play position (ms, [rsp+80h]) instead of the step's ticks: the gain
  // since [rdi+18h] becomes rounded ticks, and the part that did not fit is carried by moving [rdi+18h] back by it as
  // whole milliseconds. The dropped fraction leans one way, and at 100+ steps a second the show fell 3-6% behind its
  // sound (lips and subtitles late against the voice). Above 30 ticks the carry is kept exactly here instead.
  auto show=c->Rdi;auto& last=*reinterpret_cast<int32_t*>(show+0x18);int32_t heard=*reinterpret_cast<const int32_t*>(DisplayStack(*c)+0x80);int rate=ticksPerSecond(gameTime());
  if(rate>30){
   if(Show.synced!=show || Show.heard!=last)Show.carry=0;
   double ms=static_cast<double>(static_cast<int64_t>(heard)-last)+Show.carry;double rounded=floor(ms*rate/1000+0.5);int ticks=rounded>INT32_MAX?INT32_MAX:rounded>0?static_cast<int>(rounded):0;
   Show.carry=ms-ticks*1000.0/rate;last=heard;Show.synced=show;Show.heard=heard;
   c->Rbx=static_cast<uint32_t>(ticks);c->Rip=base()+0x71cba2;return;
  }
  memcpy(reinterpret_cast<void*>(DisplayStack(*c)+0x40),&c->Xmm6,16);c->Rip=a+5;return;
 }
 if(a==base()+0x71f69d){
  // The show clock's frame (0x71F610) tail-jumps to floorf for the same type 1 shows. Its other callers animate the
  // characters, vehicles and props of the shot with it as a float, so above 30 ticks they get the whole time too;
  // otherwise they would step at 30 Hz against the smooth camera. The frame is already in XMM0, the stack is restored.
  // Original instruction at 0x71f69d is E9 10 D5 33 02 -> target RVA 0x71f69d + 5 + 0x0233d510 = 0x2a5cbb2 (floorf).
  if(ticksPerSecond(gameTime())>30){c->Rip=reinterpret_cast<uintptr_t>(&AsarDisplayReturn);}
  else c->Rip=base()+0x2a5cbb2;
  return;
 }
 // The waits before a show plays, counted in ticks of the current rate (the next instructions overwrite the flags):
 // 300 ticks for its zone set to load before it starts anyway (0x71D16F, "Show %s timed out waiting to load zone
 // set."), and at least 120 ticks for clients to load its resources (0x71D392, 0x71E5E5).
 if(a==base()+0x71d16f){
  bool waiting=*reinterpret_cast<const int32_t*>(c->Rdi+0x20)<=nativeTicks(300,ticksPerSecond(gameTime()));
  c->Rip=base()+(waiting?0x71d4ae:0x71d17c);return;
 }
 if(a==base()+0x71d392){
  bool waiting=*reinterpret_cast<const int32_t*>(c->Rdi+0x30)<nativeTicks(120,ticksPerSecond(gameTime()));
  c->Rip=base()+(waiting?0x71d4ae:0x71d39c);return;
 }
 if(a==base()+0x71e5e5){
  bool waiting=*reinterpret_cast<const int32_t*>(c->Rbx+0x30)<nativeTicks(120,ticksPerSecond(gameTime()));
  c->Rip=base()+(waiting?0x71e6e0:0x71e5ef);return;
 }
 // An event's wait in ticks (EAX, plus EBX where Forge adds it) about to be stored in the state at RDI: start field
 // (and eax,3FFFh / add eax,ebx), end field (mov ecx,[rdi] / add eax,ebx / lea ecx,[rax+rbx]). The next instructions
 // overwrite the flags.
 if(a==base()+0x7203f2){c->Rax=capWait(c->Rdi,0,static_cast<uint32_t>(c->Rax))&0x3fff;c->Rip=a+5;return;}
 if(a==base()+0x72051c){c->Rax=static_cast<uint32_t>(capWait(c->Rdi,0,static_cast<uint32_t>(c->Rax+c->Rbx))<<4);c->Rip=a+5;return;}
 if(a==base()+0x72046e || a==base()+0x720564){
  c->Rax=capWait(c->Rdi,1,static_cast<uint32_t>(c->Rax));c->Rcx=*reinterpret_cast<const uint32_t*>(c->Rdi)&0x3ffff;c->Rip=a+8;return;
 }
 if(a==base()+0x7205c1){c->Rax=static_cast<uint32_t>(capWait(c->Rdi,1,static_cast<uint32_t>(c->Rax+c->Rbx))<<18);c->Rip=a+5;return;}
 if(a==base()+0x720610){c->Rcx=static_cast<uint32_t>(capWait(c->Rdi,1,static_cast<uint32_t>(c->Rax+c->Rbx))<<18);c->Rip=a+6;return;}
 return;
}
 }
