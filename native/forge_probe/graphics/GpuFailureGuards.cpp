#include "GpuFailureGuards.h"
#include <bcrypt.h>
#include <cstring>

namespace {
constexpr uint32_t ResourceFunction = 0x157a930, TimestampFunction = 0x15dd180, ResourceCaller = 0x1589670;
bool matches(BCRYPT_ALG_HANDLE algorithm, const unsigned char* data, size_t size, const char* expected) noexcept {
    unsigned char hash[32]{};
    if (BCryptHash(algorithm, nullptr, 0, const_cast<unsigned char*>(data), static_cast<ULONG>(size), hash, sizeof(hash)) < 0) return false;
    constexpr char hex[] = "0123456789ABCDEF";
    for (size_t i = 0; i < sizeof(hash); ++i)
        if (hex[hash[i] >> 4] != expected[i * 2] || hex[hash[i] & 15] != expected[i * 2 + 1]) return false;
    return true;
}
bool displacement(unsigned char* output, uintptr_t next, uintptr_t target) noexcept {
    // Compare unsigned distances first, avoiding overflow and silent truncation.
    const bool forward = target >= next;
    const auto distance = forward ? target - next : next - target;
    if (distance > (forward ? 0x7fffffffull : 0x80000000ull)) return false;
    const auto relative = static_cast<int32_t>(forward ? static_cast<int64_t>(distance) : -static_cast<int64_t>(distance));
    memcpy(output, &relative, sizeof(relative)); return true;
}
void jump(unsigned char* output, uintptr_t destination) noexcept {
    output[0] = 0x48; output[1] = 0xb8; memcpy(output + 2, &destination, 8);
    output[10] = 0xff; output[11] = 0xe0; // MOV RAX,imm64; JMP RAX.
}
}
DWORD asar::PrepareGpuFailureGuards(const unsigned char* image, GpuFailureGuardProfile& profile) noexcept {
    if (!image) return ERROR_INVALID_PARAMETER;
    memcpy(profile.resource.data(), image + ResourceFunction, profile.resource.size());
    memcpy(profile.timestamp.data(), image + TimestampFunction, profile.timestamp.size());
    memcpy(profile.caller.data(), image + ResourceCaller, profile.caller.size());
    BCRYPT_ALG_HANDLE algorithm{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return ERROR_NOT_SUPPORTED;
    const bool valid =
        matches(algorithm, profile.resource.data(), profile.resource.size(), "8D8E8600AB3C3EDDEA4C044C3C66A0E10F54B352937F16D62A0EFA42EC0C6A59") &&
        matches(algorithm, profile.timestamp.data(), profile.timestamp.size(), "E041A507168E5CFC7C571AD26256E95B0208D39A0E89FE01CB06A3818F38F71B") &&
        matches(algorithm, profile.caller.data(), profile.caller.size(), "AC13F07788370333D854A948F244FA5BD957689AC9135BA2CEE8977C0DDAFF7F");
    BCryptCloseAlgorithmProvider(algorithm, 0);
    return valid ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
}
bool asar::GpuFailureGuardsUnchanged(const unsigned char* image, const GpuFailureGuardProfile& profile) noexcept {
    return image && !memcmp(image + ResourceFunction, profile.resource.data(), profile.resource.size()) &&
        !memcmp(image + TimestampFunction, profile.timestamp.data(), profile.timestamp.size()) &&
        !memcmp(image + ResourceCaller, profile.caller.data(), profile.caller.size());
}
bool asar::BuildGpuFailureGuardThunks(unsigned char* block, uintptr_t resourceSuccess, uintptr_t resourceCleanup,
    uintptr_t timestampCopy, uintptr_t timestampSuccess, uintptr_t timestampCleanup) noexcept {
    if (!block) return false;
    auto* resource = block + ResourceGuardOffset;
    // Save HRESULT, guard failure, then replay all displaced argument setup.
    // fail: MOV [R14],RBP; JMP original cleanup (RBP is the verified zero).
    constexpr unsigned char resourceCode[]{0x8b,0xf0,0x85,0xc0,0x0f,0x88,25,0,0,0,
        0x4c,0x8b,0xc5,0x83,0x3f,1,0x41,0x0f,0x95,0xc0,0x49,0xff,0xc8,
        0x48,0xb8,0,0,0,0,0,0,0,0,0xff,0xe0,0x49,0x89,0x2e,
        0x48,0xb8,0,0,0,0,0,0,0,0,0xff,0xe0};
    memcpy(resource, resourceCode, sizeof(resourceCode));
    jump(resource + 23, resourceSuccess); jump(resource + 38, resourceCleanup);
    auto* timestamp = block + TimestampGuardOffset;
    // TEST EAX,EAX; JS cleanup; MOV RDX,[RSP+20h]; TEST RDX,RDX;
    // JZ cleanup; original memcpy; JMP original Unmap. Output was already zeroed.
    constexpr unsigned char timestampCode[]{0x85,0xc0,0x0f,0x88,0,0,0,0,0x48,0x8b,0x54,0x24,0x20,
        0x48,0x85,0xd2,0x0f,0x84,0,0,0,0,0x4c,0x8b,0xc6,0x48,0x8b,0xcd,
        0xe8,0,0,0,0,0x48,0xb8,0,0,0,0,0,0,0,0,0xff,0xe0};
    memcpy(timestamp, timestampCode, sizeof(timestampCode));
    jump(timestamp + 33, timestampSuccess);
    return displacement(timestamp + 4, reinterpret_cast<uintptr_t>(timestamp + 8), timestampCleanup) &&
        displacement(timestamp + 18, reinterpret_cast<uintptr_t>(timestamp + 22), timestampCleanup) &&
        displacement(timestamp + 29, reinterpret_cast<uintptr_t>(timestamp + 33), timestampCopy);
}
bool asar::BuildGpuFailureGuardPatch(unsigned char* output, size_t bytes, uintptr_t destination) noexcept {
    if (!output || bytes < 13) return false;
    memset(output, 0x90, bytes);
    output[0] = 0x49; output[1] = 0xbb; memcpy(output + 2, &destination, 8);
    output[10] = 0x41; output[11] = 0xff; output[12] = 0xe3; // MOV R11,imm64; JMP R11.
    // A rel32 JMP leaving an original function is recognized as an epilogue
    // by Windows' version-1 unwinder, before its allocated frame is restored.
    // Register JMP (ModRM.mod=3) is not an x64 epilogue form. It preserves EAX
    // and the API result, and requires no unmatched CALL/shadow-stack entry.
    return true;
}
DWORD asar::RegisterGpuFailureGuardUnwind(unsigned char* block, DWORD64 imageBase,
    const RUNTIME_FUNCTION& resourceFrame, const RUNTIME_FUNCTION& timestampFrame) noexcept {
    const auto address = reinterpret_cast<DWORD64>(block);
    if (!block || address < imageBase || address - imageBase > MAXDWORD - GpuGuardCodeBytes) return ERROR_INVALID_ADDRESS;
    const auto offset = static_cast<DWORD>(address - imageBase);
    // Chained unwind records describe the original frames at the branch points.
    // This also retains the timestamp fragment's saved RSI and its primary frame.
    constexpr unsigned char chain[]{0x21,0,0,0}; // Version 1, UNW_FLAG_CHAININFO.
    memcpy(block + 224, chain, sizeof(chain)); memcpy(block + 228, &resourceFrame, sizeof(resourceFrame));
    memcpy(block + 320, chain, sizeof(chain)); memcpy(block + 324, &timestampFrame, sizeof(timestampFrame));
    auto* table = reinterpret_cast<RUNTIME_FUNCTION*>(block + GuardTableOffset);
    table[0] = {offset + static_cast<DWORD>(ResourceGuardOffset), offset + 210, offset + 224};
    table[1] = {offset + static_cast<DWORD>(TimestampGuardOffset), offset + 301, offset + 320};
    return RtlAddFunctionTable(table, 2, imageBase) ? ERROR_SUCCESS : ERROR_INVALID_FUNCTION;
}
void asar::UnregisterGpuFailureGuardUnwind(unsigned char* block) noexcept {
    if (block) (void)RtlDeleteFunctionTable(reinterpret_cast<RUNTIME_FUNCTION*>(block + GuardTableOffset));
}
