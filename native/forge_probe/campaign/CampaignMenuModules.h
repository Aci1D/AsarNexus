#pragma once
#include <windows.h>
#include <cstdint>
#include <cstddef>

namespace asar {
class NativePatchSet;
namespace menuModules {
struct Shared { uintptr_t object{}, control{}; };
struct List { Shared* begin{}; Shared* end{}; Shared* capacity{}; };
static_assert(sizeof(Shared) == 16 && sizeof(List) == 24);
enum class CarryResult { Missing, Present, Carried, Conflict, Invalid };
using Grow = uint64_t(__fastcall*)(List*, size_t);
using Named = bool(*)(uintptr_t, const char*);
inline bool Valid(const List& list) noexcept {
    const auto begin = reinterpret_cast<uintptr_t>(list.begin), end = reinterpret_cast<uintptr_t>(list.end);
    const auto capacity = reinterpret_cast<uintptr_t>(list.capacity);
    return begin <= end && end <= capacity && capacity - begin <= 4096 * sizeof(Shared) &&
        (begin == 0 ? capacity == 0 : begin >= 65536) &&
        begin % alignof(Shared) == 0 && (end - begin) % sizeof(Shared) == 0 &&
        (capacity - begin) % sizeof(Shared) == 0;
}
// Called on the backend worker just before its native set swap. The active
// list keeps the selected owner alive while Forge grows the staged vector.
inline CarryResult Carry(const List& active, List& staged, const char* name, Grow grow, Named named) {
    if (!name || !*name || !grow || !named || !Valid(active) || !Valid(staged)) return CarryResult::Invalid;
    Shared selected{};
    for (auto row = active.begin; row != active.end; ++row)
        if (row->object && named(row->object, name)) { selected = *row; break; }
    if (!selected.object) return CarryResult::Missing;
    if (!selected.control) return CarryResult::Invalid;
    for (auto row = staged.begin; row != staged.end; ++row) {
        if (row->object == selected.object) return CarryResult::Present;
        if (row->object && named(row->object, name)) return CarryResult::Conflict;
    }
    if (staged.end == staged.capacity) grow(&staged, 1);
    if (!Valid(staged) || staged.end == staged.capacity) return CarryResult::Invalid;
    // Native module entries use shared_ptr's strong count at control+8.
    InterlockedIncrement(reinterpret_cast<volatile LONG*>(selected.control + 8));
    *staged.end = selected; ++staged.end;
    return CarryResult::Carried;
}
}
DWORD PrepareCampaignMenuModules(unsigned char* image, NativePatchSet& patches) noexcept;
DWORD SetCampaignMenuModule(const char* alias) noexcept;
struct MenuModuleObservation { uint32_t carried{}, present{}, missing{}, faults{}; };
MenuModuleObservation ObserveCampaignMenuModules() noexcept;
}
