// Scenario scripted sound placement bounds guard.
//
// See ScriptedSoundGuard.h. Both replication calls in `0x27973E0` are validated against `[qword_145A62538] + 0x694` /
// `+0x6A4` before entering Forge's unguarded helpers `0xAA25C0` and `0xAA25D0`.
#include "ScriptedSoundGuard.h"
#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::scriptedSounds;

uintptr_t base{};
void(__fastcall* originalActivate)(int32_t){};
void(__fastcall* originalDeactivate)(int32_t){};
std::atomic<uint32_t> available{};
std::atomic<uint32_t> kept{}, refused{}, unreadable{}, activateRefused{}, deactivateRefused{};
std::atomic<int32_t> lastIndex{-1}, lastCount{};
std::atomic<uint32_t> lastActivate{};

bool readBytes(uintptr_t address, void* out, size_t bytes) noexcept {
    if (!address) return false;
    __try { memcpy(out, reinterpret_cast<const void*>(address), bytes); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
template<class T> bool read(uintptr_t address, T& value) noexcept { return readBytes(address, &value, sizeof(T)); }

bool verifyRel32Call(uintptr_t imageBase, uint32_t callRva, uint32_t targetRva, unsigned char (&outCall)[5]) noexcept {
    if (!readBytes(imageBase + callRva, outCall, sizeof(outCall))) return false;
    if (outCall[0] != 0xE8) return false;
    int32_t relative{};
    memcpy(&relative, outCall + 1, sizeof(relative));
    const auto target = imageBase + callRva + 5 + static_cast<intptr_t>(relative);
    return target == imageBase + targetRva;
}

void recordRefusal(int32_t index, int32_t count, bool isActivate, bool wasUnreadable) noexcept {
    if (wasUnreadable) ++unreadable;
    ++refused;
    if (isActivate) ++activateRefused;
    else ++deactivateRefused;
    lastIndex.store(index);
    lastCount.store(count);
    lastActivate.store(isActivate ? 1u : 0u);
}

bool placementReadable(int32_t index, bool isActivate) noexcept {
    if (!base) return false;
    uintptr_t scenario{};
    if (!read(base + ScenarioGlobalRva, scenario) || !scenario) {
        recordRefusal(index, 0, isActivate, true);
        return false;
    }
    int32_t count{};
    uintptr_t elements{};
    if (!read(scenario + PlacementCountOffset, count) || !read(scenario + PlacementsOffset, elements)) {
        recordRefusal(index, 0, isActivate, true);
        return false;
    }
    if (index < 0 || count <= 0 || index >= count) {
        recordRefusal(index, count, isActivate, false);
        return false;
    }
    if (!elements) {
        recordRefusal(index, count, isActivate, true);
        return false;
    }
    const auto element = elements + static_cast<size_t>(index) * PlacementStride;
    uint32_t flags{};
    int32_t soundCount{};
    if (!read(element + ElementFlagsOffset, flags) || !read(element + ElementSoundCountOffset, soundCount)) {
        recordRefusal(index, count, isActivate, true);
        return false;
    }
    // Activate returns immediately when `(flags & 2) != 0`; deactivate loops `soundCount` unconditionally.
    const bool touchesSounds = soundCount > 0 && (!isActivate || ((flags >> 1) & 1u) == 0);
    if (touchesSounds) {
        uintptr_t sounds{};
        if (!read(element + ElementSoundsOffset, sounds) || !sounds) {
            recordRefusal(index, count, isActivate, true);
            return false;
        }
        uint32_t slotHandle{};
        const auto lastSlotOffset = static_cast<size_t>(soundCount - 1) * SoundSlotStride + SoundSlotHandleOffset;
        if (!read(sounds + SoundSlotHandleOffset, slotHandle) || !read(sounds + lastSlotOffset, slotHandle)) {
            recordRefusal(index, count, isActivate, true);
            return false;
        }
    }
    return true;
}

void __fastcall invokeGuarded(int32_t index, bool isActivate) noexcept {
    const auto incoming = GetLastError();
    const auto original = isActivate ? originalActivate : originalDeactivate;
    if (!original || !placementReadable(index, isActivate)) {
        SetLastError(incoming);
        return;
    }
    ++kept;
    __try { original(index); }
    __except (EXCEPTION_EXECUTE_HANDLER) { ++unreadable; ++refused; }
    SetLastError(incoming);
}

void __fastcall activate(int32_t index) noexcept { invokeGuarded(index, true); }
void __fastcall deactivate(int32_t index) noexcept { invokeGuarded(index, false); }
}

DWORD asar::PrepareScriptedSoundGuard(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (available.load()) return ERROR_ALREADY_INITIALIZED;

    static constexpr unsigned char activateThunk[7] = {0xB2, 0x01, 0xE9, 0xE9, 0x01, 0x00, 0x00};
    static constexpr unsigned char activateImplPrologue[17] = {
        0x40, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x05, 0x77, 0xFD, 0xFB, 0x04};
    static constexpr unsigned char deactivatePrologue[16] = {
        0x40, 0x53, 0x57, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x05, 0x58, 0xFF, 0xFB, 0x04};

    const auto imageBase = reinterpret_cast<uintptr_t>(image);
    unsigned char gotActivateThunk[sizeof(activateThunk)]{};
    unsigned char gotActivateImpl[sizeof(activateImplPrologue)]{};
    unsigned char gotDeactivate[sizeof(deactivatePrologue)]{};
    if (!readBytes(imageBase + ActivateRva, gotActivateThunk, sizeof(gotActivateThunk)) ||
        memcmp(gotActivateThunk, activateThunk, sizeof(activateThunk)))
        return ERROR_REVISION_MISMATCH;
    if (!readBytes(imageBase + ActivateImplRva, gotActivateImpl, sizeof(gotActivateImpl)) ||
        memcmp(gotActivateImpl, activateImplPrologue, sizeof(activateImplPrologue)))
        return ERROR_REVISION_MISMATCH;
    if (!readBytes(imageBase + DeactivateRva, gotDeactivate, sizeof(gotDeactivate)) ||
        memcmp(gotDeactivate, deactivatePrologue, sizeof(deactivatePrologue)))
        return ERROR_REVISION_MISMATCH;

    unsigned char callActivate[5]{}, callDeactivate[5]{};
    if (!verifyRel32Call(imageBase, CallActivateRva, ActivateRva, callActivate)) return ERROR_REVISION_MISMATCH;
    if (!verifyRel32Call(imageBase, CallDeactivateRva, DeactivateRva, callDeactivate)) return ERROR_REVISION_MISMATCH;

    if (patches.Overlaps(image + CallActivateRva, sizeof(callActivate)) ||
        patches.Overlaps(image + CallDeactivateRva, sizeof(callDeactivate)))
        return ERROR_INVALID_PARAMETER;

    const auto firstError = patches.Redirect(
        image + CallActivateRva, callActivate, reinterpret_cast<const void*>(&activate), true);
    if (firstError != ERROR_SUCCESS) return firstError;

    const auto secondError = patches.Redirect(
        image + CallDeactivateRva, callDeactivate, reinterpret_cast<const void*>(&deactivate), true);
    if (secondError != ERROR_SUCCESS) return secondError;

    base = imageBase;
    originalActivate = reinterpret_cast<decltype(originalActivate)>(image + ActivateRva);
    originalDeactivate = reinterpret_cast<decltype(originalDeactivate)>(image + DeactivateRva);
    return ERROR_SUCCESS;
}

void asar::CommitScriptedSoundGuard() noexcept {
    if (base) available.store(1);
}

void asar::RollbackScriptedSoundGuard() noexcept {
    available.store(0);
    base = 0;
    originalActivate = nullptr;
    originalDeactivate = nullptr;
}

asar::scriptedSounds::Status asar::ObserveScriptedSoundGuard() noexcept {
    return {
        available.load(),
        kept.load(),
        refused.load(),
        unreadable.load(),
        activateRefused.load(),
        deactivateRefused.load(),
        lastIndex.load(),
        lastCount.load(),
        lastActivate.load()};
}

std::string asar::ScriptedSoundGuardEvidence() {
    const auto status = ObserveScriptedSoundGuard();
    char text[320]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"kept\":%u,\"refused\":%u,\"unreadable\":%u,"
            "\"activateRefused\":%u,\"deactivateRefused\":%u,\"lastIndex\":%d,\"lastCount\":%d,\"lastActivate\":%u}",
            status.available, status.kept, status.refused, status.unreadable,
            status.activateRefused, status.deactivateRefused,
            status.lastIndex, status.lastCount, status.lastActivate) <= 0)
        return "{}";
    return text;
}
