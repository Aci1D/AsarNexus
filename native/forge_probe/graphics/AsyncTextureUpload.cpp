#include "AsyncTextureUpload.h"
#include <atomic>
#include <cstdio>
#include <cstring>

namespace {
using namespace asar::uploads;
std::atomic<bool> installed{};
}

DWORD asar::PrepareAsyncTextureUpload(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (installed.load()) return ERROR_ALREADY_INITIALIZED;
    if (memcmp(image + WaitingRva, Prologue, sizeof(Prologue)) ||
        memcmp(image + NotWaitingRva, Prologue, sizeof(Prologue)))
        return ERROR_REVISION_MISMATCH;
    if (image[WaitingRva + FlagOffset] != 1 || image[NotWaitingRva + FlagOffset] != 0)
        return ERROR_REVISION_MISMATCH;
    // The streamer's call must still be the waiting wrapper.
    unsigned char before[5]{};
    memcpy(before, image + CallRva, sizeof(before));
    if (before[0] != 0xe8) return ERROR_REVISION_MISMATCH;
    int32_t relative{};
    memcpy(&relative, before + 1, sizeof(relative));
    if (relative != static_cast<int32_t>(WaitingRva) - static_cast<int32_t>(CallRva + sizeof(before)))
        return ERROR_REVISION_MISMATCH;
    if (patches.Overlaps(image + CallRva, sizeof(before))) return ERROR_INVALID_PARAMETER;
    // Same relocation, other target: nothing else in the encoding changes.
    NativePatch patch{image + CallRva, std::vector<unsigned char>(before, before + sizeof(before)),
        std::vector<unsigned char>(before, before + sizeof(before))};
    const auto displacement = static_cast<int32_t>(NotWaitingRva) - static_cast<int32_t>(CallRva + sizeof(before));
    memcpy(patch.after.data() + 1, &displacement, sizeof(displacement));
    patches.sites.push_back(std::move(patch));
    return ERROR_SUCCESS;
}

bool asar::AsyncTextureUploadInstalled() noexcept { return installed.load(); }

void asar::CommitAsyncTextureUpload() noexcept { installed.store(true); }
void asar::RollbackAsyncTextureUpload() noexcept { installed.store(false); }

std::string asar::AsyncTextureUploadEvidence() {
    char text[96]{};
    if (sprintf_s(text, "{\"installed\":%u}", installed.load() ? 1u : 0u) <= 0) return "{}";
    return text;
}
