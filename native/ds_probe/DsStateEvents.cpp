#include "DsStateEvents.h"
#include <cstdio>
#include <cstring>

namespace dsprobe {
namespace {
constexpr uint32_t kMagic = 0x31555344;
constexpr uint16_t kVersion = 1, kHeaderSize = kDsStateHeaderBytes;
DsStateEventQueue queue;
HANDLE available{};

DWORD WINAPI runStateWriter(void*) {
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) return 1;
    const auto pid = GetCurrentProcessId();
    const auto creation = (uint64_t{created.dwHighDateTime} << 32) | created.dwLowDateTime;
    wchar_t path[160];
    swprintf_s(path, LR"(\\.\pipe\asarnexus-ds-state-%lu-%llu)", pid, creation);
    HANDLE pipe = INVALID_HANDLE_VALUE;
    DsStateEvent event;
    unsigned char packet[kDsStateHeaderBytes + kDsStateMaxBody];
    for (;;) {
        if (!queue.peek(event)) {
            WaitForSingleObject(available, INFINITE);
            continue;
        }
        if (pipe == INVALID_HANDLE_VALUE) {
            pipe = CreateFileW(path, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
            if (pipe == INVALID_HANDLE_VALUE) {
                Sleep(20);
                continue;
            }
        }
        const auto size = static_cast<DWORD>(event.encode(pid, creation, packet));
        DWORD written{};
        if (!WriteFile(pipe, packet, size, &written, nullptr) || written != size) {
            CloseHandle(pipe);
            pipe = INVALID_HANDLE_VALUE;
            continue;
        }
        queue.remove();
    }
}
}

size_t DsStateEvent::encode(uint32_t pid, uint64_t creation,
    unsigned char (&packet)[kDsStateHeaderBytes + kDsStateMaxBody]) const noexcept {
    if (!pid || !creation || !gsg || !size || size > kDsStateMaxBody || gameId == DsStateGameId{}) return 0;
    const auto wireGsg = static_cast<uint64_t>(gsg);
    memcpy(packet, &kMagic, sizeof(kMagic));
    memcpy(packet + 4, &kVersion, sizeof(kVersion));
    memcpy(packet + 6, &kHeaderSize, sizeof(kHeaderSize));
    memcpy(packet + 8, &pid, sizeof(pid));
    memcpy(packet + 12, &size, sizeof(size));
    memcpy(packet + 16, &creation, sizeof(creation));
    memcpy(packet + 24, &wireGsg, sizeof(wireGsg));
    memcpy(packet + 32, gameId.data(), gameId.size());
    memcpy(packet + kDsStateHeaderBytes, body, size);
    return kDsStateHeaderBytes + size;
}

DWORD DsStateEventQueue::capture(uintptr_t gsg, const unsigned char (&gameId)[16], const void* blob) noexcept {
    DsStateGameId id{};
    memcpy(id.data(), gameId, id.size());
    if (!blob || !gsg || id == DsStateGameId{}) return ERROR_INVALID_DATA;
    DWORD result = ERROR_NOT_ENOUGH_QUOTA;
    AcquireSRWLockExclusive(&gate);
    if (count < std::size(slots)) {
        __try {
            const auto raw = static_cast<const unsigned char*>(blob);
            const auto data = *reinterpret_cast<const unsigned char* const*>(raw + 16);
            const auto length = *reinterpret_cast<const uint32_t*>(raw + 24);
            if (data && length && length <= kDsStateMaxBody) {
                auto& slot = slots[(head + count) % std::size(slots)];
                memcpy(slot.body, data, length);
                slot.gsg = gsg;
                slot.gameId = id;
                slot.size = length;
                lastStateRequestGsg = gsg;
                ++count;
                result = ERROR_SUCCESS;
            } else {
                result = ERROR_INVALID_DATA;
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            result = ERROR_NOACCESS;
        }
    }
    ReleaseSRWLockExclusive(&gate);
    return result;
}

bool DsStateEventQueue::peek(DsStateEvent& event) noexcept {
    AcquireSRWLockShared(&gate);
    const bool ready = count != 0;
    if (ready) event = slots[head];
    ReleaseSRWLockShared(&gate);
    return ready;
}

void DsStateEventQueue::remove() noexcept {
    AcquireSRWLockExclusive(&gate);
    if (count) {
        head = (head + 1) % static_cast<unsigned>(std::size(slots));
        --count;
    }
    ReleaseSRWLockExclusive(&gate);
}

bool DsStateEventQueue::observed(uintptr_t gsg) noexcept {
    AcquireSRWLockShared(&gate);
    const bool matched = gsg && lastStateRequestGsg == gsg;
    ReleaseSRWLockShared(&gate);
    return matched;
}

bool DsStateEventQueue::consumeObservation(uintptr_t gsg) noexcept {
    AcquireSRWLockExclusive(&gate);
    const bool matched = gsg && lastStateRequestGsg == gsg;
    if (matched) lastStateRequestGsg = 0;
    ReleaseSRWLockExclusive(&gate);
    return matched;
}

bool installStateEvents() noexcept {
    available = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!available) return false;
    const auto thread = CreateThread(nullptr, 0, runStateWriter, nullptr, 0, nullptr);
    if (thread) {
        CloseHandle(thread);
        return true;
    }
    CloseHandle(available);
    available = nullptr;
    return false;
}

DWORD captureStateRequest(uintptr_t gsg, const unsigned char (&gameId)[16], const void* blob) noexcept {
    if (!available) return ERROR_INVALID_STATE;
    const auto result = queue.capture(gsg, gameId, blob);
    if (!result) SetEvent(available);
    return result;
}

bool hasObservedStateRequest(uintptr_t gsg) noexcept { return queue.observed(gsg); }
bool consumeObservedStateRequest(uintptr_t gsg) noexcept { return queue.consumeObservation(gsg); }
}
