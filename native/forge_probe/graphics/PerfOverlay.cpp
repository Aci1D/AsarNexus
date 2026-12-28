#include "PerfOverlay.h"
#include "ForgeImageProfile.h"
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <span>

namespace {
using namespace asar;

constexpr uint32_t kRvaPostWorldUiPrologue = 0x15CF050u, kRvaHookCallSite = 0x15CF25Fu;
constexpr uint32_t kRvaStatusLinesRender = 0x1573CE0u, kRvaStatusLinesRet = 0x0AC7260u;
constexpr uint32_t kRvaDrawStringCtor = 0x1569070u, kRvaDrawStringDtor = 0x0AB5400u;
constexpr uint32_t kRvaDrawStringUserScaleInit = 0x0AB52D9u;
constexpr uint32_t kRvaFontCacheCtor = 0x0AB7640u, kRvaFontCacheDtor = 0x0AB76F0u;
constexpr uint32_t kRvaSetFont = 0x0AB7130u, kRvaSetJustification = 0x0AB7160u;
constexpr uint32_t kRvaSetColor = 0x0AB6EB0u, kRvaSetShadowColor = 0x0AB7180u;
constexpr uint32_t kRvaGetLineHeight = 0x0AB6850u, kRvaGetLineHeightScaleMul = 0x0AB686Eu;
constexpr uint32_t kRvaGetTitleSafeBounds = 0x1C77C50u;
constexpr uint32_t kRvaSetBounds = 0x0AB6DE0u, kRvaDrawAscii = 0x1569390u;
constexpr uint32_t kRvaFontPackagePtr = 0x5B71268u, kRvaFrameTimingPtr = 0x6075F70u;
constexpr uint32_t kRvaSimMs = 0x6075F88u, kRvaRenMs = 0x6075F90u, kRvaGpuMs = 0x6075F98u;
constexpr uint32_t kRvaServerMs = 0x6075FA0u, kRvaPvsMatch = 0x5A3BDC0u;

constexpr size_t kDrawStringBytes = 0x1D60u;
constexpr size_t kOffsetDrawStringUserScale = 0x4Cu;
constexpr int32_t kOverlayFontSubtitle20 = 1; // font_package slot 1: 4-bit AA subtitle-20 (clamped [0, 1] in SetFont).
constexpr float kOverlayFontScale = 0.50f;    // Scales 32px subtitle-20 to 16/24/32(1:1)/48px across 720p..4K.
static_assert(kOffsetDrawStringUserScale + sizeof(kOverlayFontScale) <= kDrawStringBytes);

struct RealArgbColor { float a, r, g, b; };
struct Rect2D { int16_t top, left, bottom, right; };
static_assert(sizeof(RealArgbColor) == 16 && sizeof(Rect2D) == 8);

struct ByteGuard { uint32_t rva; uint8_t size; unsigned char bytes[12]; };
constexpr unsigned char kExpectedHookCall[]{0xE8, 0x7C, 0x4A, 0xFA, 0xFF};
constexpr ByteGuard kGuards[]{
    {kRvaPostWorldUiPrologue, 9, {0x48, 0x8B, 0xC4, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x60}},
    {kRvaHookCallSite, 5, {0xE8, 0x7C, 0x4A, 0xFA, 0xFF}},
    {kRvaStatusLinesRender, 5, {0xE9, 0x7B, 0x35, 0x55, 0xFF}},
    {kRvaStatusLinesRet, 3, {0xC2, 0x00, 0x00}},
    {kRvaDrawStringCtor, 10, {0x48, 0x89, 0x4C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x30}},
    {kRvaDrawStringDtor, 11, {0x48, 0x8D, 0x05, 0x99, 0x44, 0x96, 0x02, 0x48, 0x89, 0x01, 0xC3}},
    {kRvaFontCacheCtor, 6, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x20}},
    {kRvaFontCacheDtor, 10, {0x48, 0x8D, 0x05, 0x19, 0x24, 0x96, 0x02, 0x48, 0x89, 0x01}},
    {kRvaSetFont, 8, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x33, 0xC0}},
    {kRvaSetJustification, 4, {0x89, 0x51, 0x24, 0xC3}},
    {kRvaSetColor, 8, {0x41, 0xB0, 0x01, 0xE9, 0x08, 0x00, 0x00, 0x00}},
    {kRvaSetShadowColor, 7, {0x48, 0x83, 0xEC, 0x28, 0x0F, 0x10, 0x02}},
    {kRvaGetLineHeight, 9, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0xD9}},
    {kRvaGetTitleSafeBounds, 5, {0xE9, 0x8B, 0x1E, 0x8B, 0xFF}},
    {kRvaSetBounds, 10, {0x48, 0x85, 0xD2, 0x74, 0x5E, 0x44, 0x0F, 0xBF, 0x4A, 0x02}},
    {kRvaDrawAscii, 5, {0xE9, 0x9B, 0xC4, 0x54, 0xFF}},
    {kRvaDrawStringUserScaleInit, 7, {0xC7, 0x43, 0x4C, 0x00, 0x00, 0x80, 0x3F}},
    {kRvaGetLineHeightScaleMul, 10, {0xF3, 0x0F, 0x59, 0x73, 0x4C, 0xE8, 0xD8, 0x22, 0x00, 0x00}},
};

unsigned char* gImage{};
std::atomic<bool> gCommitted{false}, gConfigured{false};
std::atomic<uint8_t> gMode{0};
std::atomic<uint16_t> gToggleKey{0x73};
std::atomic<uint64_t> gConfigEpoch{1}, gRenders{0}, gToggles{0};
std::atomic<uint32_t> gFault{0};
std::atomic<CoopActiveQueryFn> gCoopQuery{nullptr};

float sanitizeMetric(float v) noexcept { return (std::isfinite(v) && v >= 0.0f && v < 10000.0f) ? v : 0.0f; }

bool checkGuard(const unsigned char* image, const ByteGuard& g) noexcept {
    unsigned char actual[12]{}; SIZE_T read{};
    return g.size <= sizeof(actual) && ReadProcessMemory(GetCurrentProcess(), image + g.rva, actual, g.size, &read) &&
        read == g.size && memcmp(actual, g.bytes, g.size) == 0;
}

void sampleTelemetryGuarded(const unsigned char* img, PerfTelemetrySample& out) noexcept {
    out = {};
    if (!img) return;
    if (const auto fn = gCoopQuery.load(std::memory_order_acquire)) out.coopActive = fn();
    __try {
        uintptr_t timing = 0;
        memcpy(&timing, img + kRvaFrameTimingPtr, sizeof(timing));
        if (timing >= 0x10000u) memcpy(&out.fps, reinterpret_cast<const void*>(timing + 0x28u), sizeof(out.fps));
        memcpy(&out.simMs, img + kRvaSimMs, sizeof(out.simMs));
        memcpy(&out.renMs, img + kRvaRenMs, sizeof(out.renMs));
        memcpy(&out.gpuMs, img + kRvaGpuMs, sizeof(out.gpuMs));
        memcpy(&out.serverMs, img + kRvaServerMs, sizeof(out.serverMs));
        out.pvs = *(img + kRvaPvsMatch) != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        out.fps = out.simMs = out.renMs = out.gpuMs = out.serverMs = 0.0f; out.pvs = false;
    }
}

void drawOverlayWithFontCache(unsigned char* img, const PerfOverlayLines& lines) noexcept {
    alignas(16) unsigned char drawStr[kDrawStringBytes];
    alignas(16) unsigned char fontCache[0x20];
    bool drawInit = false, cacheInit = false;
    __try {
        reinterpret_cast<void* (__fastcall*)(void*)>(img + kRvaDrawStringCtor)(drawStr); drawInit = true;
        reinterpret_cast<void* (__fastcall*)(void*)>(img + kRvaFontCacheCtor)(fontCache); cacheInit = true;
        reinterpret_cast<void (__fastcall*)(void*, int32_t)>(img + kRvaSetFont)(drawStr, kOverlayFontSubtitle20);
        // c_draw_string has no separate set_scale export; native wrappers write user_scale at +0x4C directly.
        memcpy(drawStr + kOffsetDrawStringUserScale, &kOverlayFontScale, sizeof(kOverlayFontScale));
        reinterpret_cast<void (__fastcall*)(void*, int32_t)>(img + kRvaSetJustification)(drawStr, 0);
        constexpr RealArgbColor kFg{1.0f, 0.96f, 0.98f, 1.0f}, kShadow{0.85f, 0.0f, 0.0f, 0.0f};
        reinterpret_cast<void (__fastcall*)(void*, const RealArgbColor*)>(img + kRvaSetColor)(drawStr, &kFg);
        reinterpret_cast<void (__fastcall*)(void*, const RealArgbColor*)>(img + kRvaSetShadowColor)(drawStr, &kShadow);
        Rect2D rect{};
        reinterpret_cast<void (__fastcall*)(Rect2D*)>(img + kRvaGetTitleSafeBounds)(&rect);
        if (rect.right <= rect.left || rect.bottom <= rect.top) rect = Rect2D{24, 32, 700, 1248};
        const auto setBounds = reinterpret_cast<void (__fastcall*)(void*, const Rect2D*)>(img + kRvaSetBounds);
        const auto drawAscii = reinterpret_cast<bool (__fastcall*)(void*, void*, const char*)>(img + kRvaDrawAscii);
        setBounds(drawStr, &rect);
        drawAscii(drawStr, fontCache, lines.line1);
        if (lines.hasLine2 && lines.line2[0] != '\0') {
            int16_t lh = reinterpret_cast<int16_t (__fastcall*)(const void*)>(img + kRvaGetLineHeight)(drawStr);
            const int32_t nextTop = static_cast<int32_t>(rect.top) + static_cast<int32_t>(lh > 0 ? lh : 20) + 2;
            if (nextTop < rect.bottom) {
                rect.top = static_cast<int16_t>(nextTop);
                setBounds(drawStr, &rect);
                drawAscii(drawStr, fontCache, lines.line2);
            }
        }
        gRenders.fetch_add(1, std::memory_order_relaxed);
    } __finally {
        if (cacheInit) reinterpret_cast<void (__fastcall*)(void*)>(img + kRvaFontCacheDtor)(fontCache);
        if (drawInit) reinterpret_cast<void (__fastcall*)(void*)>(img + kRvaDrawStringDtor)(drawStr);
    }
}

void renderPerfOverlayGuarded(unsigned char* img, uint8_t mode) noexcept {
    static PerfOverlayLines cachedLines{};
    static uint64_t cachedEpoch = 0;
    static int64_t lastQpc = 0, qpcFreq = 0;
    __try {
        void* fontPkg = nullptr;
        memcpy(&fontPkg, img + kRvaFontPackagePtr, sizeof(fontPkg));
        if (!fontPkg) return;
        LARGE_INTEGER now{}, freq{};
        QueryPerformanceCounter(&now);
        if (qpcFreq == 0) { QueryPerformanceFrequency(&freq); qpcFreq = freq.QuadPart > 0 ? freq.QuadPart : 10000000ll; }
        const uint64_t epoch = gConfigEpoch.load(std::memory_order_acquire);
        if (epoch != cachedEpoch || lastQpc == 0 || (now.QuadPart - lastQpc) * 5 >= qpcFreq) {
            PerfTelemetrySample sample{};
            sampleTelemetryGuarded(img, sample);
            FormatPerfOverlayLines(mode, sample, cachedLines);
            cachedEpoch = epoch; lastQpc = now.QuadPart;
        }
        if (cachedLines.line1[0] != '\0') drawOverlayWithFontCache(img, cachedLines);
    } __except (EXCEPTION_EXECUTE_HANDLER) { gFault.store(GetExceptionCode(), std::memory_order_relaxed); }
}

void __fastcall renderPerfOverlayHook() noexcept {
    if (!gCommitted.load(std::memory_order_acquire)) return;
    const uint8_t mode = gMode.load(std::memory_order_relaxed);
    if (mode == 0u || !gImage) return;
    const DWORD savedError = GetLastError();
    renderPerfOverlayGuarded(gImage, mode);
    SetLastError(savedError);
}
} // namespace

bool asar::ValidPerfOverlayOptions(const PerfOverlayOptions& o) noexcept {
    return o.magic == kPerfOverlayMagic && o.version == kPerfOverlayVersion && o.mode <= 2u &&
        o.reserved0 == 0u && o.reserved1 == 0u && (o.toggleKey == 0u || (o.toggleKey >= 0x70u && o.toggleKey <= 0x7Bu));
}
void asar::SetPerfOverlayCoopQuery(CoopActiveQueryFn fn) noexcept { gCoopQuery.store(fn, std::memory_order_release); }

DWORD asar::ConfigurePerfOverlay(const PerfOverlayOptions& opts) noexcept {
    if (!ValidPerfOverlayOptions(opts)) return ERROR_INVALID_PARAMETER;
    gMode.store(opts.mode, std::memory_order_relaxed);
    gToggleKey.store(opts.toggleKey, std::memory_order_relaxed);
    gConfigured.store(true, std::memory_order_relaxed);
    gConfigEpoch.fetch_add(1, std::memory_order_release);
    return ERROR_SUCCESS;
}

bool asar::ShouldTogglePerfOverlayKey(uint32_t vk) noexcept {
    const uint16_t key = gToggleKey.load(std::memory_order_relaxed);
    return key != 0u && vk == key;
}

uint8_t asar::CyclePerfOverlayMode() noexcept {
    uint8_t cur = gMode.load(std::memory_order_relaxed), next = 0;
    do { next = static_cast<uint8_t>((cur + 1u) % 3u); }
    while (!gMode.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_relaxed));
    gToggles.fetch_add(1, std::memory_order_relaxed);
    gConfigEpoch.fetch_add(1, std::memory_order_release);
    return next;
}
uint8_t asar::CurrentPerfOverlayMode() noexcept { return gMode.load(std::memory_order_relaxed); }

void asar::FormatPerfOverlayLines(uint8_t mode, const PerfTelemetrySample& s, PerfOverlayLines& out) noexcept {
    out = {};
    if (mode == 0u) return;
    snprintf(out.line1, sizeof(out.line1), "FPS %.0f", sanitizeMetric(s.fps));
    if (mode < 2u) return;
    const float sim = sanitizeMetric(s.simMs), ren = sanitizeMetric(s.renMs), gpu = sanitizeMetric(s.gpuMs);
    const char* pvs = s.pvs ? "ON" : "OFF";
    if (s.coopActive && std::isfinite(s.serverMs) && s.serverMs > 0.05f && s.serverMs < 10000.0f) {
        snprintf(out.line2, sizeof(out.line2), "SIM %.1fms | REN %.1fms | GPU %.1fms | PVS %s | SERVER %.1fms",
            sim, ren, gpu, pvs, s.serverMs);
    } else {
        snprintf(out.line2, sizeof(out.line2), "SIM %.1fms | REN %.1fms | GPU %.1fms | PVS %s", sim, ren, gpu, pvs);
    }
    out.hasLine2 = true;
}

DWORD asar::PreparePerfOverlay(unsigned char* image, NativePatchSet& patches) noexcept {
    if (!image || !VerifyForgePeHeaders(image)) return ERROR_REVISION_MISMATCH;
    for (const auto& guard : kGuards) if (!checkGuard(image, guard)) return ERROR_REVISION_MISMATCH;
    if (const auto pinErr = NativePatchSet::PinModuleFor(reinterpret_cast<const void*>(&renderPerfOverlayHook))) return pinErr;
    gImage = image;
    gCommitted.store(false, std::memory_order_release);
    try {
        return patches.Redirect(image + kRvaHookCallSite, std::span<const unsigned char>(kExpectedHookCall),
            reinterpret_cast<const void*>(&renderPerfOverlayHook), true);
    } catch (...) { gImage = nullptr; return ERROR_UNHANDLED_EXCEPTION; }
}
void asar::CommitPerfOverlay() noexcept { gCommitted.store(true, std::memory_order_release); }
void asar::RollbackPerfOverlay() noexcept { gCommitted.store(false, std::memory_order_release); gImage = nullptr; }

DWORD asar::PerfOverlayRequest(ProbeFrame& frame, unsigned char* image) noexcept {
    if (frame.operation == 50u) {
        if (frame.requested != sizeof(PerfOverlayOptions)) return ERROR_INVALID_PARAMETER;
        PerfOverlayOptions opts{}; memcpy(&opts, frame.bytes, sizeof(opts));
        if (const auto err = ConfigurePerfOverlay(opts)) return err;
    } else if (frame.operation != 51u || frame.requested != 0u) return ERROR_INVALID_PARAMETER;
    PerfTelemetrySample sample{};
    if (image && VerifyForgePeHeaders(image)) sampleTelemetryGuarded(image, sample);
    char text[512]{};
    const int n = sprintf_s(text,
        "{\"version\":1,\"configured\":%s,\"committed\":%s,\"mode\":%u,\"toggleKey\":%u,"
        "\"renders\":%llu,\"toggles\":%llu,\"fault\":%u,"
        "\"fps\":%.1f,\"simMs\":%.1f,\"renMs\":%.1f,\"gpuMs\":%.1f,\"serverMs\":%.1f,\"pvs\":%s,\"coopActive\":%s}",
        gConfigured.load(std::memory_order_relaxed) ? "true" : "false",
        gCommitted.load(std::memory_order_acquire) ? "true" : "false",
        static_cast<unsigned>(gMode.load(std::memory_order_relaxed)),
        static_cast<unsigned>(gToggleKey.load(std::memory_order_relaxed)),
        static_cast<unsigned long long>(gRenders.load(std::memory_order_relaxed)),
        static_cast<unsigned long long>(gToggles.load(std::memory_order_relaxed)),
        gFault.load(std::memory_order_relaxed),
        sanitizeMetric(sample.fps), sanitizeMetric(sample.simMs), sanitizeMetric(sample.renMs),
        sanitizeMetric(sample.gpuMs), sanitizeMetric(sample.serverMs),
        sample.pvs ? "true" : "false", sample.coopActive ? "true" : "false");
    if (n <= 0) return ERROR_INVALID_DATA;
    memcpy(frame.bytes, text, static_cast<size_t>(n));
    frame.returned = static_cast<uint32_t>(n);
    return ERROR_SUCCESS;
}
