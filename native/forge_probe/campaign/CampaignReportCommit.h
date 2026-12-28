#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <span>

namespace asar::campaign {

inline bool TryCommitUnchangedReport(std::span<const unsigned char> original,
                                     std::span<const unsigned char> requested,
                                     std::atomic<uint32_t>& phase) noexcept {
    if (!std::ranges::equal(original, requested)) return false;
    phase.store(3);
    return true;
}

}
