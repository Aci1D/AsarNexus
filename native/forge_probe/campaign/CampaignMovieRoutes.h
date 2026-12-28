#pragma once
#include <array>
#include <string_view>

namespace asar {
inline constexpr std::array<std::wstring_view, 6> campaignMoviePaths{
    L"bink/intro_60.bk2", L"bink/cin_010_halsey_60.bk2", L"bink/cin_180_trials_60.bk2",
    L"bink/cin_190_endgame_60.bk2", L"bink/cin_195_legendary_60.bk2", L"bink/halo_5_credits_60.bk2"};
// Caller has already normalized case. Only approved bare decoder filenames alias.
inline std::wstring_view CampaignMovieAlias(std::wstring_view leaf) {
    for (const auto path : campaignMoviePaths)
        if (leaf == path.substr(5)) return path;
    return {};
}
inline std::wstring_view CampaignMoviePathAlias(std::wstring_view path, std::wstring_view packageDirectory) {
    const auto slash = path.find_last_of(L'/');
    if (slash == std::wstring_view::npos) return CampaignMovieAlias(path);
    if (path.substr(0, slash) == L"." || (!packageDirectory.empty() && path.substr(0, slash) == packageDirectory))
        return CampaignMovieAlias(path.substr(slash + 1));
    return {};
}
inline bool IsCampaignMovie(std::wstring_view path) {
    for (const auto approved : campaignMoviePaths) if (path == approved) return true;
    return false;
}
}
