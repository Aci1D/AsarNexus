using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Planning;
using AsarNexus.Converter.Storage;
using C = AsarNexus.Converter.Generation.Conversion;
using F = AsarNexus.Converter.Generation.Forge;
using G = AsarNexus.Converter.Generation;
using P = AsarNexus.Converter.Generation.Preparation;
using R = AsarNexus.Converter.Generation.Runtime;

namespace AsarNexus.Converter.Conversion;

public sealed class SourceCacheConverter
{
    public Task<SourceConversionResult> RunAsync(
        ConverterInput input,
        IForgePreparationGateway gateway,
        IShaderValidationHost? shaderValidator,
        string job,
        Action<ConversionProgress> report,
        CancellationToken ct,
        bool menuOnlyUpdate = false) => Task.Run(async () =>
    {
        try { return await GenerateAsync(input, gateway, shaderValidator, job, report, ct, menuOnlyUpdate).ConfigureAwait(false); }
        catch (G.CacheException e) { throw new CoreFailure(e.Code, e.Message, e); }
    }, ct);

    private static async Task<SourceConversionResult> GenerateAsync(
        ConverterInput input,
        IForgePreparationGateway gateway,
        IShaderValidationHost? shaderValidator,
        string job,
        Action<ConversionProgress> report,
        CancellationToken ct,
        bool menuOnlyUpdate)
    {
        if (input.Mode != "campaign" || input.Language != "English(US)")
            throw new CoreFailure("CONVERSION_MODE_UNSUPPORTED", "This converter supports only the full English(US) campaign.");
        input = input with { SourceRoot = SourceCatalog.ResolveSource(input.SourceRoot!, ct) };
        var root = Paths.Absolute(input.CacheRoot!);
        Paths.Separate(root, input.SourceRoot!);
        if (!string.IsNullOrWhiteSpace(input.ForgeRoot)) Paths.Separate(root, input.ForgeRoot!);
        SnapshotPublisher.Initialize(root);
        using var lease = new FileStream(Paths.Child(root, "preparation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        ct.ThrowIfCancellationRequested();
        if (!menuOnlyUpdate)
        {
            if (File.Exists(Paths.Child(root, "playable.json")) && !input.AllowReplace)
                throw new CoreFailure("CACHE_REPLACE_REQUIRED", $"Confirm replacement of the existing campaign cache: {root}.");
            if (CampaignCacheUsage.ActiveSnapshots(root).Count != 0)
                throw new CoreFailure("CACHE_IN_USE", $"Campaign resources are in use: {root}.");
        }
        Directory.CreateDirectory(Paths.Child(root, "archive/converter/generated"));

        var completedCache = menuOnlyUpdate ? CompletedCampaignCache.Find(input, ct) : null;
        if (menuOnlyUpdate && completedCache is null)
            throw new CoreFailure("CACHE_MENU_UPDATE_REQUIRES_CACHE", "A complete, verified campaign cache is required before updating menu assets.");

        var stages = new ConversionStageProgress(job, report, completedCache is not null);
        report = stages.Report;
        var progress = new GenerationProgress(p => report(new(job, p.Stage, p.Completed, p.Total, p.File, p.Reused, p.OverallCompleted, p.OverallTotal)));

        stages.Begin(ConversionStage.Source, "index");
        var index = new SourceCatalog().Build(input, report, job, ct);
        stages.Complete();
        if (completedCache is not null && completedCache.Manifest.SourceFingerprint != index.Fingerprint)
            throw new CoreFailure("CACHE_SOURCE_FINGERPRINT_CHANGED", "Source files changed; a full campaign conversion is required.");

        stages.Begin(ConversionStage.Dependencies, "dependencies", 2);
        var plan = PreparePlan(input, job, report, ct, () => stages.Step(1, "dependencies"), completedCache?.Proof.PlanId);
        stages.Complete();

        stages.Begin(ConversionStage.Forge, "native-capture", 4);
        var (resolvedInput, collected) = await CaptureForgeStageAsync(input, root, plan.PlanId, gateway, progress, stages, ct).ConfigureAwait(false);
        input = resolvedInput;
        var captured = ContentStore.WriteJson(root, "archive/converter/native-collections", collected, ConverterJsonContext.Default.ForgePreparationSnapshot);
        stages.Complete();

        var request = new P.InputRequest(input.SourceRoot!, root, input.ForgeRoot!, input.PackageFullName!, plan.PlanId, Rebuild: input.AllowReplace);
        if (completedCache is not null && completedCache.Matches(index.Fingerprint, collected))
            return await MenuCacheUpdate.RunAsync(input, request, completedCache, collected, job, report, progress, stages, ct).ConfigureAwait(false);
        if (menuOnlyUpdate)
            throw new CoreFailure("CACHE_FORGE_VERSION_CHANGED", "Installed Forge files changed; a full campaign conversion is required.");
        if (shaderValidator is null)
            throw new CoreFailure("CONVERSION_SHADER_HOST_REQUIRED", "A native shader validation host is required for full PC campaign conversion.");

        // Stages 4..10 execute 100% offline: Forge session has already been released!
        stages.UseFullConversion();
        stages.Begin(ConversionStage.Inputs, "Caching verified campaign tags", 2);
        var inputs = new P.InputCacheBuilder().Run(request, progress, ct);
        Require(inputs.State, "Cached", inputs.Code, inputs.Message, inputs.Details);
        stages.Step(1, "Reading source identities");
        var effective = P.EffectivePlanBuilder.Run(new(request, collected.NativeManifestId!, collected.SchemaId!), progress, ct);
        Require(effective.State, "Planned", effective.Code, effective.Message, effective.Details);
        stages.Complete();

        TryCleanup(root, ConversionArchiveCleanup.ReleaseSourcePacks, "Source data temporary cache cleaned", job, report);
        TryCleanup(root, ConversionArchiveCleanup.ReleaseConvertedPacks, "Old resource conversion temporary cache cleaned", job, report);

        var conversion = new C.ConversionAuditRequest(request, effective.ManifestId!);
        stages.Begin(ConversionStage.Assets, "Converting campaign assets");
        var assets = C.ConvertedAssets.Run(conversion, progress, ct, streamAssets: true);
        Require(assets.State, "Converted", assets.Code, assets.Message, assets.Details);
        stages.Complete();

        var shaderRequest = new C.ShaderPreparationRequest(conversion, assets.ManifestId!);
        stages.Begin(ConversionStage.Shaders, "Converting and checking shader programs");
        var shaders = C.ShaderPreparation.Run(shaderRequest, () => new NonOwningShaderValidator(shaderValidator), progress, ct);
        Require(shaders.State, "Prepared", shaders.Code, shaders.Message, shaders.Details);
        stages.Complete();

        stages.Begin(ConversionStage.Modules, "Writing verified campaign modules");
        var modules = C.ModuleAssembly.Run(new(shaderRequest, shaders.ManifestId!), progress, ct);
        Require(modules.State, "Assembled", modules.Code, modules.Message, modules.Details);
        stages.Complete();

        stages.Begin(ConversionStage.Audio, "Preparing campaign audio");
        var audio = C.AudioPreparation.Run(new(conversion, assets.ManifestId!), () => new CachedForgeAudioReader(root, collected.AudioDirectories!), progress, ct);
        Require(audio.State, "Prepared", audio.Code, audio.Message, audio.Details);
        stages.Complete();

        TryCleanup(root, ConversionArchiveCleanup.ReleaseConvertedPacks, "Resource conversion temporary cache cleaned", job, report);

        stages.Begin(ConversionStage.Runtime, "Reading native menu controls", 7);
        var sources = R.MenuSources.Run(new(request, effective.ManifestId!), progress, ct);
        Require(sources.State, "Prepared", sources.Code, sources.Message, sources.Details);
        stages.Step(1, "Converting campaign menu pictures");
        var artwork = R.MenuArtwork.Run(new(request, effective.ManifestId!), progress, ct, sources.ManifestId!);
        Require(artwork.State, "Prepared", artwork.Code, artwork.Message, artwork.Details);
        stages.Step(2, "Preparing campaign menu configuration");
        var menuRequest = new R.MenuConfigurationRequest(request, sources.ManifestId!, artwork.ManifestId!);
        var menu = R.MenuConfiguration.Run(menuRequest, ct);
        Require(menu.State, "Prepared", menu.Code, menu.Message, menu.Details);
        stages.Step(3, "Preparing pause and campaign menu retention");
        var ui = R.UiResidency.Run(new(menuRequest, modules.ManifestId!), progress, ct);
        Require(ui.State, "Prepared", ui.Code, ui.Message, ui.Details);
        stages.Step(4, "Reading metadata");
        var catalogue = R.CampaignMetadata.Run(new(request, modules.ManifestId!), () => new CapturedMaps(collected.Maps!), progress, ct);
        Require(catalogue.State, "Registered", catalogue.Code, catalogue.Message, catalogue.Details);
        stages.Step(5, "Preparing mission completion support");
        var completion = R.CompletionConfiguration.Prepare(new(request, sources.ManifestId!, catalogue.ManifestId!), progress, ct);
        Require(completion.State, "Prepared", completion.Code, completion.Message, completion.Details);
        stages.Step(6, "Preparing display settings");
        var display = R.DisplayConfiguration.Prepare(request, sources.ManifestId!, progress, ct);
        stages.Complete();

        stages.Begin(ConversionStage.Publication, "independent-output-validation", 3);
        var assembled = Read(root, "game-manifests", modules.ManifestId!, ConverterJsonContext.Default.AssembledCampaign);
        var preparedAudio = Read(root, "audio-manifests", audio.ManifestId!, ConverterJsonContext.Default.PreparedAudio);
        var pictures = Read(root, "menu-artwork-manifests", artwork.ManifestId!, ConverterJsonContext.Default.MenuArtworkManifest);
        var maps = Read(root, "catalogue-manifests", catalogue.ManifestId!, ConverterJsonContext.Default.CampaignCatalogue);
        var native = Read(root, "native-manifests", collected.NativeManifestId!, ConverterJsonContext.Default.NativeModuleManifest);
        var effectivePlan = Read(root, "effective-plans", effective.ManifestId!, ConverterJsonContext.Default.EffectivePlan);

        var materialClones = effectivePlan.SourceDependencies.Where(x => x.CloneIdentity is not null).Select(x => x.CloneIdentity!)
            .Select(x => new AssetIdentity(x.Group, uint.Parse(x.TagId, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ulong.Parse(x.AssetId, NumberStyles.HexNumber, CultureInfo.InvariantCulture))).ToHashSet();
        List<SnapshotFile> files = [];
        var checkedOutputs = 0;
        var outputCount = assembled.Modules.Length + CampaignMoviePlan.SourcePaths.Length + 2;
        foreach (var module in assembled.Modules)
        {
            ct.ThrowIfCancellationRequested();
            files.Add(new(module.OriginalPath, module.RelativePath, module.Verified.Bytes, module.Verified.Sha256, "Module", "campaign"));
            report(new(job, "independent-output-validation", ++checkedOutputs, outputCount, module.OriginalPath));
        }
        files.Add(new("sound/win/h5solo-campaign.pck", preparedAudio.RelativePath, preparedAudio.Bytes, preparedAudio.Sha256, "Audio", "campaign"));
        var dialogue = CampaignDialoguePlan.Write(preparedAudio.DialogueBanks ?? [], preparedAudio.Sha256);
        var dialoguePath = ContentStore.Write(root, "campaign/audio-dialogue", dialogue, ".bin");
        files.Add(new(CampaignDialoguePlan.OriginalPath, dialoguePath, dialogue.Length, ContentStore.Hash(dialogue), "AudioDependencies", "campaign"));
        files.Add(new(pictures.OriginalPath, pictures.RelativePath, pictures.Verified.Bytes, pictures.Verified.Sha256, "Module", "campaign"));
        files.AddRange(CampaignVariantPlan.Stage(input.SourceRoot!, root, index.Files, ct));
        report(new(job, "independent-output-validation", ++checkedOutputs, outputCount));
        foreach (var original in CampaignMoviePlan.SourcePaths)
        {
            ct.ThrowIfCancellationRequested(); var source = index.Files.Single(x => x.Path == original);
            var path = "campaign/movies/" + source.Sha256.ToLowerInvariant() + "/" + Path.GetFileName(original);
            var destination = Paths.Child(root, path); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CacheFileReuse.CopyVerified(Paths.Child(input.SourceRoot!, original), destination, source.Bytes, source.Sha256, ct);
            files.Add(new(original, path, source.Bytes, source.Sha256, "Movie", "campaign"));
            report(new(job, "independent-output-validation", ++checkedOutputs, outputCount, original));
        }
        var metadata = R.CampaignMetadata.Stage(input.SourceRoot!, root, ct);
        report(new(job, "independent-output-validation", ++checkedOutputs, outputCount));

        stages.Step(1, "Preparing snapshot manifest");
        foreach (var map in metadata) files.Add(new(map.SourcePath, map.CachePath, new FileInfo(Paths.Child(root, map.CachePath)).Length, map.Sha256, "Metadata", "campaign"));
        var routes = maps.Maps.Select(x => new SnapshotRoute(x.MapId, x.Scenario, x.Mission, x.Sublevel, x.NextMapId,
            metadata.Single(m => m.Sha256 == x.MetadataSha256).CachePath, x.MetadataSha256, x.ModulePaths, x.Available, x.SourceModules, x.TargetModules)).ToArray();
        List<InstalledModule> installed = [];
        foreach (var module in native.Modules)
        {
            using var stream = File.OpenRead(Paths.Child(root, module.RelativePath)); var table = ModuleFile.Read(stream);
            var path = ContentStore.Write(root, "base/native-tables", table.Tables, ".bin");
            installed.Add(new(module.Path, module.Length, module.TableDigest, path, ContentStore.Hash(table.Tables)));
        }
        var basis = new BaseSnapshot(1, input.PackageFullName!, "installed-forge", [], installed.ToArray());
        var baseOutput = ContentStore.WriteJson(root, "base/manifests", basis, ConverterJsonContext.Default.BaseSnapshot);
        SnapshotConfiguration Config(string kind, string folder, string id)
        {
            var bytes = ContentStore.Read(root, P.InputFiles.PathFor(folder, id, ".bin"), 16 * 1024 * 1024);
            var path = ContentStore.Write(root, "runtime/inputs/" + kind, bytes, ".bin");
            return new(kind, path, bytes.Length, ContentStore.Hash(bytes));
        }
        var resources = files.Select(x => new CacheResource(x.OriginalPath, x.CachePath, x.Bytes, x.Sha256)).ToArray();
        var configs = new[]
        {
            Config("menu", "menu-config", menu.ConfigId!),
            Config("ui", "ui-residency", ui.ConfigId!),
            BuildMovieConfiguration(root, input.PackageFullName!, resources),
            Config("completion", "completion-config", completion.ConfigId!),
            Config("display", "display-config", display)
        };
        var proof = new SourceGenerationProof(1, SourceGenerationProof.Version, input.PackageFullName!, index.Fingerprint,
            captured.Id, collected.ExecutableSha256, collected.NativeManifestId!, collected.SchemaId!, baseOutput.Id,
            plan.PlanId, effective.ManifestId!, assets.ManifestId!, shaders.ManifestId!, modules.ManifestId!, audio.ManifestId!,
            catalogue.ManifestId!, files.Count, routes.Length, 27, true, false)
        {
            MaterialShaderClones = materialClones.OrderBy(x => x.TagId).ToArray(),
            Compatibility = new(SourceCompatibilityProof.Version, P.EffectivePlanBuilder.Rules, C.ConvertedAssets.Rules, C.ModuleAssembly.Rules,
                C.AudioPreparation.Rules, C.AudioConverter.Rules, MeterParams.Rules, CinematicMix.Rules,
                effectivePlan.RootModules.Select(x => x.Replace("/x1/", "/pc/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray(),
                new(preparedAudio.Entries.Count(x => x.Kind == "Bank"), preparedAudio.Entries.Sum(x => x.MeterEffects), preparedAudio.Entries.Sum(x => x.CinematicMixers)))
            { Dialogue = new(preparedAudio.DialogueBanks ?? [], preparedAudio.DialogueEvents?.Length ?? 0, preparedAudio.SourceMissingDialogueEvents ?? []) }
        };
        var evidence = ContentStore.WriteJson(root, "runtime/inputs/conversion-proofs", proof, ConverterJsonContext.Default.SourceGenerationProof);
        var manifest = new SnapshotManifest(2, "campaign", "English(US)", index.Fingerprint, SnapshotRepository.Rules,
            input.PackageFullName!, evidence.Id, baseOutput.Id, files.ToArray(), routes, configs, true, new("source-generated", evidence.Path, evidence.Id));
        var scorch = EmbeddedScorchGradient.Prepare(root, manifest);
        manifest = ScorchGradientCache.Attach(manifest, scorch.File);
        proof = proof with { Resources = manifest.Files.Length, ScorchGradient = scorch.Proof };
        evidence = ContentStore.WriteJson(root, "runtime/inputs/conversion-proofs", proof, ConverterJsonContext.Default.SourceGenerationProof);
        manifest = manifest with { ForgeProfileId = evidence.Id, Import = new("source-generated", evidence.Path, evidence.Id) };

        stages.Step(2, "independent-output-validation");
        var published = new SnapshotPublisher().PublishSource(root, manifest, basis, input, ct,
            message => report(new(job, "independent-output-validation", 0, 0, message)));
        var result = new SourceConversionResult(root, published, SourceGenerationProof.Version, manifest.Files.Length, assembled.Modules.Length + 1,
            routes.Length, modules.Reused, files.Sum(x => x.Bytes), assets.Tags + assets.Resources + audio.Media + audio.Banks, false,
            input.PackageFullName!, MenuOnlyUpdate: false);

        try { CompletedCampaignCache.Mark(root, published); }
        catch (Exception error)
        { G.Storage.CacheLog.TryWrite(root, "UI plan archive skipped: " + error.Message); }

        if (!input.KeepRebuildData)
        {
            try
            {
                report(new(job, "Cleaning temporary files and unused old caches", 0, 0));
                var freed = ConversionArchiveCleanup.AfterPublication(root, published);
                report(new(job, "Conversion complete", 0, 0, freed > 0 ? "Freed " + BytesText(freed) + " of temporary files and old caches" : "Temporary files and unused old caches cleaned"));
            }
            catch (Exception error)
            {
                G.Storage.CacheLog.TryWrite(root, "Conversion archive cleanup skipped: " + error.Message);
                report(new(job, "Conversion complete; some temporary files or old caches remain", 0, 0, error.Message));
            }
        }
        stages.Complete();
        return result;
    }

    private static async Task<(ConverterInput Input, ForgePreparationSnapshot Snapshot)> CaptureForgeStageAsync(
        ConverterInput input, string root, string planId, IForgePreparationGateway gateway,
        IProgress<G.IndexProgress> progress, ConversionStageProgress stages, CancellationToken ct)
    {
        var stagedMaps = R.CampaignMetadata.Stage(input.SourceRoot!, root, ct);
        var captureRequest = new ForgeConversionCaptureRequest(
            CacheRoot: root,
            AudioPackagePaths: ["sound/win/SFX/soundbank.pck", "sound/win/SFX/soundstream.pck", $"sound/win/{input.Language}/soundvoice.pck"],
            CaptureNativeSchemas: true,
            CaptureSourceRegistry: true,
            CaptureExecutableSha256: true,
            StagedMaps: stagedMaps.Select(x => new ForgeStagedMapInfo(x.SourcePath, x.CachePath, x.Sha256)).ToArray(),
            ActivateIfNotRunning: true);

        var captureComplete = false;
        try
        {
            var capture = await gateway.CaptureInputsAsync(captureRequest, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(capture.PackageFullName) || string.IsNullOrWhiteSpace(capture.InstallDirectory))
                throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", "Forge capture did not return package identity or install directory.");
            F.ForgePaths.ValidatePackage(capture.PackageFullName);
            if (!string.IsNullOrWhiteSpace(input.PackageFullName) && input.PackageFullName != capture.PackageFullName)
                throw new CoreFailure("CONVERSION_FORGE_IDENTITY", $"Captured Forge package '{capture.PackageFullName}' does not match requested '{input.PackageFullName}'.");
            var forgeRoot = Paths.Absolute(capture.InstallDirectory);
            Paths.Separate(root, forgeRoot);
            var exeSha = ContentStore.Digest(capture.ExecutableSha256);

            if (string.IsNullOrWhiteSpace(capture.NativeSchemaSnapshotPath))
                throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", "Forge capture did not return native schema snapshot path.");
            var schemaFullPath = Path.IsPathRooted(capture.NativeSchemaSnapshotPath)
                ? Paths.Absolute(capture.NativeSchemaSnapshotPath)
                : Paths.Child(root, capture.NativeSchemaSnapshotPath);
            var schemaBytes = await File.ReadAllBytesAsync(schemaFullPath, ct).ConfigureAwait(false);
            var schemaId = ContentStore.Hash(schemaBytes);
            if (!string.IsNullOrWhiteSpace(capture.NativeSchemaSnapshotSha256) &&
                !string.Equals(ContentStore.Digest(capture.NativeSchemaSnapshotSha256), schemaId, StringComparison.OrdinalIgnoreCase))
                throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", "Captured native schema snapshot SHA-256 mismatch.");
            var schemas = JsonSerializer.Deserialize(schemaBytes, ConverterJsonContext.Default.NativeSchemaSnapshot)
                ?? throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", "Captured native schema snapshot could not be parsed.");
            P.InputFiles.Write(root, P.InputFiles.PathFor("native-schemas", schemaId), schemaBytes);

            if (capture.SourceRegistrySlots is not { Length: 19 })
                throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", $"Forge capture returned {capture.SourceRegistrySlots?.Length ?? 0} source registry slots; expected 19.");
            var maps = capture.SourceRegistrySlots.OrderBy(x => x.Index)
                .Select(x => new R.CampaignMapMetadata(x.MapId, x.Mission, x.Sublevel, x.Modules)).ToArray();

            if (capture.AudioHeaderSnapshots is not { Length: 3 })
                throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", $"Forge capture returned {capture.AudioHeaderSnapshots?.Length ?? 0} audio header snapshots; expected 3.");
            var audioDirs = new List<NativeAudioDirectory>(3);
            foreach (var audioSnap in capture.AudioHeaderSnapshots)
            {
                var tableFullPath = Path.IsPathRooted(audioSnap.TableRelativePath)
                    ? Paths.Absolute(audioSnap.TableRelativePath)
                    : Paths.Child(root, audioSnap.TableRelativePath);
                var tableBytes = await File.ReadAllBytesAsync(tableFullPath, ct).ConfigureAwait(false);
                var actualSha = ContentStore.Hash(tableBytes);
                var expectedSha = ContentStore.Digest(audioSnap.TableSha256);
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase) || tableBytes.Length != audioSnap.TableLength)
                    throw new CoreFailure("CONVERSION_NATIVE_COLLECTION_INCOMPLETE", $"Captured audio header verification failed for {audioSnap.RelativePath}.");
                _ = G.Content.FileMetadata.FromAudioTables(tableBytes, audioSnap.Length, audioSnap.LastWriteFileTime);
                var storedRel = P.InputFiles.PathFor("native-audio-tables", expectedSha, ".bin");
                P.InputFiles.Write(root, storedRel, tableBytes);
                audioDirs.Add(new(audioSnap.RelativePath.Replace('\\', '/'), audioSnap.Length, audioSnap.LastWriteFileTime, storedRel, expectedSha));
            }

            var resolved = input with { ForgeRoot = forgeRoot, PackageFullName = capture.PackageFullName };

            stages.Step(1, "Reading Forge global tables");
            var forgeResult = new F.ForgePreparation().Run(
                new(resolved.SourceRoot!, root, resolved.ForgeRoot!, resolved.PackageFullName!, planId),
                () => new GatewayForgeReader(gateway), progress, ct);
            Require(forgeResult.State, "Prepared", forgeResult.Code, forgeResult.Message, forgeResult.Details);

            stages.Step(2, "Collecting native game controls (MiB)");
            var nativeResult = F.NativeModuleCache.Run(
                new(resolved.SourceRoot!, root, resolved.ForgeRoot!, resolved.PackageFullName!, planId, Rebuild: input.AllowReplace),
                () => new GatewayForgeReader(gateway), progress, ct);
            Require(nativeResult.State, "Cached", nativeResult.Code, nativeResult.Message, nativeResult.Details);

            stages.Step(3, "Releasing Forge session");
            var snapshot = new ForgePreparationSnapshot(
                Format: 2,
                PackageFullName: resolved.PackageFullName!,
                ExecutableSha256: exeSha,
                Layouts: schemas.Structures.Select(x => new NativeLayout(x.Guid, Convert.ToUInt64(x.Schema, 16), checked((int)x.Size))).ToArray(),
                Capabilities: ["complete-native-modules", "native-structure-registry", "english-audio-directory", "native-map-registration", "shader-validation"],
                TableHashes: nativeResult.Modules!.Select(x => x.TableDigest).Concat(audioDirs.Select(x => x.TablesSha256)).ToArray(),
                NativeManifestId: nativeResult.ManifestId,
                SchemaId: schemaId,
                Maps: maps,
                Modules: nativeResult.Modules,
                AudioDirectories: audioDirs.ToArray());
            captureComplete = true;
            return (resolved, snapshot);
        }
        finally
        {
            try
            {
                await gateway.ReleaseForgeSessionAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (!captureComplete)
            {
                G.Storage.CacheLog.TryWrite(root, "Forge session cleanup also failed: " + ex.Message);
            }
        }
    }

    private static void TryCleanup(string root, Func<string, long> action, string label, string job, Action<ConversionProgress> report)
    {
        try
        {
            var freed = action(root);
            if (freed > 0) report(new(job, label, 0, 0, BytesText(freed)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CoreFailure)
        {
            G.Storage.CacheLog.TryWrite(root, label + " skipped: " + error.Message);
        }
    }

    private static string BytesText(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("N2", CultureInfo.InvariantCulture) + " GiB";

    private static T Read<T>(string root, string folder, string id, JsonTypeInfo<T> typeInfo) =>
        P.InputFiles.Read(root, P.InputFiles.PathFor(folder, id), 128L * 1024 * 1024, typeInfo, id);

    public static G.Planning.PlanSummary PreparePlan(ConverterInput input, string job, Action<ConversionProgress> report, CancellationToken ct, Action? indexedSource = null, string? reusablePlanId = null)
    {
        if (string.IsNullOrWhiteSpace(input.SourceRoot) || string.IsNullOrWhiteSpace(input.CacheRoot))
            throw new CoreFailure("CONVERSION_PATH_REQUIRED", "Source plan requires Guardians source files and a separate output directory.");
        var progress = new GenerationProgress(p => report(new(job, p.Stage, p.Completed, p.Total, p.File, p.Reused, p.OverallCompleted, p.OverallTotal)));
        try
        {
            var indexed = new G.Content.SourceIndexer().Run(new(input.SourceRoot, input.CacheRoot, input.ForgeRoot), progress, ct);
            Require(indexed.State, "Indexed", indexed.Code, indexed.Message, indexed.Details);
            indexedSource?.Invoke();
            if (reusablePlanId is not null && CompletedCampaignCache.RestorePlan(input, reusablePlanId, ct) is { } restored)
                return restored;
            var planned = new G.Planning.BuildPlanner().Run(new(input.SourceRoot, input.CacheRoot, input.ForgeRoot), progress, ct);
            Require(planned.State, "Planned", planned.Code, planned.Message, planned.Details);
            return planned.Summary!;
        }
        catch (G.CacheException e) { throw new CoreFailure(e.Code, e.Message, e); }
    }

    public static P.InputRequest CurrentInput(ConverterInput input)
    {
        var source = G.Content.SourceDiscovery.Describe(input.SourceRoot!);
        var cache = G.Storage.CacheFolders.Open(input.CacheRoot!, source.Root, input.ForgeRoot);
        using var catalog = new G.Planning.CatalogSnapshot(cache, source);
        var plan = G.Planning.BuildPlanStore.ReadSummary(cache, catalog.Fingerprint)
            ?? throw new CoreFailure("CONVERSION_PLAN_REQUIRED", "Source conversion plan is missing.");
        return new(source.Root, cache.Root, input.ForgeRoot!, input.PackageFullName!, plan.PlanId);
    }

    private static void Require(string state, string expected, string? code, string? message, string? details = null)
    {
        if (state == "Paused") throw new OperationCanceledException();
        if (state != expected) throw new CoreFailure(code ?? "SOURCE_GENERATION_FAILED",
            message ?? $"Generation step ended in state '{state}'; expected '{expected}'.",
            string.IsNullOrWhiteSpace(details) ? null : new RecordedException(details));
    }

    public static SnapshotConfiguration BuildMovieConfiguration(string root, string package, IEnumerable<CacheResource> resources)
    {
        var bytes = CampaignMoviePlan.Write(root, package, resources);
        var path = ContentStore.Write(root, "runtime/inputs/movie", bytes, ".bin");
        return new("movie", path, bytes.Length, ContentStore.Hash(bytes));
    }

    private sealed class GenerationProgress(Action<G.IndexProgress> callback) : IProgress<G.IndexProgress>
    {
        public void Report(G.IndexProgress value) => callback(value);
    }

    private sealed class NonOwningShaderValidator(IShaderValidationHost host) : C.IShaderValidator
    {
        public void VerifyHash(byte[] program) => host.VerifyHash(program);
        public byte[] FinalizeAndValidate(C.TranslatedShader program) => host.FinalizeAndValidate(program);
        public void Dispose() { }
    }

    private sealed class GatewayForgeReader(IForgePreparationGateway gateway) : F.IForgeBulkExportReader
    {
        public string Mode => gateway.ReaderMode;

        public F.ForgeRead Read(string relative, long offset, int count, CancellationToken cancellation)
        {
            var data = gateway.ReadForgeSliceAsync(relative, offset, count, cancellation).GetAwaiter().GetResult();
            return new(data.Bytes, data.FileLength, data.LastWriteFileTime);
        }

        public F.ForgeRead ReadPayload(string relative, long offset, int count, CancellationToken cancellation) =>
            Read(relative, offset, count, cancellation);

        public F.ForgeModuleExport ExportModule(string relative, string destinationPath, CancellationToken cancellation)
        {
            var exported = gateway.ExportForgeModuleAsync(relative, destinationPath, cancellation).GetAwaiter().GetResult();
            return new(exported.FileLength, exported.LastWriteFileTime, exported.Sha256);
        }

        public void Dispose() { }
    }

    private sealed class CapturedMaps(R.CampaignMapMetadata[] maps) : R.ICampaignRegistry
    {
        public R.CampaignMapMetadata[] Read(R.CampaignMapInput[] inputs, IProgress<G.IndexProgress> progress, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return maps;
        }

        public void Dispose() { }
    }
}
