#include "CoopLanJoin.h"
#include "CoopCoreLobbyLan.h"
#include "CoopLanJoinQueue.h"
#include "CoopBridge.h"
#include "CoopGameSessionGrant.h"
#include "ForgeImageProfile.h"
#include "CoopJoinHandleGrant.h"
#include "CoopLobbyEndpoint.h"
#include "CoopLobbyGrant.h"
#include <algorithm>
#include <array>
#include <cstring>
#include <memory>
#include <new>
#include <vector>

namespace {
constexpr uint64_t kSampleIntervalMilliseconds = 250;
constexpr uint64_t kLanJoinRetryCooldownMilliseconds = 1000;
// CoreLobby join-handle dispatch on the update thread (0x25C5910 via vt+0x78)
// issues the party join without setting CoreLobby::IsLan or navigating UI pages.
constexpr uint32_t kGetActiveCoreLobbyRva = 0x2079780;
constexpr uint32_t kStdStringAssignRva = 0x5ec340;
constexpr uint32_t kCoreLobbyJoinHandleRva = 0x25c5910;
constexpr uint32_t kFreeUntrackedIatRva = 0x32837d0;
// Player count getter kept for observation diagnostics; UI-free CoreLobby
// vt+0x78 bypasses the 0x2148750 multi-player confirmation modal.
constexpr uint32_t kLobbyPlayerCountRva = 0x2143ba0;
constexpr uint32_t kManagerRva = 0x641b310;
constexpr uint32_t kManagerGetterRva = 0x2081060;
constexpr uint32_t kCoreLobbyVtableRva = 0x390e020;
constexpr uint32_t kSessionReadyRva = 0x6418e90;
constexpr uint32_t kDedicatedGateRva = 0x50b48c4;

struct SharedPtrCoreLobby {
    unsigned char* lobby;
    volatile LONG* refBase;
};

struct ForgeStdString {
    union {
        char buf[16];
        char* ptr;
    };
    uint64_t size;
    uint64_t capacity;
};
static_assert(sizeof(ForgeStdString) == 32, "MSVC std::string layout mismatch");

bool executableAddress(const void* address) noexcept {
    MEMORY_BASIC_INFORMATION memory{};
    return address && VirtualQuery(address, &memory, sizeof(memory)) &&
        memory.State == MEM_COMMIT && !(memory.Protect & (PAGE_GUARD | PAGE_NOACCESS)) &&
        (memory.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY));
}

void releaseCoreLobbyRef(volatile LONG* refBase) noexcept {
    if (!refBase) return;
    if (InterlockedDecrement(refBase + 2) == 0) {
        const auto* vtable = *reinterpret_cast<void(__fastcall* const**)(volatile LONG*)>(
            const_cast<LONG*>(refBase));
        vtable[0](refBase);
        if (InterlockedDecrement(refBase + 3) == 0)
            vtable[1](refBase);
    }
}

unsigned char* imageBase() noexcept {
    return reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
}

DWORD nativeProfile() noexcept {
    auto* b = imageBase();
    if (!b) return ERROR_MOD_NOT_FOUND;
    __try {
        if (!asar::VerifyForgePeHeaders(b))
            return ERROR_REVISION_MISMATCH;
        constexpr unsigned char getLobby[]{0x40, 0x53, 0x48, 0x83, 0xec, 0x30, 0x80, 0x3d, 0x03,
            0xf7, 0x39, 0x04, 0x00, 0x48, 0x8b, 0xd9, 0xc7, 0x44, 0x24, 0x20, 0x00, 0x00, 0x00, 0x00};
        constexpr unsigned char assignStr[]{0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24,
            0x10, 0x57, 0x48, 0x83, 0xec, 0x20, 0x49, 0x8b, 0xf8, 0x48, 0x8b, 0xf2, 0x48, 0x8b, 0xd9};
        constexpr unsigned char joinHandle[]{0x40, 0x55, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57, 0x48,
            0x8d, 0x6c, 0x24, 0xd9, 0x48, 0x81, 0xec, 0xc0, 0x00, 0x00, 0x00, 0x48, 0xc7, 0x45, 0xaf};
        constexpr unsigned char count[]{0x40, 0x57, 0x48, 0x83, 0xec, 0x40, 0x48, 0xc7, 0x44,
            0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48, 0x89, 0x5c, 0x24, 0x50};
        constexpr unsigned char getter[]{0x48, 0x8d, 0x05, 0xa9, 0xa2, 0x39, 0x04, 0xc3};
        // vt+0x160 IsLan: movzx eax, byte ptr [rcx+4C9h]; ret
        constexpr unsigned char isLan[]{0x0f, 0xb6, 0x81, 0xc9, 0x04, 0x00, 0x00, 0xc3};
        // vt+0x180 LAN address: lea rax, [rcx+4F0h]; ret
        constexpr unsigned char lanAddress[]{0x48, 0x8d, 0x81, 0xf0, 0x04, 0x00, 0x00, 0xc3};
        if (memcmp(b + kGetActiveCoreLobbyRva, getLobby, sizeof(getLobby)) ||
            memcmp(b + kStdStringAssignRva, assignStr, sizeof(assignStr)) ||
            memcmp(b + kCoreLobbyJoinHandleRva, joinHandle, sizeof(joinHandle)) ||
            memcmp(b + kLobbyPlayerCountRva, count, sizeof(count)) ||
            memcmp(b + kManagerGetterRva, getter, sizeof(getter)))
            return ERROR_REVISION_MISMATCH;
        const auto freeUntracked = *reinterpret_cast<void* const*>(b + kFreeUntrackedIatRva);
        if (!executableAddress(freeUntracked))
            return ERROR_REVISION_MISMATCH;
        const auto* table = reinterpret_cast<const uintptr_t*>(b + kCoreLobbyVtableRva);
        const auto base = reinterpret_cast<uintptr_t>(b);
        if (table[0] != base + 0x25c42d0 || table[0x160 / 8] != base + 0x25c1c50 ||
            table[0x168 / 8] != base + 0x25c4280 || table[0x180 / 8] != base + 0x25c1240 ||
            table[0x188 / 8] != base + 0x25c44d0 || table[0x78 / 8] != base + kCoreLobbyJoinHandleRva ||
            memcmp(b + 0x25c1c50, isLan, sizeof(isLan)) ||
            memcmp(b + 0x25c1240, lanAddress, sizeof(lanAddress)))
            return ERROR_REVISION_MISMATCH;
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

template <typename T> T field(const unsigned char* object, uint32_t offset) noexcept {
    T value{};
    memcpy(&value, object + offset, sizeof(value));
    return value;
}

// Update-thread reads of fields owned by that thread. The player count is the
// native getter 0x2148750 consults; it is called only with a CoreLobby present.
DWORD nativeSample(CoopLanJoinSample& out) noexcept {
    auto* b = imageBase();
    out.tick = GetTickCount64();
    __try {
        out.sessionReady = b[kSessionReadyRva];
        out.dedicatedGate = b[kDedicatedGateRva];
        const auto* manager = b + kManagerRva;
        const auto* lobby = field<const unsigned char*>(manager, 0x20);
        if (!lobby) {
            out.providerKind = CoopLobbyProviderNone;
            return ERROR_SUCCESS;
        }
        if (field<uintptr_t>(lobby, 0) != reinterpret_cast<uintptr_t>(b + kCoreLobbyVtableRva)) {
            out.providerKind = CoopLobbyProviderUnknown;
            return ERROR_SUCCESS;
        }
        out.providerKind = CoopLobbyProviderCore;
        out.lobby = reinterpret_cast<uintptr_t>(lobby);
        memcpy(&out.lobbyGuid, lobby + 0x1d4, sizeof(out.lobbyGuid));
        out.generation = field<uint32_t>(lobby, 0x24);
        out.connected = field<uint8_t>(lobby, 0x26e);
        out.lan = field<uint8_t>(lobby, 0x4c9);
        memcpy(out.lanAddress, lobby + 0x4f0, sizeof(out.lanAddress));
        out.raw688 = field<uint64_t>(lobby, 0x2b0);
        out.raw704 = field<uint64_t>(lobby, 0x2c0);
        if (out.sessionReady)
            out.playerCount = reinterpret_cast<uint32_t(__fastcall*)()>(b + kLobbyPlayerCountRva)();
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

DWORD invokeCoreLobbyJoin(unsigned char* b, const char* handle, uint64_t xuid) noexcept {
    SharedPtrCoreLobby active{};
    ForgeStdString handleStr{};
    handleStr.capacity = 15;
    DWORD status = ERROR_SUCCESS;
    __try {
        reinterpret_cast<void(__fastcall*)(SharedPtrCoreLobby*)>(
            b + kGetActiveCoreLobbyRva)(&active);
        const auto* managerLobby = field<const unsigned char*>(b + kManagerRva, 0x20);
        if (!active.lobby || active.lobby != managerLobby ||
            field<uintptr_t>(active.lobby, 0) != reinterpret_cast<uintptr_t>(b + kCoreLobbyVtableRva)) {
            status = ERROR_NOT_READY;
        } else {
            const auto len = strlen(handle);
            reinterpret_cast<void(__fastcall*)(ForgeStdString*, const char*, uint64_t)>(
                b + kStdStringAssignRva)(&handleStr, handle, static_cast<uint64_t>(len));
            const auto joinHandle = reinterpret_cast<void(__fastcall*)(
                void*, const ForgeStdString*, uint64_t, uint64_t, int, char)>(
                *reinterpret_cast<const uintptr_t*>(b + kCoreLobbyVtableRva + 0x78));
            joinHandle(active.lobby, &handleStr, 0, xuid, 1, 1);
        }
    } __finally {
        if (handleStr.capacity >= 16 && handleStr.ptr) {
            const auto freeUntracked = *reinterpret_cast<void(**)(void*)>(b + kFreeUntrackedIatRva);
            if (executableAddress(reinterpret_cast<const void*>(freeUntracked)))
                freeUntracked(handleStr.ptr);
        }
        releaseCoreLobbyRef(active.refBase);
    }
    return status;
}

DWORD nativeJoin(const char* handle, uint64_t xuid) noexcept {
    auto* b = imageBase();
    if (!b) return ERROR_MOD_NOT_FOUND;
    __try {
        return invokeCoreLobbyJoin(b, handle, xuid);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

CoopLanJoinQueue joins;
struct ExecutedJoins {
    GUID party{};
    uint32_t generation{};
    std::vector<std::array<unsigned char, 16>> handles;
    uint64_t tick{};
};
ExecutedJoins executed;
uint64_t lastSampleTick{};

bool sameGuid(const GUID& a, const GUID& b) noexcept {
    return memcmp(&a, &b, sizeof(GUID)) == 0;
}

void handleText(const unsigned char (&handle)[16], char (&text)[33]) noexcept {
    constexpr char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < 16; ++i) {
        text[i * 2] = hex[handle[i] >> 4];
        text[i * 2 + 1] = hex[handle[i] & 15];
    }
    text[32] = 0;
}

void reject(CoopLanJoinObservation& out, uint32_t check, DWORD error) noexcept {
    out.state = CoopLanJoinStateRejected;
    out.failedCheck = check;
    out.checkError = error;
    out.error = error;
}

void copyHandleState(CoopLanJoinObservation& out) noexcept {
    CoopJoinHandleGrantOwned handle{};
    CopyCoopJoinHandleGrant(handle);
    out.handleState = handle.state;
    out.handleAnswerStatus = handle.answerStatus;
    out.handleAnswers = handle.answers;
}

// Runs on the update thread without the state lock: native code can reenter
// Probe IPC, which must only ever observe the last published result.
void run(const CoopLanJoinCommand& command, uint64_t xuid, uint64_t identityRevision,
         bool current, CoopLanJoinObservation& out) noexcept {
    out.threadId = GetCurrentThreadId();
    out.error = ERROR_SUCCESS;
    if (const auto error = nativeProfile()) return reject(out, CoopLanJoinCheckImage, error);
    if (!current || !xuid || xuid != command.xuid || identityRevision != command.identityRevision)
        return reject(out, CoopLanJoinCheckIdentity, ERROR_REVISION_MISMATCH);
    const auto now = GetTickCount64();
    auto grant = std::unique_ptr<CoopLobbyGrantOwned>(new (std::nothrow) CoopLobbyGrantOwned{});
    if (!grant) return reject(out, CoopLanJoinCheckLobbyGrant, ERROR_NOT_ENOUGH_MEMORY);
    if (!CopyActiveCoopLobbyGrant(now, *grant) || grant->xuid != command.xuid ||
        grant->identityRevision != command.identityRevision ||
        grant->leaseId < command.leaseId || !sameGuid(grant->lobbyGuid, command.lobbyGuid))
        return reject(out, CoopLanJoinCheckLobbyGrant, ERROR_NOT_READY);
    CoopJoinHandleGrantOwned handle{};
    if (!PeekCoopJoinHandleGrant(command.handle, now, handle) || handle.xuid != command.xuid ||
        handle.identityRevision != command.identityRevision ||
        !sameGuid(handle.lobbyGuid, command.lobbyGuid))
        return reject(out, CoopLanJoinCheckHandle, ERROR_NOT_FOUND);

    if (const auto error = nativeSample(out.before)) {
        out.before.readError = error;
        return reject(out, CoopLanJoinCheckLobby, error);
    }
    const auto& before = out.before;
    if (!before.sessionReady || before.dedicatedGate)
        return reject(out, CoopLanJoinCheckSession, ERROR_NOT_READY);
    if (before.providerKind != CoopLobbyProviderCore)
        return reject(out, CoopLanJoinCheckLobby, ERROR_NOT_FOUND);
    if (!sameGuid(before.lobbyGuid, command.lobbyGuid))
        return reject(out, CoopLanJoinCheckParty, ERROR_REVISION_MISMATCH);
    if (!before.connected) return reject(out, CoopLanJoinCheckConnected, ERROR_NOT_READY);
    std::array<unsigned char, 16> requestedHandle{};
    memcpy(requestedHandle.data(), command.handle, requestedHandle.size());
    const bool sameGeneration = !executed.handles.empty() &&
        sameGuid(executed.party, before.lobbyGuid) && executed.generation == before.generation;
    if (sameGeneration) {
        if (std::find(executed.handles.begin(), executed.handles.end(), requestedHandle) !=
            executed.handles.end()) {
            return reject(out, CoopLanJoinCheckRepeated, ERROR_ALREADY_EXISTS);
        }
        if (now - executed.tick < kLanJoinRetryCooldownMilliseconds) {
            return reject(out, CoopLanJoinCheckRepeated, ERROR_BUSY);
        }
    }
    // Processing owns the join slot. Reserve before dispatch so recording a
    // successful join cannot fail after the native call has taken effect.
    try {
        if (executed.handles.empty() ||
            (sameGeneration && executed.handles.size() == executed.handles.capacity()))
            executed.handles.reserve(executed.handles.size() * 2 + 1);
    } catch (...) {
        return reject(out, CoopLanJoinCheckRepeated, ERROR_NOT_ENOUGH_MEMORY);
    }

    if (const auto error = PrepareCoreLobbyLanJoin(before.lan != 0,
            [now] { return HasActiveCoopGameSessionGrant(now); }, DisarmCoopCoreLobbyLan))
        return reject(out, CoopLanJoinCheckLan, error);

    char text[33]{};
    handleText(command.handle, text);
    const auto joinError = nativeJoin(text, command.xuid);
    out.executedTick = GetTickCount64();
    if (joinError == ERROR_SUCCESS) {
        if (!sameGeneration) executed.handles.clear();
        executed.party = before.lobbyGuid;
        executed.generation = before.generation;
        executed.handles.push_back(requestedHandle);
        executed.tick = out.executedTick;
    }
    out.state = joinError ? CoopLanJoinStateFaulted : CoopLanJoinStateExecuted;
    out.checkError = joinError;
    out.error = joinError;
    if (const auto error = nativeSample(out.afterCall)) out.afterCall.readError = error;
    out.latest = out.afterCall;
    out.observeUntilTick = out.executedTick + CoopLanJoinObserveMilliseconds;
    copyHandleState(out);
}

} // namespace

void ServiceCoopLanJoin(uint64_t xuid, uint64_t identityRevision, bool current) noexcept {
    CoopLanJoinCommand command{};
    CoopLanJoinObservation observation{};
    if (joins.claim(command, observation)) {
        run(command, xuid, identityRevision, current, observation);
        lastSampleTick = observation.executedTick;
        joins.complete(observation);
        return;
    }

    const auto now = GetTickCount64();
    observation = joins.snapshot();
    if (observation.state != CoopLanJoinStateExecuted || now >= observation.observeUntilTick ||
        now - lastSampleTick < kSampleIntervalMilliseconds) return;
    observation.latest = {};
    const auto error = nativeSample(observation.latest);
    observation.latest.readError = error;
    ++observation.latestSamples;
    copyHandleState(observation);
    lastSampleTick = now;
    joins.updateSample(observation);
}

DWORD CoopLanJoinRequest(ProbeFrame& frame) noexcept {
    return joins.request(frame);
}
