#pragma once
#include <windows.h>
#include <cstdint>

namespace asar { class NativePatchSet; }

struct CoopHandoffObserverCounts {
    uint64_t dedicatedJoinEnter{}, coreEndpointEnter{}, endpointResult{}, udpJoinStarted{};
    uint32_t lastEndpointSessionByte{}, lastEndpointResultAl{};
};

DWORD PrepareCoopHandoffObserver(unsigned char* image, asar::NativePatchSet& patches) noexcept;
CoopHandoffObserverCounts ReadCoopHandoffObserverCounts() noexcept;
