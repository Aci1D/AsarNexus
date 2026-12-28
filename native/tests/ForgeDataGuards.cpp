#include "NativeTests.h"
#include "InflateAccel.h"
#include "SoundTagGuard.h"

#include <algorithm>
#include <cstring>

namespace {
constexpr std::array<unsigned char, 16> ZlibBlock{
    0x78,0x9c,0xcb,0x48,0xcd,0xc9,0xc9,0x57,0xc8,0x40,0x90,0x00,0x3a,0x2e,0x06,0x7d};

void* __fastcall windowAllocate(void* storage, uint32_t items, uint32_t size) {
    return items == asar::inflateaccel::WindowBytes && size == 1 ? storage : nullptr;
}
void __fastcall windowFree(void*, void*) {}

struct InflateFixture {
    using Byte = unsigned char;
    std::array<Byte, ZlibBlock.size()> input = ZlibBlock;
    std::array<Byte, 18> output{};
    std::array<Byte, asar::inflateaccel::WindowBytes> window{};
    asar::inflateaccel::State state{};
    asar::inflateaccel::Stream stream{};

    InflateFixture() {
        state.wrap = 1;
        state.wbits = 15;
        stream.nextIn = input.data();
        stream.availIn = static_cast<uint32_t>(input.size());
        stream.nextOut = output.data();
        stream.availOut = static_cast<uint32_t>(output.size());
        stream.state = &state;
        stream.zalloc = reinterpret_cast<uintptr_t>(&windowAllocate);
        stream.zfree = reinterpret_cast<uintptr_t>(&windowFree);
        stream.opaque = reinterpret_cast<uintptr_t>(window.data());
    }
};

void testEligible() {
    using namespace asar::inflateaccel;
    InflateFixture caseData;
    const auto initial = caseData.state;
    check(Eligible(caseData.stream, initial), "initial zlib stream is eligible");
    for (const uint32_t invalid : {0u, 5u, UINT32_MAX}) {
        caseData.stream.availIn = invalid;
        check(!Eligible(caseData.stream, initial), "invalid block sizes use native inflate");
    }
    caseData.stream.availIn = static_cast<uint32_t>(caseData.input.size());
    caseData.stream.totalOut = 1;
    check(!Eligible(caseData.stream, initial), "partially decoded stream uses native inflate");
    caseData.stream.totalOut = 0;
    caseData.state.mode = Done;
    check(!Eligible(caseData.stream, caseData.state), "a finished stream remains native");
    caseData.state = initial;
    caseData.state.bits = 1;
    check(!Eligible(caseData.stream, caseData.state), "a stream with read-ahead bits remains native");
    caseData.state = initial;
    caseData.state.wrap = 3;
    check(!Eligible(caseData.stream, caseData.state), "gzip-capable mode remains native");
}

void testWholeBlockDecode() {
    using namespace asar::inflateaccel;
    std::array<unsigned char, 18> scratch{};
    size_t read{}, written{};
    check(DecodeWholeBlock(ZlibBlock, scratch, read, written) && read == ZlibBlock.size() && written == 17 &&
        !memcmp(scratch.data(), "hello hello hello", written), "whole zlib block consumes its input and checks its output");
    auto corrupt = ZlibBlock;
    corrupt.back() ^= 1;
    read = written = 91;
    check(!DecodeWholeBlock(std::span(ZlibBlock).first(ZlibBlock.size() - 1), scratch, read, written) &&
        !DecodeWholeBlock(corrupt, scratch, read, written) && read == 91 && written == 91,
        "truncation and corrupt Adler do not publish consumed or produced counts");
    std::array<unsigned char, ZlibBlock.size() + 1> trailing{};
    std::copy(ZlibBlock.begin(), ZlibBlock.end(), trailing.begin());
    check(!DecodeWholeBlock(trailing, scratch, read, written), "a stream followed by extra input remains native");
}

void testInflateEndState() {
    using namespace asar::inflateaccel;
    InflateFixture caseData;
    std::array<unsigned char, 18> scratch{};
    size_t read{}, written{};
    check(DecodeWholeBlock(caseData.input, scratch, read, written), "completion fixture decodes");
    const auto savedOutput = caseData.stream.nextOut;
    const auto data = std::span(scratch).first(written);
    caseData.stream.opaque = 0;
    check(!ApplyEndState(caseData.stream, caseData.state, read, data) && caseData.stream.nextOut == savedOutput &&
        caseData.stream.totalIn == 0 && caseData.state.mode == Head && caseData.output[0] == 0,
        "history allocation failure leaves the native stream and destination intact");
    caseData.stream.opaque = reinterpret_cast<uintptr_t>(caseData.window.data());
    check(ApplyEndState(caseData.stream, caseData.state, read, data), "complete stream applies output and window state");
    check(caseData.stream.nextIn == caseData.input.data() + read && caseData.stream.availIn == 0 &&
        caseData.stream.totalIn == read && caseData.stream.nextOut == savedOutput + written &&
        caseData.stream.availOut == 1 && caseData.stream.totalOut == written && caseData.stream.dataType == 64,
        "native pointer, count, and data-type postconditions hold");
    check(caseData.stream.adler == 0x3a2e067d && caseData.state.check == caseData.stream.adler &&
        caseData.state.mode == Done && caseData.state.last && caseData.state.total == written &&
        !caseData.state.hold && !caseData.state.bits && caseData.state.window == caseData.stream.opaque &&
        caseData.state.wsize == WindowBytes && caseData.state.whave == written && caseData.state.wnext == written &&
        !memcmp(caseData.output.data(), caseData.window.data(), written), "stream end keeps the native history and check value");
}

struct Image {
    unsigned char* bytes = static_cast<unsigned char*>(VirtualAlloc(nullptr, 0x6000000, MEM_RESERVE, PAGE_NOACCESS));
    ~Image() { if (bytes) VirtualFree(bytes, 0, MEM_RELEASE); }
    unsigned char* at(uint32_t rva) const {
        check(bytes && VirtualAlloc(bytes + (rva & ~0xfffu), 4096, MEM_COMMIT, PAGE_EXECUTE_READWRITE), "commit guard fixture page");
        return bytes + rva;
    }
};

void testGuardPatch(uint32_t entryRva, uint32_t callRva, uint32_t targetRva,
    std::span<const unsigned char> entrySignature, std::span<const unsigned char> targetSignature,
    DWORD (*prepare)(unsigned char*, asar::NativePatchSet&), void (*commit)() noexcept, void (*rollback)() noexcept,
    bool (*active)()) {
    Image image;
    auto* const entry = image.at(entryRva);
    auto* const target = image.at(targetRva);
    auto* const call = image.at(callRva);
    memcpy(entry, entrySignature.data(), entrySignature.size());
    memcpy(target, targetSignature.data(), targetSignature.size());
    std::array<unsigned char, 5> original{0xe8};
    const auto rel = static_cast<int32_t>(targetRva - callRva - 5);
    memcpy(original.data() + 1, &rel, sizeof(rel));
    memcpy(call, original.data(), original.size());
    asar::NativePatchSet patches;
    check(patches.AllocateNear(image.bytes) == ERROR_SUCCESS, "allocate guarded call relay");
    for (auto* bad : {entry, target, call + 1}) {
        *bad ^= 1;
        check(prepare(image.bytes, patches) == ERROR_REVISION_MISMATCH && patches.sites.empty() && !active(),
            "prologue or call target drift refuses installation");
        *bad ^= 1;
    }
    check(prepare(image.bytes, patches) == ERROR_SUCCESS && patches.sites.size() == 1 && !active() &&
        !memcmp(original.data(), call, original.size()), "prepare preserves native code until commit");
    check(patches.Seal() == ERROR_SUCCESS && patches.Commit() == ERROR_SUCCESS &&
        memcmp(original.data(), call, original.size()) != 0, "one guarded call is redirected");
    commit();
    check(active(), "committed adapter publishes its installed state");
    check(patches.Rollback() == ERROR_SUCCESS && !memcmp(original.data(), call, original.size()), "rollback restores original call bytes");
    rollback();
    check(!active(), "adapter no longer reports installed after rollback");
}

template<typename T> void put(unsigned char* address, T value) { memcpy(address, &value, sizeof(value)); }

void testSoundDefinitions() {
    using namespace asar::sounds;
    Image image;
    const auto base = reinterpret_cast<uintptr_t>(image.bytes);
    constexpr uint32_t handle = 0x102, identifier = 0x78;
    std::array<unsigned char, 0x60> pool{};
    std::array<unsigned char, RowBytes> row{};
    std::array<unsigned char, 0x10> group{};
    std::array<unsigned char, 0x70> definition{};
    const auto root = reinterpret_cast<uintptr_t>(definition.data());
    put(image.at(TagPoolRva), reinterpret_cast<uintptr_t>(pool.data()));
    put(pool.data() + 0x20, uint64_t{RowBytes});
    put(pool.data() + 0x4c, uint32_t{1});
    put(pool.data() + 0x58, reinterpret_cast<uintptr_t>(row.data()));
    put(row.data(), handle);
    put(row.data() + 0x20, reinterpret_cast<uintptr_t>(group.data()));
    put(row.data() + 0x28, root);
    put(group.data() + 0x0c, SoundGroup);
    put(definition.data(), base + SoundVtableRva);
    put(definition.data() + 8, identifier);
    put(definition.data() + 0x0c, handle);
    const auto valid = CheckDefinition(base, handle, root);
    check(valid.verdict == Verdict::Sound && valid.identifier == identifier, "matching snd! row and root are accepted");
    put(group.data() + 0x0c, uint32_t{0x6269746d});
    check(CheckDefinition(base, handle, root).verdict == Verdict::Mismatch, "another group cannot pass with a sound vtable");
    put(group.data() + 0x0c, SoundGroup);
    put(definition.data(), base + SoundVtableRva + 8);
    check(CheckDefinition(base, handle, root).verdict == Verdict::Mismatch, "a sound group cannot substitute a wrong root vtable");
    put(row.data() + 0x28, uintptr_t{1});
    check(CheckDefinition(base, handle, 1).verdict == Verdict::Unreadable, "an unreadable root is rejected without a fault");
}
}

void TestInflateAccel() {
    using namespace asar::inflateaccel;
    testEligible();
    testWholeBlockDecode();
    testInflateEndState();
    constexpr unsigned char wrapper[]{0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c,0x24,0x10,0x48,0x89,0x74,0x24,0x18,0x57};
    constexpr unsigned char native[]{0x89,0x54,0x24,0x10,0x48,0x89,0x4c,0x24,0x08,0x55,0x57,0x41,0x54,0x48,0x8b,0xec};
    testGuardPatch(WrapperRva, CallRva, InflateRva, wrapper, native, asar::PrepareInflateAccel,
        asar::CommitInflateAccel, asar::RollbackInflateAccel, []() { return asar::ObserveInflateAccel().installed != 0; });
}

void TestSoundTagGuard() {
    using namespace asar::sounds;
    testSoundDefinitions();
    constexpr unsigned char entry[]{0x44,0x88,0x4c,0x24,0x20,0x89,0x54,0x24,0x10,0x55,0x57,0x48,0x8d,0x6c,0x24,0xc9};
    constexpr unsigned char native[]{0x40,0x55,0x57,0x48,0x83,0xec,0x48,0x4c,0x8b,0x05,0xd2,0xb9,0x21,0x04,0x8b,0xea};
    testGuardPatch(SoundStartRva, CallRva, LookupRva, entry, native, asar::PrepareSoundTagGuard,
        asar::CommitSoundTagGuard, asar::RollbackSoundTagGuard, []() { return asar::ObserveSoundTagGuard().available != 0; });
}
