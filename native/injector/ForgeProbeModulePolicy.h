#pragma once
#include <windows.h>
#include <string_view>

namespace asar {
inline bool SameModuleName(std::wstring_view left, std::wstring_view right) noexcept {
    return left.size() == right.size() &&
        CompareStringOrdinal(left.data(), static_cast<int>(left.size()),
            right.data(), static_cast<int>(right.size()), TRUE) == CSTR_EQUAL;
}

inline bool IsForgeProbeModule(std::wstring_view name) noexcept {
    constexpr std::wstring_view base = L"AsarNexus.ForgeProbe";
    constexpr std::wstring_view suffix = L".dll";
    if (name.size() < base.size() + suffix.size() ||
        !SameModuleName(name.substr(0, base.size()), base) ||
        !SameModuleName(name.substr(name.size() - suffix.size()), suffix)) return false;
    return name.size() == base.size() + suffix.size() ||
        (name.size() > base.size() + suffix.size() + 1 && name[base.size()] == L'.');
}

enum class ForgeProbeModuleMatch { Unrelated, Expected, RestartRequired };

inline ForgeProbeModuleMatch MatchForgeProbeModule(std::wstring_view name,
    std::wstring_view loadedPath, std::wstring_view expectedPath) noexcept {
    if (!IsForgeProbeModule(name)) return ForgeProbeModuleMatch::Unrelated;
    return SameModuleName(loadedPath, expectedPath)
        ? ForgeProbeModuleMatch::Expected : ForgeProbeModuleMatch::RestartRequired;
}
}
