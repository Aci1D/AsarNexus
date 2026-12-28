#pragma once
#include <cstdint>

namespace asar {
inline constexpr uint32_t AudioLoadRva = 0xa3f8f0;
inline constexpr uint32_t AudioLanguageRva = 0xaaf300;
inline constexpr uint32_t AudioSuccess = 1, AudioLanguageMissing = 22;
inline constexpr wchar_t CampaignAudioLanguage[] = L"English(US)";

// The version-bound native loader publishes the package ID for both 1 and 22.
// 22 comes from the language lookup, after parsing the package successfully.
inline bool AudioPackageRegistered(uint32_t result) noexcept {
    return result == AudioSuccess || result == AudioLanguageMissing;
}

// Use the native package list and match the returned ID before selecting a
// language. This never changes the global language or another package.
template<class Read, class Select>
uint32_t SelectCampaignAudioEnglish(uintptr_t manager, uint32_t id, Read read, Select select) noexcept {
    uintptr_t package{};
    if (!read(manager + 0x650, package)) return 0;
    for (uint32_t count = 0; package && count < 1024; ++count) {
        uint32_t candidate{};
        if (!read(package + 0x40, candidate)) return 0;
        if (candidate == id) {
            const auto result = select(package + 0x10, CampaignAudioLanguage);
            uint16_t language{};
            // The supported sealed campaign package declares English(US) as ID 1.
            return result == AudioSuccess && read(package + 0x18, language) && language == 1 ? AudioSuccess :
                result == AudioSuccess ? 0 : result;
        }
        uintptr_t next{};
        if (!read(package + 8, next) || next == package) return 0;
        package = next;
    }
    return 0;
}
}
