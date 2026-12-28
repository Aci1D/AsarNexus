#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <span>
#include <string>

namespace asar::inflateaccel {
inline constexpr uint32_t WrapperRva = 0xabce80, CallRva = 0xabcec9, InflateRva = 0xda7610;
inline constexpr int32_t Head = 0, Done = 28, StreamEnd = 1;
inline constexpr uint32_t WindowBytes = 1u << 15;

struct Status { uint32_t installed, decoded, left; uint64_t bytes; };

// Forge's x64 z_stream uses 32-bit uLong fields.
struct Stream {
    unsigned char* nextIn;
    uint32_t availIn, totalIn;
    unsigned char* nextOut;
    uint32_t availOut, totalOut;
    uint64_t msg;
    void* state;
    uint64_t zalloc, zfree, opaque;
    int32_t dataType;
    uint32_t adler, reserved;
};
struct State {
    int32_t mode, last, wrap, havedict, flags;
    uint32_t dmax, check, total;
    uint64_t head;
    uint32_t wbits, wsize, whave, wnext;
    uint64_t window;
    uint32_t hold, bits;
};

bool Eligible(const Stream& stream, const State& state) noexcept;
// The destination is scratch space. Read and written are assigned on a complete stream.
bool DecodeWholeBlock(std::span<const unsigned char> input, std::span<unsigned char> scratch,
    size_t& read, size_t& written) noexcept;
bool ApplyEndState(Stream& stream, State& state, size_t read, std::span<const unsigned char> decoded) noexcept;
}

namespace asar {
inflateaccel::Status ObserveInflateAccel() noexcept;
std::string InflateAccelEvidence();
DWORD PrepareInflateAccel(unsigned char* image, NativePatchSet& patches);
void CommitInflateAccel() noexcept;
void RollbackInflateAccel() noexcept;
}
