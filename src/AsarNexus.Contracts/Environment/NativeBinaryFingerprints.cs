namespace AsarNexus.Contracts.Environment;

/// <summary>
/// Pinned AMD64 PE32+ binary identity (TimeDateStamp + SizeOfImage).
/// Must stay 1:1 aligned with <c>native/include/ImageProfiles.h</c> and
/// <c>docs/knowledges/engine/00-binary-fingerprints-and-abi.md</c>.
/// </summary>
public readonly record struct NativePeIdentity(uint TimeDateStamp, uint SizeOfImage);

/// <summary>
/// Single managed source of truth for all 7 pinned Halo 5 Forge and LocalDS module fingerprints.
/// </summary>
public static class NativeBinaryFingerprints
{
    public static readonly NativePeIdentity ForgeExe = new(0x5A9E5422u, 0x0751A000u);
    public static readonly NativePeIdentity ForgeXboxWrapperDll = new(0x5A9E4EF3u, 0x002B1000u);
    public static readonly NativePeIdentity ForgeServiceLinkDll = new(0x5A9E5085u, 0x00B04000u);
    public static readonly NativePeIdentity ForgeNetProtocolDll = new(0x5A9E5026u, 0x025EC000u);

    public static readonly NativePeIdentity LocalDsExe = new(0x5A965B9Du, 0x07DB4000u);
    public static readonly NativePeIdentity LocalDsServiceLink = new(0x5A965898u, 0x00234000u);
    public static readonly NativePeIdentity LocalDsNetProtocol = new(0x5A96582Au, 0x01A2D000u);

    public const uint ForgeEntryPoint = 0x010EB824u;
    public const uint ForgeServiceLinkEntryPoint = 0x00185BF0u;
}
