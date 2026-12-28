#pragma once

#include <windows.h>
#include <cstdint>

namespace asar::profiles {

struct PeIdentity {
    uint32_t timeDateStamp;
    uint32_t sizeOfImage;
};

inline constexpr PeIdentity kForgeExe{0x5A9E5422u, 0x0751A000u};
inline constexpr PeIdentity kForgeXboxWrapperDll{0x5A9E4EF3u, 0x002B1000u};
inline constexpr PeIdentity kForgeServiceLinkDll{0x5A9E5085u, 0x00B04000u};
inline constexpr PeIdentity kForgeNetProtocolDll{0x5A9E5026u, 0x025EC000u};
inline constexpr PeIdentity kLocalDsExe{0x5A965B9Du, 0x07DB4000u};
inline constexpr PeIdentity kLocalDsServiceLink{0x5A965898u, 0x00234000u};
inline constexpr PeIdentity kLocalDsNetProtocol{0x5A96582Au, 0x01A2D000u};
inline constexpr uint32_t kForgeEntryPoint = 0x010EB824u;
inline constexpr uint32_t kForgeServiceLinkEntryPoint = 0x00185BF0u;

inline constexpr wchar_t kForgePackageFamily[] = L"Microsoft.Halo5Forge_8wekyb3d8bbwe";
inline constexpr wchar_t kForgeAumid[] = L"Microsoft.Halo5Forge_8wekyb3d8bbwe!Ausar";
inline constexpr wchar_t kLocalDsPackageFamily[] = L"Microsoft.Halo5LocalDS_8wekyb3d8bbwe";
inline constexpr wchar_t kLocalDsAumid[] = L"Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server";

inline constexpr bool IsAmd64Pe(const IMAGE_NT_HEADERS64& nt) noexcept {
    return nt.Signature == IMAGE_NT_SIGNATURE &&
        nt.FileHeader.Machine == IMAGE_FILE_MACHINE_AMD64 &&
        nt.FileHeader.SizeOfOptionalHeader >= sizeof(IMAGE_OPTIONAL_HEADER64) &&
        nt.OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC &&
        nt.OptionalHeader.SizeOfImage != 0;
}

inline constexpr bool MatchesAmd64Pe(const IMAGE_NT_HEADERS64& nt, PeIdentity expected) noexcept {
    return IsAmd64Pe(nt) && nt.FileHeader.TimeDateStamp == expected.timeDateStamp &&
        nt.OptionalHeader.SizeOfImage == expected.sizeOfImage;
}

inline constexpr bool HasPeHeaderOffset(const IMAGE_DOS_HEADER& dos) noexcept {
    return dos.e_magic == IMAGE_DOS_SIGNATURE && dos.e_lfanew >= 64 && dos.e_lfanew <= 4096;
}

inline bool ReadAmd64Pe(const void* imageBase, IMAGE_NT_HEADERS64& nt) noexcept {
    if (!imageBase) return false;
    __try {
        const auto* image = static_cast<const unsigned char*>(imageBase);
        const auto& dos = *reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
        if (!HasPeHeaderOffset(dos)) return false;
        nt = *reinterpret_cast<const IMAGE_NT_HEADERS64*>(image + dos.e_lfanew);
        return IsAmd64Pe(nt);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

inline bool MatchesAmd64Pe(const void* imageBase, PeIdentity expected) noexcept {
    IMAGE_NT_HEADERS64 nt{};
    return ReadAmd64Pe(imageBase, nt) && MatchesAmd64Pe(nt, expected);
}

} // namespace asar::profiles
