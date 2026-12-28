using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.DsCache.Formats;

namespace AsarNexus.DsCache;

/// <summary>
/// Single finite transactional builder for both LocalDS runtime modes:
/// Overlay (<c>asarnexus-ds-overlay/2</c>) and pure Full-Copy Standalone (<c>asarnexus-ds-runtime/2</c>).
/// Acquires the stable root <c>runtime.lock</c>, pins read-only source leases, checks incremental free space,
/// materializes and verifies a staged payload and receipts, then publishes them under the lock.
/// </summary>
public static class DsRuntimeBuilder
{
    internal sealed record BuildHooks(
        Func<string, (bool Ok, long AvailableBytes)>? QueryAvailableFreeBytes = null,
        Action<DsOverlayManifestDto>? ValidateOverlayManifest = null,
        Action<DsStandaloneManifestDto>? ValidateStandaloneManifest = null,
        Func<string, CancellationToken, Task>? OnItemExecutedAsync = null,
        Func<CancellationToken, Task>? BeforePreCommitVerifyAsync = null,
        Func<CancellationToken, Task>? BeforeCommitAsync = null,
        Func<Task>? AfterCommitBeforeCleanupAsync = null);

    private readonly record struct ItemExecutionResult(string Sha256, long Bytes, int Tags);

    public static Task<DsBuildOutput> BuildOverlayAsync(
        string x1Root,
        string output,
        bool allowReplaceExisting = false,
        IProgress<DsBuildProgress>? progress = null,
        CancellationToken ct = default) =>
        BuildCoreAsync(
            DsRuntimeKind.Overlay,
            x1Root,
            dsRoot: null,
            output,
            allowReplaceExisting,
            DsCampaignCatalog.EmbeddedCatalog,
            baseCatalog: null,
            progress,
            ct,
            hooks: null);

    public static Task<DsBuildOutput> BuildStandaloneAsync(
        string x1Root,
        string? dsRoot,
        string output,
        bool allowReplaceExisting = false,
        IProgress<DsBuildProgress>? progress = null,
        CancellationToken ct = default) =>
        BuildCoreAsync(
            DsRuntimeKind.Standalone,
            x1Root,
            dsRoot,
            output,
            allowReplaceExisting,
            DsCampaignCatalog.EmbeddedCatalog,
            baseCatalog: null,
            progress,
            ct,
            hooks: null);

    internal static async Task<DsBuildOutput> BuildCoreAsync(
        DsRuntimeKind kind,
        string x1Root,
        string? dsRoot,
        string output,
        bool allowReplaceExisting,
        DsCampaignCatalog.Profile catalog,
        OfficialDsBaseCatalog? baseCatalog,
        IProgress<DsBuildProgress>? progress,
        CancellationToken ct,
        BuildHooks? hooks)
    {
        var isStandalone = kind == DsRuntimeKind.Standalone;
        var copyServer = isStandalone && dsRoot is not null;
        if (copyServer && string.IsNullOrWhiteSpace(dsRoot))
            throw new DsCacheException(DsCacheErrorCodes.ProgramSourceMissing,
                "Select a readable unpacked LocalDS directory containing halo5server.exe.");
        var rawX1Root = PortableManifestPaths.ResolveCliPath(x1Root);
        var rawDsRoot = copyServer ? PortableManifestPaths.ResolveCliPath(dsRoot!) : null;
        output = PortableManifestPaths.ResolveCliPath(output);

        var resolvedX1Root = StreamingBuildHelpers.ValidateInputRoot(rawX1Root, "x1Root", expectVersionFile: true);
        string? resolvedDsRoot = null;
        if (copyServer)
        {
            resolvedDsRoot = StreamingBuildHelpers.ValidateInputRoot(rawDsRoot!, "dsRoot", expectVersionFile: false);
            ValidateReadableDsBinary(resolvedDsRoot);
        }

        var stopwatch = Stopwatch.StartNew();
        var effectiveBase = copyServer ? (baseCatalog ?? StreamingBuildHelpers.BaseCatalog) : null;
        var plan = isStandalone
            ? DsMaterializationPlan.BuildStandalonePlan(catalog, effectiveBase)
            : DsMaterializationPlan.BuildOverlayPlan(catalog);

        var inputRoots = copyServer
            ? new[] { rawX1Root, resolvedX1Root, rawDsRoot!, resolvedDsRoot! }
            : [rawX1Root, resolvedX1Root];

        using var buildDirectory = RuntimeBuildDirectory.Open(output, inputRoots);
        var manifestPath = buildDirectory.CheckTarget(kind, allowReplaceExisting);

        using var leases = new StreamingVolumeAndLeaseHelpers.DsInputLeasePool();
        DsMaterializationPlan.AcquireAllInputLeases(plan, leases, resolvedX1Root, resolvedDsRoot);
        ct.ThrowIfCancellationRequested();

        var maxScnrConcurrency = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var maxCopyConcurrency = Math.Clamp(Environment.ProcessorCount, 1, 4);
        var budget = plan.EstimateDiskBudget(maxScnrConcurrency);
        StreamingVolumeAndLeaseHelpers.EnsureAvailableDiskSpace(
            output, budget.RequiredAdditionalFreeBytes, hooks?.QueryAvailableFreeBytes);

        var prepared = buildDirectory.Stage(manifestPath);
        var committed = false;

        try
        {
            long physicalWrittenBytes = 0;
            StreamingBuildHelpers.Report(progress, "preflight", 1, 4, 1, 1, "Preflight validated");

            var itemResults = new ItemExecutionResult[plan.Items.Length];
            var scnrIndices = new List<int>();
            var emptyIndices = new List<int>();
            var stage3Indices = new List<int>();

            for (var i = 0; i < plan.Items.Length; i++)
            {
                switch (plan.Items[i].Action)
                {
                    case MaterializationAction.ConvertScnr:
                        scnrIndices.Add(i);
                        break;
                    case MaterializationAction.EmptySlot:
                        emptyIndices.Add(i);
                        break;
                    case MaterializationAction.EmbeddedSmallAsset:
                    case MaterializationAction.PhysicalCopy:
                    case MaterializationAction.OverlayExternalReference:
                        stage3Indices.Add(i);
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported materialization action: {plan.Items[i].Action}");
                }
            }

            // Stage 2: Convert SCNR modules + synthesize empty DS slots.
            var stage2Total = scnrIndices.Count + emptyIndices.Count;
            var stage2Done = 0;

            await Parallel.ForEachAsync(
                scnrIndices,
                new ParallelOptions { MaxDegreeOfParallelism = maxScnrConcurrency, CancellationToken = ct },
                async (index, token) =>
                {
                    var item = plan.Items[index];
                    itemResults[index] = await ExecuteItemAsync(
                        item, isStandalone, resolvedX1Root, leases, prepared,
                        written => Interlocked.Add(ref physicalWrittenBytes, written), token)
                        .ConfigureAwait(false);
                    if (hooks?.OnItemExecutedAsync is not null)
                        await hooks.OnItemExecutedAsync(item.Route, token).ConfigureAwait(false);
                    var done = Interlocked.Increment(ref stage2Done);
                    StreamingBuildHelpers.Report(progress, "convert-scnr", 2, 4, done, stage2Total, item.Route);
                }).ConfigureAwait(false);

            foreach (var index in emptyIndices)
            {
                var item = plan.Items[index];
                itemResults[index] = await ExecuteItemAsync(
                    item, isStandalone, resolvedX1Root, leases, prepared,
                    written => Interlocked.Add(ref physicalWrittenBytes, written), ct)
                    .ConfigureAwait(false);
                if (hooks?.OnItemExecutedAsync is not null)
                    await hooks.OnItemExecutedAsync(item.Route, ct).ConfigureAwait(false);
                var done = Interlocked.Increment(ref stage2Done);
                StreamingBuildHelpers.Report(progress, "convert-scnr", 2, 4, done, stage2Total, item.Route);
            }

            // Stage 3: Materialize embedded small assets + verify/copy external assets.
            var stage3Name = isStandalone ? "materialize-files" : "materialize-metadata";
            var stage3Total = stage3Indices.Count;
            var stage3Done = 0;

            await Parallel.ForEachAsync(
                stage3Indices,
                new ParallelOptions { MaxDegreeOfParallelism = maxCopyConcurrency, CancellationToken = ct },
                async (index, token) =>
                {
                    var item = plan.Items[index];
                    itemResults[index] = await ExecuteItemAsync(
                        item, isStandalone, resolvedX1Root, leases, prepared,
                        written => Interlocked.Add(ref physicalWrittenBytes, written), token)
                        .ConfigureAwait(false);
                    if (hooks?.OnItemExecutedAsync is not null)
                        await hooks.OnItemExecutedAsync(item.Route, token).ConfigureAwait(false);
                    var done = Interlocked.Increment(ref stage3Done);
                    StreamingBuildHelpers.Report(progress, stage3Name, 3, 4, done, stage3Total, item.Route);
                }).ConfigureAwait(false);

            // Stage 4: Derive receipts and manifest from single itemResults[], pre-commit verify, single atomic commit.
            StreamingBuildHelpers.Report(progress, "seal-manifest", 4, 4, 0, 1,
                isStandalone ? "Sealing runtime manifest" : "Sealing overlay manifest");

            var records = new List<DsManifestRecordDto>(plan.Items.Length);
            var x1AnyRecords = isStandalone ? null : new List<DsOverlayX1AnyRecordDto>(285);
            var sceneReceiptFiles = new Dictionary<string, List<DsSceneFileReceipt>>(catalog.Scenes.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var scene in catalog.Scenes)
                sceneReceiptFiles[scene.Name] = [];

            for (var i = 0; i < plan.Items.Length; i++)
            {
                var item = plan.Items[i];
                var res = itemResults[i];
                if (item.Action == MaterializationAction.OverlayExternalReference)
                {
                    x1AnyRecords!.Add(new DsOverlayX1AnyRecordDto(item.Route, res.Sha256, res.Bytes));
                }
                else
                {
                    var recordProfile = item.Action == MaterializationAction.ConvertScnr
                        ? DsProfileDigests.ApprovedAlgorithmProfile
                        : null;
                    records.Add(new DsManifestRecordDto(item.Route, res.Sha256, res.Bytes, item.Origin, recordProfile));
                }

                if (item.SceneNames.Count > 0)
                {
                    var receiptAction = ResolveReceiptAction(item);
                    var receiptEntry = new DsSceneFileReceipt(
                        item.Route, receiptAction, item.LogicalSource!, item.ExpectedSourceSha256,
                        res.Sha256, res.Bytes, res.Tags);
                    foreach (var sceneName in item.SceneNames)
                        sceneReceiptFiles[sceneName].Add(receiptEntry);
                }
            }

            var externalGlobals = catalog.OfficialGlobals
                .Select(static g => new DsSceneExternalRecord(g.Path, "ds:" + g.Path, g.Sha256, g.Bytes))
                .ToArray();

            var orderedRecords = records.OrderBy(static r => r.Path, StringComparer.Ordinal).ToArray();
            var toolSha256 = ToolBinaryIdentity.CurrentSha256();
            var sceneReceiptPaths = new List<(string Relative, string ExpectedSha256)>(catalog.Scenes.Length);

            byte[] manifestBytes;
            int sceneCount = catalog.Scenes.Length;
            long totalPayloadBytes = orderedRecords.Sum(static r => r.Bytes);

            if (!isStandalone)
            {
                var overlayScenes = new List<DsOverlaySceneDto>(catalog.Scenes.Length);
                foreach (var scene in catalog.Scenes)
                {
                    ct.ThrowIfCancellationRequested();
                    var (receiptRelative, receiptHash) = await WriteSceneReceiptAsync(
                        prepared.WorkRoot, scene, sceneReceiptFiles[scene.Name], externalGlobals, ct)
                        .ConfigureAwait(false);
                    sceneReceiptPaths.Add((receiptRelative, receiptHash));
                    overlayScenes.Add(new DsOverlaySceneDto(
                        scene.Name,
                        scene.Scenario,
                        DsCampaignCatalog.ResolveMapId(scene.Name),
                        DsProfileDigests.ApprovedAlgorithmProfile,
                        "deploy/ds/" + scene.Scenario + "-rtx-1.module",
                        "__cms__/rtx/" + scene.Scenario + ".mapinfo",
                        DsCampaignCatalog.MapVariantPath(scene.Scenario),
                        receiptRelative,
                        receiptHash));
                }

                var orderedX1Any = x1AnyRecords!.OrderBy(static r => r.Path, StringComparer.Ordinal).ToArray();
                var orderedScenes = overlayScenes.OrderBy(static s => s.Name, StringComparer.Ordinal).ToArray();
                var closureDigest = DsManifestValidator.ComputeOverlayClosureDigest(orderedRecords, orderedX1Any, orderedScenes);

                var overlayManifest = new DsOverlayManifestDto(
                    Schema: DsOverlayManifestDto.ExpectedSchema,
                    CreatedAt: DateTimeOffset.UtcNow,
                    ProfileId: DsProfileDigests.ApprovedProfileId,
                    AlgorithmProfile: DsProfileDigests.ApprovedAlgorithmProfile,
                    ToolSha256: toolSha256,
                    PayloadRoot: RuntimeBuildDirectory.PayloadRoute,
                    ReceiptsRoot: RuntimeBuildDirectory.ReceiptsRoute,
                    ContentClosureDigest: closureDigest,
                    Records: orderedRecords,
                    X1AnyRecords: orderedX1Any,
                    Scenes: orderedScenes,
                    MutableFiles: DsManifestStore.DefaultMutableFiles,
                    SuggestedX1Root: PortableManifestPaths.ToManifestRelative(resolvedX1Root, output));

                if (hooks?.BeforePreCommitVerifyAsync is not null)
                    await hooks.BeforePreCommitVerifyAsync(ct).ConfigureAwait(false);

                (hooks?.ValidateOverlayManifest ?? DsManifestValidator.ValidateOverlay)(overlayManifest);
                await VerifyCandidateBeforeCommitAsync(
                    prepared, orderedRecords, orderedX1Any, sceneReceiptPaths, leases, verifyDsExe: false, ct)
                    .ConfigureAwait(false);

                manifestBytes = JsonSerializer.SerializeToUtf8Bytes(overlayManifest, DsCacheJsonContext.Default.DsOverlayManifestDto);
            }
            else
            {
                var runtimeScenes = new List<DsStandaloneSceneDto>(catalog.Scenes.Length);
                foreach (var scene in catalog.Scenes)
                {
                    ct.ThrowIfCancellationRequested();
                    var (receiptRelative, receiptHash) = await WriteSceneReceiptAsync(
                        prepared.WorkRoot, scene, sceneReceiptFiles[scene.Name], externalGlobals, ct)
                        .ConfigureAwait(false);
                    sceneReceiptPaths.Add((receiptRelative, receiptHash));

                    var dsModules = scene.DsSlots.Select(static s => s.Path);
                    var anyModules = scene.Files
                        .Where(static f => f.Path.StartsWith("deploy/any/", StringComparison.Ordinal))
                        .Select(static f => f.Path);
                    var modulePaths = dsModules.Concat(anyModules).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

                    runtimeScenes.Add(new DsStandaloneSceneDto(
                        scene.Name,
                        scene.Scenario,
                        DsCampaignCatalog.ResolveMapId(scene.Name),
                        DsProfileDigests.ApprovedAlgorithmProfile,
                        modulePaths,
                        "__cms__/rtx/" + scene.Scenario + ".mapinfo",
                        DsCampaignCatalog.MapVariantPath(scene.Scenario),
                        receiptRelative,
                        receiptHash));
                }

                var orderedScenes = runtimeScenes.OrderBy(static s => s.Name, StringComparer.Ordinal).ToArray();
                var closureDigest = DsManifestValidator.ComputeStandaloneClosureDigest(orderedRecords, orderedScenes);

                var runtimeManifest = new DsStandaloneManifestDto(
                    Schema: DsStandaloneManifestDto.ExpectedSchema,
                    CreatedAt: DateTimeOffset.UtcNow,
                    ProfileId: DsProfileDigests.ApprovedProfileId,
                    AlgorithmProfile: DsProfileDigests.ApprovedAlgorithmProfile,
                    DsExeSha256: effectiveBase?.DsExeSha256,
                    ToolSha256: toolSha256,
                    PayloadRoot: RuntimeBuildDirectory.PayloadRoute,
                    ReceiptsRoot: RuntimeBuildDirectory.ReceiptsRoute,
                    ContentClosureDigest: closureDigest,
                    Records: orderedRecords,
                    Scenes: orderedScenes,
                    MutableFiles: DsManifestStore.DefaultMutableFiles);

                if (hooks?.BeforePreCommitVerifyAsync is not null)
                    await hooks.BeforePreCommitVerifyAsync(ct).ConfigureAwait(false);

                (hooks?.ValidateStandaloneManifest ?? DsManifestValidator.ValidateStandalone)(runtimeManifest);
                await VerifyCandidateBeforeCommitAsync(
                    prepared, orderedRecords, x1AnyRecords: null, sceneReceiptPaths, leases, verifyDsExe: copyServer, ct)
                    .ConfigureAwait(false);

                manifestBytes = JsonSerializer.SerializeToUtf8Bytes(runtimeManifest, DsCacheJsonContext.Default.DsStandaloneManifestDto);
            }

            if (hooks?.BeforeCommitAsync is not null)
                await hooks.BeforeCommitAsync(ct).ConfigureAwait(false);

            // Final cancellation check immediately before the single atomic commit point.
            ct.ThrowIfCancellationRequested();

            var manifestHash = Convert.ToHexString(SHA256.HashData(manifestBytes));
            buildDirectory.Publish(prepared, kind, allowReplaceExisting,
                orderedRecords.Select(static r => RuntimeBuildDirectory.PayloadRoute + "/" + r.Path)
                    .Concat(sceneReceiptPaths.Select(static r => r.Relative)), manifestBytes);
            committed = true;

            // Post-commit: late cancellation and cleanup issues are reported as warnings and NEVER fail a committed build.
            var warnings = new List<string>();
            if (hooks?.AfterCommitBeforeCleanupAsync is not null)
            {
                try
                {
                    await hooks.AfterCommitBeforeCleanupAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Post-commit hook reported warning: {ex.Message}");
                }
            }

            if (ct.IsCancellationRequested)
                warnings.Add("Cancellation was requested after root manifest commit; the new runtime remains active.");

            try
            {
                RuntimeBuildDirectory.Cleanup(prepared);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Post-commit cleanup reported warning: {ex.Message}");
            }

            try
            {
                StreamingBuildHelpers.Report(progress, "seal-manifest", 4, 4, 1, 1,
                    isStandalone ? DsManifestStore.StandaloneManifestFileName : DsManifestStore.OverlayManifestFileName);
            }
            catch (Exception ex)
            {
                warnings.Add($"Post-commit progress callback reported warning: {ex.Message}");
            }

            return new DsBuildOutput(
                Kind: isStandalone ? "standalone" : "overlay",
                ArtifactRoot: output,
                ManifestPath: prepared.TargetManifestPath,
                PayloadRoot: Path.Combine(output, RuntimeBuildDirectory.PayloadRoute),
                ManifestSha256: manifestHash,
                Scenes: sceneCount,
                Files: orderedRecords.Length,
                TotalBytes: totalPayloadBytes,
                PhysicalWrittenBytes: physicalWrittenBytes,
                ElapsedSeconds: Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                Warnings: warnings.Count > 0 ? warnings.ToArray() : null,
                X1Root: isStandalone ? null : resolvedX1Root);
        }
        catch (Exception error) when (!committed && error is not AggregateException)
        {
            try
            {
                RuntimeBuildDirectory.Cleanup(prepared);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                throw new AggregateException("DS build and staging cleanup failed.", error, cleanupError);
            }
            throw;
        }
    }

    private static async Task<ItemExecutionResult> ExecuteItemAsync(
        MaterializationItem item,
        bool isStandalone,
        string resolvedX1Root,
        StreamingVolumeAndLeaseHelpers.DsInputLeasePool leases,
        RuntimeBuildDirectory.PreparedBuild prepared,
        Action<long> addWrittenBytes,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        switch (item.Action)
        {
            case MaterializationAction.ConvertScnr:
            {
                var target = DsManifestStore.Child(prepared.PayloadRoot, item.Route);
                var relative = item.Route["deploy/ds/".Length..];
                var part = StreamingBuildHelpers.CreatePartPath(prepared.PartsRoot, item.Route);

                CacheBuild.ConvertedModuleResult converted;
                using (var _ = leases.OpenVerifiedReadView(DsMaterializationPlan.X1LeaseRootKey, item.SourceRelativePath!))
                {
                    converted = CacheBuild.ConvertModuleToFile(
                        resolvedX1Root, relative, item.ExpectedSourceSha256, part, createOutputDirectory: false);
                }

                ct.ThrowIfCancellationRequested();
                StreamingBuildHelpers.MoveAtomic(part, target);
                if (isStandalone)
                    StreamingBuildHelpers.ApplyReadOnlyIfIsolated(target, prepared.PayloadRoot);

                var targetId = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                    target, prepared.PayloadRoot, requireSingleLink: true);
                if (leases.ContainsPhysicalIdentity(targetId))
                    throw new DsCacheException(DsCacheErrorCodes.PhysicalIndependenceFailed, $"Converted output aliases source identity: {item.Route}");

                addWrittenBytes(converted.Bytes);
                return new ItemExecutionResult(converted.Sha256, converted.Bytes, converted.Tags);
            }

            case MaterializationAction.EmptySlot:
            {
                var target = DsManifestStore.Child(prepared.PayloadRoot, item.Route);
                var part = StreamingBuildHelpers.CreatePartPath(prepared.PartsRoot, item.Route);

                var bytes = EmbeddedDsAssets.SynthesizeEmptyDsModule(item.Route);
                await File.WriteAllBytesAsync(part, bytes, ct).ConfigureAwait(false);
                if (ModuleConverter.ReadHeader(part) is not { Version: 23, CountTags: 0, CountResources: 0, CountBlocks: 0 })
                    throw new InvalidDataException("Synthesized empty DS module failed header validation: " + item.Route);

                var sha = Convert.ToHexString(SHA256.HashData(bytes));
                StreamingBuildHelpers.MoveAtomic(part, target);
                if (isStandalone)
                    StreamingBuildHelpers.ApplyReadOnlyIfIsolated(target, prepared.PayloadRoot);

                var targetId = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                    target, prepared.PayloadRoot, requireSingleLink: true);
                if (leases.ContainsPhysicalIdentity(targetId))
                    throw new DsCacheException(DsCacheErrorCodes.PhysicalIndependenceFailed, $"Synthesized output aliases source identity: {item.Route}");

                addWrittenBytes(48);
                return new ItemExecutionResult(sha, 48, 0);
            }

            case MaterializationAction.EmbeddedSmallAsset:
            {
                var target = DsManifestStore.Child(prepared.PayloadRoot, item.Route);
                var part = StreamingBuildHelpers.CreatePartPath(prepared.PartsRoot, item.Route);

                var (actualHash, actualBytes) = await EmbeddedDsAssets.WriteSmallAssetToPartAsync(
                    item.Route, item.ExpectedSourceSha256, item.ExpectedSourceBytes, part, ct).ConfigureAwait(false);
                StreamingBuildHelpers.MoveAtomic(part, target);
                if (isStandalone)
                    StreamingBuildHelpers.ApplyReadOnlyIfIsolated(target, prepared.PayloadRoot);

                var targetId = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                    target, prepared.PayloadRoot, requireSingleLink: true);
                if (leases.ContainsPhysicalIdentity(targetId))
                    throw new DsCacheException(DsCacheErrorCodes.PhysicalIndependenceFailed, $"Embedded asset output aliases source identity: {item.Route}");

                addWrittenBytes(actualBytes);
                return new ItemExecutionResult(actualHash, actualBytes, 0);
            }

            case MaterializationAction.PhysicalCopy:
            {
                var target = DsManifestStore.Child(prepared.PayloadRoot, item.Route);
                var part = StreamingBuildHelpers.CreatePartPath(prepared.PartsRoot, item.Route);

                int tags = 0;
                string actualHash;
                long actualBytes;
                try
                {
                    await using var src = leases.OpenVerifiedReadView(item.SourceLeaseKey!, item.SourceRelativePath!);
                    if (src.Length != item.ExpectedSourceBytes)
                        throw new InvalidDataException($"Source file length differs for {item.Route}: expected {item.ExpectedSourceBytes}, got {src.Length}.");

                    if (item.Origin == "x1-any")
                    {
                        var header = ModuleConverter.ReadHeader(src);
                        if (header.Version != 23)
                            throw new InvalidDataException("Original any module is not v23: " + item.Route);
                        tags = header.CountTags;
                        src.Position = 0;
                    }

                    (actualHash, actualBytes) = await StreamingBuildHelpers.StreamCopyAndHashFromStreamAsync(src, part, ct)
                        .ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex) when (item.Origin is "official-base" or "official-globals")
                {
                    throw new DsCacheException(
                        DsCacheErrorCodes.DsSourceEncrypted,
                        $"Cannot read official LocalDS source file '{item.Route}'. Supply a readable unpacked LocalDS directory.",
                        ex);
                }

                if (actualBytes != item.ExpectedSourceBytes || actualHash != item.ExpectedSourceSha256)
                    throw new InvalidDataException($"Materialized hash/size mismatch for {item.Route}: expected {item.ExpectedSourceSha256}, got {actualHash}.");

                StreamingBuildHelpers.MoveAtomic(part, target);
                StreamingBuildHelpers.ApplyReadOnlyIfIsolated(target, prepared.PayloadRoot);

                var targetId = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                    target, prepared.PayloadRoot, requireSingleLink: true);
                if (leases.ContainsPhysicalIdentity(targetId))
                    throw new DsCacheException(DsCacheErrorCodes.PhysicalIndependenceFailed, $"Copied output aliases source identity: {item.Route}");

                addWrittenBytes(actualBytes);
                return new ItemExecutionResult(actualHash, actualBytes, tags);
            }

            case MaterializationAction.OverlayExternalReference:
            {
                await using var srcView = leases.OpenVerifiedReadView(DsMaterializationPlan.X1LeaseRootKey, item.Route);
                if (srcView.Length != item.ExpectedSourceBytes)
                    throw new InvalidDataException("X1 shared module length differs: " + item.Route);

                var header = ModuleConverter.ReadHeader(srcView);
                if (header.Version != 23)
                    throw new InvalidDataException("Original any module is not v23: " + item.Route);
                srcView.Position = 0;

                var actualHash = await StreamingBuildHelpers.StreamHashStreamAsync(srcView, ct).ConfigureAwait(false);
                if (actualHash != item.ExpectedSourceSha256)
                    throw new InvalidDataException("X1 shared module hash differs: " + item.Route);

                return new ItemExecutionResult(actualHash, item.ExpectedSourceBytes, header.CountTags);
            }

            default:
                throw new InvalidDataException($"Unsupported materialization action: {item.Action}");
        }
    }

    private static string ResolveReceiptAction(MaterializationItem item) => item.Action switch
    {
        MaterializationAction.ConvertScnr => item.Route.EndsWith("-rtx-1.module", StringComparison.Ordinal)
            ? "SOURCE_ONLY_SCNR_BUILD"
            : "SOURCE_ONLY_SCNR_REVISION_BUILD",
        MaterializationAction.EmptySlot => "EXPLICIT_SCNR_ONLY_DS_HALF_EMPTY_REVISION",
        MaterializationAction.EmbeddedSmallAsset => "ORIGINAL_METADATA_PRESERVE",
        MaterializationAction.OverlayExternalReference => "ORIGINAL_ANY_FULL_MODULE_PRESERVE",
        MaterializationAction.PhysicalCopy when item.Origin == "x1-any" => "ORIGINAL_ANY_FULL_MODULE_PRESERVE",
        _ => "ORIGINAL_METADATA_PRESERVE",
    };

    private static async Task<(string ReceiptRelative, string ReceiptHash)> WriteSceneReceiptAsync(
        string workRoot,
        DsCampaignCatalog.Scene scene,
        List<DsSceneFileReceipt> files,
        DsSceneExternalRecord[] externalGlobals,
        CancellationToken ct)
    {
        var receiptRelative = $"{RuntimeBuildDirectory.ReceiptsRoute}/scenes/{scene.Name}/scene.json";
        var receiptPath = DsManifestStore.Child(workRoot, receiptRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);

        var sceneReceipt = new DsSceneReceipt(
            Schema: "source-only-ds-scene/2",
            Result: "SCENE_MODULE_SET_WRITTEN",
            Scenario: scene.Scenario,
            Policy: "ORIGINAL_ANY_FULL_PRESERVE_PLUS_SINGLETON_SCNR_DS_HALF_V2",
            Files: files.OrderBy(static f => f.Path, StringComparer.Ordinal).ToArray(),
            ExternalBase: externalGlobals);

        var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(sceneReceipt, DsCacheJsonContext.Default.DsSceneReceipt);
        await File.WriteAllBytesAsync(receiptPath, receiptBytes, ct).ConfigureAwait(false);
        return (receiptRelative, Convert.ToHexString(SHA256.HashData(receiptBytes)));
    }

    private static async Task VerifyCandidateBeforeCommitAsync(
        RuntimeBuildDirectory.PreparedBuild prepared,
        DsManifestRecordDto[] records,
        DsOverlayX1AnyRecordDto[]? x1AnyRecords,
        List<(string Relative, string ExpectedSha256)> sceneReceipts,
        StreamingVolumeAndLeaseHelpers.DsInputLeasePool leases,
        bool verifyDsExe,
        CancellationToken ct)
    {
        var payloadPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(prepared.PayloadRoot);
        var workPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(prepared.WorkRoot);
        var payloadDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var workDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in records)
        {
            ct.ThrowIfCancellationRequested();
            var path = DsManifestStore.Child(prepared.PayloadRoot, r.Path);
            var id = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                path, prepared.PayloadRoot, requireSingleLink: true, payloadPrefix, payloadDirs);
            if (id.Length != r.Bytes)
                throw new InvalidDataException($"Candidate payload size mismatch before commit: {r.Path}");
            if (leases.ContainsPhysicalIdentity(id))
                throw new DsCacheException(DsCacheErrorCodes.PhysicalIndependenceFailed, $"Candidate payload aliases source identity: {r.Path}");
        }

        if (verifyDsExe)
        {
            ct.ThrowIfCancellationRequested();
            DsManifestStore.ValidateDsPe(DsManifestStore.Child(prepared.PayloadRoot, "halo5server.exe"));
        }

        if (x1AnyRecords is not null)
        {
            foreach (var x in x1AnyRecords)
            {
                ct.ThrowIfCancellationRequested();
                if (!leases.HasPinnedLength(DsMaterializationPlan.X1LeaseRootKey, x.Path, x.Bytes))
                    throw new InvalidDataException($"Overlay X1 external dependency is no longer pinned with expected length: {x.Path}");
            }
        }

        foreach (var (relative, expectedSha) in sceneReceipts)
        {
            ct.ThrowIfCancellationRequested();
            var receiptPath = DsManifestStore.Child(prepared.WorkRoot, relative);
            _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(
                receiptPath, prepared.WorkRoot, requireSingleLink: true, workPrefix, workDirs);
            var actualSha = await DsManifestStore.ComputeFileSha256Async(receiptPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                throw new InvalidDataException($"Candidate scene receipt hash mismatch before commit: {relative}");
        }
    }

    private static void ValidateReadableDsBinary(string dsRoot)
    {
        var exePath = Path.Combine(dsRoot, "halo5server.exe");
        if (!File.Exists(exePath))
        {
            throw new DsCacheException(
                DsCacheErrorCodes.ProgramSourceMissing,
                $"LocalDS source directory '{dsRoot}' does not contain halo5server.exe.");
        }

        try
        {
            _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(exePath, dsRoot, requireSingleLink: false);
            DsManifestStore.ValidateDsPe(exePath);
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> probe = stackalloc byte[64];
            stream.ReadExactly(probe);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DsCacheException(
                DsCacheErrorCodes.DsSourceEncrypted,
                $"Cannot read '{exePath}' (access denied / Store EFS). Supply a readable unpacked LocalDS directory or choose Overlay runtime.",
                ex);
        }
    }
}
