#pragma once
#include "ProbeProtocol.h"
#include "CampaignPatchTransaction.h"
#include <atomic>
#include <cstdint>

namespace asar { struct MovieInput; }
namespace asar::campaign {

DWORD ReadMovieInputFromHandle(HANDLE assetHandle, uint64_t assetSize, const wchar_t* path, asar::MovieInput& out);

struct AudioProbeState {
    std::atomic<uint32_t> phase{};
    std::atomic<uint32_t> fault{};
    std::atomic<uint32_t> result{};
    std::atomic<uint32_t> packageId{};
    std::atomic<uint32_t> languageResult{};
};

struct MovieProbeState {
    std::atomic<uint32_t> phase{};
    std::atomic<uint32_t> fault{};
    std::atomic<uint32_t> opens{};
    std::atomic<uint32_t> stamp{};
    std::atomic<uint32_t> imageBytes{};
    std::atomic<uint32_t> importRva{};
};

DWORD HandleAudioProbe(
    ProbeFrame& frame,
    unsigned char* image,
    bool active,
    HANDLE packagePck,
    HANDLE dialogueFile,
    uint64_t dialogueSize,
    AudioProbeState& state);

DWORD HandleMovieProbe(
    ProbeFrame& frame,
    bool active,
    bool hasIntroMovie,
    BridgeOpenFn expectedOpen,
    BridgeOpenFn replacementOpen,
    MovieProbeState& state);

} // namespace asar::campaign
