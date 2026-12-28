#pragma once
#include <cstdint>

// A timeout is diagnostic evidence, never proof that shader-bank publication
// completed. Allowing a frame with an unready bank can submit empty shaders and
// leave the native SetPipelineState consumer with a null PSO.
namespace asar {
enum class FramePermit : uint8_t { Permit, Deny, WaitExpired };
struct FrameGateFacts {
    bool pending;
    bool publicationReady;
    uint64_t waitedMs;
    uint64_t limitMs;
};
inline FramePermit DecideFramePermit(const FrameGateFacts& facts) noexcept {
    if (!facts.pending || facts.publicationReady) return FramePermit::Permit;
    return facts.waitedMs >= facts.limitMs ? FramePermit::WaitExpired : FramePermit::Deny;
}
}
