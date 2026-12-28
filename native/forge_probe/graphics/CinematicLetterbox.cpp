#include "CinematicLetterbox.h"
#include <bcrypt.h>
#include <atomic>
#include <intrin.h>

// Independently verified in the immutable Forge image and the live PID 31072.
// Evidence: artifacts/cinematic-letterbox-20261004/native-evidence.json.
// The original two rectangle draws have completed at this call site, before
// subtitle/overlay and fade passes. Their target binding flushes RT barriers.
namespace {
unsigned char* image{};
using Overlay = void(__fastcall*)(void*);
Overlay originalOverlay{};
std::atomic<uint32_t> installed{}, callbacks{}, fills{}, skipped{}, rejected{}, fault{};

bool matches(BCRYPT_ALG_HANDLE algorithm, uint32_t rva, ULONG length, const char* expected) noexcept {
    unsigned char hash[32]{};
    if (BCryptHash(algorithm, nullptr, 0, image + rva, length, hash, sizeof(hash)) < 0) return false;
    constexpr char digits[] = "0123456789ABCDEF";
    for (unsigned i = 0; i < sizeof(hash); ++i)
        if (digits[hash[i] >> 4] != expected[i * 2] || digits[hash[i] & 15] != expected[i * 2 + 1]) return false;
    return true;
}
template<typename T> bool read(uintptr_t address, T& result) noexcept {
    SIZE_T returned{};
    return address && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &result, sizeof(result), &returned) && returned == sizeof(result);
}
DWORD clearBars(uintptr_t callerStack, uintptr_t cinematic) {
    float amount{};
    if (!read(cinematic + 0x2c3b0, amount)) return ERROR_NOACCESS;
    // Native rectangles are undefined until the positive-amount branch runs.
    if (amount == 0) { ++skipped; return ERROR_SUCCESS; }
    if (!std::isfinite(amount) || amount < 0 || amount > 1) return ERROR_INVALID_DATA;
    const auto render = reinterpret_cast<uintptr_t(__fastcall*)()>(image + 0x15298d0)();
    D3D12_VIEWPORT viewport{}; asar::CinematicRect rectangles[2]{}; uint32_t slots{};
    uintptr_t target{}; ID3D12GraphicsCommandList* commands{};
    if (!render || !read(render + 0x31980, viewport) || !read(callerStack + 0x20, rectangles) ||
        !read(render + 0x31aa4, slots) || !read(render + 0x31aa8, target) || !read(render + 0x68, commands)) return ERROR_NOACCESS;
    // Forge uses a four-slot output array with empty slots. Visible color is
    // output zero; the array size is not the number of non-null RTVs.
    if ((slots != 1 && slots != 4) || !target || !commands) return ERROR_INVALID_STATE;
    D3D12_CPU_DESCRIPTOR_HANDLE descriptor{};
    if (!read(target + 0x40, descriptor) || !descriptor.ptr) return ERROR_NOACCESS;
    asar::CinematicBars bars{};
    if (!asar::BuildCinematicBars(amount, viewport, rectangles, bars)) return ERROR_INVALID_DATA;
    if (!bars.count) { ++skipped; return ERROR_SUCCESS; }
    constexpr float black[] = {0, 0, 0, 1};
    commands->ClearRenderTargetView(descriptor, black, bars.count, bars.rectangles);
    ++fills;
    return ERROR_SUCCESS;
}
}

DWORD asar::PrepareCinematicLetterbox(unsigned char* candidate) noexcept {
    if (!candidate || installed.load()) return ERROR_INVALID_STATE;
    image = candidate;
    BCRYPT_ALG_HANDLE algorithm{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return ERROR_NOT_SUPPORTED;
    const bool valid =
        matches(algorithm, 0x729200, 125, "1BFFC72C9FC548B83E55DEA95E25291E590F2897C7C1B6F06277D97055D77CC6") &&
        matches(algorithm, 0x15298d0, 96, "C004B295547CF7DE22E27F5DDF32934FB858E354544999B496E1067DFCCC0513") &&
        matches(algorithm, 0x1584130, 534, "40F2211BD9445DCF6AF3AAB3AD4691A833E900F42E463BA2B1E4AC2905DAB0E7") &&
        matches(algorithm, 0x6fc820, 738, "69C2BAA1ECC83A88762B9CBDEF6FB88E97B12DEEAE1630C01BAD46342B0F0C06") &&
        matches(algorithm, 0x7297a0, 1944, "BD39D42970CF788CD6669B3DF26CF682E8EA022C0CF2F5D057D6CBB13C91D4B2");
    BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!valid) return ERROR_REVISION_MISMATCH;
    originalOverlay = reinterpret_cast<Overlay>(image + 0x7297a0);
    return ERROR_SUCCESS;
}
void asar::CommitCinematicLetterbox() noexcept { installed.store(1); }
void asar::RollbackCinematicLetterbox() noexcept { installed.store(0); }

__declspec(noinline) void __fastcall asar::RenderCinematicOverlay(void* cinematic) {
    const auto incoming = GetLastError();
    ++callbacks;
    DWORD result = ERROR_INVALID_STATE;
    // The near thunk jumps, so this is the original CALL's return-address slot.
    // The caller's stack rectangles start 0x20 bytes above its pre-CALL RSP.
    const auto callerStack = reinterpret_cast<uintptr_t>(_AddressOfReturnAddress()) + sizeof(void*);
    if (_ReturnAddress() == image + CinematicOverlayCallRva + 5) {
        __try { result = clearBars(callerStack, reinterpret_cast<uintptr_t>(cinematic)); }
        __except(EXCEPTION_EXECUTE_HANDLER) { result = GetExceptionCode(); }
    }
    if (result) { ++rejected; fault.store(result); }
    SetLastError(incoming);
    originalOverlay(cinematic);
}
asar::CinematicLetterboxState asar::ObserveCinematicLetterbox() noexcept {
    return {installed.load(), callbacks.load(), fills.load(), skipped.load(), rejected.load(), fault.load()};
}
