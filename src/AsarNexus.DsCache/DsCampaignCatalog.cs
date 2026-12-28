using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache;

public sealed record CacheSceneInfo(string Name, string Scenario, string[] ConvertibleRevisions);
public sealed record PinnedAsset(string Path, string Sha256, long Bytes, string? Role = null);

/// <summary>
/// Embedded, version-pinned Halo 5 v23 campaign catalog (15 playable scenes, 37 SCNR conversion
/// slots, 248 empty DS slots, 2 campaign variants, 38 official DS globals).
/// </summary>
public static class DsCampaignCatalog
{
    private const string ProfileResourceName = "AsarNexus.DsCache.Profiles.campaign-v23.json";

    private static readonly Profile Catalog = LoadProfile();

    // Property (not field) so LoadProfile() validates safely during static initialization.
    public static string[] CampaignVariantPaths =>
        ["__cms__/campaign/campaignnormal.bin", "__cms__/campaign/campaignarcade.bin"];

    public static PinnedAsset[] CampaignVariants => Catalog.CampaignVariants
        .Select(static x => new PinnedAsset(x.Path, x.Sha256, x.Bytes, x.Role))
        .ToArray();

    public static PinnedAsset[] OfficialGlobals => Catalog.OfficialGlobals
        .Select(static x => new PinnedAsset(x.Path, x.Sha256, x.Bytes, x.Role))
        .ToArray();

    public static CacheSceneInfo[] Scenes => Catalog.Scenes
        .Select(static s => new CacheSceneInfo(
            s.Name,
            s.Scenario,
            s.DsSlots
                .Where(static x => x.Action == "CONVERT_SCNR")
                .Select(static x => Path.GetFileNameWithoutExtension(x.Path))
                .ToArray()))
        .ToArray();

    public static string MapVariantPath(string scenario) => "__cms__/rtx/variants/" + scenario + ".mvar";

    public static PinnedAsset MapVariant(string scene)
    {
        var selected = Select(scene);
        var file = selected.Files.Single(f => f.Path == MapVariantPath(selected.Scenario));
        return new PinnedAsset(file.Path, file.Sha256, file.Bytes, file.Role);
    }

    internal static Profile EmbeddedCatalog => Catalog;

    internal static uint ResolveMapId(string sceneName) =>
        CampaignCatalog.BuiltIn.TryResolveBySceneName(sceneName, out var level) && level is not null
            ? level.MapId
            : throw new InvalidDataException("Unknown campaign scene in built-in catalog: " + sceneName);

    internal static byte[] ComputeDsPathHash(string route)
    {
        var hash = MD5.HashData(Encoding.ASCII.GetBytes(route.Replace('/', '\\')));
        return hash.AsSpan(8, 8).ToArray().Reverse().ToArray();
    }

    private static Scene Select(string name) =>
        Catalog.Scenes.SingleOrDefault(s => s.Name == name || s.Scenario == name)
        ?? throw new InvalidDataException("Unsupported scene: " + name);

    private static Profile LoadProfile()
    {
        using var stream = typeof(DsCampaignCatalog).Assembly.GetManifestResourceStream(ProfileResourceName)
            ?? throw new InvalidDataException("Missing embedded profile: " + ProfileResourceName);
        var profile = JsonSerializer.Deserialize(stream, DsCacheJsonContext.Default.Profile)
            ?? throw new InvalidDataException("Missing profile payload.");
        if (profile.Schema != "asarnexus-ds-cache-profile/1" ||
            profile.Id != DsProfileDigests.ApprovedAlgorithmProfile ||
            profile.Scenes.Length != 15)
        {
            throw new InvalidDataException("Invalid embedded profile.");
        }
        if (profile.CampaignVariants is not { Length: 2 } ||
            !profile.CampaignVariants.Select(static v => v.Path).SequenceEqual(CampaignVariantPaths))
        {
            throw new InvalidDataException("Invalid embedded campaign variants.");
        }
        if (profile.Scenes.Any(s => s.Files.Count(f => f.Path == MapVariantPath(s.Scenario)) != 1))
        {
            throw new InvalidDataException("Invalid embedded map variants.");
        }
        return profile;
    }

    public sealed record PinnedFile(string Path, string Sha256, long Bytes, string? Role = null);
    public sealed record Slot(string Path, string Action);
    public sealed record Scene(string Name, string Scenario, PinnedFile[] Files, Slot[] DsSlots);
    public sealed record Profile(
        string Schema,
        string Id,
        string Algorithm,
        PinnedFile[] OfficialGlobals,
        PinnedFile[] CampaignVariants,
        Scene[] Scenes);
}
