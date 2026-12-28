#pragma once
#include <windows.h>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string_view>

namespace asar::campaign_report {
struct Guid {
    uint64_t low{}, high{};
    bool empty() const { return !low && !high; }
    bool operator==(const Guid&) const = default;
};
struct Vector { uintptr_t begin{}, end{}, capacity{}; };
static_assert(sizeof(Guid) == 16 && sizeof(Vector) == 24);
inline bool IsAddressInImageRange(uintptr_t address, uintptr_t imageBase, size_t imageSize, size_t requiredBytes = 1) noexcept {
    return imageBase != 0 && requiredBytes > 0 && imageSize >= requiredBytes &&
        address >= imageBase && (address - imageBase) <= (imageSize - requiredBytes);
}
inline bool TryReadLocalMemory(uintptr_t address, void* out, size_t size) noexcept {
    SIZE_T readBytes{};
    return address > 0x10000 &&
        ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), out, size, &readBytes) &&
        readBytes == size;
}
// Isolated SEH helper with no C++ objects requiring unwinding.
inline bool TryInvokeLanMatchGetter(uintptr_t getter, uintptr_t matchProvider, const Guid*& outPtr) noexcept {
    outPtr = nullptr;
    __try {
        outPtr = reinterpret_cast<const Guid*(__fastcall*)(uintptr_t)>(getter)(matchProvider);
        return outPtr != nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        outPtr = nullptr;
        return false;
    }
}
inline bool TryResolveLanMatchId(
    uintptr_t sessionContainer,
    uintptr_t imageBase,
    size_t imageSize,
    Guid& outId) noexcept {
    outId = {};
    if (sessionContainer <= 0x10000 || !imageBase || imageSize < 0xa0 + sizeof(uintptr_t))
        return false;
    const auto matchProvider = sessionContainer + 0xa678 + 0x198;
    uintptr_t vtable{};
    if (!TryReadLocalMemory(matchProvider, &vtable, sizeof(vtable)) ||
        !IsAddressInImageRange(vtable, imageBase, imageSize, 0xa0 + sizeof(uintptr_t)))
        return false;
    uintptr_t getter{};
    if (!TryReadLocalMemory(vtable + 0xa0, &getter, sizeof(getter)) ||
        !IsAddressInImageRange(getter, imageBase, imageSize, 1))
        return false;
    const Guid* matchPtr{};
    if (!TryInvokeLanMatchGetter(getter, matchProvider, matchPtr))
        return false;
    Guid candidate{};
    if (!TryReadLocalMemory(reinterpret_cast<uintptr_t>(matchPtr), &candidate, sizeof(candidate)) || candidate.empty())
        return false;
    outId = candidate;
    return true;
}
struct Player {
    uint64_t xuid{};
    int32_t score{};
    uint32_t engineKills{}, engineDeaths{};
    uint16_t team{};
    std::array<wchar_t, 32> name{};
};
struct Snapshot {
    Guid match{}, mission{};
    uint32_t mapId{}, missionIndex{}, difficulty{}, playerCount{};
    uint32_t simulation{}, endReason{};
    uint16_t skullMask{};
    float seconds{};
    bool endRequested{}, won{}, scoring{};
    std::array<Player, 4> players{};
};
inline bool IsCoopCompleted(const Snapshot& s) noexcept {
    // On Co-op clients (simulation == 2), forge+0x1363900 (game_won) aborts so game+0x56758
    // stays 0, while game_end(5) sets endRequested=1 and endReason=5. Aligned with X1,
    // Co-op local PGCR reports are synthesized only for Score Attack (campaignarcade).
    return s.simulation == 2 && s.scoring && s.endRequested && s.endReason == 5;
}
inline bool Valid(const Snapshot& s) {
    const bool coopComplete = IsCoopCompleted(s);
    const bool timeValid = std::isfinite(s.seconds) &&
        (coopComplete ? s.seconds >= 0 : s.seconds > 0) &&
        s.seconds <= 30 * 86400;
    if (s.match.empty() || s.mission.empty() || s.mapId == UINT32_MAX || s.missionIndex >= 15 || s.difficulty > 3 ||
        !s.endRequested || (!coopComplete && (!s.won || !s.scoring)) || !timeValid ||
        !s.playerCount || s.playerCount > s.players.size()) return false;
    for (uint32_t i = 0; i < s.playerCount; ++i) {
        const auto& p = s.players[i];
        if (!p.xuid || p.score < -2000000000 || p.score > 2000000000 || p.name.front() == 0 || p.name.back() != 0) return false;
        for (uint32_t j = 0; j < i; ++j) if (p.xuid == s.players[j].xuid) return false;
    }
    return true;
}
template<size_t N> struct alignas(8) Buffer {
    std::array<unsigned char, N> bytes{};
    template<class T> void put(size_t at, const T& v) {
        if (at > N || sizeof(T) > N - at) return;
        memcpy(bytes.data() + at, &v, sizeof(T));
    }
    template<class T> T get(size_t at) const {
        T v{}; if (at <= N && sizeof(T) <= N - at) memcpy(&v, bytes.data() + at, sizeof(T)); return v;
    }
    uintptr_t address() const { return reinterpret_cast<uintptr_t>(bytes.data()); }
    void emptyString(size_t at) { put<uint64_t>(at + 24, 7); }
    void string(size_t at, std::wstring_view v) {
        put<uint64_t>(at + 16, v.size());
        if (v.size() < 8) { emptyString(at); memcpy(bytes.data() + at, v.data(), v.size() * sizeof(wchar_t)); }
        else { put<uintptr_t>(at, reinterpret_cast<uintptr_t>(v.data())); put<uint64_t>(at + 24, v.size()); }
    }
};
// This is a borrowed input to native CampaignExitExperienceStat::operator=.
// Native copy constructors allocate their own vectors/strings. It must never be
// moved, destructed by Halo, or stored directly in the service cache.
struct Borrowed {
    Buffer<416> report;
    std::array<Buffer<816>, 4> rows;
    std::array<int32_t, 16> skulls{};
    explicit Borrowed(const Snapshot& s, std::wstring_view duration) {
        for (size_t at : {8u, 200u, 280u, 344u}) report.emptyString(at);
        report.put<uint64_t>(152, 15); // native narrow string at +128
        report.put<uint8_t>(0, s.endRequested && (s.won || IsCoopCompleted(s)));
        // ExitExperienceDataContext (0x1cc3b20) treats a zero +120 as a
        // failed report even when its completed flag and player rows exist.
        // Describe this locally generated result as successful only after
        // validating its real identity, completion, timing and players.
        report.put<uint8_t>(120, Valid(s));
        report.put<Guid>(88, s.mission);
        report.put<uint32_t>(376, s.difficulty);
        report.string(344, duration); // native ISO 8601 duration parser
        for (uint32_t i = 0; i < s.playerCount; ++i) {
            auto& row = rows[i]; const auto& p = s.players[i];
            for (size_t at : {192u, 248u, 424u, 464u, 536u}) row.emptyString(at);
            row.put<uint32_t>(0, p.engineKills);
            row.put<uint32_t>(224, p.engineDeaths);
            row.string(464, {p.name.data()});
            row.put<uint64_t>(512, p.xuid); row.put<uint8_t>(520, 1);
            row.put<uint16_t>(528, p.team);
            uint16_t rank = 1;
            for (uint32_t j = 0; j < s.playerCount; ++j) if (s.players[j].score > p.score) ++rank;
            row.put<uint16_t>(530, rank);
            row.put<int32_t>(808, p.score);
        }
        const auto begin = rows[0].address(), end = begin + s.playerCount * sizeof(rows[0]);
        report.put<Vector>(320, {begin, end, end});
        size_t count{};
        for (int32_t i = 0; i < 16; ++i) if (s.skullMask & (1u << i)) skulls[count++] = i;
        const auto skullBegin = reinterpret_cast<uintptr_t>(skulls.data()), skullEnd = skullBegin + count * sizeof(skulls[0]);
        if (count) report.put<Vector>(384, {skullBegin, skullEnd, skullEnd});
    }
    Borrowed(const Borrowed&) = delete;
    Borrowed& operator=(const Borrowed&) = delete;
};
static_assert(sizeof(Buffer<416>) == 416 && sizeof(Buffer<816>) == 816);
}
