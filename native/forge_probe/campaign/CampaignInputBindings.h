#pragma once
#include <windows.h>
#include <cstdint>
#include <string>
#include <array>
#include <cstddef>
#include "ProbeProtocol.h"

namespace asar {
// Layout recovered from 86C8F0 / 871550 / 873730. Padding is explicit so a
// physical binding can be sampled privately without changing the native map.
struct PhysicalInputKey { uint8_t mouse{}, pad[3]{}; int32_t key{}; uint8_t modifier{}, tail[3]{}; };
struct InputAction { int32_t context{}; uint8_t analog{}, pad[3]{}; int32_t action{}; };
struct InputBindingEntry {
    int32_t index{}; uint8_t processed{}, state{}, down{}, up{}, fixed{}, valid{}, initialized{}, pad{};
    int32_t hold{}, started{}; uint32_t unknown{}; uintptr_t callback{}, argument{};
    int32_t context{}, keyCount{}; std::array<PhysicalInputKey, 4> keys{};
    int32_t actionCount{}; std::array<InputAction, 6> actions{}; uint32_t tail{};
};
struct InputBindingMap { int32_t kind{}, count{}; std::array<InputBindingEntry, 116> entries{}; };
static_assert(sizeof(InputBindingEntry) == 176 && offsetof(InputBindingEntry, keys) == 48 &&
    offsetof(InputBindingEntry, actionCount) == 96 && offsetof(InputBindingEntry, actions) == 100);
static_assert(sizeof(InputBindingMap) == 20424);
}
