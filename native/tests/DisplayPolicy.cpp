#include "NativeTests.h"
#include "DisplayTiming.h"
#include "ForgeImageProfile.h"
#include "GraphicsSettingsDispatch.h"
#include "CampaignDisplay.h"
#include "CampaignMovieApi.h"
#include "NativePatchSet.h"
#include "ScreenModePolicy.h"
#include <algorithm>
#include <iterator>
#include <limits>
#include <memory>
#include <span>
#include <thread>
#include <vector>

using namespace asar::display;

// The native fixture inspects the continuation address without executing its assembly thunk.
extern "C" void AsarDisplayReturn() {}

namespace {
void testBinkOutputRectangle() {
    using asar::movie::FitOutputRectangle;
    asar::movie::OutputRectangle rectangle{};
    const auto matches = [&](float left, float right, float top, float bottom) {
        return fabsf(rectangle.left - left) < 1e-6f && fabsf(rectangle.right - right) < 1e-6f &&
            fabsf(rectangle.top - top) < 1e-6f && fabsf(rectangle.bottom - bottom) < 1e-6f;
    };
    check(FitOutputRectangle(1920, 1080, 1920, 1080, rectangle) && matches(0, 1, 0, 1),
        "a 1080p 16:9 movie fills a 1080p viewport");
    check(FitOutputRectangle(1920, 1080, 2560, 1440, rectangle) && matches(0, 1, 0, 1) &&
        FitOutputRectangle(1920, 1080, 3840, 2160, rectangle) && matches(0, 1, 0, 1),
        "the same movie fills 1440p and 4K viewports after a resolution change");
    check(FitOutputRectangle(1920, 1080, 3440, 1440, rectangle) && matches(440.f / 3440, 3000.f / 3440, 0, 1),
        "an ultrawide viewport centers the movie with equal side margins");
    check(FitOutputRectangle(1920, 800, 3840, 2160, rectangle) && matches(0, 1, 280.f / 2160, 1880.f / 2160),
        "a wider movie keeps its source aspect with equal top and bottom margins");
    check(FitOutputRectangle(1920, 1080, 1280, 720, rectangle) && matches(0, 1, 0, 1),
        "a small viewport scales the full movie down without clipping");
    check(!FitOutputRectangle(0, 1080, 3840, 2160, rectangle) &&
        !FitOutputRectangle(1920, 1080, 0, 2160, rectangle) &&
        !FitOutputRectangle(1920, 1080, 3840, std::numeric_limits<float>::infinity(), rectangle) &&
        matches(0, 1, 0, 1), "invalid dimensions leave the output untouched for the native fallback");
}

void testFixedPeriods() {
    check(SimulationPeriod(3, 0, true) == 6944, "play retains the selected 144 FPS period");
    check(SimulationPeriod(4, 0, true) == 5555, "play retains the selected 180 FPS period");
    check(SimulationPeriod(5, 0, true) == 8333, "play retains the selected 120 FPS period");
    for (const int option : {3, 4, 5}) {
        check(SimulationPeriod(option, 1, true) == 16666, "every extended cinematic option uses the native 60 Hz period");
        check(SimulationPeriod(option, 0, false) == 16666 &&
              SimulationPeriod(option, 1, false) == 16666, "disabled extension retains the standard period");
    }
    check(SimulationPeriod(1, 0, true) == 16666 && SimulationPeriod(1, 1, true) == 16666,
          "the 60 FPS option retains both native periods");
    check(SimulationPeriod(2, 0, true) == 16666 && SimulationPeriod(2, 1, true) == 33333,
          "the 30 FPS option retains both native periods");
}

void testRenderThrottleBudget() {
    const auto oldExtended = highFrameRate;
    const auto oldAdaptive = adaptiveStepEnabled.load();
    const auto oldRate = ActiveRate.load();
    highFrameRate = false;
    asar::DisplayContext disabled{};
    disabled.R14 = 4;
    ApplyRenderThrottleBudget(disabled);
    check(disabled.Xmm10.Low == 0, "disabled extension retains the original budget lane");
    highFrameRate = true;
    for (const bool adaptive : {false, true}) {
        adaptiveStepEnabled.store(adaptive);
        for (const int active : {60, 90, 120, 144, 180}) {
            ActiveRate.store(active);
            for (const int option : {1, 2, 3, 4, 5}) {
                asar::DisplayContext context{};
                context.R14 = option;
                context.Xmm10.Low = 0xabcdef1200000000ull;
                context.Xmm10.High = 0x1234;
                const float original = option == 1 ? 16.667f : option == 2 ? 33.333f : 0.0f;
                memcpy(&context.Xmm10.Low, &original, sizeof(original));
                ApplyRenderThrottleBudget(context);
                float budget{};
                memcpy(&budget, &context.Xmm10.Low, sizeof(budget));
                check(budget == (option == 2 ? 33.333f : 16.667f) && budget >= QualityBudget60Hz,
                      "quality budget is separate from all fixed and adaptive simulation periods");
                check((context.Xmm10.Low >> 32) == 0xabcdef12 && context.Xmm10.High == 0x1234,
                      "the throttle adapter changes only the low scalar lane");
            }
        }
    }
    highFrameRate = oldExtended;
    adaptiveStepEnabled.store(oldAdaptive);
    ActiveRate.store(oldRate);
    RenderFeedback.frameOption.store(0);
    RenderFeedback.throttleBudgetMs.store(0);
}

void testRenderThrottleObservation() {
    RenderFeedbackStats stats;
    stats.sampleThrottle(0.81f, 0.91f, 2);
    stats.sampleThrottle(0.86f, 0.73f, 3);
    stats.sampleThrottle(0.9f, 0.83f, 1);
    check(stats.throttleSamples == 3 && stats.cpuThrottleMin == 0.81f &&
          stats.gpuThrottleMin == 0.73f && stats.gpuQueueDepthMax == 3, "read-only evidence accumulates both minima and peak depth");
}

void testRenderFeedbackCadence() {
    // Exercise the native feedback operations at the cadence used at both call sites.
    const auto converge = [](int fps, int option, float value, float factor, float offset) {
        FeedbackCadence cadence;
        check(cadence.advance(option, 0) == 1, "the first feedback call seeds the cadence");
        int totalSteps{};
        for (int frame=1; frame<=fps; ++frame) {
            const auto steps = cadence.advance(option, 1'000'000ull * frame / fps);
            totalSteps += steps;
            for (int i=0; i<steps; ++i) value = std::max(1.0f, value * factor + offset);
        }
        check(totalSteps == 60 && cadence.remainder == 0, "one second consumes exactly 60 native updates with no phase drift");
        return value;
    };
    for (auto factor : {1.01f, 1.1f, 0.99f}) {
        const float offset = factor < 1.0f ? 1.0f - factor : 0.0f;
        const auto expected = converge(60, 1, 2.0f, factor, offset);
        check(expected == converge(180, 4, 2.0f, factor, offset) &&
              expected == converge(144, 4, 2.0f, factor, offset) &&
              expected == converge(100, 4, 2.0f, factor, offset),
              "fixed and adaptive render cadences use the same native feedback operations");
    }
    check(converge(180,4,0.5f,0.99f,1.0f-0.99f) == 1.0f, "native feedback retains the 1.0 floor");
    FeedbackCadence cadence;
    check(cadence.advance(4, 100) == 1 && cadence.advance(4, 8'100) == 0 &&
          cadence.advance(4, 41'767) == 2 && cadence.advance(4, 400'000) == 1 &&
          cadence.advance(4, 20) == 1 && cadence.advance(5, 21) == 1,
          "cadence carries fractional time, catches up from short delays, and reanchors after pauses or option changes");
}

void testRenderFeedbackPatchTransaction() {
    using namespace asar;
    const auto release = [](unsigned char* memory) { if (memory) VirtualFree(memory, 0, MEM_RELEASE); };
    const std::unique_ptr<unsigned char, decltype(release)> fixture(static_cast<unsigned char*>(
        VirtualAlloc(nullptr, 0x2a1b000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)), release);
    auto* const candidate = fixture.get();
    check(candidate != nullptr, "allocate render patch transaction fixture");

    constexpr uint32_t bspReadback = 0xabe1f0;
    constexpr unsigned char bspInstructions[]{0x44,0x8b,0xc8,0x89,0x84,0x24,0xa8,0x00,0x00,0x00};
    memcpy(candidate + bspReadback, bspInstructions, sizeof(bspInstructions));

    struct Signature { uint32_t rva; std::span<const unsigned char> bytes; bool call; };
    const Signature signatures[]{
        {ThrottleBudgetSite, std::span(DisplayClockSites[0].expected).first(DisplayClockSites[0].bytes), false},
        {ThrottleSampleSite, std::span(ThrottleSample.expected).first(ThrottleSample.bytes), false},
        {LightFeedbackCall.rva, LightFeedbackCall.expected, true},
        {ShadowFeedbackCall.rva, ShadowFeedbackCall.expected, true},
        {TextureDowngradeCall.rva, TextureDowngradeCall.expected, true},
    };
    for (const auto& call : {LightFeedbackCall, ShadowFeedbackCall, TextureDowngradeCall}) {
        int32_t displacement{};
        memcpy(&displacement, call.expected.data() + 1, sizeof(displacement));
        check(call.expected[0] == 0xe8 && static_cast<int64_t>(call.rva) + 5 + displacement == call.target,
              "each wrapped original call target matches the audited rel32 signature");
    }
    const auto dispatchEntry = +[] {};
    const auto stage = [&](NativePatchSet& patches) {
        if (const auto error = PrepareDisplayContextSite(candidate, patches, DisplayClockSites[0], dispatchEntry)) return error;
        return PrepareDisplayFeedback(candidate, patches, dispatchEntry);
    };
    const auto bytesMatch = [&] {
        return std::ranges::all_of(signatures, [&](const auto& site) {
            return memcmp(candidate + site.rva, site.bytes.data(), site.bytes.size()) == 0;
        });
    };
    for (const auto& site : signatures)
        std::ranges::copy(site.bytes, candidate + site.rva);
    for (const auto& site : signatures) {
        auto* const target = candidate + site.rva;
        for (size_t byte = 0; byte < site.bytes.size(); ++byte) {
            NativePatchSet rejected;
            check(rejected.AllocateNear(candidate) == 0, "allocate signature rejection relays");
            target[byte] ^= 1;
            check(stage(rejected) == ERROR_REVISION_MISMATCH && target[byte] != site.bytes[byte],
                  "each signature byte is mandatory before writing a redirect");
            target[byte] ^= 1;
            check(bytesMatch(), "failed preflight does not write another site");
        }
        NativePatchSet overlapping;
        check(overlapping.AllocateNear(candidate) == 0 &&
              overlapping.Redirect(target, site.bytes, reinterpret_cast<const void*>(dispatchEntry)) == 0 &&
              stage(overlapping) == ERROR_INVALID_PARAMETER && bytesMatch(), "reject overlapping render redirects before writing");
    }

    NativePatchSet patches;
    check(patches.AllocateNear(candidate) == 0 && stage(patches) == 0 &&
          patches.sites.size() == std::size(signatures) && patches.Seal() == 0 && bytesMatch(),
          "all display hooks form one sealed transaction");
    auto* const last = candidate + TextureDowngradeCall.rva;
    last[4] ^= 1;
    check(patches.Commit() == ERROR_REVISION_MISMATCH && candidate[ThrottleBudgetSite] == signatures[0].bytes[0],
          "commit preflight detects late edits before writing any earlier site");
    last[4] ^= 1;
    DWORD old{}, unused{};
    check(VirtualProtect(last, 1, PAGE_READONLY, &old) != 0, "deny writes to the final site for partial rollback");
    check(patches.Commit() == ERROR_NOACCESS && bytesMatch(), "partial commit rolls every earlier site back");
    check(VirtualProtect(last, 1, old, &unused) != 0 && patches.Commit() == 0, "restoring protection permits the transaction");
    for (const auto& site : signatures)
        check(candidate[site.rva] == (site.call ? 0xe8 : 0xe9), "installed call sites and context jumps use their original ABI");
    check(memcmp(candidate + bspReadback, bspInstructions, sizeof(bspInstructions)) == 0,
          "activating extended render feedback leaves the original BSP slot consumer intact");
    check(patches.Rollback() == 0 && bytesMatch(), "rollback restores every original instruction byte");
}

struct AdaptiveFrames {
    AdaptiveStepPolicy policy;
    AdaptiveSampleInput sample{0, 0, 0, 0, 4, 0, 3.0f};
    int rate = policy.Update(sample);

    int advance(uint64_t us, int presented = 0) {
        sample.nowUs += us;
        sample.presents += presented;
        ++sample.elapsedTicks;
        return rate = policy.Update(sample);
    }

    int window(int steps, int presents, uint64_t span = AdaptiveStepPolicy::WindowUs) {
        for (int i = 1; i <= steps; ++i) {
            advance(span * i / steps - span * (i - 1) / steps,
                    presents * i / steps - presents * (i - 1) / steps);
        }
        return rate;
    }
};

void testAdaptiveStepPolicy() {
    const int hz120[]{60, 90, 120}, hz144[]{60, 72, 90, 120, 144}, hz180[]{60, 90, 120, 144, 180};
    check(std::ranges::equal(AdaptiveRates(5), hz120) && std::ranges::equal(AdaptiveRates(3), hz144) &&
          std::ranges::equal(AdaptiveRates(4), hz180) && AdaptiveRates(2).empty(), "adaptive option ladders");
    const int ladderPeriods[]{16666, 13888, 11111, 8333, 6944, 5555};
    int periodIndex = 0;
    for (const int rate : {60, 72, 90, 120, 144, 180})
        check(1'000'000 / rate == ladderPeriods[periodIndex++], "adaptive ladder uses integer microseconds");

    AdaptiveFrames frames;
    check(frames.advance(1'000'000) == 180, "first adaptive window follows the warmup");
    const auto twoLowWindows = [&] {
        check(frames.window(80, 80) == 180 && frames.window(80, 80) == 180, "two low windows retain the rate");
    };
    twoLowWindows();
    ++frames.sample.pacingTimeouts;
    check(frames.window(80, 80) == 180 && frames.policy.lowStreak == 0, "pacing timeout discards the window");
    twoLowWindows();
    check(frames.window(80, 39) == 180 && frames.policy.lowStreak == 0, "presentation stall discards the window");
    twoLowWindows();
    check(frames.advance(750'001, 1) == 180 && frames.policy.lowStreak == 0, "a late single frame discards the window");
    twoLowWindows();
    check(frames.window(80, 80) == 144 && frames.policy.changes == 1, "three low windows select the safe rate");

    frames.sample.workMs = 4.73f;
    for (int i = 0; i < 5; ++i) check(frames.window(72, 72) == 144, "GPU work over next budget holds 144");
    frames.sample.workMs = 4.72f;
    for (int i = 0; i < 4; ++i) check(frames.window(72, 72) == 144, "probe requires five full windows at 144");
    check(frames.window(72, 72) == 180 && frames.policy.changes == 2, "next-budget headroom restores 180 at full 144 delivery");

    frames.sample.workMs = 3.0f;
    for (const uint64_t cooldown : {5'000'000u, 10'000'000u, 20'000'000u, 30'000'000u, 30'000'000u}) {
        check(frames.window(90, 72) == 180 && frames.window(90, 72) == 180 && frames.window(90, 72) == 120,
              "a 144 Hz presentation ceiling rejects the 180 probe and observes the safe margin");
        check(frames.policy.backoffUs == cooldown && frames.policy.retryAtUs == frames.sample.nowUs + cooldown,
              "repeated failures double cooldown up to thirty seconds");
        while (frames.sample.nowUs + AdaptiveStepPolicy::WindowUs < frames.policy.retryAtUs)
            check(frames.window(60, 60) == 120, "the lower rate stays fixed during cooldown");
        for (int i = 0; i < 4; ++i) check(frames.window(60, 60) == 120, "a cooled probe still needs full windows");
        check(frames.window(60, 60) == 144, "first allowed probe advances one rate");
        for (int i = 0; i < 4; ++i) check(frames.window(72, 72) == 144, "144 has its own probe streak");
        check(frames.window(72, 72) == 180, "headroom permits another 180 probe");
    }
    for (int i = 0; i < 12; ++i) check(frames.window(90, 90) == 180, "an accepted probe remains at 180");
    check(frames.policy.backoffUs == 0 && frames.policy.retryAtUs == 0, "six stable seconds clear failed-probe backoff");

    for (int i = 0; i < 3; ++i) frames.window(55, 55);
    check(frames.rate == 90, "safe downshift can skip multiple rates");
    frames.sample.mode = 1;
    frames.advance(1);
    for (int i = 0; i < 12; ++i) check(frames.window(45, 45) == 90, "cutscene freezes the selected rate");
    frames.sample.mode = 0;
    check(frames.advance(1) == 90 && frames.advance(999'999) == 90 && frames.policy.warming,
          "return from cinematic warms for one second");
    frames.advance(1);
    frames.sample.workMs = -1.0f;
    for (int i = 0; i < 4; ++i) check(frames.window(45, 45) == 90, "warmup is excluded from the probe streak");
    check(frames.window(45, 45) == 120, "unavailable work sample uses full delivery and cooldown to probe");
    frames.sample.nowUs -= 1;
    check(frames.policy.Update(frames.sample) == 120 && frames.policy.warming, "clock rollback preserves the rate and warms again");
    check(frames.advance(2'000'001) == 180 && frames.policy.backoffUs == 0, "a long pause restarts at the cap");
    frames.sample.option = 5;
    check(frames.advance(1) == 120, "menu option restarts at its own cap");
    frames.advance(1'000'000);
    for (int i = 0; i < 3; ++i) frames.window(31, 31);
    check(frames.rate == 60, "the bottom rate is the safe fallback");
    frames.sample.elapsedTicks = -1;
    check(frames.advance(1) == 120 && frames.policy.warming, "elapsed tick rewind restarts at the cap");
}

struct AdaptiveTestGameTime {
    uint32_t initialized = 1, tickRate = 0;
    float secPerTick = 0;
    int32_t elapsed = 0;
};
AdaptiveTestGameTime clockTime;
unsigned char* mockAdaptiveGameTime() { return reinterpret_cast<unsigned char*>(&clockTime); }

void testCinematicMetronomeDispatch() {
    const struct RestoreMetronome {
        uint64_t oldImage = image;
        bool extended = highFrameRate, adaptive = adaptiveStepEnabled.load();
        decltype(gameTime) time = gameTime;
        AdaptiveStepPolicy policy = Adaptive;
        int rate = ActiveRate.load();
        uint32_t changes = AdaptiveChanges.load();
        ~RestoreMetronome() {
            image = oldImage;
            highFrameRate = extended;
            adaptiveStepEnabled.store(adaptive);
            gameTime = time;
            Adaptive = policy;
            ActiveRate.store(rate);
            AdaptiveChanges.store(changes);
            clockTime = {};
        }
    } restore;
    const auto release = [](unsigned char* p) { if (p) VirtualFree(p, 0, MEM_RELEASE); };
    const std::unique_ptr<unsigned char, decltype(release)> fixture(static_cast<unsigned char*>(
        VirtualAlloc(nullptr, RenderFrameOption + 4096, MEM_RESERVE, PAGE_NOACCESS)), release);
    check(fixture != nullptr, "reserve the Forge metronome fixture");
    for (const auto rva : {PeriodTable, RenderFrameOption, MetronomeMode, FullScreenFlag, FrameOwnerRva, 0x6075f98u}) {
        check(VirtualAlloc(fixture.get() + rva, 1, MEM_COMMIT, PAGE_READWRITE) != nullptr,
              "commit each page read by the metronome callback");
    }
    auto& option = *reinterpret_cast<int*>(fixture.get() + RenderFrameOption);
    auto& mode = *reinterpret_cast<int*>(fixture.get() + MetronomeMode);
    auto* table = reinterpret_cast<uint64_t*>(fixture.get() + PeriodTable);
    image = reinterpret_cast<uint64_t>(fixture.get());
    highFrameRate = true;
    gameTime = mockAdaptiveGameTime;
    const auto dispatchStep = [&](int nextMode, uint64_t period, uint64_t now) {
        mode = nextMode;
        asar::DisplayContext ctx{};
        ctx.Rip = base() + 0xad5217;
        ctx.Rdi = period;
        ctx.Rax = now;
        dispatch(&ctx);
        check(ctx.Rip == base() + 0xad5220, "resume at the native metronome continuation");
        return ctx.Rdi;
    };

    for (const bool adaptive : {true, false}) {
        adaptiveStepEnabled.store(adaptive);
        Adaptive = {};
        table[0] = 16666;
        table[2] = 33333;
        option = 4;
        check(dispatchStep(0, table[0], 1) == 5555, "gameplay enters the requested cadence");
        const auto cinematic = dispatchStep(1, table[2], 6'000);
        check(table[0] == 5555 && table[2] == 16666 && cinematic == 16666,
              "the real callback keeps its cinematic row at 60 Hz even under AdaptiveStep");
        check(!adaptive || (Adaptive.inCinematic && ActiveRate.load() == 60),
              "the adaptive policy pauses sampling and reports the active target");
        check(dispatchStep(1, 33333, 22'666) == 33333 && table[2] == 16666,
              "the native forced-30 period bypass survives a cinematic step");
        check(dispatchStep(0, table[0], 55'999) == 5555 && option == 4,
              "exit restores the play cadence without rewriting the setting");
        check(!adaptive || (!Adaptive.inCinematic && Adaptive.warming && ActiveRate.load() == 180),
              "return to play resumes the previous AdaptiveStep cadence");
        option = 2;
        check(dispatchStep(1, table[2], 62'000) == 33333 && table[2] == 33333 && table[0] == 16666,
              "the native 30 FPS option retains its 30 Hz cinematic period");
    }
}

void testCinematicAudioAndAnimationAt60Hz() {
    const struct RestoreShow {
        uint64_t oldImage = image;
        decltype(gameTime) time = gameTime;
        ShowTiming show = Show;
        ~RestoreShow() { image = oldImage; gameTime = time; Show = show; clockTime = {}; }
    } restore;
    image = 0x10000;
    gameTime = mockAdaptiveGameTime;
    clockTime = {1, 60, 1.0f / 60, 0};
    alignas(8) unsigned char show[0x20]{};
    struct Cue {
        asar::DisplayContext context{};
        unsigned char caller[0x80]{};
    } cue;
    auto& ctx = cue.context;
    auto& heard = *reinterpret_cast<int32_t*>(asar::DisplayStack(ctx) + 0x80);
    ctx.Rdi = reinterpret_cast<uint64_t>(show);
    uint64_t ticks = 0;
    for (int frame = 1; frame <= 600; ++frame) {
        heard = frame * 1000 / 60;
        ctx.Rip = base() + 0x71cb4f;
        dispatch(&ctx);
        check(ctx.Rip == base() + 0x71cba2 && ctx.Rbx == 1, "60 Hz audio drives one show tick per frame");
        ticks += ctx.Rbx;
    }
    check(ticks == 600 && std::abs(Show.carry) < 1e-9, "ten seconds of audio and show ticks finish in sync");
    ctx.Rip = base() + 0x71f69d;
    dispatch(&ctx);
    check(ctx.Rip == reinterpret_cast<uint64_t>(&AsarDisplayReturn),
          "real-time animation retains fractional show frames at 60 Hz");
    clockTime = {1, 30, 1.0f / 30, 0};
    ctx.Rip = base() + 0x71f69d;
    dispatch(&ctx);
    check(ctx.Rip == base() + 0x2a5cbb2, "30 Hz animation still takes the native floor path");
}

void testPiecewiseClock() {
    const struct RestoreClock {
        decltype(gameTime) before = gameTime;
        ~RestoreClock() { gameTime = before; clockTime = {}; VisualClock.clear(); }
    } restore;
    VisualClock.clear();
    gameTime = mockAdaptiveGameTime;
    check(VisualClock.toSeconds(20, 0.25f) == 5, "an unpublished clock uses the native step");
    const float firstStep = 1.0f / 180;
    VisualClock.noteStep(0, firstStep);
    const auto firstSequence = VisualClock.sequence();
    for (int tick = 1; tick < 180; ++tick) VisualClock.noteStep(tick, firstStep);
    check(VisualClock.sequence() == firstSequence && VisualClock.adds == 0 && VisualClock.segments() == 1,
          "steady steps never publish or update counters");
    std::thread otherWriter([&] { VisualClock.noteStep(180, 1.0f / 30); });
    otherWriter.join();
    check(VisualClock.sequence() == firstSequence, "only the main updater owns the clock");

    const float birth = renderSeconds(170);
    double anchor = 180 * static_cast<double>(firstStep);
    int32_t tick = 180;
    float olderAge = 0;
    for (const int rate : {90, 144, 180, 60, 30}) {
        const float newStep = 1.0f / static_cast<float>(rate);
        VisualClock.noteStep(tick, newStep);
        clockTime = {1, 0, newStep, tick};
        const float newBirth = renderSeconds(static_cast<float>(tick));
        check(shaderSeconds() == newBirth && newBirth == static_cast<float>(anchor), "pre-step tick pins a continuous segment boundary");
        const auto oldBirth = renderSeconds(170);
        check(oldBirth == birth && newBirth - oldBirth > olderAge, "old decal retains its birth time as its age grows");
        ++clockTime.elapsed;
        check(shaderSeconds() - newBirth > 0 && shaderSeconds() == renderSeconds(static_cast<float>(tick + 1)),
              "first tick after the rate change uses the new step for both consumers");
        olderAge = newBirth - oldBirth;
        tick += rate;
        anchor += rate * static_cast<double>(newStep);
    }
    VisualClock.noteStep(2, std::numeric_limits<float>::infinity());
    check(VisualClock.resets == 0, "invalid step cannot reset history");
    VisualClock.noteStep(2, 0.25f);
    check(VisualClock.resets == 1 && VisualClock.segments() == 1 && VisualClock.toSeconds(2, firstStep) == 0.5f,
          "tick rollback begins a new timeline using the native step");

    PiecewiseClock ring;
    double seconds = 0;
    float lastStep = 0;
    for (int i = 0; i <= 260; ++i) {
        seconds += 2 * static_cast<double>(lastStep);
        lastStep = i % 2 ? 0.25f : 0.125f;
        ring.noteStep(i * 2, lastStep);
        check(ring.toSeconds(i * 2, 99) == seconds, "new segment remains exact through eviction");
    }
    check(ring.segments() == 256 && ring.evictions == 5 && ring.toSeconds(513, 99) == 96.125f &&
          ring.toSeconds(521, 99) == 97.625f, "ring reads historical and current intervals after wraparound");
}

void testAdaptivePatchTransaction() {
    constexpr wchar_t flag[] = L"ASARNEXUS_ADAPTIVE_STEP";
    const struct RestoreEnvironment {
        std::vector<wchar_t> old;
        explicit RestoreEnvironment(const wchar_t* key) : old(GetEnvironmentVariableW(key, nullptr, 0)) {
            if (!old.empty()) GetEnvironmentVariableW(key, old.data(), static_cast<DWORD>(old.size()));
        }
        ~RestoreEnvironment() { SetEnvironmentVariableW(L"ASARNEXUS_ADAPTIVE_STEP", old.empty() ? nullptr : old.data()); }
    } restore(flag);
    const auto release = [](unsigned char* memory) { if (memory) VirtualFree(memory, 0, MEM_RELEASE); };
    const std::unique_ptr<unsigned char, decltype(release)> fixture(static_cast<unsigned char*>(
        VirtualAlloc(nullptr, 0x15e3000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)), release);
    auto* const candidate = fixture.get();
    check(candidate != nullptr, "allocate adaptive transaction fixture");
    constexpr uint32_t expectedSites[]{0x156e819, 0x76a7cc, 0x7a1dc2, 0x15e25cf, 0x1564032, 0x158b843, 0x15e2950};
    static_assert(std::size(expectedSites) == std::size(AdaptiveClockCalls));
    for (size_t i = 0; i < std::size(expectedSites); ++i) {
        const auto& site = AdaptiveClockCalls[i];
        check(site.rva == expectedSites[i], "adaptive transaction contains each approved site");
        std::ranges::copy(site.expected, candidate + site.rva);
    }
    const auto signaturesMatch = [&] {
        return std::ranges::all_of(AdaptiveClockCalls, [&](const auto& site) {
            return memcmp(candidate + site.rva, site.expected.data(), site.expected.size()) == 0;
        });
    };
    for (const auto value : {static_cast<const wchar_t*>(nullptr), L"0", L"10"}) {
        check(SetEnvironmentVariableW(flag, value) != 0, "set adaptive test environment");
        asar::NativePatchSet disabled;
        check(PrepareAdaptiveClockCalls(candidate, disabled, AdaptiveStepRequested(true)) == 0 && disabled.sites.empty(),
              "default and nonexact environments stage no time calls");
    }
    check(SetEnvironmentVariableW(flag, L"1") != 0 && AdaptiveStepRequested(true) && !AdaptiveStepRequested(false),
          "adaptive installation requires both the exact flag and extended-rate support");
    asar::NativePatchSet patches;
    check(patches.AllocateNear(candidate) == 0, "allocate adaptive call relays");
    for (const auto& site : AdaptiveClockCalls) {
        for (size_t i = 0; i < site.expected.size(); ++i) {
            auto& byte = candidate[site.rva + i];
            byte ^= 1;
            check(PrepareAdaptiveClockCalls(candidate, patches, AdaptiveStepRequested(true)) == ERROR_REVISION_MISMATCH &&
                  patches.sites.empty() && byte == (site.expected[i] ^ 1), "any mismatched call byte rejects all seven sites");
            byte ^= 1;
            check(signaturesMatch(), "a rejected prepare leaves all original bytes visible");
        }
    }
    check(PrepareAdaptiveClockCalls(candidate, patches, AdaptiveStepRequested(true)) == 0 &&
          patches.sites.size() == std::size(expectedSites) && signaturesMatch() && patches.Seal() == 0,
          "prepare and seal leave the Forge image unchanged");
    auto& lateByte = candidate[expectedSites[6] + 4];
    lateByte ^= 1;
    check(patches.Commit() == ERROR_REVISION_MISMATCH && lateByte == (AdaptiveClockCalls[6].expected[4] ^ 1),
          "commit rechecks every site before writing any call");
    lateByte ^= 1;
    check(signaturesMatch() && patches.Commit() == 0, "validated transaction commits together");
    for (const auto& patch : patches.sites) {
        check(patch.after[0] == 0xe8 && patch.before != patch.after &&
              memcmp(patch.address, patch.after.data(), patch.after.size()) == 0, "commit writes each exact replacement call");
    }
    check(patches.Rollback() == 0 && signaturesMatch(), "rollback restores all original call bytes");
}

void testStepRoundingAndLimits() {
    check(RoundSimulationTicks(0.49, true) == 0 && RoundSimulationTicks(0.51, true) == 1,
          "fixed-step rounding retains sub-tick carry across the nearest-tick boundary");
    check(RoundSimulationTicks(1.51, true) == 2 && RoundSimulationTicks(0.75, false) == 0.75,
          "standard steps retain native truncation input");
    check(ScaleNativeTicks(4, 144, 0) == 10 && ScaleNativeTicks(4, 180, 1) == 24,
          "step limits round up using the native mode's baseline");
    check(ScaleNativeTicks(INT32_MAX, 180, 1) == INT32_MAX, "scaled waits saturate at the native limit");
}

void testEventWaitOverflow() {
    uint32_t remaining{};
    check(StoreEventWait(MaxEventWait + 17, remaining) == MaxEventWait && remaining == 17,
          "packing a wide wait preserves the excess");
    check(RefillEventWait(MaxEventWait - 8, remaining) == MaxEventWait && remaining == 9,
          "refill respects available bits before the next decrement");
    check(RefillEventWait(MaxEventWait - 12, remaining) == MaxEventWait - 3 && remaining == 0,
          "refill preserves total wait length across steps");
    check(StoreEventWait(UINT32_MAX, remaining) == UINT32_MAX && remaining == 0,
          "negative native sentinels retain their bit pattern");
}

void testEffectTimerCadence() {
    for (const int rate : {120, 144, 180}) {
        EffectClock timer;
        int steps{};
        for (int frame = 0; frame < rate; ++frame) {
            const float elapsed = AdvanceEffectTimer(timer, true, 1.0f / static_cast<float>(rate));
            check(elapsed == 0 || elapsed == 1.0f / 60, "the event timer uses whole 60 Hz steps");
            steps += elapsed != 0;
        }
        check(steps == 60, "the event timer advances sixty times per simulated second");
        check(AdvanceEffectTimer(timer, false, 1.0f / 30) == 1.0f / 30 && timer.pendingSteps == 0,
              "standard mode passes through and clears accumulated time");
    }
}

float widenInput;
float mockWiden(int, void*, void*, float fov) {
    widenInput = fov;
    return std::clamp(std::atan(1.1f * std::tan(fov)), WidenLowest, WidenWidest);
}

void testWidenedFov() {
    forgeWiden = mockWiden;
    const float normal = widenedFov(0, nullptr, nullptr, 1.2f);
    check(widenInput == 1.2f && normal > 1.2f, "safe angles use the original widening call");
    const float overNinety = widenedFov(0, nullptr, nullptr, 1.92f);
    check(widenInput == WidenSafe && overNinety > 1.92f && overNinety <= WidenWidest,
          "wide angles sample below 90 degrees independently of frame rate");
    forgeWiden = nullptr;
}

int nativeToggles{};
bool nativeTarget{};
void recordToggle(void*, bool full) { ++nativeToggles; nativeTarget = full; }
}

void TestHighResFxaaThreshold() {
    static constexpr unsigned char presetSignature[]{
        0x4c, 0x8b, 0x04, 0xfe, 0x41, 0xf7, 0xd9, 0x1b, 0xc9, 0x83, 0xe1, 0x02, 0x4b, 0x8b, 0x04, 0x07,
        0x81, 0xb8, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x7e, 0x07, 0x83, 0xf9, 0x02, 0x41,
        0x0f, 0x44, 0xcc, 0x89, 0x88, 0xa0, 0x00, 0x00, 0x00, 0xeb, 0x4a, 0x48, 0x8b, 0x04, 0xfe, 0x49,
    };
    static constexpr unsigned char resolutionSignature[]{
        0x00, 0x48, 0x8b, 0x0c, 0x0a, 0x89, 0x1d, 0xd9, 0x2f, 0xbe, 0x04, 0x89, 0x3d, 0xd7, 0x2f, 0xbe,
        0x04, 0x81, 0xb9, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x8b, 0x81, 0xa0, 0x00, 0x00,
        0x00, 0x7e, 0x0a, 0xba, 0x03, 0x00, 0x00, 0x00, 0x83, 0xf8, 0x02, 0xeb, 0x08, 0xba, 0x02, 0x00,
        0x00, 0x00, 0x83, 0xf8, 0x03, 0x0f, 0x44, 0xc2, 0x89, 0x81, 0xa0, 0x00, 0x00, 0x00, 0x48, 0x8b,
    };
    static constexpr unsigned char aaSetterSignature[]{
        0x8b, 0x15, 0xe6, 0xe8, 0x9b, 0x04, 0x65, 0x48, 0x8b, 0x04, 0x25, 0x58, 0x00, 0x00, 0x00,
        0x41, 0xb8, 0x50, 0x30, 0x00, 0x00, 0x48, 0x8b, 0x04, 0xd0, 0x49, 0x8b, 0x14, 0x00,
        0x81, 0xba, 0xa4, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x7e, 0x12, 0x83, 0xf9, 0x02, 0xb8,
        0x03, 0x00, 0x00, 0x00, 0x0f, 0x44, 0xc8, 0x89, 0x8a, 0xa0, 0x00, 0x00, 0x00, 0xc3,
        0x83, 0xf9, 0x03, 0xb8, 0x02, 0x00, 0x00, 0x00, 0x0f, 0x44, 0xc8, 0x89, 0x8a, 0xa0, 0x00, 0x00, 0x00, 0xc3,
    };
    constexpr struct {
        uint32_t signatureRva, immediateRva;
        std::span<const unsigned char> signature;
    } sites[]{
        {0x155d425, 0x155d43b, presetSignature},
        {0x155e960, 0x155e977, resolutionSignature},
        {0x155ec80, 0x155eca3, aaSetterSignature},
    };
    const auto release = [](unsigned char* address) noexcept { VirtualFree(address, 0, MEM_RELEASE); };
    const std::unique_ptr<unsigned char, decltype(release)> fixture{
        static_cast<unsigned char*>(VirtualAlloc(nullptr, 0x155f000, MEM_RESERVE, PAGE_NOACCESS)), release};
    check(fixture != nullptr, "Reserve synthetic Forge image");
    for (const auto& site : sites) {
        auto* const start = fixture.get() + site.signatureRva;
        check(VirtualAlloc(start, site.signature.size(), MEM_COMMIT, PAGE_READWRITE) != nullptr,
            "Commit the synthetic FXAA signature");
        std::copy(site.signature.begin(), site.signature.end(), start);
    }
    const auto originalSignaturesMatch = [&] {
        return std::ranges::all_of(sites, [&](const auto& site) {
            return std::equal(site.signature.begin(), site.signature.end(), fixture.get() + site.signatureRva);
        });
    };
    asar::NativePatchSet patches;
    check(asar::PrepareHighResFxaaThreshold(nullptr, patches) == ERROR_INVALID_PARAMETER && patches.sites.empty(),
        "Reject a missing image without queuing any write");
    for (const auto& site : sites) {
        auto* const start = fixture.get() + site.signatureRva;
        std::vector<unsigned char> altered(site.signature.begin(), site.signature.end());
        for (size_t i = 0; i < altered.size(); ++i) {
            altered[i] ^= 1;
            start[i] = altered[i];
            asar::NativePatchSet rejected;
            check(asar::PrepareHighResFxaaThreshold(fixture.get(), rejected) == ERROR_REVISION_MISMATCH &&
                rejected.sites.empty() && std::equal(altered.begin(), altered.end(), start),
                "Reject every signature byte mismatch before queuing or writing");
            altered[i] = site.signature[i];
            start[i] = site.signature[i];
            check(originalSignaturesMatch(), "Mismatch rejection leaves all signature spans intact");
        }
        auto* const overlap = fixture.get() + site.immediateRva + 3;
        const asar::NativePatch existing{overlap, {overlap, overlap + 2}, {0xcc, 0xcc}};
        asar::NativePatchSet rejected;
        rejected.sites.push_back(existing);
        check(asar::PrepareHighResFxaaThreshold(fixture.get(), rejected) == ERROR_INVALID_PARAMETER &&
            rejected.sites.size() == 1 && originalSignaturesMatch(), "Reject a partial overlap at each threshold");
        const auto& retained = rejected.sites.front();
        check(retained.address == existing.address && retained.before == existing.before && retained.after == existing.after,
            "Overlap rejection preserves the existing transaction entry");
    }

    DWORD unused{};
    for (const auto& site : sites) {
        check(VirtualProtect(fixture.get() + site.signatureRva, site.signature.size(), PAGE_EXECUTE_READ, &unused) != 0,
            "Protect the synthetic FXAA code as executable");
    }
    check(asar::PrepareHighResFxaaThreshold(fixture.get(), patches) == ERROR_SUCCESS &&
        patches.sites.size() == std::size(sites) && patches.Unchanged() && originalSignaturesMatch(),
        "Queue exactly three threshold writes while preserving the image");
    const std::vector<unsigned char> before{0x00, 0x10, 0x00, 0x00};
    const std::vector<unsigned char> after{0x80, 0x07, 0x00, 0x00};
    auto regions = patches.ProtectionRegions({});
    check(regions.size() == std::size(sites), "Request protection for all three thresholds");
    for (size_t i = 0; i < std::size(sites); ++i) {
        auto* const address = fixture.get() + sites[i].immediateRva;
        const auto& patch = patches.sites[i];
        check(patch.address == address && patch.before == before && patch.after == after,
            "Record only the verified four-byte immediate");
        auto& region = regions[i];
        check(region.address == address && region.bytes == 4, "Protect only the threshold write");
        check(VirtualProtect(region.address, region.bytes, region.access, &region.previous) != 0,
            "Enable the transaction write");
    }
    check(patches.Commit() == ERROR_SUCCESS, "Commit all three FXAA thresholds");
    for (const auto& site : sites) {
        std::vector<unsigned char> patched(site.signature.begin(), site.signature.end());
        std::copy(after.begin(), after.end(), patched.data() + (site.immediateRva - site.signatureRva));
        check(std::equal(patched.begin(), patched.end(), fixture.get() + site.signatureRva),
            "Commit lowers the threshold and leaves surrounding code intact");
    }
    check(patches.Rollback() == ERROR_SUCCESS && originalSignaturesMatch(),
        "Rollback restores every byte of the three signature spans");
    // The resolution and AA setter share a page and restore its protection in reverse order.
    for (auto it = regions.rbegin(); it != regions.rend(); ++it) {
        check(VirtualProtect(it->address, it->bytes, it->previous, &unused) != 0,
            "Restore the FXAA code page protection");
    }

    constexpr struct { int32_t width, aaMode; bool normalize; } cases[]{
        {1920, 2, false}, {1921, 2, true}, {2560, 2, true}, {3840, 2, true}, {2560, 0, false}, {5120, 3, false},
    };
    for (const auto& entry : cases) {
        check(asar::ShouldNormalizeColdStartFxaa(entry.width, entry.aaMode) == entry.normalize,
            "Normalize only stale AA mode 2 above 1920 pixels");
    }
    check(!asar::HasPendingGraphicsSettingsWork(), "No normalization before commit");
    asar::CommitHighResFxaaThreshold();
    check(asar::HasPendingGraphicsSettingsWork(), "Commit arms cold-start normalization");
    asar::ServiceGraphicsSettings(/*onRenderFrame=*/true);
    check(asar::HasPendingGraphicsSettingsWork(), "Keep normalization pending without a Forge settings context");
    asar::RollbackHighResFxaaThreshold();
    check(!asar::HasPendingGraphicsSettingsWork(), "Threshold rollback clears pending normalization");
    asar::CommitHighResFxaaThreshold();
    check(asar::RollbackGraphicsSettings() == ERROR_SUCCESS && !asar::HasPendingGraphicsSettingsWork(),
        "Graphics settings rollback also clears pending normalization");
}

void TestUi4kAssetGate() {
    constexpr unsigned char signature[]{
        0x48, 0x83, 0xec, 0x48, 0x80, 0x3d, 0xfa, 0x12, 0x74, 0x04, 0x00,
        0x74, 0x07, 0x32, 0xc0, 0x48, 0x83, 0xc4, 0x48, 0xc3,
    };
    asar::Ui4kAssetGatePatch patch{};
    check(asar::PrepareUi4kAssetGate(nullptr, patch) == ERROR_INVALID_PARAMETER && !patch.prepared,
        "A null Forge image does not prepare a gate");
    check(asar::ObserveUi4kAssetGate().installed == 0, "The gate starts uninstalled");

    const auto release = [&](unsigned char* address) noexcept {
        (void)asar::RollbackUi4kAssetGate(patch);
        VirtualFree(address, 0, MEM_RELEASE);
    };
    const std::unique_ptr<unsigned char, decltype(release)> fixture{
        static_cast<unsigned char*>(VirtualAlloc(nullptr, asar::kForgeImageSize, MEM_RESERVE, PAGE_NOACCESS)), release};
    check(fixture != nullptr, "Reserve synthetic Forge image for the UI asset gate");
    auto* const fixtureImage = fixture.get();
    auto* const entry = fixtureImage + 0x1cae830u;
    auto* const flag = fixtureImage + 0x63efb35u;
    check(VirtualAlloc(entry, sizeof(signature), MEM_COMMIT, PAGE_READWRITE) != nullptr, "Commit gate signature page");
    std::copy(std::begin(signature), std::end(signature), entry);
    check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_NOACCESS && !patch.prepared,
        "A reserved data page cannot be written");

    check(VirtualAlloc(flag - 1, 4, MEM_COMMIT, PAGE_READWRITE) != nullptr, "Commit gate data page");
    flag[-1] = 0x3a;
    flag[0] = 0;
    flag[1] = 1; // Force flag. The native early return takes priority over it.
    flag[2] = 0xe7;
    DWORD previous{};
    check(VirtualProtect(flag, 1, PAGE_READONLY, &previous) != FALSE, "Make the data page read-only");
    check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_NOACCESS && !patch.prepared && *flag == 0,
        "A read-only data page is rejected without writing the flag");
    check(VirtualProtect(flag, 1, PAGE_READWRITE | PAGE_GUARD, &previous) != FALSE, "Guard the data page");
    check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_NOACCESS && !patch.prepared,
        "A guarded data page is rejected");
    check(VirtualProtect(flag, 1, PAGE_READWRITE, &previous) != FALSE, "Restore writable data protection");

    for (size_t i = 0; i < sizeof(signature); ++i) {
        entry[i] ^= 1;
        check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_REVISION_MISMATCH && !patch.prepared && *flag == 0,
            "Every signature byte is checked before preparing the data write");
        entry[i] ^= 1;
    }

    check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_SUCCESS && patch.prepared &&
        !patch.applied && patch.before == 0 && *flag == 0 && asar::ObserveUi4kAssetGate().installed == 0,
        "Prepare captures the original value and leaves the gate uninstalled");
    entry[6] ^= 1;
    check(!asar::Ui4kAssetGateUnchanged(patch) &&
        asar::CommitUi4kAssetGate(patch) == ERROR_REVISION_MISMATCH && !patch.applied && *flag == 0,
        "A changed RIP displacement blocks commit");
    entry[6] ^= 1;
    *flag = 1;
    check(!asar::Ui4kAssetGateUnchanged(patch) &&
        asar::CommitUi4kAssetGate(patch) == ERROR_REVISION_MISMATCH && !patch.applied && *flag == 1,
        "A flag changed since prepare blocks commit even if it has the target value");
    *flag = 0;

    auto* const requested = reinterpret_cast<uint32_t*>(fixtureImage + 0x620c1d0u);
    auto* const active = reinterpret_cast<uint32_t*>(fixtureImage + 0x488c7a0u);
    check(VirtualAlloc(requested, sizeof(*requested), MEM_COMMIT, PAGE_READWRITE) != nullptr,
        "Commit WPF requested mode page");
    check(VirtualAlloc(active, sizeof(*active), MEM_COMMIT, PAGE_READWRITE) != nullptr,
        "Commit WPF active mode page");
    *requested = 3;
    *active = 3;
    check(VirtualProtect(requested, sizeof(*requested), PAGE_READONLY, &previous) != FALSE &&
        VirtualProtect(active, sizeof(*active), PAGE_READONLY, &previous) != FALSE, "Make WPF modes read-only");
    check(VirtualProtect(entry, sizeof(signature), PAGE_READONLY, &previous) != FALSE, "Make the signature read-only");

    check(asar::Ui4kAssetGateUnchanged(patch) && asar::CommitUi4kAssetGate(patch) == ERROR_SUCCESS && patch.applied,
        "Commit a verified gate");
    check(flag[-1] == 0x3a && flag[0] == 1 && flag[1] == 1 && flag[2] == 0xe7 &&
        std::equal(std::begin(signature), std::end(signature), entry), "Commit writes only the disable byte");
    MEMORY_BASIC_INFORMATION info{};
    check(VirtualQuery(flag, &info, sizeof(info)) == sizeof(info) && info.Protect == PAGE_READWRITE,
        "The flag page remains non-executable and writable");
    const auto installed = asar::ObserveUi4kAssetGate();
    check(installed.installed == 1 && installed.beforeFlag == 0 && installed.currentFlag == 1 &&
        installed.forceFlag == 1 && installed.wpfRequested == 3 && installed.wpfActive == 3,
        "Read back the installed gate and both original WPF modes");

    check(asar::RollbackUi4kAssetGate(patch) == ERROR_SUCCESS && !patch.applied && *flag == 0,
        "Rollback restores the original byte");
    const auto rolledBack = asar::ObserveUi4kAssetGate();
    check(rolledBack.installed == 0 && rolledBack.beforeFlag == 0 && rolledBack.currentFlag == 0 &&
        rolledBack.forceFlag == 0 && rolledBack.wpfRequested == 0 && rolledBack.wpfActive == 0,
        "Rollback clears all observable gate state");

    *flag = 1;
    check(asar::PrepareUi4kAssetGate(fixtureImage, patch) == ERROR_SUCCESS && patch.before == 1 &&
        asar::CommitUi4kAssetGate(patch) == ERROR_SUCCESS && *flag == 1 &&
        asar::ObserveUi4kAssetGate().beforeFlag == 1, "Commit succeeds when the gate was already disabled");
    check(asar::RollbackUi4kAssetGate(patch) == ERROR_SUCCESS && *flag == 1 &&
        asar::ObserveUi4kAssetGate().installed == 0, "Rollback preserves the already-disabled value");
}

void TestDisplayTiming() {
    testBinkOutputRectangle();
    testCinematicMetronomeDispatch();
    testFixedPeriods();
    testCinematicAudioAndAnimationAt60Hz();
    testRenderThrottleBudget();
    testRenderThrottleObservation();
    testRenderFeedbackCadence();
    testRenderFeedbackPatchTransaction();
    testStepRoundingAndLimits();
    testEventWaitOverflow();
    testEffectTimerCadence();
    testWidenedFov();
    testAdaptiveStepPolicy();
    testPiecewiseClock();
    testAdaptivePatchTransaction();
}

void TestScreenModePolicy() {
    using namespace asar::display::screen;
    using asar::display::EvaluateWindowResizeStep;
    using asar::display::WindowResizeStep;
    check(asar::display::IsPresetResolutionHeight(2160) && !asar::display::IsPresetResolutionHeight(2161),
        "4K is an explicit preset");
    check(EvaluateWindowResizeStep(3, 0, 2560, 1440, 2160) == WindowResizeStep::Wait &&
        EvaluateWindowResizeStep(3, 0, 3840, 2160, 2160) == WindowResizeStep::Publish,
        "The 4K window resize requires matching render dimensions");
    toggle = recordToggle;
    choose(Window);
    ForgeRequest(nullptr, true);
    check(Desired() == FullScreen && nativeToggles == 1 && nativeTarget, "Alt+Enter enters native fullscreen");
    ForgeRequest(nullptr, false);
    check(Desired() == Window && nativeToggles == 2 && !nativeTarget, "Alt+Enter exits native fullscreen");
    choose(Borderless);
    const auto borderlessEpoch = FrameEpoch();
    check(borderlessEpoch != 0 && !ForgeAutoFull(nullptr), "borderless blocks native maximize entry");
    ForgeRequest(nullptr, true);
    check(Desired() == Window && FrameEpoch() != borderlessEpoch && nativeToggles == 2,
          "Alt+Enter restores the ordinary window from borderless");
    ForgeRequest(nullptr, true);
    check(Desired() == Borderless && nativeToggles == 2, "Alt+Enter remembers the borderless preference");
    choose(FullScreen);
    State.frameReady = borderlessEpoch;
    ForgeRequest(nullptr, true);
    check(nativeToggles == 2, "stale frame restoration cannot enter fullscreen");
    State.frameReady = FrameEpoch();
    ForgeRequest(nullptr, true);
    check(nativeToggles == 3 && nativeTarget, "current frame restoration allows native fullscreen");
    toggle = nullptr;
}
