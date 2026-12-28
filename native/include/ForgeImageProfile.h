#pragma once
#include "ImageProfiles.h"
#include <appmodel.h>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>

namespace asar {

using profiles::kForgeEntryPoint;
using profiles::kForgePackageFamily;
using profiles::kLocalDsPackageFamily;
inline constexpr uint32_t kForgeImageTimestamp = profiles::kForgeExe.timeDateStamp;
inline constexpr uint32_t kForgeImageSize = profiles::kForgeExe.sizeOfImage;

inline bool MatchesForgePeNtHeaders(const IMAGE_NT_HEADERS64* nt) noexcept {
    return nt && profiles::MatchesAmd64Pe(*nt, profiles::kForgeExe);
}

inline bool VerifyForgePeHeaders(const void* imageBase) noexcept {
    return profiles::MatchesAmd64Pe(imageBase, profiles::kForgeExe);
}

inline DWORD VerifyForgeImageOnce() noexcept {
    static std::once_flag once;
    static DWORD cached = ERROR_REVISION_MISMATCH;
    std::call_once(once, []() noexcept {
        cached = VerifyForgePeHeaders(GetModuleHandleW(nullptr)) ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
    });
    return cached;
}

inline bool MatchesPackageFamily(const wchar_t* fullName, const wchar_t* expectedFamily) noexcept {
    if (!fullName || !expectedFamily) return false;
    wchar_t family[PACKAGE_FAMILY_NAME_MAX_LENGTH + 1]{};
    UINT32 length = PACKAGE_FAMILY_NAME_MAX_LENGTH + 1;
    return PackageFamilyNameFromFullName(fullName, &length, family) == ERROR_SUCCESS &&
        _wcsicmp(family, expectedFamily) == 0;
}

inline bool MatchesForgePackageUtf8(std::string_view fullName) noexcept {
    return fullName.size() > sizeof("Microsoft.Halo5Forge___8wekyb3d8bbwe") - 1 &&
        fullName.starts_with("Microsoft.Halo5Forge_") &&
        fullName.ends_with("__8wekyb3d8bbwe");
}

inline bool ResolveInstalledPackageFullName(const wchar_t* expectedFamily, std::wstring* outFullName) {
    if (!expectedFamily || !outFullName) return false;
    outFullName->clear();
    uint32_t count = 0;
    uint32_t bufferLen = 0;
    const LONG first = GetPackagesByPackageFamily(expectedFamily, &count, nullptr, &bufferLen, nullptr);
    if (first != ERROR_INSUFFICIENT_BUFFER || count == 0 || bufferLen == 0) return false;
    std::wstring storage(bufferLen, L'\0');
    auto* ptrs = static_cast<PWSTR*>(HeapAlloc(GetProcessHeap(), 0, static_cast<size_t>(count) * sizeof(PWSTR)));
    if (!ptrs) return false;
    const LONG second = GetPackagesByPackageFamily(expectedFamily, &count, ptrs, &bufferLen, storage.data());
    if (second == ERROR_SUCCESS && count > 0 && ptrs[0] && *ptrs[0])
        outFullName->assign(ptrs[0]);
    HeapFree(GetProcessHeap(), 0, ptrs);
    return !outFullName->empty();
}

} // namespace asar
