using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using AsarNexus.DsCache.Formats;

namespace AsarNexus.DsCache;

/// <summary>
/// Provides the embedded 48-byte v23 empty module header template and the 32 pinned campaign
/// metadata/variant files (<c>.mapinfo</c>, <c>.mvar</c>, <c>campaign*.bin</c>), verified against
/// <c>campaign-v23.json</c> without requiring external template reads.
/// </summary>
public static class EmbeddedDsAssets
{
    public const string EmptyOracleRoute = "deploy/ds/levels/globals-rtx-93402-1.module";
    public const string EmptyOracleSha256 = "0213DA7D15E03E1E8452A1DB1E9733FC6AF1608F21EAB425A94212759A198FA3";
    public const int ExpectedSmallAssetCount = 32;
    public const long ExpectedSmallAssetTotalBytes = 140_881;

    private const string SmallAssetsResourceName = "AsarNexus.DsCache.Profiles.campaign-small-assets.zip";

    private static readonly byte[] ExpectedStubBuildWords = [0x5F, 0x63, 0xE7, 0x8F, 0xFB, 0x4B, 0x81, 0xDA];

    // 48B v23 empty module header ("mohd", version=23 LE, [8..15]=route hash slot, zeros, build words [40..47]).
    private static readonly byte[] EmptyV23Template = CreateEmptyV23Template();

    private static readonly Lazy<Dictionary<string, VerifiedAsset>> VerifiedSmallAssets =
        new(LoadAndVerifySmallAssets, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyCollection<string> SmallAssetRoutes => VerifiedSmallAssets.Value.Keys;

    /// <summary>Synthesizes a valid 48-byte v23 empty DS module for <paramref name="dsRoute"/>.</summary>
    public static byte[] SynthesizeEmptyDsModule(string dsRoute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dsRoute);
        var bytes = (byte[])EmptyV23Template.Clone();
        DsCampaignCatalog.ComputeDsPathHash(dsRoute).CopyTo(bytes, 8);
        ValidateEmptyModuleBytes(bytes, dsRoute);
        return bytes;
    }

    public static ReadOnlyMemory<byte> GetSmallAsset(string route)
    {
        var key = NormalizeRoute(route);
        if (!VerifiedSmallAssets.Value.TryGetValue(key, out var asset))
            throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Missing embedded small asset: " + key);
        return asset.Bytes;
    }

    public static async Task<(string Sha256, long Bytes)> WriteSmallAssetToPartAsync(
        string route,
        string expectedSha256,
        long expectedBytes,
        string destPartPath,
        CancellationToken ct)
    {
        var key = NormalizeRoute(route);
        if (!VerifiedSmallAssets.Value.TryGetValue(key, out var asset))
            throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Missing embedded small asset: " + key);

        if (asset.Bytes.Length != expectedBytes || !string.Equals(asset.Sha256, expectedSha256, StringComparison.Ordinal))
            throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Catalog mismatch for small asset: " + key);

        Directory.CreateDirectory(Path.GetDirectoryName(destPartPath)!);
        await File.WriteAllBytesAsync(destPartPath, asset.Bytes, ct).ConfigureAwait(false);
        return (asset.Sha256, asset.Bytes.Length);
    }

    internal static void ValidateEmptyModuleBytes(ReadOnlySpan<byte> bytes, string dsRoute)
    {
        if (bytes.Length != ModuleHeader.HeaderBytesFor(ModuleHeader.SupportedV23) ||
            !bytes[..4].SequenceEqual("mohd"u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..8]) != ModuleHeader.SupportedV23 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[16..20]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[20..24]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[24..28]) != 0 ||
            !bytes[40..48].SequenceEqual(ExpectedStubBuildWords))
        {
            throw new InvalidDataException("Synthesized empty DS module failed header validation: " + dsRoute);
        }
    }

    private static byte[] CreateEmptyV23Template()
    {
        var template = new byte[48];
        "mohd"u8.CopyTo(template);
        BinaryPrimitives.WriteInt32LittleEndian(template.AsSpan(4, 4), ModuleHeader.SupportedV23);
        ExpectedStubBuildWords.CopyTo(template, 40);

        // Self-check pinned globals empty oracle hash before exposing template.
        var oracleCheck = (byte[])template.Clone();
        DsCampaignCatalog.ComputeDsPathHash(EmptyOracleRoute).CopyTo(oracleCheck, 8);
        var oracleHash = Convert.ToHexString(SHA256.HashData(oracleCheck));
        if (!string.Equals(oracleHash, EmptyOracleSha256, StringComparison.Ordinal))
            throw new InvalidDataException("Empty 48-byte DS module template does not match pinned v23/93402 signature.");

        return template;
    }

    private static Dictionary<string, VerifiedAsset> LoadAndVerifySmallAssets()
    {
        var catalog = DsCampaignCatalog.EmbeddedCatalog;
        var expected = new Dictionary<string, DsCampaignCatalog.PinnedFile>(ExpectedSmallAssetCount, StringComparer.OrdinalIgnoreCase);

        foreach (var scene in catalog.Scenes)
        {
            foreach (var file in scene.Files)
            {
                if (file.Path.EndsWith(".mapinfo", StringComparison.Ordinal) ||
                    file.Path.EndsWith(".mvar", StringComparison.Ordinal))
                {
                    expected[NormalizeRoute(file.Path)] = file;
                }
            }
        }

        foreach (var variant in catalog.CampaignVariants)
            expected[NormalizeRoute(variant.Path)] = variant;

        if (expected.Count != ExpectedSmallAssetCount ||
            expected.Values.Sum(static v => v.Bytes) != ExpectedSmallAssetTotalBytes)
        {
            throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Embedded catalog small-asset expectation count/size mismatch.");
        }

        using var resourceStream = typeof(EmbeddedDsAssets).Assembly.GetManifestResourceStream(SmallAssetsResourceName)
            ?? throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Missing embedded resource " + SmallAssetsResourceName);
        using var archive = new ZipArchive(resourceStream, ZipArchiveMode.Read, leaveOpen: false);

        if (archive.Entries.Count != ExpectedSmallAssetCount)
        {
            throw new InvalidDataException(
                $"EMBEDDED_DS_ASSETS_CORRUPT: Expected {ExpectedSmallAssetCount} entries, found {archive.Entries.Count}.");
        }

        var loaded = new Dictionary<string, VerifiedAsset>(ExpectedSmallAssetCount, StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        foreach (var entry in archive.Entries)
        {
            var route = NormalizeRoute(entry.FullName);
            if (!expected.TryGetValue(route, out var pin))
                throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Unexpected archive entry: " + route);
            if (loaded.ContainsKey(route))
                throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Duplicate archive entry: " + route);

            using var entryStream = entry.Open();
            using var buffer = new MemoryStream(checked((int)pin.Bytes));
            entryStream.CopyTo(buffer);
            var raw = buffer.ToArray();

            var sha = Convert.ToHexString(SHA256.HashData(raw));
            if (raw.LongLength != pin.Bytes || !string.Equals(sha, pin.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"EMBEDDED_DS_ASSETS_CORRUPT: Integrity mismatch for {route} (bytes {raw.LongLength}/{pin.Bytes}, sha {sha}/{pin.Sha256}).");
            }

            loaded[route] = new VerifiedAsset(raw, sha);
            totalBytes += raw.LongLength;
        }

        if (loaded.Count != ExpectedSmallAssetCount || totalBytes != ExpectedSmallAssetTotalBytes)
            throw new InvalidDataException("EMBEDDED_DS_ASSETS_CORRUPT: Incomplete small-asset archive.");

        return loaded;
    }

    private static string NormalizeRoute(string route) =>
        route.Replace('\\', '/').TrimStart('/');

    private sealed record VerifiedAsset(byte[] Bytes, string Sha256);
}
