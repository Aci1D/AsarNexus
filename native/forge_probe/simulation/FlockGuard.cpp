// Scenario flock bounds guard.
//
// See FlockGuard.h. Guards replicated `flockIndex` in `0x2793550` (`call 0x119B1A0` at `0x2793567`) against
// `[qword_145A62538] + 0xDAC` / `+0xDBC` and child source/target arrays before entering unguarded `0x119B1A0`.
#include "FlockGuard.h"
#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::flock;

uintptr_t base{};
int32_t(__fastcall* originalSpawn)(int32_t){};
std::atomic<uint32_t> available{};
std::atomic<uint32_t> kept{}, refused{}, unreadable{};
std::atomic<int32_t> lastIndex{-1}, lastCount{};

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

void recordRefusal(int32_t index, int32_t count, bool wasUnreadable) noexcept {
    if (wasUnreadable) ++unreadable;
    ++refused;
    lastIndex.store(index);
    lastCount.store(count);
}

bool childArrayReadable(uintptr_t arrayPtr, int32_t childCount, size_t childStride) noexcept {
    if (childCount < 0) return false;
    if (childCount == 0) return true;
    if (!arrayPtr || childStride == 0 || childStride > 256) return false;
    unsigned char probe[256]{};
    const auto lastOffset = static_cast<size_t>(childCount - 1) * childStride;
    return readBytes(arrayPtr, probe, childStride) && readBytes(arrayPtr + lastOffset, probe, childStride);
}

bool flockReadable(int32_t index) noexcept {
    if (!base) return false;
    uintptr_t scenario{};
    if (!read(base + ScenarioGlobalRva, scenario) || !scenario) {
        recordRefusal(index, 0, true);
        return false;
    }
    int32_t count{};
    uintptr_t flocks{};
    if (!read(scenario + FlockCountOffset, count) || !read(scenario + FlocksOffset, flocks)) {
        recordRefusal(index, 0, true);
        return false;
    }
    if (index < 0 || count <= 0 || index >= count) {
        recordRefusal(index, count, false);
        return false;
    }
    if (!flocks) {
        recordRefusal(index, count, true);
        return false;
    }
    unsigned char element[FlockStride]{};
    if (!readBytes(flocks + static_cast<size_t>(index) * FlockStride, element, sizeof(element))) {
        recordRefusal(index, count, true);
        return false;
    }
    uintptr_t sources{}, targets{};
    int32_t sourceCount{}, targetCount{};
    memcpy(&sources, element + SourcesOffset, sizeof(sources));
    memcpy(&sourceCount, element + SourceCountOffset, sizeof(sourceCount));
    memcpy(&targets, element + TargetsOffset, sizeof(targets));
    memcpy(&targetCount, element + TargetCountOffset, sizeof(targetCount));
    if (!childArrayReadable(sources, sourceCount, SourceStride) ||
        !childArrayReadable(targets, targetCount, TargetStride)) {
        recordRefusal(index, count, true);
        return false;
    }
    return true;
}

int32_t __fastcall spawn(int32_t index) noexcept {
    const auto incoming = GetLastError();
    const auto original = originalSpawn;
    if (!original || !flockReadable(index)) {
        SetLastError(incoming);
        return -1;
    }
    ++kept;
    int32_t result = -1;
    __try { result = original(index); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        recordRefusal(index, lastCount.load(), true);
        result = -1;
    }
    SetLastError(incoming);
    return result;
}
}

DWORD asar::PrepareFlockGuard(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (available.load()) return ERROR_ALREADY_INITIALIZED;

    static constexpr unsigned char spawnPrologue[27] = {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24,
        0x20, 0x57, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0x3D, 0x7D, 0x73, 0x8C, 0x04};
    static constexpr unsigned char createObjectPrologue[23] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48,
        0x83, 0xEC, 0x30, 0x48, 0x8B, 0xF1, 0x8B, 0xFA, 0x41, 0x8B, 0x09};

    const auto imageBase = reinterpret_cast<uintptr_t>(image);
    unsigned char gotSpawn[sizeof(spawnPrologue)]{};
    unsigned char gotCreateObject[sizeof(createObjectPrologue)]{};
    if (!readBytes(imageBase + SpawnRva, gotSpawn, sizeof(gotSpawn)) ||
        memcmp(gotSpawn, spawnPrologue, sizeof(spawnPrologue)))
        return ERROR_REVISION_MISMATCH;
    if (!readBytes(imageBase + CreateObjectRva, gotCreateObject, sizeof(gotCreateObject)) ||
        memcmp(gotCreateObject, createObjectPrologue, sizeof(createObjectPrologue)))
        return ERROR_REVISION_MISMATCH;

    unsigned char callSpawn[5]{};
    if (!verifyRel32Call(imageBase, CallSpawnRva, SpawnRva, callSpawn)) return ERROR_REVISION_MISMATCH;
    if (patches.Overlaps(image + CallSpawnRva, sizeof(callSpawn))) return ERROR_INVALID_PARAMETER;

    const auto error = patches.Redirect(
        image + CallSpawnRva, callSpawn, reinterpret_cast<const void*>(&spawn), true);
    if (error != ERROR_SUCCESS) return error;

    base = imageBase;
    originalSpawn = reinterpret_cast<decltype(originalSpawn)>(image + SpawnRva);
    return ERROR_SUCCESS;
}

void asar::CommitFlockGuard() noexcept {
    if (base) available.store(1);
}

void asar::RollbackFlockGuard() noexcept {
    available.store(0);
    base = 0;
    originalSpawn = nullptr;
}

asar::flock::Status asar::ObserveFlockGuard() noexcept {
    return {
        available.load(),
        kept.load(),
        refused.load(),
        unreadable.load(),
        lastIndex.load(),
        lastCount.load()};
}

std::string asar::FlockGuardEvidence() {
    const auto status = ObserveFlockGuard();
    char text[256]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"kept\":%u,\"refused\":%u,\"unreadable\":%u,\"lastIndex\":%d,\"lastCount\":%d}",
            status.available, status.kept, status.refused, status.unreadable,
            status.lastIndex, status.lastCount) <= 0)
        return "{}";
    return text;
}
