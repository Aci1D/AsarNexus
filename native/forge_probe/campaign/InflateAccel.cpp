#include "InflateAccel.h"
#include "miniz.h"

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <vector>

namespace {
using namespace asar::inflateaccel;

using Inflate = int32_t(__fastcall*)(Stream*, int32_t);
using Allocate = void*(__fastcall*)(void*, uint32_t, uint32_t);
Inflate originalInflate{};
std::atomic<bool> installed{};
std::atomic<uint32_t> decodedBlocks{}, fallbackBlocks{};
std::atomic<uint64_t> decodedBytes{};

static_assert(offsetof(Stream, availIn) == 0x08 && offsetof(Stream, nextOut) == 0x10 &&
    offsetof(Stream, availOut) == 0x18 && offsetof(Stream, state) == 0x28 &&
    offsetof(Stream, zalloc) == 0x30 && offsetof(Stream, opaque) == 0x40 &&
    offsetof(Stream, dataType) == 0x48 && offsetof(Stream, adler) == 0x4c);
static_assert(offsetof(State, wrap) == 0x08 && offsetof(State, check) == 0x18 &&
    offsetof(State, wbits) == 0x28 && offsetof(State, window) == 0x38 &&
    offsetof(State, hold) == 0x40 && offsetof(State, bits) == 0x44);

bool tryDecode(Stream& stream) noexcept {
    auto* const state = static_cast<State*>(stream.state);
    if (!state || !Eligible(stream, *state)) return false;
    thread_local std::vector<unsigned char> scratch;
    try {
        scratch.resize(stream.availOut);
    } catch (...) {
        return false;
    }
    size_t read{}, written{};
    if (!DecodeWholeBlock({stream.nextIn, stream.availIn}, scratch, read, written) ||
        !ApplyEndState(stream, *state, read, std::span(scratch).first(written))) return false;
    ++decodedBlocks;
    decodedBytes.fetch_add(written);
    return true;
}

int32_t __fastcall inflateHook(Stream* stream, int32_t flush) noexcept {
    const auto incoming = GetLastError();
    if (installed.load() && flush == MZ_NO_FLUSH && stream && tryDecode(*stream)) {
        SetLastError(incoming);
        return StreamEnd;
    }
    ++fallbackBlocks;
    SetLastError(incoming);
    return originalInflate(stream, flush);
}
}

bool asar::inflateaccel::Eligible(const Stream& stream, const State& state) noexcept {
    return stream.nextIn && stream.nextOut && stream.availIn >= 6 && stream.availIn <= INT32_MAX &&
        stream.availOut && stream.availOut <= INT32_MAX && !stream.totalIn && !stream.totalOut &&
        !stream.msg && stream.zalloc && stream.zfree &&
        state.mode == Head && !state.last && state.wrap == 1 && !state.havedict &&
        state.wbits == 15 && !state.wsize && !state.whave && !state.wnext &&
        !state.total && !state.hold && !state.bits;
}

bool asar::inflateaccel::DecodeWholeBlock(std::span<const unsigned char> input,
    std::span<unsigned char> scratch, size_t& read, size_t& written) noexcept {
    if (input.size() < 6 || input.size() > INT32_MAX || scratch.empty() || scratch.size() > INT32_MAX ||
        input[0] != 0x78 || (input[1] & 0x20)) return false;
    auto consumed = static_cast<mz_ulong>(input.size());
    auto produced = static_cast<mz_ulong>(scratch.size());
    if (mz_uncompress2(scratch.data(), &produced, input.data(), &consumed) != MZ_OK ||
        consumed != input.size()) return false;
    read = consumed;
    written = produced;
    return true;
}

bool asar::inflateaccel::ApplyEndState(Stream& stream, State& state, size_t read,
    std::span<const unsigned char> decoded) noexcept {
    if (read != stream.availIn || read < 6 || decoded.size() > stream.availOut) return false;
    const auto written = static_cast<uint32_t>(decoded.size());
    const auto* const trailer = stream.nextIn + read - 4;
    uint32_t check{};
    for (size_t index = 0; index < 4; ++index) check = (check << 8) | trailer[index];
    if (written) {
        auto* window = reinterpret_cast<unsigned char*>(state.window);
        if (!window) {
            const auto allocate = reinterpret_cast<Allocate>(stream.zalloc);
            window = static_cast<unsigned char*>(allocate(reinterpret_cast<void*>(stream.opaque), WindowBytes, 1));
            if (!window) return false;
        }
        const auto history = std::min(written, WindowBytes);
        memcpy(window, decoded.data() + written - history, history);
        memcpy(stream.nextOut, decoded.data(), written);
        state.window = reinterpret_cast<uintptr_t>(window);
        state.wsize = WindowBytes;
        state.whave = history;
        state.wnext = history % WindowBytes;
    }
    stream.nextIn += read;
    stream.nextOut += written;
    stream.availIn = 0;
    stream.availOut -= written;
    stream.totalIn = static_cast<uint32_t>(read);
    stream.totalOut = written;
    stream.adler = check;
    stream.dataType = 64;
    state.dmax = WindowBytes;
    state.flags = 0;
    state.check = check;
    state.total = written;
    state.last = 1;
    state.mode = Done;
    return true;
}

DWORD asar::PrepareInflateAccel(unsigned char* image, NativePatchSet& patches) {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (originalInflate) return ERROR_ALREADY_INITIALIZED;
    constexpr unsigned char wrapper[]{
        0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c,0x24,0x10,0x48,0x89,0x74,0x24,0x18,0x57};
    constexpr unsigned char entry[]{
        0x89,0x54,0x24,0x10,0x48,0x89,0x4c,0x24,0x08,0x55,0x57,0x41,0x54,0x48,0x8b,0xec};
    if (memcmp(image + WrapperRva, wrapper, sizeof(wrapper)) ||
        memcmp(image + InflateRva, entry, sizeof(entry))) return ERROR_REVISION_MISMATCH;
    constexpr unsigned char call[]{0xe8,0x42,0xa7,0x2e,0x00};
    static_assert(CallRva + sizeof(call) + 0x002ea742 == InflateRva);
    if (const auto error = patches.Redirect(image + CallRva, call, reinterpret_cast<const void*>(&inflateHook), true))
        return error;
    originalInflate = reinterpret_cast<Inflate>(image + InflateRva);
    return ERROR_SUCCESS;
}

void asar::CommitInflateAccel() noexcept { if (originalInflate) installed.store(true); }
void asar::RollbackInflateAccel() noexcept { installed.store(false); originalInflate = nullptr; }
asar::inflateaccel::Status asar::ObserveInflateAccel() noexcept {
    return {installed.load(), decodedBlocks.load(), fallbackBlocks.load(), decodedBytes.load()};
}
std::string asar::InflateAccelEvidence() {
    const auto status = ObserveInflateAccel();
    char text[160]{};
    if (sprintf_s(text, "{\"installed\":%u,\"decoded\":%u,\"left\":%u,\"bytes\":%llu}", status.installed, status.decoded,
        status.left, static_cast<unsigned long long>(status.bytes)) <= 0) return "{}";
    return text;
}
