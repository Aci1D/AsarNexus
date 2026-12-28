using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Generation;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Runtime;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

internal static class MenuCacheUpdate
{
    internal const string Rules = "campaign-ui-update-1";
    internal const string ArtworkPath = "deploy/pc/levels/h5solo-menu.module";

    internal static Task<SourceConversionResult> RunAsync(ConverterInput input, InputRequest request,
        CompletedCampaignCache previous, ForgePreparationSnapshot native,
        string job, Action<ConversionProgress> report, IProgress<IndexProgress> progress,
        ConversionStageProgress stages, CancellationToken ct)
    {
        var root = input.CacheRoot!;
        string fingerprint;
        using (var catalog = new CatalogSnapshot(CacheFolders.Open(root, input.SourceRoot!, input.ForgeRoot), SourceDiscovery.Describe(input.SourceRoot!)))
            fingerprint = catalog.Fingerprint;
        var context = new MenuBuildContext(request.PlanId, fingerprint, native.NativeManifestId!, native.SchemaId!);
        var contextId = ContentStore.Hash(JsonSerializer.SerializeToUtf8Bytes(
            new MenuUpdateContextKey(Rules, context),
            ConverterJsonContext.Default.MenuUpdateContextKey));
        var menuSources = new MenuSourceRequest(request, contextId, context);

        stages.Begin(ConversionStage.Runtime, "Reading native menu controls", 4);
        report(new(job, previous.Proof.ScorchGradient is null ? "Reusing complete campaign cache; updating UI and scorch gradient" : "Reusing complete campaign cache; updating UI only", 0, 0, previous.Id));
        var sources = MenuSources.Run(menuSources, progress, ct);
        Require(sources.State, sources.Code, sources.Message, sources.Details);
        stages.Step(1, "Converting campaign menu pictures");
        var artwork = MenuArtwork.Run(menuSources, progress, ct, sources.ManifestId!);
        Require(artwork.State, artwork.Code, artwork.Message, artwork.Details);
        stages.Step(2, "Preparing campaign menu configuration");
        var menuRequest = new MenuConfigurationRequest(request, sources.ManifestId!, artwork.ManifestId!);
        var menu = MenuConfiguration.Run(menuRequest, ct);
        Require(menu.State, menu.Code, menu.Message, menu.Details);
        stages.Step(3, "Preparing pause and campaign menu retention");
        var modules = previous.Manifest.Files.Where(x => x.Kind == "Module" && x.OriginalPath != ArtworkPath)
            .Select(x => new UiExistingModule(x.OriginalPath, x.CachePath, x.Bytes, x.Sha256)).ToArray();
        var ui = UiResidency.Run(new(menuRequest, previous.Proof.ModulesId, modules), progress, ct);
        Require(ui.State, ui.Code, ui.Message, ui.Details);
        stages.Complete();

        stages.Begin(ConversionStage.Publication, "Preparing snapshot manifest", 2);
        var pictures = InputFiles.Read(root, InputFiles.PathFor("menu-artwork-manifests", artwork.ManifestId!), 1024 * 1024, ConverterJsonContext.Default.MenuArtworkManifest, artwork.ManifestId);
        var replacement = new SnapshotFile(pictures.OriginalPath, pictures.RelativePath, pictures.Verified.Bytes, pictures.Verified.Sha256, "Module", "campaign");
        var configs = new[] { Config("menu", "menu-config", menu.ConfigId!), Config("ui", "ui-residency", ui.ConfigId!) };
        var manifest = ReplaceUi(previous.Manifest, replacement, configs);
        var proof = previous.Proof with
        {
            Resources = manifest.Files.Length,
            MenuUpdate = new(Rules, previous.Id, contextId)
        };
        if (proof.ScorchGradient is null)
        {
            report(new(job, "Installing built-in Storm Rifle scorch gradient", 0, 1));
            var scorch = EmbeddedScorchGradient.Prepare(root, manifest);
            manifest = ScorchGradientCache.Attach(manifest, scorch.File);
            proof = proof with { Resources = manifest.Files.Length, ScorchGradient = scorch.Proof };
            report(new(job, "Installing built-in Storm Rifle scorch gradient", 1, 1));
        }
        var evidence = ContentStore.WriteJson(root, "runtime/inputs/conversion-proofs", proof, ConverterJsonContext.Default.SourceGenerationProof);
        manifest = manifest with { ForgeProfileId = evidence.Id, Import = new("source-generated", evidence.Path, evidence.Id) };

        stages.Step(1, "independent-output-validation");
        var published = new SnapshotPublisher().PublishSource(root, manifest, previous.Basis, input, ct,
            message => report(new(job, "independent-output-validation", 0, 0, message)));
        var result = new SourceConversionResult(root, published, SourceGenerationProof.Version, manifest.Files.Length,
            manifest.Files.Count(x => x.Kind == "Module" && x.OriginalPath != ArtworkPath), manifest.Maps.Length, modules.Length,
            manifest.Files.Sum(x => x.Bytes), artwork.Images, false, manifest.PackageFullName, MenuOnlyUpdate: true);
        try
        {
            CompletedCampaignCache.Mark(root, published);
            if (!input.KeepRebuildData)
            {
                report(new(job, "Cleaning temporary files and unused old caches", 0, 0));
                var freed = ConversionArchiveCleanup.AfterPublication(root, published);
                if (freed > 0) report(new(job, "Temporary files and old caches cleaned", 0, 0, $"Freed {freed / (1024d * 1024 * 1024):F2} GiB"));
            }
        }
        catch (Exception error)
        { CacheLog.TryWrite(root, "UI plan archive or cleanup skipped: " + error.Message); }
        stages.Complete();
        return Task.FromResult(result);

        SnapshotConfiguration Config(string kind, string folder, string id)
        {
            var bytes = ContentStore.Read(root, InputFiles.PathFor(folder, id, ".bin"), 16 * 1024 * 1024);
            if (ContentStore.Hash(bytes) != id) throw InputFiles.Damaged();
            var path = ContentStore.Write(root, "runtime/inputs/" + kind, bytes, ".bin");
            return new(kind, path, bytes.Length, ContentStore.Hash(bytes));
        }
    }

    internal static SnapshotManifest ReplaceUi(SnapshotManifest previous, SnapshotFile artwork, SnapshotConfiguration[] configs)
    {
        if (artwork.OriginalPath != ArtworkPath || artwork.Kind != "Module" || artwork.Owner != "campaign" ||
            previous.Files.Count(x => x.OriginalPath == ArtworkPath) != 1 || configs.Length != 2 ||
            !configs.Select(x => x.Kind).ToHashSet().SetEquals(["menu", "ui"]))
            throw new CoreFailure("CAMPAIGN_UI_UPDATE_INVALID", "UI update must not modify campaign resources and requires the necessary configuration.");
        return previous with
        {
            Files = previous.Files.Select(x => x.OriginalPath == ArtworkPath ? artwork : x).ToArray(),
            Configurations = previous.Configurations.Select(x => configs.SingleOrDefault(c => c.Kind == x.Kind) ?? x).ToArray()
        };
    }

    private static void Require(string state, string? code, string? message, string? details)
    {
        if (state == "Paused") throw new OperationCanceledException();
        if (state != "Prepared") throw new CoreFailure(code ?? "CAMPAIGN_UI_UPDATE_FAILED",
            message ?? $"Campaign UI step ended in state '{state}'; expected 'Prepared'.",
            string.IsNullOrWhiteSpace(details) ? null : new RecordedException(details));
    }
}
