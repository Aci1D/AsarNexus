using System.Buffers.Binary;
using System.Text;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed record CampaignConfiguration(string Kind, string CachePath, string Sha256, long Bytes, int Format);
public sealed record CampaignLaunchPlan(int Format, string SnapshotId, string CacheRoot, string PackageFullName,
    string Language, CacheRoute Entry, CacheRoute[] Routes, CacheResource[] Resources, string[] NativeModules,
    CampaignConfiguration[] Configurations);

public static class CampaignPlanner
{
    public static AssetIdentity ResolveScenario(CacheRoute route, IEnumerable<ModuleItem> items)
    {
        var identities = items.Where(x => x.Parent == -1 && x.Identity.Group == "scnr" &&
            x.Name.Replace('\\', '/') == route.Scenario + ".scenario").Select(x => x.Identity).Distinct().ToArray();
        if (identities.Length != 1 || identities[0].TagId == uint.MaxValue)
            throw new CoreFailure("CAMPAIGN_SCENARIO_IDENTITY", $"Scenario has no unique tag identity: {route.Scenario}; matched {identities.Length}.");
        return identities[0];
    }

    public static CampaignLaunchPlan Create(ResolvedCache cache, string? scenario = null, CancellationToken ct = default)
    {
        var routes = cache.Routes.OrderBy(x => x.Mission).ThenBy(x => x.Sublevel).ToArray();
        if (routes.Length != 19 || routes.Any(x => !x.Available || x.Mission is < 0 or > 14 || x.Sublevel is < 0 or > 2) ||
            routes.Select(x => (x.Mission, x.Sublevel)).Distinct().Count() != 19 ||
            routes.Select(x => x.Mission).Distinct().Count() != 15 || routes.Select(x => x.MapId).Distinct().Count() != 19 ||
            routes.Select(x => x.Scenario).Distinct(StringComparer.Ordinal).Count() != 19)
            throw new CoreFailure("CAMPAIGN_ROUTES_INCOMPLETE", $"Launch plan requires 15 missions and 19 scenario routes; got {routes.Length} routes.");

        for (var i = 0; i < routes.Length; i++)
            if (routes[i].NextMapId != (i + 1 < routes.Length ? routes[i + 1].MapId : uint.MaxValue))
                throw new CoreFailure("CAMPAIGN_TRANSITION_INVALID", $"Mission transition chain broken at scenario {routes[i].Scenario}; next map {routes[i].NextMapId} does not match campaign order.");

        var entry = scenario is null ? routes[0] : routes.SingleOrDefault(x => x.Scenario == scenario)
            ?? throw new CoreFailure("CAMPAIGN_SCENARIO_UNKNOWN", $"Selected scenario is not in the playable list: {scenario}.");
        var mapping = cache.Resources.ToDictionary(x => x.OriginalPath, StringComparer.OrdinalIgnoreCase);
        if (mapping.TryGetValue(CampaignDialoguePlan.OriginalPath, out var dialogue))
        {
            var audio = mapping["sound/win/h5solo-campaign.pck"];
            _ = CampaignDialoguePlan.Read(ContentStore.Read(cache.Info.Root, dialogue.CachePath, 556), audio.Sha256);
        }
        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            if (route.ModulePaths.Length == 0 || route.ModulePaths.Any(x => !route.EngineModules.Contains(x, StringComparer.OrdinalIgnoreCase)))
                throw new CoreFailure("CAMPAIGN_MODULE_ROUTES_MISMATCH", $"Level module list is empty or inconsistent with engine modules: {route.Scenario}.");
            foreach (var module in route.EngineModules)
                if (!mapping.ContainsKey(module) && !InstalledGlobal(module))
                    throw new CoreFailure("CAMPAIGN_MODULE_UNRESOLVED", $"Level module file not found in cache or installation: {module}.");
        }
        var selected = entry.EngineModules.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resources = cache.Resources.Where(x => selected.Contains(x.OriginalPath) || !x.OriginalPath.EndsWith(".module", StringComparison.Ordinal) ||
            x.CachePath.StartsWith("campaign/menu-artwork/", StringComparison.Ordinal)).ToArray();
        var configurations = new List<CampaignConfiguration>();
        foreach (var path in cache.Configurations)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = ContentStore.Read(cache.Info.Root, path, 16 * 1024 * 1024);
            var kind = path.Split('/')[^2] switch
            {
                "menu-config" or "menu" => "menu",
                "ui-residency" or "ui" => "ui",
                "movie-config" or "movie" => "movie",
                "completion-config" or "completion" => "completion",
                "display-config" or "display" => "display",
                _ => throw new CoreFailure("CAMPAIGN_CONFIG_UNSUPPORTED", $"Runtime configuration kind unsupported: {path}.")
            };
            var magic = kind switch { "menu" => "H5MN", "ui" => "H5UI", "movie" => "H5MV", "completion" => "H5CP", _ => "H5DS" };
            var format = bytes.Length >= 12 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) : 0;
            if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual(Encoding.ASCII.GetBytes(magic)) || (format != 1 && !(kind == "movie" && format is 2 or 3)))
                throw new CoreFailure("CAMPAIGN_CONFIG_UNSUPPORTED", $"Configuration has an unsupported header or format {format}: {kind}.");
            var nameBytes = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
            if (nameBytes <= 0 || nameBytes > bytes.Length - 12 || !bytes.AsSpan(12, nameBytes).SequenceEqual(Encoding.UTF8.GetBytes(cache.PackageFullName)))
                throw new CoreFailure("CAMPAIGN_CONFIG_PACKAGE_MISMATCH", $"Runtime configuration Forge identity mismatch; expected package {cache.PackageFullName}: {kind}.");
            configurations.Add(new(kind, path, ContentStore.Hash(bytes), bytes.Length, format));
            if (kind == "movie") _ = CampaignMoviePlan.ReadMany(bytes, cache.Info.Root, cache.PackageFullName, cache.Resources);
        }
        if (configurations.Count != 5 || configurations.Select(x => x.Kind).Distinct().Count() != 5)
            throw new CoreFailure("CAMPAIGN_CONFIG_INCOMPLETE", $"Launch plan requires 5 configuration kinds; got {configurations.Count}.");
        return new(1, cache.Info.Id, cache.Info.Root, cache.PackageFullName, cache.Info.Language, entry, routes, resources,
            entry.EngineModules.Where(x => !mapping.ContainsKey(x)).ToArray(), configurations.ToArray());
    }

    public static bool InstalledGlobal(string path) => new[] { "any", "pc" }.Any(platform =>
        new[] { "1", "11587-1", "12719-1" }.Any(version => path == $"deploy/{platform}/levels/globals-rtx-{version}.module"));
}
