using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;

namespace AsarNexus.DsCache;

internal readonly record struct DsDiskBudget(
    long CandidatePayloadBytes,
    long PartScratchBytes,
    long MetadataBytes,
    long HeadroomBytes)
{
    internal long RequiredAdditionalFreeBytes =>
        CandidatePayloadBytes + PartScratchBytes + MetadataBytes + HeadroomBytes;

}

internal sealed class DsMaterializationPlan
{
    internal const string X1LeaseRootKey = "x1";
    internal const string DsLeaseRootKey = "ds";

    private DsMaterializationPlan(MaterializationItem[] items) => Items = items;

    internal MaterializationItem[] Items { get; }

    internal static DsMaterializationPlan BuildOverlayPlan(DsCampaignCatalog.Profile catalog) =>
        CreatePlan(DsRuntimeKind.Overlay, catalog, baseCatalog: null);

    internal static DsMaterializationPlan BuildStandalonePlan(
        DsCampaignCatalog.Profile catalog,
        OfficialDsBaseCatalog? baseCatalog) =>
        CreatePlan(DsRuntimeKind.Standalone, catalog, baseCatalog);

    internal static void AcquireAllInputLeases(
        DsMaterializationPlan plan,
        StreamingVolumeAndLeaseHelpers.DsInputLeasePool leases,
        string x1Root,
        string? dsRoot)
    {
        var x1Files = plan.Items
            .Where(static i => i.SourceLeaseKey == X1LeaseRootKey && i.SourceRelativePath is not null)
            .Select(static i => (i.SourceRelativePath!, i.ExpectedSourceBytes))
            .Distinct()
            .ToArray();
        leases.AcquireAll(X1LeaseRootKey, x1Root, x1Files);

        if (dsRoot is not null)
        {
            var dsFiles = plan.Items
                .Where(static i => i.SourceLeaseKey == DsLeaseRootKey && i.SourceRelativePath is not null)
                .Select(static i => (i.SourceRelativePath!, i.ExpectedSourceBytes))
                .Distinct()
                .ToArray();
            try
            {
                leases.AcquireAll(DsLeaseRootKey, dsRoot, dsFiles);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new DsCacheException(
                    DsCacheErrorCodes.DsSourceEncrypted,
                    $"Cannot read LocalDS source files under '{dsRoot}'. Supply a readable unpacked LocalDS directory or choose Overlay runtime.",
                    ex);
            }
        }
    }

    internal DsDiskBudget EstimateDiskBudget(int maxScnrConcurrency)
    {
        long candidatePayloadBytes = 0;
        long maxScnrSize = 0;

        foreach (var item in Items)
        {
            if (item.Action == MaterializationAction.OverlayExternalReference)
                continue;

            candidatePayloadBytes += item.EstimatedOutputBytes;

            if (item.Action == MaterializationAction.ConvertScnr && item.EstimatedOutputBytes > maxScnrSize)
            {
                maxScnrSize = item.EstimatedOutputBytes;
            }
        }

        // SCNR conversion allocates bounded parallel temporary .part buffers; copies move .part atomically into payload.
        var effectiveConcurrency = Math.Max(1, maxScnrConcurrency);
        var partScratchBytes = Math.Max(64L * 1024 * 1024, effectiveConcurrency * Math.Max(4L * 1024 * 1024, maxScnrSize / 2));
        const long metadataBytes = 8L * 1024 * 1024;
        var headroomBytes = StreamingBuildHelpers.MinimumDiskHeadroomBytes;
        return new DsDiskBudget(
            candidatePayloadBytes,
            partScratchBytes,
            metadataBytes,
            headroomBytes);
    }

    private static DsMaterializationPlan CreatePlan(
        DsRuntimeKind kind,
        DsCampaignCatalog.Profile catalog,
        OfficialDsBaseCatalog? baseCatalog)
    {
        var itemsByRoute = new Dictionary<string, MaterializationItem>(
            kind == DsRuntimeKind.Standalone ? 1500 : 620,
            StringComparer.OrdinalIgnoreCase);

        void AddOrValidateItem(
            string route,
            MaterializationAction action,
            string origin,
            string? logicalSource,
            string? leaseKey,
            string? sourceRel,
            string expectedSourceSha256,
            long expectedSourceBytes,
            long estimatedOutputBytes,
            string? sceneName)
        {
            if (!DsManifestValidator.IsValidCanonicalRelativeRoute(route) || DsManifestValidator.IsMutableRoute(route))
                throw new DsCacheException(DsCacheErrorCodes.PlanConflict, $"Invalid or mutable route in plan: {route}");

            var planKey = action == MaterializationAction.OverlayExternalReference ? "ext|" + route : route;
            if (itemsByRoute.TryGetValue(planKey, out var existing))
            {
                if (existing.Action != action ||
                    !string.Equals(existing.Origin, origin, StringComparison.Ordinal) ||
                    !string.Equals(existing.ExpectedSourceSha256, expectedSourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    existing.ExpectedSourceBytes != expectedSourceBytes ||
                    !string.Equals(existing.SourceRelativePath, sourceRel, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DsCacheException(
                        DsCacheErrorCodes.PlanConflict,
                        $"Conflicting materialization entries mapped to target route '{route}' ({existing.Origin}/{existing.ExpectedSourceSha256} vs {origin}/{expectedSourceSha256}).");
                }
                if (sceneName is not null && !existing.SceneNames.Contains(sceneName, StringComparer.OrdinalIgnoreCase))
                {
                    var updatedScenes = existing.SceneNames.Append(sceneName).ToArray();
                    itemsByRoute[planKey] = existing with { SceneNames = updatedScenes };
                }
                return;
            }

            itemsByRoute[planKey] = new MaterializationItem(
                route,
                action,
                origin,
                logicalSource,
                leaseKey,
                sourceRel,
                expectedSourceSha256.ToUpperInvariant(),
                expectedSourceBytes,
                estimatedOutputBytes,
                sceneName is null ? [] : [sceneName]);
        }

        foreach (var scene in catalog.Scenes)
        {
            foreach (var slot in scene.DsSlots)
            {
                if (slot.Action == "CONVERT_SCNR")
                {
                    var x1Route = "deploy/x1/" + slot.Path["deploy/ds/".Length..];
                    var src = scene.Files.Single(f => f.Path == x1Route);
                    AddOrValidateItem(
                        slot.Path,
                        MaterializationAction.ConvertScnr,
                        "ds-converted",
                        "x1:" + src.Path,
                        X1LeaseRootKey,
                        src.Path,
                        src.Sha256,
                        src.Bytes,
                        src.Bytes, // Conservative upper bound: stripped DS SCNR <= source X1 SCNR module
                        scene.Name);
                }
                else if (slot.Action == "EMPTY_DS_SLOT")
                {
                    AddOrValidateItem(
                        slot.Path,
                        MaterializationAction.EmptySlot,
                        "ds-empty",
                        "embedded:" + EmbeddedDsAssets.EmptyOracleRoute,
                        null,
                        null,
                        EmbeddedDsAssets.EmptyOracleSha256,
                        48,
                        48,
                        scene.Name);
                }
                else
                {
                    throw new InvalidDataException("Unsupported DS slot action: " + slot.Action);
                }
            }

            foreach (var f in scene.Files)
            {
                if (f.Path.StartsWith("deploy/x1/", StringComparison.Ordinal) ||
                    f.Path.Equals("version.txt", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (f.Path.EndsWith(".mapinfo", StringComparison.Ordinal) || f.Path.EndsWith(".mvar", StringComparison.Ordinal))
                {
                    var origin = f.Path.EndsWith(".mapinfo", StringComparison.Ordinal) ? "mapinfo" : "mvar";
                    AddOrValidateItem(
                        f.Path,
                        MaterializationAction.EmbeddedSmallAsset,
                        origin,
                        "embedded:" + f.Path,
                        null,
                        null,
                        f.Sha256,
                        f.Bytes,
                        f.Bytes,
                        scene.Name);
                }
                else if (f.Path.StartsWith("deploy/any/", StringComparison.Ordinal))
                {
                    AddOrValidateItem(
                        f.Path,
                        kind == DsRuntimeKind.Standalone ? MaterializationAction.PhysicalCopy : MaterializationAction.OverlayExternalReference,
                        "x1-any",
                        "x1:" + f.Path,
                        X1LeaseRootKey,
                        f.Path,
                        f.Sha256,
                        f.Bytes,
                        kind == DsRuntimeKind.Standalone ? f.Bytes : 0,
                        scene.Name);
                }
                else
                {
                    throw new InvalidDataException("Unexpected scene source route: " + f.Path);
                }
            }
        }

        foreach (var v in catalog.CampaignVariants)
        {
            AddOrValidateItem(
                v.Path,
                MaterializationAction.EmbeddedSmallAsset,
                "campaign-variant",
                "embedded:" + v.Path,
                null,
                null,
                v.Sha256,
                v.Bytes,
                v.Bytes,
                null);
        }

        if (baseCatalog is not null)
        {
            foreach (var g in catalog.OfficialGlobals)
            {
                AddOrValidateItem(
                    g.Path,
                    MaterializationAction.PhysicalCopy,
                    "official-globals",
                    "ds:" + g.Path,
                    DsLeaseRootKey,
                    g.Path,
                    g.Sha256,
                    g.Bytes,
                    g.Bytes,
                    null);
            }

            foreach (var b in baseCatalog.Records)
            {
                AddOrValidateItem(
                    b.Path,
                    MaterializationAction.PhysicalCopy,
                    "official-base",
                    "ds:" + b.Path,
                    DsLeaseRootKey,
                    b.Path,
                    b.Sha256,
                    b.Bytes,
                    b.Bytes,
                    null);
            }
        }

        var items = itemsByRoute.Values
            .OrderBy(static i => i.Action)
            .ThenBy(static i => i.Route, StringComparer.Ordinal)
            .ToArray();

        return new DsMaterializationPlan(items);
    }
}
