using System.Text.Json;
using System.Text.RegularExpressions;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache;

/// <summary>
/// NativeAOT runtime self-check for <c>AsarNexus.DsCache</c>: verifies all 3 embedded resources,
/// canonical digests in <see cref="DsProfileDigests"/>, 48B empty module oracle, source-generated
/// JSON contexts, and <see cref="ToolBinaryIdentity"/>.
/// </summary>
public static class DsCacheSelfCheck
{
    public static DsCacheSelfCheckResult VerifyAot()
    {
        // 1. Embedded campaign-v23.json via DsCacheJsonContext & canonical digest alignment.
        var catalog = DsCampaignCatalog.EmbeddedCatalog;
        var overlayPlan = DsMaterializationPlan.BuildOverlayPlan(catalog);
        var scnrSlots = overlayPlan.Items.Count(static i => i.Action == MaterializationAction.ConvertScnr);
        var emptySlots = overlayPlan.Items.Count(static i => i.Action == MaterializationAction.EmptySlot);
        if (catalog.Scenes.Length != DsProfileDigests.ExpectedSceneCount ||
            scnrSlots != DsProfileDigests.ExpectedConvertedScnrCount ||
            emptySlots != DsProfileDigests.ExpectedEmptySlotCount)
        {
            throw new InvalidDataException(
                $"DS_SELF_CHECK_FAILED: Unexpected campaign catalog counts (scenes={catalog.Scenes.Length}, scnr={scnrSlots}, empty={emptySlots}).");
        }

        foreach (var scene in catalog.Scenes)
            _ = DsCampaignCatalog.ResolveMapId(scene.Name);

        var globalsDigest = DsProfileDigests.ComputeCanonicalLinesSha256(
            catalog.OfficialGlobals.Select(static g => $"{g.Path.ToLowerInvariant()}|{g.Sha256.ToUpperInvariant()}|{g.Bytes}"));
        if (globalsDigest != DsProfileDigests.OfficialGlobalsCatalogSha256)
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: OfficialGlobals digest differs from DsProfileDigests.");

        // 2. Embedded campaign-small-assets.zip + 48B empty DS module oracle.
        var emptySample = EmbeddedDsAssets.SynthesizeEmptyDsModule(EmbeddedDsAssets.EmptyOracleRoute);
        EmbeddedDsAssets.ValidateEmptyModuleBytes(emptySample, EmbeddedDsAssets.EmptyOracleRoute);

        var smallAssetRoutes = EmbeddedDsAssets.SmallAssetRoutes;
        long smallAssetBytes = 0;
        foreach (var route in smallAssetRoutes)
            smallAssetBytes += EmbeddedDsAssets.GetSmallAsset(route).Length;

        if (smallAssetRoutes.Count != EmbeddedDsAssets.ExpectedSmallAssetCount ||
            smallAssetBytes != EmbeddedDsAssets.ExpectedSmallAssetTotalBytes)
        {
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: Embedded small-asset count/size mismatch.");
        }

        // 3. Embedded official-ds-base-97230.json via DsCacheJsonContext + 820-file clean baseline check.
        var officialBase = StreamingBuildHelpers.BaseCatalog;
        if (officialBase.Records.Length != DsProfileDigests.ExpectedOfficialBaseCount ||
            officialBase.TotalBytes != DsProfileDigests.ExpectedOfficialBaseBytes)
        {
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: Official DS base catalog mismatch.");
        }

        var standalonePlan = DsMaterializationPlan.BuildStandalonePlan(catalog, officialBase);
        if (standalonePlan.Items.Length != DsProfileDigests.ExpectedStandaloneRecordCount)
            throw new InvalidDataException($"DS_SELF_CHECK_FAILED: Expected 1422 standalone plan items, got {standalonePlan.Items.Length}.");

        // 4. NativeAOT ToolBinaryIdentity (resolved from Environment.ProcessPath).
        var toolSha256 = ToolBinaryIdentity.CurrentSha256();
        if (!Regex.IsMatch(toolSha256, "^[A-F0-9]{64}$"))
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: ToolBinaryIdentity produced invalid SHA-256.");

        // 5. Round-trip verification for DsCacheJsonContext (scene receipt + build summary).
        var sampleReceipt = new DsSceneReceipt(
            "source-only-ds-scene/2",
            "SCENE_MODULE_SET_WRITTEN",
            "levels/campaignworld030/w3_halsey/w3_halsey",
            "ORIGINAL_ANY_FULL_PRESERVE_PLUS_SINGLETON_SCNR_DS_HALF_V2",
            [new DsSceneFileReceipt("deploy/ds/levels/test.module", "EXPLICIT_SCNR_ONLY_DS_HALF_EMPTY_REVISION", "embedded:test", toolSha256, toolSha256, 48, 0)],
            [new DsSceneExternalRecord("deploy/ds/levels/globals-rtx-97230-1.module", "ds:deploy/ds/levels/globals-rtx-97230-1.module", toolSha256, 48)]);
        var receiptJson = JsonSerializer.Serialize(sampleReceipt, DsCacheJsonContext.Default.DsSceneReceipt);
        var parsedReceipt = JsonSerializer.Deserialize(receiptJson, DsCacheJsonContext.Default.DsSceneReceipt);
        if (parsedReceipt is null || parsedReceipt.Schema != sampleReceipt.Schema || parsedReceipt.Files.Length != 1)
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: DsSceneReceipt round-trip mismatch.");

        var sampleOutput = new DsBuildOutput(
            "overlay", @"C:\aot-check\ds", @"C:\aot-check\ds\ds-overlay-manifest.json",
            @"C:\aot-check\ds\payload", toolSha256, 15, 317, 1024, 1024, 0.1, ["sample-warning"]);
        var outputJson = JsonSerializer.Serialize(sampleOutput, DsCacheJsonContext.Default.DsBuildOutput);
        var parsedOutput = JsonSerializer.Deserialize(outputJson, DsCacheJsonContext.Default.DsBuildOutput);
        if (parsedOutput is null || parsedOutput.PayloadRoot != sampleOutput.PayloadRoot || parsedOutput.Warnings is not ["sample-warning"])
            throw new InvalidDataException("DS_SELF_CHECK_FAILED: DsBuildOutput round-trip mismatch.");

        return new DsCacheSelfCheckResult(
            Ok: true,
            Scenes: catalog.Scenes.Length,
            ScnrSlots: scnrSlots,
            EmptySlots: emptySlots,
            SmallAssets: smallAssetRoutes.Count,
            SmallAssetBytes: smallAssetBytes,
            OfficialBaseFiles: officialBase.Records.Length,
            OfficialBaseBytes: officialBase.TotalBytes,
            ToolSha256: toolSha256);
    }
}
