#pragma once
#include <windows.h>
#include <cstdint>

namespace asar {
// Bounded MPSC storage. Neither a producer nor the consumer waits for another
// thread. The consumer releases a slot only after finishing with its payload.
template<typename T, uint32_t Capacity> struct ObservationQueue {
    struct Slot { volatile LONG state{}; T value{}; };
    Slot slots[Capacity]{};
    volatile LONG next{}, dropped{};
    bool push(const T& value) noexcept {
        const auto start = static_cast<uint32_t>(InterlockedIncrement(&next));
        for (uint32_t i = 0; i < Capacity; ++i) {
            auto& slot = slots[(start + i) % Capacity];
            if (InterlockedCompareExchange(&slot.state, -1, 0) != 0) continue;
            slot.value = value; InterlockedExchange(&slot.state, 1); return true;
        }
        InterlockedIncrement(&dropped); return false;
    }
};
}
