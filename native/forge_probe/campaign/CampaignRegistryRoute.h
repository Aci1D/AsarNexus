#pragma once
#include <cstdint>
#include <cstring>
#include <span>

namespace asar {
inline constexpr size_t RegistryRowBytes = 0x13c0;
inline constexpr size_t RegistryModuleSizeOffset = 0x148;
inline constexpr size_t RegistryModuleOffset = 0x150;
inline constexpr size_t RegistryModuleCapacity = 4096;

inline bool ValidateRegistryRoute(std::span<const unsigned char> row, uint32_t map,
    std::span<const unsigned char> source, std::span<const unsigned char> target) noexcept {
    if (row.size() != RegistryRowBytes || map <= 3 || source.empty() || target.empty() ||
        source.size() > RegistryModuleCapacity || target.size() > RegistryModuleCapacity ||
        source.back() != 0 || target.back() != 0) return false;
    uint32_t id{}, size{};
    std::memcpy(&id, row.data() + 4, sizeof(id));
    std::memcpy(&size, row.data() + RegistryModuleSizeOffset, sizeof(size));
    return id == map && size == source.size() &&
        !std::memcmp(row.data() + RegistryModuleOffset, source.data(), source.size());
}
inline bool BindRegistryRoute(std::span<unsigned char> row, uint32_t map,
    std::span<const unsigned char> source, std::span<const unsigned char> target) noexcept {
    if (!ValidateRegistryRoute(row, map, source, target)) return false;
    const auto size = static_cast<uint32_t>(target.size());
    std::memset(row.data() + RegistryModuleOffset, 0, RegistryModuleCapacity);
    std::memcpy(row.data() + RegistryModuleOffset, target.data(), target.size());
    std::memcpy(row.data() + RegistryModuleSizeOffset, &size, sizeof(size));
    return true;
}
}
