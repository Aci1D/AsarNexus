#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Owned copies of observed requests, never interpreted as admission or success.
// Wire layout matches ProbeLobbyFrames action 28 v1. Up to eight records are
// paged within 64 KiB; nextSequence acknowledges only records actually returned.
namespace asar::lobby_requests {
constexpr uint32_t Action = 28, MaxEntries = 8, MaxBodyBytes = 32768;
DWORD Record(uint32_t kind, uint32_t method, const char* path, const char* typeName,
    const void* body, size_t bodyBytes) noexcept;
DWORD Request(ProbeFrame& frame) noexcept;
}
