#pragma once
#include <windows.h>
#include <array>
#include <cstdint>

namespace dsprobe {
constexpr uint32_t kDsStateHeaderBytes = 48;
constexpr uint32_t kDsStateMaxBody = 4096;
using DsStateGameId = std::array<unsigned char, 16>;

struct DsStateEvent {
    uintptr_t gsg{};
    DsStateGameId gameId{};
    uint32_t size{};
    unsigned char body[kDsStateMaxBody]{};

    size_t encode(uint32_t pid, uint64_t creation,
        unsigned char (&packet)[kDsStateHeaderBytes + kDsStateMaxBody]) const noexcept;
};

class DsStateEventQueue {
    SRWLOCK gate = SRWLOCK_INIT;
    DsStateEvent slots[8]{};
    unsigned head{}, count{};
    uintptr_t lastStateRequestGsg{};
public:
    DWORD capture(uintptr_t gsg, const unsigned char (&gameId)[16], const void* blob) noexcept;
    bool peek(DsStateEvent& event) noexcept;
    void remove() noexcept;
    bool observed(uintptr_t gsg) noexcept;
    bool consumeObservation(uintptr_t gsg) noexcept;
};

bool installStateEvents() noexcept;
DWORD captureStateRequest(uintptr_t gsg, const unsigned char (&gameId)[16], const void* blob) noexcept;
bool hasObservedStateRequest(uintptr_t gsg) noexcept;
bool consumeObservedStateRequest(uintptr_t gsg) noexcept;
}
