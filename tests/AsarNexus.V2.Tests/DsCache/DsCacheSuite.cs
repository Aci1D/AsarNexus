using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.DsCache;
using AsarNexus.DsCache.Formats;
using AsarNexus.DsCache.Scnr;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.V2.Tests.DsCache;

internal static class DsCacheSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("DsCache", "AotSelfCheckAndEmbeddedCatalog", AotSelfCheckAndEmbeddedCatalog);
        registry.Add("DsCache", "ManifestStoreV2RoundtripAndCanonicalDigests", ManifestStoreV2RoundtripAndCanonicalDigests);
        registry.Add("DsCache", "RuntimeLockMutualExclusionAndVerificationDepths", RuntimeLockMutualExclusionAndVerificationDepths);
        registry.Add("DsCache", "CommitBoundaryPreAndPostSwap", CommitBoundaryPreAndPostSwap);
        registry.Add("DsCache", "TwoModeEquivalencePhysicalIndependenceAndSourcesRemoved", TwoModeEquivalencePhysicalIndependenceAndSourcesRemoved);
        registry.Add("DsCache", "FlatReplacementPreservesUnmanagedEntries", FlatReplacementPreservesUnmanagedEntries);
        registry.Add("DsCache", "SourceSafetyAliasesHardlinksReparseAndAnyTamper", SourceSafetyAliasesHardlinksReparseAndAnyTamper);
        registry.Add("DsCache", "DiskSpaceBudgetNoDoubleCountAndMidBuildCancellation", DiskSpaceBudgetNoDoubleCountAndMidBuildCancellation);
        registry.Add("DsCache", "SyntheticScnrAndModuleRoundtrip", SyntheticScnrAndModuleRoundtrip);
        registry.Add("DsCache", "PortablePathsVolumeFreeSpaceAndMaterializationPlan", PortablePathsVolumeFreeSpaceAndMaterializationPlan);
        registry.Add("DsCache", "X1MountRootResolution", X1MountRootResolution);
        registry.Add("DsCache", "OutputSafetyAndKindMismatchGuards", OutputSafetyAndKindMismatchGuards);
        registry.Add("DsCache", "SingleCacheContractRejectsInvalidRootsWithoutMutation", SingleCacheContractRejectsInvalidRootsWithoutMutation);
        registry.Add("DsCache", "DsProcessHostLaunchRoutingAndNoStoreFallback", DsProcessHostLaunchRoutingAndNoStoreFallback);
    }

    private static void AotSelfCheckAndEmbeddedCatalog()
    {
        var check = DsCacheSelfCheck.VerifyAot();
        TestAssert.True(check.Ok && check.Scenes == 15 && check.ScnrSlots == 37 && check.EmptySlots == 248 &&
            check.SmallAssets == EmbeddedDsAssets.ExpectedSmallAssetCount &&
            check.SmallAssetBytes == EmbeddedDsAssets.ExpectedSmallAssetTotalBytes &&
            check.OfficialBaseFiles == 782 && check.OfficialBaseBytes == 3_077_849_223L &&
            check.ToolSha256.Length == 64 && check.ToolSha256.All(static c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F')),
            "DsCacheSelfCheck.VerifyAot must validate clean 3,077,849,223B official base baseline and embedded resources.");
        TestAssert.True(DsCampaignCatalog.EmbeddedCatalog.Id == DsProfileDigests.ApprovedAlgorithmProfile &&
            DsCampaignCatalog.OfficialGlobals.Length == 38 && DsCampaignCatalog.CampaignVariants.Length == 2,
            "Embedded campaign catalog identity and globals/variants declarations must match approved v23 invariants.");

        var oracle = EmbeddedDsAssets.SynthesizeEmptyDsModule(EmbeddedDsAssets.EmptyOracleRoute);
        TestAssert.True(oracle.Length == 48 && Sha256Hex(oracle) == EmbeddedDsAssets.EmptyOracleSha256,
            "Empty DS oracle must be 48B matching EmbeddedDsAssets.EmptyOracleSha256.");
        var other = EmbeddedDsAssets.SynthesizeEmptyDsModule("deploy/ds/levels/campaignworld010/w1_evacuation/w1_evacuation-rtx-97230-1.module");
        TestAssert.True(other.Length == 48 && !oracle.AsSpan(8, 8).SequenceEqual(other.AsSpan(8, 8)),
            "Per-scene empty DS module must be 48B with a route-specific path hash.");
        var view = IndependentModuleReader.Parse(other, "empty.module");
        TestAssert.True(view.Version == 23 && view.Tags.Length == 0, "Synthesized empty module must parse as v23 with 0 tags.");
    }

    private static void ManifestStoreV2RoundtripAndCanonicalDigests() => WithTempDir("manifests-v2", root =>
    {
        var x1Dir = Path.Combine(root, "x1");
        Directory.CreateDirectory(x1Dir);
        var overlayDir = Path.Combine(root, "overlay-pkg");
        var overlayDto = BuildCanonicalOverlayFixture(overlayDir, x1Dir);

        var overlayPath = Path.Combine(overlayDir, DsManifestStore.OverlayManifestFileName);
        DsManifestStore.SaveOverlay(overlayPath, overlayDto);
        File.WriteAllBytes(Path.Combine(overlayDir, DsManifestStore.RuntimeLockFileName), []);

        var readOverlay = DsManifestStore.ReadOverlay(overlayDir);
        TestAssert.True(readOverlay.Schema == DsOverlayManifestDto.ExpectedSchema &&
            readOverlay.Records.Length == DsProfileDigests.ExpectedOverlayRecordCount &&
            readOverlay.X1AnyRecords.Length == DsProfileDigests.ExpectedX1AnyCount &&
            DsManifestStore.ReadOverlay(overlayPath).Scenes.Length == DsProfileDigests.ExpectedSceneCount,
            "Overlay v2 manifest must round-trip cleanly via directory and file paths.");

        AssertZeroSidecarFiles(overlayDir, DsManifestStore.OverlayManifestFileName);

        // Tampering profile digest, algorithm profile, schema, or ContentClosureDigest must fail strict ValidateOverlay.
        _ = AssertThrows<InvalidDataException>(
            () => DsManifestValidator.ValidateOverlay(readOverlay with { ProfileId = "tampered-profile" }),
            "Tampered ProfileId must fail DsManifestValidator.ValidateOverlay.");
        _ = AssertThrows<InvalidDataException>(
            () => DsManifestValidator.ValidateOverlay(readOverlay with { AlgorithmProfile = "h5-v23-campaign-singleton-v1" }),
            "Historical non-approved AlgorithmProfile must fail DsManifestValidator.ValidateOverlay.");
        _ = AssertThrows<InvalidDataException>(
            () => DsManifestValidator.ValidateOverlay(readOverlay with { AlgorithmProfile = "custom-unknown-algo" }),
            "Arbitrary non-approved AlgorithmProfile must fail DsManifestValidator.ValidateOverlay.");
        _ = AssertThrows<InvalidDataException>(
            () => DsManifestValidator.ValidateOverlay(readOverlay with { ContentClosureDigest = new string('F', 64) }),
            "Tampered ContentClosureDigest must fail DsManifestValidator.ValidateOverlay.");

        // Dual-manifest directory must be rejected even when reading explicit filename.
        File.WriteAllText(Path.Combine(overlayDir, DsManifestStore.StandaloneManifestFileName), "{}");
        AssertDsCacheError(() => _ = DsManifestStore.ReadOverlay(overlayPath),
            DsCacheErrorCodes.AmbiguousManifest, "Dual-manifest directory must raise DS_RUNTIME_AMBIGUOUS_MANIFEST.");
        File.Delete(Path.Combine(overlayDir, DsManifestStore.StandaloneManifestFileName));

        // Any non-current schema (complete DTO with /1 or /99 -> InvalidDataException; missing required fields or corrupt JSON -> JsonException).
        var validOverlayJson = File.ReadAllText(overlayPath);
        foreach (var (tag, schema) in new[] { ("full-v1", "asarnexus-ds-overlay/1"), ("full-v99", "asarnexus-ds-overlay/99") })
        {
            var badDir = Path.Combine(root, tag);
            Directory.CreateDirectory(badDir);
            File.WriteAllText(Path.Combine(badDir, DsManifestStore.OverlayManifestFileName),
                validOverlayJson.Replace(DsOverlayManifestDto.ExpectedSchema, schema, StringComparison.Ordinal));
            _ = AssertThrows<InvalidDataException>(
                () => _ = DsManifestStore.ReadOverlay(badDir),
                $"ReadOverlay must reject complete DTO with non-current schema '{schema}' via uniform InvalidDataException.");
        }

        foreach (var (tag, json) in new[]
        {
            ("partial-v1", """{"schema":"asarnexus-ds-overlay/1","generation":"g0"}"""),
            ("corrupt-overlay", "{not-valid-json"),
        })
        {
            var badDir = Path.Combine(root, tag);
            Directory.CreateDirectory(badDir);
            File.WriteAllText(Path.Combine(badDir, DsManifestStore.OverlayManifestFileName), json);
            _ = AssertThrows<JsonException>(
                () => _ = DsManifestStore.ReadOverlay(badDir),
                $"ReadOverlay must reject partial/corrupt JSON '{tag}' via JsonException without legacy special casing.");
        }
    });

    private static Task RuntimeLockMutualExclusionAndVerificationDepths() => WithTempDirAsync("lock-depth", async root =>
    {
        var x1Dir = Path.Combine(root, "x1");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");
        var overlayDir = Path.Combine(root, "overlay-pkg");
        var overlayDto = BuildCanonicalOverlayFixture(overlayDir, x1Dir);
        DsManifestStore.SaveOverlay(Path.Combine(overlayDir, DsManifestStore.OverlayManifestFileName), overlayDto);
        File.WriteAllBytes(Path.Combine(overlayDir, DsManifestStore.RuntimeLockFileName), []);

        var fakeStore = new GamePackageStatus(
            PackageAvailability.Ready, "Microsoft.Halo5LocalDS_8wekyb3d8bbwe",
            "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe",
            @"C:\FakeStore\LocalDS", @"C:\FakeLocal", "Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server");
        var sel = new DsServerSelection(overlayDir, OverlayProgramSource.StorePackage, null, x1Dir);
        var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");

        var lease = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore);
        try
        {
            // A quick read shares the active runtime lease.
            var quick = DsRuntimeReader.Inspect(sel, checkProgramSource: true, storeStatusOverride: fakeStore).ToQuickStatus();
            TestAssert.True(quick.Ready && quick.Kind == DsRuntimeKind.Overlay,
                "DsRuntimeReader.Inspect must read cleanly while DsRuntimeLease holds shared lock.");

            AssertDsCacheError(() => _ = DsManifestStore.AcquireExclusiveLock(lease.LockFilePath),
                DsCacheErrorCodes.RuntimeInUse, "AcquireExclusiveLock must throw DS_RUNTIME_IN_USE while DsRuntimeLease is held.");
            AssertDsCacheError(() => _ = RuntimeBuildDirectory.Open(overlayDir, x1Dir),
                DsCacheErrorCodes.RuntimeInUse, "RuntimeBuildDirectory.Open must throw DS_RUNTIME_IN_USE while DsRuntimeLease is held.");
            await AssertDsCacheErrorAsync(
                () => DsRuntimeBuilder.BuildOverlayAsync(x1Dir, overlayDir, allowReplaceExisting: true),
                DsCacheErrorCodes.RuntimeInUse, "DsRuntimeBuilder.BuildOverlayAsync must throw DS_RUNTIME_IN_USE while DsRuntimeLease is held.");
        }
        finally { lease.Dispose(); }

        using (var exclusive = DsManifestStore.AcquireExclusiveLock(lease.LockFilePath))
        {
            AssertDsCacheError(() => _ = DsManifestStore.AcquireExclusiveLock(lease.LockFilePath),
                DsCacheErrorCodes.RuntimeInUse, "Second AcquireExclusiveLock must throw DS_RUNTIME_IN_USE.");
            var ex = AssertThrows<ForgeOperationException>(
                () => _ = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore),
                "DsRuntimeLease.Acquire must fail while exclusive lock is held.");
            TestAssert.Equal("DS_RUNTIME_LOCK_CONFLICT", ex.Code, "Exclusive lock must cause DS_RUNTIME_LOCK_CONFLICT.");
        }

        // Reverse end-to-end check: while DsRuntimeBuilder itself is paused inside a live build holding runtime.lock,
        // DsRuntimeLease.Acquire must fail with DS_RUNTIME_LOCK_CONFLICT on that exact same root lock!
        {
            var mini = CreateMiniBuildFixture(Path.Combine(root, "mini-lock"));
            var miniOut = Path.Combine(root, "mini-out");
            _ = await RunMiniOverlayBuildAsync(mini, miniOut, allowReplace: false).ConfigureAwait(false);
            var builderHeldLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBuilder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pauseHooks = CreateMiniHooks(mini, beforeCommitAsync: async ct =>
            {
                builderHeldLock.TrySetResult();
                await releaseBuilder.Task.WaitAsync(ct).ConfigureAwait(false);
            });
            var buildTask = RunMiniOverlayBuildAsync(mini, miniOut, allowReplace: true, hooks: pauseHooks);
            await builderHeldLock.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                var miniSel = new DsServerSelection(miniOut, OverlayProgramSource.StorePackage, null, mini.X1Root);
                var lockEx = AssertThrows<ForgeOperationException>(
                    () => _ = DsRuntimeLease.Acquire(miniSel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore),
                    "DsRuntimeLease.Acquire must hit DS_RUNTIME_LOCK_CONFLICT while DsRuntimeBuilder holds root lock.");
                TestAssert.Equal("DS_RUNTIME_LOCK_CONFLICT", lockEx.Code, "Live builder exclusive lock must raise DS_RUNTIME_LOCK_CONFLICT.");
            }
            finally { releaseBuilder.TrySetResult(); }
            var completed = await buildTask.ConfigureAwait(false);
            TestAssert.Equal(Path.Combine(miniOut, "payload"), completed.PayloadRoot, "Paused builder must complete cleanly once released.");
        }

        // Tamper a NON-target scene payload file with same byte length (bit flip).
        // LaunchFastVerify skips hashing non-target large files, whereas FullContentVerify MUST catch the hash tamper!
        var nonTargetRoute = "deploy/ds/levels/campaignworld030/w3_halsey/w3_halsey-rtx-1.module";
        var nonTargetPath = DsManifestStore.Child(Path.Combine(overlayDir, "payload"), nonTargetRoute);
        var tamperedBytes = File.ReadAllBytes(nonTargetPath);
        tamperedBytes[0] ^= 0xFF;
        File.WriteAllBytes(nonTargetPath, tamperedBytes);

        using (var fastLease = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore))
        {
            TestAssert.True(!fastLease.IsDisposed, "LaunchFastVerify succeeds without hashing non-target scene files.");
        }

        var fullTamperEx = AssertThrows<ForgeOperationException>(
            () => _ = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.FullContentVerify, fakeStore),
            "FullContentVerify must detect same-length content tampering on non-target scene files.");
        TestAssert.Equal("CACHE_HASH_MISMATCH", fullTamperEx.Code, "Same-length content tamper must raise CACHE_HASH_MISMATCH.");
    });

    // T-DS1: Pre-commit cancel/verify fault preserves old active; post-commit cancel/cleanup fault still succeeds with warnings.
    private static Task CommitBoundaryPreAndPostSwap() => WithTempDirAsync("t-ds1", async root =>
    {
        var fixture = CreateMiniBuildFixture(root);
        var outDir = Path.Combine(root, "out-overlay");

        // Initial g1 build succeeds cleanly.
        var g1 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: false).ConfigureAwait(false);
        TestAssert.Equal(Path.Combine(outDir, "payload"), g1.PayloadRoot, "Initial build publishes fixed payload.");
        TestAssert.True(g1.Warnings is null or { Length: 0 }, "Clean initial build must have no warnings.");
        var g1ManifestBytes = File.ReadAllBytes(g1.ManifestPath);
        var g1ManifestSha = g1.ManifestSha256;

        // 1) Pause right BEFORE root manifest commit -> cancel -> throws OCE, old g1 untouched, candidate g2 cleaned up.
        using (var cancelBeforeCommit = new CancellationTokenSource())
        {
            var hooks = CreateMiniHooks(fixture, beforeCommitAsync: _ =>
            {
                cancelBeforeCommit.Cancel();
                return Task.CompletedTask;
            });
            await AssertThrowsAsync<OperationCanceledException>(
                () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: hooks, ct: cancelBeforeCommit.Token),
                "Cancel immediately before root manifest swap must throw OperationCanceledException.").ConfigureAwait(false);

            TestAssert.True(File.ReadAllBytes(g1.ManifestPath).SequenceEqual(g1ManifestBytes),
                "Cancelled pre-commit rebuild must leave old g1 root manifest byte-for-byte intact.");
            TestAssert.Equal(g1ManifestSha, DsManifestStore.ComputeFileSha256(g1.ManifestPath), "Old g1 manifest hash unchanged.");
            TestAssert.True(!Directory.Exists(Path.Combine(outDir, ".staging")),
                "Aborted pre-commit candidate g2 directory must be cleaned up.");
            TestAssert.True(Directory.Exists(g1.PayloadRoot), "Old g1 payload must remain intact.");
        }

        // 2) Pre-commit verification fault -> throws InvalidDataException, old g1 untouched, candidate cleaned up.
        {
            var hooks = CreateMiniHooks(fixture, beforePreCommitVerifyAsync: _ =>
                throw new InvalidDataException("Injected pre-commit verification fault"));
            await AssertThrowsAsync<InvalidDataException>(
                () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: hooks),
                "Pre-commit verification fault must abort before swapping root manifest.").ConfigureAwait(false);
            TestAssert.True(File.ReadAllBytes(g1.ManifestPath).SequenceEqual(g1ManifestBytes),
                "Pre-commit verify failure must never overwrite active g1 manifest.");
            TestAssert.True(!Directory.Exists(Path.Combine(outDir, ".staging")),
                "Failed pre-commit candidate g2 must be cleaned up.");
        }

        // Retain the old file bytes when publication reaches a Windows sharing violation.
        var oldModule = DsManifestStore.Child(g1.PayloadRoot, fixture.ScnrDsRoute);
        var oldModuleHash = DsManifestStore.ComputeFileSha256(oldModule);
        using (var manifestReader = new FileStream(g1.ManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var commitError = await AssertThrowsAsync<Exception>(
                () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true),
                "A pinned manifest blocks the final replacement and rolls file moves back.").ConfigureAwait(false);
            TestAssert.True(commitError is IOException or UnauthorizedAccessException,
                "Windows must reject the manifest replacement while file deletion is denied.");
        }
        TestAssert.Equal(oldModuleHash, DsManifestStore.ComputeFileSha256(oldModule), "Failed replacement rolls the payload back.");
        TestAssert.Equal(g1ManifestSha, DsManifestStore.ComputeFileSha256(g1.ManifestPath), "Failed replacement preserves the manifest.");
        TestAssert.True(!Directory.Exists(Path.Combine(outDir, ".staging")), "Rollback removes this job's staging.");

        // 3) Pause AFTER root manifest commit -> cancel -> build STILL SUCCEEDS with g2 active and post-commit warning!
        DsBuildOutput g2;
        using (var cancelAfterCommit = new CancellationTokenSource())
        {
            var hooks = CreateMiniHooks(fixture, afterCommitBeforeCleanupAsync: () =>
            {
                cancelAfterCommit.Cancel();
                return Task.CompletedTask;
            });
            g2 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: hooks, ct: cancelAfterCommit.Token)
                .ConfigureAwait(false);
            TestAssert.Equal("payload", Path.GetFileName(g2.PayloadRoot), "Post-commit cancellation must report committed g2.");
            TestAssert.True(g2.Warnings is { Length: >= 1 } &&
                g2.Warnings.Any(w => w.Contains("after root manifest commit", StringComparison.OrdinalIgnoreCase)),
                "Post-commit cancellation must emit explicit warning while returning success.");
            TestAssert.Equal(g2.ManifestSha256, DsManifestStore.ComputeFileSha256(g2.ManifestPath), "Root manifest must point to committed g2.");
            TestAssert.True(!Directory.Exists(Path.Combine(outDir, "generations", "g1")),
                "Replaced g1 must be cleaned cleanly once g2 is committed.");
        }

        // Post-commit faults still report the committed manifest identity.
        {
            var hooks = CreateMiniHooks(fixture, afterCommitBeforeCleanupAsync: () =>
                throw new IOException("Simulated post-commit hook failure"));
            var built = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: hooks).ConfigureAwait(false);
            TestAssert.True(built.Warnings?.Any(w => w.Contains("Simulated post-commit hook failure", StringComparison.Ordinal)) == true,
                "A completed build reports a post-commit hook failure as a warning.");
            TestAssert.Equal(built.ManifestSha256, DsManifestStore.ComputeFileSha256(built.ManifestPath),
                "The new manifest remains published.");
        }

        // 5) Post-commit final progress callback fault -> build STILL SUCCEEDS with g4 active and progress warning!
        {
            var threwOnFinalProgress = false;
            var faultProgress = new ThrowingProgress(p =>
            {
                if (p.Stage == "seal-manifest" && p.Completed == 1)
                {
                    threwOnFinalProgress = true;
                    throw new InvalidOperationException("Simulated post-commit progress callback fault");
                }
            });
            var g4 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, progress: faultProgress).ConfigureAwait(false);
            TestAssert.Equal("payload", Path.GetFileName(g4.PayloadRoot), "Post-commit progress callback fault must still report committed g4.");
            TestAssert.True(threwOnFinalProgress, "Final post-commit progress callback must have executed.");
            TestAssert.True(g4.Warnings is { Length: >= 1 } &&
                g4.Warnings.Any(w => w.Contains("Simulated post-commit progress callback fault", StringComparison.Ordinal)),
                "Post-commit progress callback exception must surface as warning on successful result.");
            TestAssert.Equal(g4.ManifestSha256, DsManifestStore.ComputeFileSha256(g4.ManifestPath), "Root manifest must remain committed to g4.");
        }
    });

    // T-DS2: Single unified finite builder produces equivalent Overlay & physically independent Standalone,
    // and Standalone keeps working after original sources are deleted; rejects empty/missing dsRoot and legacy v1.
    private static Task TwoModeEquivalencePhysicalIndependenceAndSourcesRemoved() => WithTempDirAsync("t-ds2", async root =>
    {
        var fixture = CreateMiniBuildFixture(root);
        var overlayOut = Path.Combine(root, "out-overlay");
        var standaloneOut = Path.Combine(root, "out-standalone");

        var ovBuild = await RunMiniOverlayBuildAsync(fixture, overlayOut, allowReplace: false).ConfigureAwait(false);
        var stBuild = await RunMiniStandaloneBuildAsync(fixture, standaloneOut, allowReplace: false).ConfigureAwait(false);

        var ovManifest = JsonSerializer.Deserialize(File.ReadAllBytes(ovBuild.ManifestPath), DsCacheJsonContext.Default.DsOverlayManifestDto)!;
        var stManifest = JsonSerializer.Deserialize(File.ReadAllBytes(stBuild.ManifestPath), DsCacheJsonContext.Default.DsStandaloneManifestDto)!;

        // Overlay must NOT materialize x1-any inside payloadRoot, but must record verified SHA-256 in X1AnyRecords.
        TestAssert.Equal(1, ovManifest.X1AnyRecords.Length, "Overlay must track external x1-any dependency.");
        var x1AnyRoute = ovManifest.X1AnyRecords[0].Path;
        TestAssert.True(!File.Exists(DsManifestStore.Child(ovBuild.PayloadRoot, x1AnyRoute)),
            "Overlay must not copy external x1-any into payloadRoot.");

        // Standalone must materialize x1-any, official-globals, and official-base as independent read-only physical copies (nlinks==1).
        var stX1AnyRec = stManifest.Records.Single(r => r.Path == x1AnyRoute);
        TestAssert.Equal(ovManifest.X1AnyRecords[0].Sha256, stX1AnyRec.Sha256,
            "Overlay external x1-any SHA-256 must match Standalone physical copy SHA-256.");
        TestAssert.Equal(ovManifest.X1AnyRecords[0].Bytes, stX1AnyRec.Bytes,
            "Overlay external x1-any length must match Standalone physical copy length.");

        // Shared converted SCNR, empty slot, and embedded small assets must be byte-identical across Overlay and Standalone!
        foreach (var ovRec in ovManifest.Records)
        {
            var stRec = stManifest.Records.Single(r => r.Path == ovRec.Path);
            TestAssert.Equal(ovRec.Sha256, stRec.Sha256, $"Shared payload SHA-256 must match across Overlay/Standalone for {ovRec.Path}.");
            TestAssert.Equal(ovRec.Bytes, stRec.Bytes, $"Shared payload byte count must match for {ovRec.Path}.");
            TestAssert.Equal(ovRec.Origin, stRec.Origin, $"Shared payload origin must match for {ovRec.Path}.");
        }

        // Verify physical independence of every Standalone record (nlinks == 1, distinct FileIndex from sources, read-only).
        var sourceIds = new HashSet<(uint Vol, ulong Idx)>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var srcFile in Directory.EnumerateFiles(fixture.X1Root, "*", SearchOption.AllDirectories)
                         .Concat(Directory.EnumerateFiles(fixture.DsRoot, "*", SearchOption.AllDirectories)))
            {
                using var h = StreamingVolumeAndLeaseHelpers.OpenNoFollowHandle(srcFile, isDirectory: false);
                var sid = StreamingVolumeAndLeaseHelpers.QueryHandleInformation(h, srcFile);
                sourceIds.Add((sid.VolumeSerialNumber, sid.FileIndex));
            }
        }

        foreach (var rec in stManifest.Records)
        {
            var full = DsManifestStore.Child(stBuild.PayloadRoot, rec.Path);
            var pid = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(full, stBuild.PayloadRoot, requireSingleLink: true);
            TestAssert.Equal(rec.Bytes, pid.Length, $"Standalone file size mismatch for {rec.Path}.");
            TestAssert.True((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0,
                $"Standalone payload file must be marked ReadOnly: {rec.Path}");
            if (OperatingSystem.IsWindows())
                TestAssert.True(!sourceIds.Contains((pid.VolumeSerialNumber, pid.FileIndex)),
                    $"Standalone file must NOT share physical FileIndex with source: {rec.Path}");
        }

        // Delete original X1 and DS source directories completely -> Standalone runtime remains 100% readable & SHA-verified!
        DeleteDirectoryForce(fixture.X1Root);
        DeleteDirectoryForce(fixture.DsRoot);
        foreach (var rec in stManifest.Records)
        {
            var full = DsManifestStore.Child(stBuild.PayloadRoot, rec.Path);
            TestAssert.Equal(rec.Sha256, DsManifestStore.ComputeFileSha256(full),
                $"Standalone payload must remain intact after original sources are removed: {rec.Path}");
        }
        DsManifestStore.ValidateDsPe(DsManifestStore.Child(stBuild.PayloadRoot, "halo5server.exe"));

        // Production entry guards: Standalone rejects empty or missing dsRoot / halo5server.exe with DS_PROGRAM_SOURCE_MISSING.
        var x1Stub = Path.Combine(root, "x1-stub");
        Directory.CreateDirectory(x1Stub);
        File.WriteAllText(Path.Combine(x1Stub, "version.txt"), "1.1.31695.21");
        foreach (var emptyDs in new string?[] { "", "   " })
        {
            await AssertDsCacheErrorAsync(
                () => DsRuntimeBuilder.BuildStandaloneAsync(x1Stub, emptyDs!, Path.Combine(root, "out-empty-" + emptyDs!.Length)),
                DsCacheErrorCodes.ProgramSourceMissing,
                "DsRuntimeBuilder.BuildStandaloneAsync must refuse empty dsRoot.").ConfigureAwait(false);
        }

        var noExeDir = Path.Combine(root, "ds-no-exe");
        Directory.CreateDirectory(noExeDir);
        await AssertDsCacheErrorAsync(
            () => DsRuntimeBuilder.BuildStandaloneAsync(x1Stub, noExeDir, Path.Combine(root, "out-no-exe")),
            DsCacheErrorCodes.ProgramSourceMissing,
            "DsRuntimeBuilder.BuildStandaloneAsync must refuse unpacked dsRoot missing halo5server.exe.").ConfigureAwait(false);

        // Any non-current standalone schema (complete DTO with /1 or /99 -> InvalidDataException; partial -> JsonException; Reader -> DS_RUNTIME_MANIFEST_INVALID).
        var fullValidStJson = File.ReadAllText(stBuild.ManifestPath);
        foreach (var (tag, schema) in new[]
        {
            ("v1-standalone", "asarnexus-ds-runtime/1"),
            ("v99-standalone", "asarnexus-ds-runtime/99"),
        })
        {
            var badDir = Path.Combine(root, tag);
            Directory.CreateDirectory(badDir);
            File.WriteAllText(Path.Combine(badDir, DsManifestStore.StandaloneManifestFileName),
                fullValidStJson.Replace(DsStandaloneManifestDto.ExpectedSchema, schema, StringComparison.Ordinal));
            _ = AssertThrows<InvalidDataException>(
                () => _ = DsManifestStore.ReadStandalone(badDir),
                $"ReadStandalone must reject non-current schema '{schema}' via uniform InvalidDataException.");
            var inspected = DsRuntimeReader.Inspect(new DsServerSelection(badDir), checkProgramSource: false);
            TestAssert.True(!inspected.Ready && inspected.ErrorCode == DsCacheErrorCodes.ManifestInvalid,
                $"DsRuntimeReader must reject '{schema}' with DS_RUNTIME_MANIFEST_INVALID (got {inspected.ErrorCode}).");
        }
        var partialStDir = Path.Combine(root, "partial-standalone");
        Directory.CreateDirectory(partialStDir);
        File.WriteAllText(Path.Combine(partialStDir, DsManifestStore.StandaloneManifestFileName),
            """{"schema":"asarnexus-ds-runtime/1","generation":"g0","dsExeSha256":"","records":[]}""");
        _ = AssertThrows<JsonException>(
            () => _ = DsManifestStore.ReadStandalone(partialStDir),
            "ReadStandalone must reject partial manifest missing required DTO fields via JsonException.");
        TestAssert.Equal(DsCacheErrorCodes.ManifestInvalid,
            DsRuntimeReader.Inspect(new DsServerSelection(partialStDir), checkProgramSource: false).ErrorCode!,
            "DsRuntimeReader must report DS_RUNTIME_MANIFEST_INVALID for partial standalone manifest.");
    });

    // T-DS4: Cleanup deletes ONLY tracked current-job files and old-manifest-listed files + empty dirs;
    private static Task FlatReplacementPreservesUnmanagedEntries() => WithTempDirAsync("flat-replace", async root =>
    {
        var fixture = CreateMiniBuildFixture(root);
        var output = Path.Combine(root, new string('a', 72), new string('b', 72), "out");
        TestAssert.True(Path.Combine(output, ".staging", new string('c', 32), "payload", fixture.ScnrDsRoute).Length >= 260,
            "The isolated temp build exercises a staged Win32 path beyond MAX_PATH.");
        Directory.CreateDirectory(output);
        var outsideNote = Path.Combine(output, "user-note.txt");
        File.WriteAllText(outsideNote, "keep root");
        var first = await RunMiniOverlayBuildAsync(fixture, output, allowReplace: false).ConfigureAwait(false);

        var insideNote = Path.Combine(first.PayloadRoot, "notes.txt");
        File.WriteAllText(insideNote, "keep payload");
        var receiptNote = Path.Combine(output, "receipts", "notes.txt");
        File.WriteAllText(receiptNote, "keep receipts");
        await AssertDsCacheErrorAsync(() => RunMiniOverlayBuildAsync(fixture, output, allowReplace: false),
            DsCacheErrorCodes.OutputReplaceRequired, "Existing assets require an explicit replacement.").ConfigureAwait(false);

        // A stale same-kind manifest can be replaced without assuming ownership of unrelated entries.
        File.WriteAllText(first.ManifestPath, "{old");
        var replacement = await RunMiniOverlayBuildAsync(fixture, output, allowReplace: true).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(replacement.ManifestPath),
            DsCacheJsonContext.Default.DsOverlayManifestDto)!;
        TestAssert.Equal("payload", manifest.PayloadRoot, "New builds use the fixed payload route.");
        TestAssert.Equal("receipts", manifest.ReceiptsRoot, "New builds use the fixed receipts route.");
        TestAssert.True(manifest.Scenes.All(scene => scene.Receipt == $"receipts/scenes/{scene.Name}/scene.json"),
            "Every scene receipt has a fixed route.");
        TestAssert.True(!Directory.Exists(Path.Combine(output, ".staging")) &&
            !Directory.Exists(Path.Combine(output, "generations")), "A complete build leaves no job staging or generations.");
        TestAssert.True(File.ReadAllText(outsideNote) == "keep root" && File.ReadAllText(insideNote) == "keep payload" &&
            File.ReadAllText(receiptNote) == "keep receipts", "Unmanaged files survive replacement at every level.");
    });

    private static Task SourceSafetyAliasesHardlinksReparseAndAnyTamper() => WithTempDirAsync("t-ds5", async root =>
    {
        var fixture = CreateMiniBuildFixture(root);

        // Snapshot every source file SHA-256 before all builds/negative tests.
        var beforeHashes = SnapshotDirectoryHashes(fixture.X1Root)
            .Concat(SnapshotDirectoryHashes(fixture.DsRoot))
            .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        // 1) Nested source/output overlap rejected.
        await AssertDsCacheErrorAsync(
            () => RunMiniOverlayBuildAsync(fixture, Path.Combine(fixture.X1Root, "nested-out"), allowReplace: false),
            DsCacheErrorCodes.OutputNotManaged,
            "Output nested inside X1 source must fail with DS_OUTPUT_NOT_MANAGED.").ConfigureAwait(false);

        // 2) Physical alias (same physical directory via Windows directory junction on parent) rejected!
        if (OperatingSystem.IsWindows())
        {
            var aliasParent = Path.Combine(root, "alias-parent");
            if (TryCreateDirectoryJunction(aliasParent, root))
            {
                try
                {
                    var aliasedX1 = Path.Combine(aliasParent, Path.GetFileName(fixture.X1Root));
                    AssertDsCacheError(
                        () => _ = RuntimeBuildDirectory.Open(aliasedX1, fixture.X1Root),
                        DsCacheErrorCodes.OutputNotManaged,
                        "Different path pointing to same physical directory via junction alias must be rejected.");
                }
                finally
                {
                    if (Directory.Exists(aliasParent))
                        Directory.Delete(aliasParent, recursive: false);
                }
            }

            // 3) Hardlink (nlinks > 1) rejected by physical containment guard!
            var hlContainer = Path.Combine(root, "hl-container");
            Directory.CreateDirectory(hlContainer);
            var orig = Path.Combine(root, "hl-source.bin");
            var link = Path.Combine(hlContainer, "linked.bin");
            File.WriteAllBytes(orig, [1, 2, 3, 4]);
            if (CreateHardLinkW(link, orig, IntPtr.Zero))
            {
                AssertDsCacheError(
                    () => _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(link, hlContainer, requireSingleLink: true),
                    DsCacheErrorCodes.PhysicalIndependenceFailed,
                    "Hardlinked output (NumberOfLinks > 1) must fail with DS_PHYSICAL_INDEPENDENCE_FAILED.");
            }

            // 4) Reparse point inside source tree rejected!
            var badX1 = Path.Combine(root, "x1-reparse");
            Directory.CreateDirectory(badX1);
            File.WriteAllText(Path.Combine(badX1, "version.txt"), "1.1.31695.21");
            var badDeploy = Path.Combine(badX1, "deploy");
            if (TryCreateDirectoryJunction(badDeploy, Path.Combine(fixture.X1Root, "deploy")))
            {
                try
                {
                    await AssertDsCacheErrorAsync(
                        () => RunMiniOverlayBuildAsync(fixture with { X1Root = badX1 }, Path.Combine(root, "out-reparse"), allowReplace: false),
                        DsCacheErrorCodes.ReparsePointDetected,
                        "Source directory containing a reparse point must fail with DS_REPARSE_POINT_DETECTED.").ConfigureAwait(false);
                }
                finally
                {
                    if (Directory.Exists(badDeploy))
                        Directory.Delete(badDeploy, recursive: false);
                }
            }
        }

        // 5) Same-length 1-byte tamper of external x1-any MUST fail Overlay build (SHA is always verified, never skipped) and NOT publish!
        var tamperX1 = Path.Combine(root, "x1-tamper");
        CopyDirectory(fixture.X1Root, tamperX1);
        var tamperedAny = DsManifestStore.Child(tamperX1, fixture.X1AnyRoute);
        var anyBytes = File.ReadAllBytes(tamperedAny);
        anyBytes[^1] ^= 0xFF; // Same length, 1 byte flipped.
        File.WriteAllBytes(tamperedAny, anyBytes);

        var tamperOut = Path.Combine(root, "out-tamper");
        var tamperEx = await AssertThrowsAsync<InvalidDataException>(
            () => RunMiniOverlayBuildAsync(fixture with { X1Root = tamperX1 }, tamperOut, allowReplace: false),
            "Same-length tampered external x1-any must fail Overlay build.").ConfigureAwait(false);
        TestAssert.True(tamperEx.Message.Contains("hash differs", StringComparison.OrdinalIgnoreCase),
            $"Tampered x1-any must report hash mismatch (got: {tamperEx.Message}).");
        TestAssert.True(!File.Exists(Path.Combine(tamperOut, DsManifestStore.OverlayManifestFileName)),
            "Failed tamper check must not publish root manifest.");

        // 6) Full Overlay + Standalone builds do not mutate a single byte of source trees.
        _ = await RunMiniOverlayBuildAsync(fixture, Path.Combine(root, "out-ov-clean"), allowReplace: false).ConfigureAwait(false);
        _ = await RunMiniStandaloneBuildAsync(fixture, Path.Combine(root, "out-st-clean"), allowReplace: false).ConfigureAwait(false);

        var afterHashes = SnapshotDirectoryHashes(fixture.X1Root)
            .Concat(SnapshotDirectoryHashes(fixture.DsRoot))
            .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        TestAssert.Equal(beforeHashes.Count, afterHashes.Count, "Source file count must remain unchanged.");
        foreach (var (path, sha) in beforeHashes)
            TestAssert.Equal(sha, afterHashes[path], $"Source file must remain immutable: {path}");
    });

    // T-DS6: Incremental disk space budget does not double-count old active, ignores fake legacy checkpoints,
    // fails before deleting old active when below threshold, and supports clean mid-build cancellation + retry.
    private static Task DiskSpaceBudgetNoDoubleCountAndMidBuildCancellation() => WithTempDirAsync("t-ds6", async root =>
    {
        var fixture = CreateMiniBuildFixture(root);
        var outDir = Path.Combine(root, "out-budget");

        // Build active g1.
        var g1 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: false).ConfigureAwait(false);
        var g1ManifestBytes = File.ReadAllBytes(g1.ManifestPath);

        // Plant a fake legacy .staging/checkpoint.jsonl claiming huge completed bytes — must be completely ignored!
        var fakeStaging = Path.Combine(outDir, ".staging");
        Directory.CreateDirectory(fakeStaging);
        var fakeCheckpoint = Path.Combine(fakeStaging, "checkpoint.jsonl");
        File.WriteAllText(fakeCheckpoint, "{\"lineType\":\"header\",\"schema\":\"asarnexus-ds-checkpoint/2\"}\n{\"lineType\":\"item\",\"bytes\":999999999999}\n");

        var plan = DsMaterializationPlan.BuildOverlayPlan(fixture.Catalog);
        var concurrency = Math.Clamp(Environment.ProcessorCount, 1, 8);
        const long hugeExistingBytes = 50L * 1024 * 1024 * 1024;
        var budget = plan.EstimateDiskBudget(concurrency);
        TestAssert.True(budget.RequiredAdditionalFreeBytes < hugeExistingBytes,
            "RequiredAdditionalFreeBytes must NOT double-count already-occupied old active bytes.");

        // 1) Free space 1 byte below RequiredAdditionalFreeBytes -> fails INSUFFICIENT_DISK_SPACE without touching g1!
        var lowDiskHooks = CreateMiniHooks(fixture,
            queryAvailableFreeBytes: _ => (true, budget.RequiredAdditionalFreeBytes - 1));
        await AssertDsCacheErrorAsync(
            () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: lowDiskHooks),
            DsCacheErrorCodes.InsufficientDiskSpace,
            "Free space 1 byte short must fail with INSUFFICIENT_DISK_SPACE even with fake checkpoint present.").ConfigureAwait(false);
        TestAssert.True(File.ReadAllBytes(g1.ManifestPath).SequenceEqual(g1ManifestBytes) &&
            Directory.Exists(g1.PayloadRoot),
            "Low-disk failure must preserve old active g1 untouched.");

        // 2) Free space EXACTLY equal to RequiredAdditionalFreeBytes (ignoring huge old active) -> SUCCEEDS!
        var exactDiskHooks = CreateMiniHooks(fixture,
            queryAvailableFreeBytes: _ => (true, budget.RequiredAdditionalFreeBytes));
        var g2 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: exactDiskHooks).ConfigureAwait(false);
        TestAssert.Equal("payload", Path.GetFileName(g2.PayloadRoot), "Exact additional free space budget must succeed without double-counting old active.");
        TestAssert.True(File.Exists(fakeCheckpoint), "Unknown legacy checkpoint file in .staging must be ignored, not relied upon or blindly deleted.");

        // 3) Cancel mid-Stage 2 (after ConvertScnr item) -> clean abort, g2 intact, subsequent full rebuild succeeds.
        using (var cancelStage2 = new CancellationTokenSource())
        {
            var cancelHooks = CreateMiniHooks(fixture, onItemExecutedAsync: (route, _) =>
            {
                if (route == fixture.ScnrDsRoute)
                    cancelStage2.Cancel();
                return Task.CompletedTask;
            });
            await AssertThrowsAsync<OperationCanceledException>(
                () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: cancelHooks, ct: cancelStage2.Token),
                "Cancel after Stage 2 SCNR item must throw OperationCanceledException.").ConfigureAwait(false);
            TestAssert.Equal(g2.ManifestSha256, DsManifestStore.ComputeFileSha256(g2.ManifestPath), "Cancelled Stage 2 rebuild must leave g2 active.");
            TestAssert.True(Directory.EnumerateFileSystemEntries(fakeStaging).SequenceEqual([fakeCheckpoint]), "Cancelled g3 candidate must be cleaned up.");
        }

        // 4) Cancel mid-Stage 3 (on external x1-any verification) -> clean abort, g2 intact, subsequent full rebuild succeeds.
        using (var cancelStage3 = new CancellationTokenSource())
        {
            var cancelHooks = CreateMiniHooks(fixture, onItemExecutedAsync: (route, _) =>
            {
                if (route == fixture.X1AnyRoute)
                    cancelStage3.Cancel();
                return Task.CompletedTask;
            });
            await AssertThrowsAsync<OperationCanceledException>(
                () => RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true, hooks: cancelHooks, ct: cancelStage3.Token),
                "Cancel in Stage 3 must throw OperationCanceledException.").ConfigureAwait(false);
            TestAssert.Equal(g2.ManifestSha256, DsManifestStore.ComputeFileSha256(g2.ManifestPath), "Cancelled Stage 3 rebuild must leave g2 active.");
        }

        var g3 = await RunMiniOverlayBuildAsync(fixture, outDir, allowReplace: true).ConfigureAwait(false);
        TestAssert.Equal("payload", Path.GetFileName(g3.PayloadRoot), "Full finite rebuild after cancellations must succeed cleanly.");

        // 5) Standalone mid-copy cancellation (on CopyFromDs / halo5server.exe) -> old Standalone g1 intact, candidate cleaned, full retry succeeds.
        var stDir = Path.Combine(root, "out-standalone-cancel");
        var stG1 = await RunMiniStandaloneBuildAsync(fixture, stDir, allowReplace: false).ConfigureAwait(false);
        var stG1ManifestBytes = File.ReadAllBytes(stG1.ManifestPath);
        using (var cancelCopy = new CancellationTokenSource())
        {
            var copyCancelHooks = CreateMiniHooks(fixture, onItemExecutedAsync: (route, _) =>
            {
                if (route == "halo5server.exe")
                    cancelCopy.Cancel();
                return Task.CompletedTask;
            });
            await AssertThrowsAsync<OperationCanceledException>(
                () => RunMiniStandaloneBuildAsync(fixture, stDir, allowReplace: true, hooks: copyCancelHooks, ct: cancelCopy.Token),
                "Cancel during Standalone CopyFromDs stage must throw OperationCanceledException.").ConfigureAwait(false);
            TestAssert.True(File.ReadAllBytes(stG1.ManifestPath).SequenceEqual(stG1ManifestBytes),
                "Cancelled Standalone copy rebuild must leave active g1 manifest untouched.");
            TestAssert.True(!Directory.Exists(Path.Combine(stDir, ".staging")),
                "Cancelled Standalone g2 candidate directory must be cleaned up.");
        }
        var stG2 = await RunMiniStandaloneBuildAsync(fixture, stDir, allowReplace: true).ConfigureAwait(false);
        TestAssert.Equal("payload", Path.GetFileName(stG2.PayloadRoot), "Standalone full rebuild after copy-stage cancel must succeed cleanly.");
    });

    private static void SyntheticScnrAndModuleRoundtrip() => WithTempDir("scnr", root =>
    {
        var scnrPayload = BuildSyntheticScnrPayload();
        var childPayload = Encoding.UTF8.GetBytes("synthetic-child-bitmap-payload-v23");
        var plan = SingletonLightingPlanner.BuildPlan(UcshHeadLayout.Parse(scnrPayload, "synthetic.scnr"));
        TestAssert.True(plan.RemovedBlockIndices.SequenceEqual([2]) && plan.RemovedSectionIndices.SequenceEqual([3]) &&
            plan.ParentShrinkEdits.Length == 1 && plan.StructureListShrinkEdits.Length == 1 &&
            plan.RootWord48Target == (plan.RootWord48Source | 0x00040000u) &&
            plan.LiveTailRootKeys.SequenceEqual([0x0000A001u]) && plan.DroppedTailRootKeys.SequenceEqual([0x0000A002u]),
            "SingletonLightingPlanner must compute exact block/section removals, shrinks, lighting bit, and tail root keys.");

        // T-DS8: Unique latest SCNR algorithm must match pre-CC-02A frozen synthetic goldens bit-for-bit with zero V1 oracle.
        const int expectedSynthScnrLen = 739;
        const string expectedSynthScnrSha = "E894DEE1FF37AA40DF0BFFF0B430EA852D99E4694D9EBEF5FE6E8EDA4B638402";
        const long expectedSynthModBytes = 1119;
        const string expectedSynthModSha = "B2030503D70427C58074E66EA82B6E2FA618B3970D24CCC096835A7261AACE81";

        var rA = SourceOnlyScnr.ConvertSingleton(scnrPayload, "synthetic.scnr");
        var rB = SourceOnlyScnr.ConvertSingleton(scnrPayload, "synthetic.scnr");
        TestAssert.Equal(expectedSynthScnrLen, rA.Payload.Length, "Synthetic SCNR output byte length must match pre-CC-02A frozen golden.");
        TestAssert.Equal(expectedSynthScnrSha, Sha256Hex(rA.Payload), "Synthetic SCNR output SHA-256 must match pre-CC-02A frozen golden.");
        TestAssert.True(rA.Payload.SequenceEqual(rB.Payload) &&
            rA.ConversionReceipt.Profile == DsProfileDigests.ApprovedAlgorithmProfile &&
            rA.ConversionReceipt.Plan.Profile == DsProfileDigests.ApprovedAlgorithmProfile &&
            rA.ConversionReceipt.RemovedTailRootKeys.SequenceEqual(["0000A002"]) &&
            rA.ConversionReceipt.StructureRecords == 1 && rA.ConversionReceipt.BlockRecords == 4 &&
            rA.ConversionReceipt.SectionRecords == 4 && rA.ConversionReceipt.RemovedNames == 1 &&
            rA.ConversionReceipt.Section2OffsetTarget == 276u &&
            rA.Payload.AsSpan(16, 12).SequenceEqual(scnrPayload.AsSpan(16, 12)),
            "Unique SCNR transform must be deterministic, emit approved profile, prune lighting/render_geo/tail-root, and preserve header[16..27].");

        const string relative = "levels/test/syn-rtx-1.module";
        var v27Path = Path.Combine(root, "source-v27.module");
        var v23From27 = Path.Combine(root, "converted-v23.module");
        File.WriteAllBytes(v27Path, BuildSyntheticModuleBytes(27, relative, scnrPayload, childPayload));
        var reencode = ModuleConverter.ConvertToV23(v27Path, v23From27);
        var v23View = IndependentModuleReader.Parse(File.ReadAllBytes(v23From27), v23From27);
        TestAssert.True(reencode.Action == "re-encoded-27-to-23" && reencode.TargetVersion == 23 &&
            IndependentModuleReader.ReadLogical(v23View, 0).SequenceEqual(scnrPayload) &&
            IndependentModuleReader.ReadLogical(v23View, 1).SequenceEqual(childPayload),
            "v27->v23 re-encode must preserve both tag logical payloads verbatim.");

        var x1Mount = Path.Combine(root, "x1-mount");
        var x1ModulePath = Path.Combine(x1Mount, "deploy", "x1", relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(x1ModulePath)!);
        var x1Bytes = BuildSyntheticModuleBytes(23, relative, scnrPayload, childPayload);
        File.WriteAllBytes(x1ModulePath, x1Bytes);

        var dsOut1 = Path.Combine(root, "ds-out-1.module");
        var dsOut2 = Path.Combine(root, "ds-out-2.module");
        var r1 = CacheBuild.ConvertModuleToFile(x1Mount, relative, Sha256Hex(x1Bytes), dsOut1, createOutputDirectory: false);
        var r2 = CacheBuild.ConvertModuleToFile(x1Mount, relative, Sha256Hex(x1Bytes), dsOut2, createOutputDirectory: false);
        TestAssert.Equal(expectedSynthModBytes, r1.Bytes, "Converted synthetic module byte count must match pre-CC-02A frozen golden.");
        TestAssert.Equal(expectedSynthModSha, r1.Sha256, "Converted synthetic module SHA-256 must match pre-CC-02A frozen golden.");
        TestAssert.True(r1.Sha256 == r2.Sha256 && File.ReadAllBytes(dsOut1).SequenceEqual(File.ReadAllBytes(dsOut2)) &&
            r1.Tags == 2 && r1.ReadbackReceipt.Result == "PASS" &&
            StandaloneReadback.VerifyConvertedModuleStructure(dsOut1).Result == "PASS",
            "ModuleBuilder conversion must be deterministic with zero byte drift and PASS independent readback.");

        using (var doc = ModuleDocument.Open(dsOut1))
        {
            TestAssert.True(doc.Header.Version == 23 && doc.Identity(0).Group == "scnr" && doc.Parent(1) == 0 &&
                doc.ResourceLinks(0).SequenceEqual([1]) && doc.ReadPayload(0).SequenceEqual(rA.Payload) &&
                doc.ReadPayload(1).SequenceEqual(childPayload),
                "ModuleDocument must read back exact remapped v23 SCNR and child payloads.");
        }

        var tampered = Path.Combine(root, "ds-tampered.module");
        var badBytes = File.ReadAllBytes(dsOut1);
        badBytes[badBytes.Length - childPayload.Length - rA.Payload.Length] ^= 0x01;
        File.WriteAllBytes(tampered, badBytes);
        _ = AssertThrows<InvalidDataException>(() => _ = StandaloneReadback.VerifyConvertedModuleStructure(tampered),
            "Tampered SCNR payload must fail StandaloneReadback.");
    });

    private static void PortablePathsVolumeFreeSpaceAndMaterializationPlan() => WithTempDir("paths-plan", root =>
    {
        var manifestDir = Path.Combine(root, "cache", "overlay-pkg");
        var siblingX1 = Path.Combine(root, "x1", "mount");
        var nested = Path.Combine(manifestDir, "generations", "g1", "payload");
        Directory.CreateDirectory(manifestDir); Directory.CreateDirectory(siblingX1); Directory.CreateDirectory(nested);

        var relSibling = PortableManifestPaths.ToManifestRelative(siblingX1, manifestDir);
        var relNested = PortableManifestPaths.ToManifestRelative(nested, manifestDir);
        TestAssert.True(relSibling == "../../x1/mount" && relNested == "./generations/g1/payload" &&
            PortableManifestPaths.ResolveManifestPath(relSibling, manifestDir, allowParentTraversal: true) == siblingX1 &&
            PortableManifestPaths.ResolveManifestPath(relNested, manifestDir, allowParentTraversal: false) == nested,
            "Same-volume relative paths must serialize and resolve deterministically.");
        _ = AssertThrows<InvalidDataException>(() => _ = PortableManifestPaths.ResolveManifestPath(relSibling, manifestDir, allowParentTraversal: false),
            "Parent traversal must be rejected when allowParentTraversal=false.");

        foreach (var badUnc in new[] { @"\\server\share\x1", "//server/share/x1" })
        {
            var ex = AssertThrows<InvalidDataException>(() => _ = PortableManifestPaths.ResolveManifestPath(badUnc, manifestDir),
                $"UNC path '{badUnc}' must be rejected.");
            TestAssert.True(ex.Message.StartsWith("LOCAL_PATH_REQUIRED:", StringComparison.Ordinal), "UNC error must emit LOCAL_PATH_REQUIRED.");
        }

        TestAssert.True(VolumeFreeSpace.TryQueryAvailableFreeBytes(Path.Combine(root, "FutureChild"), out var free) && free > 0 &&
            !VolumeFreeSpace.TryQueryAvailableFreeBytes(@"\\server\share\x1", out _) &&
            VolumeFreeSpace.QueryAvailableFreeBytes(@"\\server\share\x1") == 0,
            "VolumeFreeSpace must report positive bytes for local paths and reject UNC paths.");

        // DsMaterializationPlan deduplication & exact 782 base inclusion
        var ovPlan = DsMaterializationPlan.BuildOverlayPlan(DsCampaignCatalog.EmbeddedCatalog);
        var stPlan = DsMaterializationPlan.BuildStandalonePlan(DsCampaignCatalog.EmbeddedCatalog, StreamingBuildHelpers.BaseCatalog);
        TestAssert.Equal(DsProfileDigests.ExpectedOverlayRecordCount + DsProfileDigests.ExpectedX1AnyCount, ovPlan.Items.Length,
            "Overlay plan must hold 317 materialized + 285 external X1 items.");
        TestAssert.Equal(DsProfileDigests.ExpectedStandaloneRecordCount, stPlan.Items.Length,
            "Standalone plan must hold 1,422 deduplicated items including all 782 official-base entries.");
        TestAssert.True(stPlan.Items.Count(static i => i.Origin == "official-base") == DsProfileDigests.ExpectedOfficialBaseCount &&
            stPlan.Items.Where(static i => i.Origin == "official-base").All(static i => i.SourceLeaseKey == DsMaterializationPlan.DsLeaseRootKey),
            "All 782 official-base entries must route through DsInputLeasePool.");

        var concurrency = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var ovBudget = ovPlan.EstimateDiskBudget(concurrency);
        var stBudget = stPlan.EstimateDiskBudget(concurrency);
        TestAssert.True(stBudget.RequiredAdditionalFreeBytes > ovBudget.RequiredAdditionalFreeBytes &&
            ovBudget.CandidatePayloadBytes > 0 && stBudget.CandidatePayloadBytes > ovBudget.CandidatePayloadBytes,
            "Standalone incremental disk budget must strictly exceed Overlay incremental disk budget.");
    });

    private static void X1MountRootResolution() => WithTempDir("x1-mount", root =>
    {
        var dumpContainer = Path.Combine(root, "dump");
        var packageDir = Path.Combine(dumpContainer, "Halo5-Guardians_1.1.31695.21_x64");
        var mountDir = Path.Combine(packageDir, "Mount");
        var deployDir = Path.Combine(mountDir, "deploy");
        Directory.CreateDirectory(deployDir);
        File.WriteAllText(Path.Combine(mountDir, "version.txt"), "1.1.31695.21");

        TestAssert.Equal(mountDir, StreamingBuildHelpers.ValidateInputRoot(mountDir, "x1Root", expectVersionFile: true),
            "Direct Mount directory containing version.txt resolves to itself.");
        TestAssert.Equal(mountDir, StreamingBuildHelpers.ValidateInputRoot(packageDir, "x1Root", expectVersionFile: true),
            "X1 package root containing Mount/version.txt resolves to Mount.");
        TestAssert.Equal(mountDir, StreamingBuildHelpers.ValidateInputRoot(deployDir, "x1Root", expectVersionFile: true),
            "Selected Mount/deploy directory resolves back to Mount.");
        TestAssert.Equal(mountDir, StreamingBuildHelpers.ValidateInputRoot(dumpContainer, "x1Root", expectVersionFile: true),
            "Container with a single package/Mount/version.txt resolves to Mount.");

        var emptyDir = Path.Combine(root, "empty");
        Directory.CreateDirectory(emptyDir);
        _ = AssertThrows<FileNotFoundException>(() => _ = StreamingBuildHelpers.ValidateInputRoot(emptyDir, "x1Root", expectVersionFile: true),
            "Missing version.txt must throw FileNotFoundException.");
        _ = AssertThrows<DirectoryNotFoundException>(() => _ = StreamingBuildHelpers.ValidateInputRoot(Path.Combine(root, "missing"), "x1Root", expectVersionFile: true),
            "Missing directory must throw DirectoryNotFoundException.");
    });

    private static void OutputSafetyAndKindMismatchGuards() => WithTempDir("output-safety", root =>
    {
        var input = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        AssertDsCacheError(() => _ = RuntimeBuildDirectory.Open(Path.GetPathRoot(root)!), DsCacheErrorCodes.OutputNotManaged,
            "A drive root cannot be a DS output.");
        AssertDsCacheError(() => _ = RuntimeBuildDirectory.Open(Path.Combine(input, "inside"), input),
            DsCacheErrorCodes.OutputNotManaged, "Output and input must be disjoint.");
        var pc = Directory.CreateDirectory(Path.Combine(root, "pc")).FullName;
        File.WriteAllText(Path.Combine(pc, "cache.json"), "{}");
        AssertDsCacheError(() => _ = RuntimeBuildDirectory.Open(pc), DsCacheErrorCodes.OutputNotManaged,
            "A PC campaign cache cannot be the DS output.");

        var output = Path.Combine(root, "output");
        using var directory = RuntimeBuildDirectory.Open(output);
        var manifest = directory.CheckTarget(DsRuntimeKind.Overlay, allowReplace: false);
        File.WriteAllText(manifest, "{}");
        AssertDsCacheError(() => directory.CheckTarget(DsRuntimeKind.Standalone, allowReplace: true),
            DsCacheErrorCodes.ArtifactKindMismatch, "A different runtime kind cannot overwrite the root.");
    });

    // T-DS7: Single cache contract — identical complete DTO with mutated schema/algorithm, corrupt JSON, or legacy flat dir
    // fails uniformly with DS_RUNTIME_MANIFEST_INVALID across Store/Reader/Lease.
    private static void SingleCacheContractRejectsInvalidRootsWithoutMutation() => WithTempDir("t-ds7", root =>
    {
        var x1Dir = Path.Combine(root, "x1");
        Directory.CreateDirectory(x1Dir);
        File.WriteAllText(Path.Combine(x1Dir, "version.txt"), "1.1.31695.21");

        var validOverlayDir = Path.Combine(root, "valid-overlay");
        var validDto = BuildCanonicalOverlayFixture(validOverlayDir, x1Dir);
        var validManifestPath = Path.Combine(validOverlayDir, DsManifestStore.OverlayManifestFileName);
        DsManifestStore.SaveOverlay(validManifestPath, validDto);
        File.WriteAllBytes(Path.Combine(validOverlayDir, DsManifestStore.RuntimeLockFileName), []);

        var fakeStore = new GamePackageStatus(
            PackageAvailability.Ready, "Microsoft.Halo5LocalDS_8wekyb3d8bbwe",
            "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe",
            @"C:\FakeStore\LocalDS", @"C:\FakeLocal", "Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server");
        var targetLevel = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");

        // 1) Valid current Overlay /2 is accepted identically via directory path and explicit manifest file path across Store/Reader/Lease.
        foreach (var path in new[] { validOverlayDir, validManifestPath })
        {
            var stored = DsManifestStore.ReadOverlay(path);
            TestAssert.Equal(validDto.ContentClosureDigest, stored.ContentClosureDigest, "Canonical overlay closure digest must be preserved.");
            var sel = new DsServerSelection(path, OverlayProgramSource.StorePackage, null, x1Dir);
            var inspected = DsRuntimeReader.Inspect(sel, checkProgramSource: true, storeStatusOverride: fakeStore);
            TestAssert.True(inspected.Ready && inspected.Kind == DsRuntimeKind.Overlay,
                $"DsRuntimeReader must accept valid current overlay via '{path}' (err={inspected.ErrorCode}).");
            using var lease = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore);
            TestAssert.True(!lease.IsDisposed && lease.Kind == DsRuntimeKind.Overlay,
                $"DsRuntimeLease must acquire valid current overlay via '{path}'.");
        }

        // 2) Mutating ONLY Schema on an otherwise complete DTO (to /1 or arbitrary /99), or mutating AlgorithmProfile, or writing corrupt JSON,
        //    must fail uniformly with DS_RUNTIME_MANIFEST_INVALID across Store/Reader/Lease and NEVER allow replacement or mutate files!
        var fullValidJson = File.ReadAllText(validManifestPath);
        var invalidCases = new[]
        {
            ("schema-v1", fullValidJson.Replace(DsOverlayManifestDto.ExpectedSchema, "asarnexus-ds-overlay/1", StringComparison.Ordinal)),
            ("schema-v99", fullValidJson.Replace(DsOverlayManifestDto.ExpectedSchema, "asarnexus-ds-overlay/99", StringComparison.Ordinal)),
            ("algo-v1", fullValidJson.Replace(DsProfileDigests.ApprovedAlgorithmProfile, "h5-v23-campaign-singleton-v1", StringComparison.Ordinal)),
            ("corrupt-json", "{truncated-manifest"),
        };

        foreach (var (tag, manifestContent) in invalidCases)
        {
            var badRoot = Path.Combine(root, "bad-" + tag);
            Directory.CreateDirectory(badRoot);
            var badManifest = Path.Combine(badRoot, DsManifestStore.OverlayManifestFileName);
            var userSentinel = Path.Combine(badRoot, "user-keep.txt");
            File.WriteAllText(badManifest, manifestContent);
            File.WriteAllText(userSentinel, "user-owned-content-" + tag);
            var beforeBytes = File.ReadAllBytes(badManifest);

            foreach (var target in new[] { badRoot, badManifest })
            {
                var sel = new DsServerSelection(target, OverlayProgramSource.StorePackage, null, x1Dir);
                var inspected = DsRuntimeReader.Inspect(sel, checkProgramSource: false);
                TestAssert.True(!inspected.Ready && inspected.ErrorCode == DsCacheErrorCodes.ManifestInvalid,
                    $"Reader must reject '{tag}' via '{target}' with DS_RUNTIME_MANIFEST_INVALID (got {inspected.ErrorCode}).");
                var leaseEx = AssertThrows<ForgeOperationException>(
                    () => _ = DsRuntimeLease.Acquire(sel, targetLevel, DsLeaseVerificationDepth.LaunchFastVerify, fakeStore),
                    $"Lease must reject invalid root '{tag}' via '{target}'.");
                TestAssert.Equal(DsCacheErrorCodes.ManifestInvalid, leaseEx.Code,
                    $"Lease must fail '{tag}' with DS_RUNTIME_MANIFEST_INVALID.");
            }

            TestAssert.True(File.ReadAllBytes(badManifest).SequenceEqual(beforeBytes) &&
                File.ReadAllText(userSentinel) == "user-owned-content-" + tag, "Read-side validation preserves rejected inputs.");
        }

        // 3) Standalone invalid root (historical /1 & arbitrary /99) fails uniformly with DS_RUNTIME_MANIFEST_INVALID and zero mutation.
        foreach (var (tag, schema) in new[] { ("st-v1", "asarnexus-ds-runtime/1"), ("st-v99", "asarnexus-ds-runtime/99") })
        {
            var badStRoot = Path.Combine(root, "bad-" + tag);
            Directory.CreateDirectory(badStRoot);
            var badStManifest = Path.Combine(badStRoot, DsManifestStore.StandaloneManifestFileName);
            var stSentinel = Path.Combine(badStRoot, "user-keep.txt");
            File.WriteAllText(badStManifest, $$"""{"schema":"{{schema}}","generation":"g0","dsExeSha256":"","records":[]}""");
            File.WriteAllText(stSentinel, "keep-" + tag);
            var stBefore = File.ReadAllBytes(badStManifest);

            var stInspect = DsRuntimeReader.Inspect(new DsServerSelection(badStRoot), checkProgramSource: false);
            TestAssert.True(!stInspect.Ready && stInspect.ErrorCode == DsCacheErrorCodes.ManifestInvalid,
                $"Reader must reject standalone '{tag}' with DS_RUNTIME_MANIFEST_INVALID (got {stInspect.ErrorCode}).");
            TestAssert.True(File.ReadAllBytes(badStManifest).SequenceEqual(stBefore) && File.Exists(stSentinel),
                "Read-side validation preserves the standalone input.");
        }

        // 4) Legacy flat directory (no manifest, random files) rejected without mutation.
        var flatDir = Path.Combine(root, "legacy-flat");
        Directory.CreateDirectory(flatDir);
        var flatFile = Path.Combine(flatDir, "halo5server.exe");
        File.WriteAllBytes(flatFile, [1, 2, 3, 4]);
        var flatInspect = DsRuntimeReader.Inspect(new DsServerSelection(flatDir), checkProgramSource: false);
        TestAssert.True(!flatInspect.Ready && flatInspect.ErrorCode == "DS_RUNTIME_MANIFEST_MISSING",
            $"Flat directory without manifest must fail Reader with DS_RUNTIME_MANIFEST_MISSING (got {flatInspect.ErrorCode}).");
        TestAssert.True(File.Exists(flatFile) && File.ReadAllBytes(flatFile).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
            "Flat directory files must remain completely untouched.");

        // 4) DsRuntimeQuickStatus AOT JSON contract emits zero legacy v1 fields.
        var quickJson = JsonSerializer.Serialize(
            DsRuntimeReader.Inspect(new DsServerSelection(validOverlayDir, OverlayProgramSource.StorePackage, null, x1Dir), checkProgramSource: false).ToQuickStatus(),
            ControlJsonContext.Default.DsRuntimeQuickStatus);
        TestAssert.True(!quickJson.Contains("Legacy", StringComparison.OrdinalIgnoreCase),
            $"DsRuntimeQuickStatus JSON must contain no legacy fields (got: {quickJson}).");
    });

    private static void DsProcessHostLaunchRoutingAndNoStoreFallback()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string payloadRoot = @"D:\Cache\ds\generations\g1\payload";
        const string unpackedProg = @"D:\CleanSources\LocalDsUnpacked";
        const string x1Root = @"D:\X1Mount";

        var storeProg = new DsProgramSourceDiscovery(
            true, OverlayProgramSource.StorePackage, null, @"C:\Program Files\WindowsApps\LocalDs",
            @"C:\Program Files\WindowsApps\LocalDs\halo5server.exe", PackageFullName: WindowsPackages.DsFullName);
        var unpackedOk = new DsProgramSourceDiscovery(
            true, OverlayProgramSource.UnpackedDirectory, unpackedProg, unpackedProg,
            Path.Combine(unpackedProg, "halo5server.exe"), ExecutableSha256: DsProfileDigests.OfficialDsExeSha256);

        // 1. Overlay + StorePackage -> UwpVfs
        var overlayStore = DsProcessHost.ResolveLaunchPlan(DsRuntimeKind.Overlay, payloadRoot, x1Root, DsLaunchTransport.UwpVfs);
        TestAssert.True(overlayStore == new DsLaunchPlan(DsLaunchTransport.UwpVfs, payloadRoot, x1Root),
            "Overlay + StorePackage must plan UwpVfs(payloadRoot, x1Root).");

        // 2. Overlay + UnpackedDirectory -> Win32OverlayVfs (even when Store LocalDS is installed!)
        var overlayUnpacked = DsProcessHost.ResolveLaunchPlan(DsRuntimeKind.Overlay, payloadRoot, x1Root, DsLaunchTransport.Win32OverlayVfs);
        TestAssert.True(overlayUnpacked == new DsLaunchPlan(DsLaunchTransport.Win32OverlayVfs, payloadRoot, x1Root),
            "Overlay + UnpackedDirectory must plan Win32OverlayVfs and NEVER switch to StorePackage.");

        // 3. Standalone -> ALWAYS Win32Standalone (ignores external StorePackage entirely!)
        var standalonePlan = DsProcessHost.ResolveLaunchPlan(DsRuntimeKind.Standalone, payloadRoot, null, DsLaunchTransport.Win32Standalone);
        TestAssert.True(standalonePlan == new DsLaunchPlan(DsLaunchTransport.Win32Standalone, null, null),
            "Standalone must always plan Win32Standalone regardless of Store availability.");
    }

    internal static DsOverlayManifestDto BuildCanonicalOverlayFixture(
        string packageDir,
        string x1Dir,
        bool useLegacyLayout = false,
        bool populateRealModuleReadback = false)
    {
        var catalog = DsCampaignCatalog.EmbeddedCatalog;
        var prefix = useLegacyLayout ? "generations/g1/" : "";
        var payloadRoot = Path.Combine(packageDir, prefix, "payload");
        var records = new List<DsManifestRecordDto>(DsProfileDigests.ExpectedOverlayRecordCount);
        var x1Any = new List<DsOverlayX1AnyRecordDto>(DsProfileDigests.ExpectedX1AnyCount);
        var scenes = new List<DsOverlaySceneDto>(DsProfileDigests.ExpectedSceneCount);

        byte[]? validConvertedBytes = null;
        if (populateRealModuleReadback)
        {
            var tmpRoot = Path.Combine(packageDir, ".synth-tmp");
            try
            {
                const string synthRel = "levels/test/syn-rtx-1.module";
                var synthX1 = Path.Combine(tmpRoot, "x1");
                var synthSrc = Path.Combine(synthX1, "deploy", "x1", synthRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(synthSrc)!);
                var rawMod = BuildSyntheticModuleBytes(23, synthRel, BuildSyntheticScnrPayload(), Encoding.UTF8.GetBytes("child-v23"));
                File.WriteAllBytes(synthSrc, rawMod);
                var synthOut = Path.Combine(tmpRoot, "out.module");
                _ = CacheBuild.ConvertModuleToFile(synthX1, synthRel, Sha256Hex(rawMod), synthOut, createOutputDirectory: false);
                validConvertedBytes = File.ReadAllBytes(synthOut);
            }
            finally
            {
                if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true);
            }
        }
        var scnrBytes = validConvertedBytes ?? "scnr-stub"u8.ToArray();
        var scnrSha = Sha256Hex(scnrBytes);

        Directory.CreateDirectory(x1Dir);
        var emittedRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedX1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scene in catalog.Scenes)
        {
            var mainRoute = "deploy/ds/" + scene.Scenario + "-rtx-1.module";
            var mapinfoRoute = "__cms__/rtx/" + scene.Scenario + ".mapinfo";
            var mvarPin = DsCampaignCatalog.MapVariant(scene.Name);
            var receiptRel = $"{prefix}receipts/scenes/{scene.Name}/scene.json";

            foreach (var slot in scene.DsSlots)
            {
                if (!emittedRecords.Add(slot.Path)) continue;
                if (slot.Action == "CONVERT_SCNR")
                {
                    WriteBytes(payloadRoot, slot.Path, scnrBytes);
                    records.Add(new(slot.Path, scnrSha, scnrBytes.Length, "ds-converted", DsProfileDigests.ApprovedAlgorithmProfile));
                }
                else
                {
                    var emptyBytes = EmbeddedDsAssets.SynthesizeEmptyDsModule(slot.Path);
                    WriteBytes(payloadRoot, slot.Path, emptyBytes);
                    records.Add(new(slot.Path, Sha256Hex(emptyBytes), emptyBytes.Length, "ds-empty", null));
                }
            }

            if (emittedRecords.Add(mapinfoRoute))
            {
                var mapinfoBytes = EmbeddedDsAssets.GetSmallAsset(mapinfoRoute).ToArray();
                WriteBytes(payloadRoot, mapinfoRoute, mapinfoBytes);
                records.Add(new(mapinfoRoute, Sha256Hex(mapinfoBytes), mapinfoBytes.Length, "mapinfo", null));
            }

            if (emittedRecords.Add(mvarPin.Path))
            {
                var mvarBytes = EmbeddedDsAssets.GetSmallAsset(mvarPin.Path).ToArray();
                WriteBytes(payloadRoot, mvarPin.Path, mvarBytes);
                records.Add(new(mvarPin.Path, mvarPin.Sha256, mvarBytes.Length, "mvar", null));
            }

            var receiptBytes = "{\"schema\":\"source-only-ds-scene/2\"}"u8.ToArray();
            WriteBytes(packageDir, receiptRel, receiptBytes);

            foreach (var f in scene.Files.Where(static f => f.Path.StartsWith("deploy/any/", StringComparison.Ordinal)))
            {
                if (!emittedX1.Add(f.Path)) continue;
                WriteSparseFile(x1Dir, f.Path, f.Bytes);
                x1Any.Add(new(f.Path, f.Sha256, f.Bytes));
            }

            scenes.Add(new(scene.Name, scene.Scenario, DsCampaignCatalog.ResolveMapId(scene.Name),
                DsProfileDigests.ApprovedAlgorithmProfile, mainRoute, mapinfoRoute, mvarPin.Path, receiptRel, Sha256Hex(receiptBytes)));
        }

        foreach (var v in catalog.CampaignVariants)
        {
            if (!emittedRecords.Add(v.Path)) continue;
            var vBytes = EmbeddedDsAssets.GetSmallAsset(v.Path).ToArray();
            WriteBytes(payloadRoot, v.Path, vBytes);
            records.Add(new(v.Path, v.Sha256, v.Bytes, "campaign-variant", null));
        }

        var orderedRec = records.OrderBy(static r => r.Path, StringComparer.Ordinal).ToArray();
        var orderedX1 = x1Any.OrderBy(static x => x.Path, StringComparer.Ordinal).ToArray();
        var orderedScenes = scenes.OrderBy(static s => s.Name, StringComparer.Ordinal).ToArray();
        var closure = DsManifestValidator.ComputeOverlayClosureDigest(orderedRec, orderedX1, orderedScenes);

        return new DsOverlayManifestDto(
            DsOverlayManifestDto.ExpectedSchema,
            DateTimeOffset.UnixEpoch,
            DsProfileDigests.ApprovedProfileId,
            DsProfileDigests.ApprovedAlgorithmProfile,
            ToolBinaryIdentity.CurrentSha256(),
            $"{prefix}payload",
            $"{prefix}receipts",
            closure,
            orderedRec,
            orderedX1,
            orderedScenes,
            DsManifestStore.DefaultMutableFiles,
            PortableManifestPaths.ToManifestRelative(x1Dir, packageDir));

        static void WriteBytes(string rootDir, string rel, byte[] data)
        {
            var full = DsManifestStore.Child(rootDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, data);
        }

        static void WriteSparseFile(string rootDir, string rel, long len)
        {
            var full = DsManifestStore.Child(rootDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var s = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
            s.SetLength(len);
        }
    }

    private static byte[] BuildSyntheticScnrPayload()
    {
        var strings = Encoding.UTF8.GetBytes("\0levels/test/syn\0lightmap_strl\0light_blvo\0render_geo\0kept_name\0");
        const uint offEmpty = 0, offScnr = 1, offStrl = 17, offBlvo = 31, offRenderGeo = 42, offKept = 53;

        using var structures = new MemoryStream();
        WriteStruct(structures, "rncs"u8, offScnr, 0x11, 0x1001);
        WriteStruct(structures, "lrts"u8, offStrl, 0x22, 0x2002);
        WriteStruct(structures, "ovlb"u8, offBlvo, 0x33, 0x2003);

        using var blocks = new MemoryStream();
        WriteBlock(blocks, 128, 1, 0); WriteBlock(blocks, 280, 1, 128); WriteBlock(blocks, 32, 1, 408);
        WriteBlock(blocks, 16, 1, 440); WriteBlock(blocks, 16, 2, 0);

        using var sections = new MemoryStream();
        WriteSection(sections, LightingVectorAnalyzer.RootSectionIdentity16, LightingVectorAnalyzer.RootSectionKind, 0, -1, 0);
        WriteSection(sections, LightingVectorAnalyzer.LightingParentIdentity16, 0, 1, 0, 64);
        WriteSection(sections, SectionTransformer.RootContainerIdentity16, 0, 2, 1, 100);
        WriteSection(sections, SectionTransformer.RootContainerIdentity16, 0, 2, 1, 240);
        WriteSection(sections, SingletonLightingPlanner.StructureListIdentity16, 0, 3, 0, 96);

        using var refs = new MemoryStream();
        WriteRef(refs, 1, 4, offStrl, 1); WriteRef(refs, 1, 36, offEmpty, -1); WriteRef(refs, 1, 68, offEmpty, -1);
        WriteRef(refs, 1, 144, offEmpty, -1); WriteRef(refs, 1, 176, offEmpty, -1); WriteRef(refs, 1, 208, offEmpty, -1);
        WriteRef(refs, 2, 0, offBlvo, 2);

        var names = new byte[16];
        W32(names, 0, 129); W32(names, 4, offRenderGeo); W32(names, 8, 42); W32(names, 12, offKept);

        var tail = new byte[124];
        W64(tail, 0, 2); W64(tail, 8, 16);
        W64(tail, 16, 0x0000A001); W64(tail, 24, 1); W64(tail, 32, 96); W64(tail, 40, 2); W64(tail, 48, 100);
        W64(tail, 56, 0x0000A002); W64(tail, 80, 1); W64(tail, 88, 116);
        W32(tail, 96, 1); W32(tail, 100, 0x1001); W32(tail, 108, 0x2002); W32(tail, 116, 0x1001);

        var data = new byte[456 + 16];
        W32(data, 48, 1); W32(data, 80, 2); W32(data, 112, 2);
        WriteTagRef(data, 132, 0x2002, "lrts"u8); WriteTagRef(data, 164, 0x2004, "mlts"u8);
        WriteNullTagRef(data, 196); W32(data, 244, 1);
        WriteNullTagRef(data, 272); WriteNullTagRef(data, 304); WriteNullTagRef(data, 336);
        WriteTagRef(data, 408, 0x2003, "ovlb"u8);
        SingletonLightingPlanner.StructureListHeaderMagic.CopyTo(data.AsSpan(440));
        W32(data, 444, 0x0000A001); W32(data, 452, 0x0000A002);
        for (var i = 0; i < 16; i++) data[456 + i] = (byte)(0xA5 + i);

        var dataStart = 80 + (int)structures.Length + (int)blocks.Length + (int)sections.Length + (int)refs.Length + names.Length + strings.Length + tail.Length;
        var header = new byte[80];
        "ucsh"u8.CopyTo(header); W32(header, 4, 27);
        for (var i = 0; i < 12; i++) header[16 + i] = (byte)(0x10 + i);
        W32(header, 28, 3); W32(header, 32, 5); W32(header, 36, 5); W32(header, 44, 7);
        W32(header, 48, 2); W32(header, 52, (uint)strings.Length); W32(header, 56, (uint)tail.Length);
        W32(header, 60, (uint)dataStart); W32(header, 64, 456); W32(header, 68, 16);

        using var payload = new MemoryStream(dataStart + data.Length);
        payload.Write(header); payload.Write(structures.ToArray()); payload.Write(blocks.ToArray());
        payload.Write(sections.ToArray()); payload.Write(refs.ToArray()); payload.Write(names);
        payload.Write(strings); payload.Write(tail); payload.Write(data);
        return payload.ToArray();
    }

    private static byte[] BuildSyntheticModuleBytes(int version, string relative, byte[] scnr, byte[] child)
    {
        var strings = Encoding.UTF8.GetBytes("levels/test/syn.scenario\0child.bitmap\0");
        var header = new byte[ModuleHeader.HeaderBytesFor(version)];
        "mohd"u8.CopyTo(header); WI32(header, 4, version);
        var pathHash = MD5.HashData(Encoding.ASCII.GetBytes("deploy\\x1\\" + relative.Replace('/', '\\'))).AsSpan(8, 8).ToArray();
        Array.Reverse(pathHash); pathHash.CopyTo(header.AsSpan(8));
        WI32(header, 16, 2); WI32(header, 24, 1); WI32(header, 28, strings.Length); WI32(header, 32, 1); WI32(header, 36, 2);
        header[40] = 0x5A;

        var rows = new byte[176];
        WI32(rows, 4, -1); WI32(rows, 8, 1); WI32(rows, 16, 1); W32(rows, 32, (uint)scnr.Length); W32(rows, 36, (uint)scnr.Length);
        rows[43] = 2; W32(rows, 44, 0x1001); W64(rows, 48, 0x11); "rncs"u8.CopyTo(rows.AsSpan(64)); scnr.AsSpan(60, 12).CopyTo(rows.AsSpan(68));
        WI32(rows, 88, "levels/test/syn.scenario\0".Length); WI32(rows, 100, 1); WI32(rows, 104, 1); WI32(rows, 108, 1);
        W64(rows, 112, (ulong)scnr.Length); W32(rows, 120, (uint)child.Length); W32(rows, 124, (uint)child.Length);
        rows[131] = 2; W32(rows, 132, 0x3005); W64(rows, 136, 0x55); "mtib"u8.CopyTo(rows.AsSpan(152));

        var resources = new byte[4]; W32(resources, 0, 1);
        var blockLen = ModuleHeader.BlockBytesFor(version);
        var blocks = new byte[2 * blockLen];
        var off = ModuleHeader.BlockDescriptorOffset(version);
        W32(blocks, off + 4, (uint)scnr.Length); W32(blocks, off + 12, (uint)scnr.Length);
        W32(blocks, blockLen + off + 4, (uint)child.Length); W32(blocks, blockLen + off + 12, (uint)child.Length);

        using var ms = new MemoryStream();
        ms.Write(header); ms.Write(rows); ms.Write(strings); ms.Write(resources); ms.Write(blocks); ms.Write(scnr); ms.Write(child);
        return ms.ToArray();
    }

    private static void AssertZeroSidecarFiles(string dir, string expectedManifest)
    {
        var top = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        TestAssert.True(top.Length == 2 &&
            string.Equals(top[0], expectedManifest, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(top[1], DsManifestStore.RuntimeLockFileName, StringComparison.OrdinalIgnoreCase),
            $"Manifest directory must contain only '{expectedManifest}' and 'runtime.lock' at root.");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".module", ".mapinfo", ".mvar", ".bin", ".exe", ".lock" };
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            TestAssert.True(allowed.Contains(Path.GetExtension(file)), $"Unexpected sidecar or temp file emitted: {file}");
    }

    private sealed record MiniBuildFixture(
        string X1Root,
        string DsRoot,
        DsCampaignCatalog.Profile Catalog,
        OfficialDsBaseCatalog BaseCatalog,
        string ScnrDsRoute,
        string X1AnyRoute);

    private static MiniBuildFixture CreateMiniBuildFixture(string root)
    {
        var x1Root = Path.Combine(root, "mini-x1");
        var dsRoot = Path.Combine(root, "mini-ds");
        Directory.CreateDirectory(x1Root);
        Directory.CreateDirectory(dsRoot);
        File.WriteAllText(Path.Combine(x1Root, "version.txt"), "1.1.31695.21");

        const string sceneName = "w2_campsite";
        const string scenario = "levels/campaignworld020/w2_campsite/w2_campsite";
        const string scnrRel = scenario + "-rtx-1.module";
        const string scnrX1Route = "deploy/x1/" + scnrRel;
        const string scnrDsRoute = "deploy/ds/" + scnrRel;
        const string emptyDsRoute = "deploy/ds/" + scenario + "-rtx-97230-1.module";
        const string x1AnyRoute = "deploy/any/" + scenario + "-rtx-1.module";
        const string mapinfoRoute = "__cms__/rtx/" + scenario + ".mapinfo";
        var mvarPin = DsCampaignCatalog.MapVariant(sceneName);
        var variantPin = DsCampaignCatalog.EmbeddedCatalog.CampaignVariants[0];

        // 1. Real synthetic v23 SCNR module in x1Root/deploy/x1/...
        var scnrModuleBytes = BuildSyntheticModuleBytes(23, scnrRel, BuildSyntheticScnrPayload(), Encoding.UTF8.GetBytes("mini-child-v23"));
        WriteFixtureFile(x1Root, scnrX1Route, scnrModuleBytes);

        // 2. Real synthetic v23 x1-any module in x1Root/deploy/any/...
        var anyModuleBytes = BuildSyntheticModuleBytes(23, scenario + "-rtx-1.module", BuildSyntheticScnrPayload(), Encoding.UTF8.GetBytes("mini-any-v23"));
        WriteFixtureFile(x1Root, x1AnyRoute, anyModuleBytes);

        // 3. Real embedded mapinfo/mvar/campaign-variant pins.
        var mapinfoBytes = EmbeddedDsAssets.GetSmallAsset(mapinfoRoute).ToArray();
        var mvarBytes = EmbeddedDsAssets.GetSmallAsset(mvarPin.Path).ToArray();

        // 4. Official globals + minimal valid AMD64 PE halo5server.exe in dsRoot.
        const string globalsRoute = "deploy/ds/levels/globals-rtx-1.module";
        var globalsBytes = EmbeddedDsAssets.SynthesizeEmptyDsModule(globalsRoute);
        WriteFixtureFile(dsRoot, globalsRoute, globalsBytes);

        var exeBytes = BuildMinimalAmd64ExePe();
        WriteFixtureFile(dsRoot, "halo5server.exe", exeBytes);
        var exeSha = Sha256Hex(exeBytes);

        var catalog = new DsCampaignCatalog.Profile(
            Schema: "asarnexus-ds-cache-profile/1",
            Id: DsProfileDigests.ApprovedAlgorithmProfile,
            Algorithm: "ORIGINAL_ANY_FULL_PRESERVE_PLUS_SINGLETON_SCNR_DS_HALF_V2",
            OfficialGlobals:
            [
                new DsCampaignCatalog.PinnedFile(globalsRoute, Sha256Hex(globalsBytes), globalsBytes.Length)
            ],
            CampaignVariants: [variantPin],
            Scenes:
            [
                new DsCampaignCatalog.Scene(
                    Name: sceneName,
                    Scenario: scenario,
                    Files:
                    [
                        new DsCampaignCatalog.PinnedFile(scnrX1Route, Sha256Hex(scnrModuleBytes), scnrModuleBytes.Length),
                        new DsCampaignCatalog.PinnedFile(x1AnyRoute, Sha256Hex(anyModuleBytes), anyModuleBytes.Length),
                        new DsCampaignCatalog.PinnedFile(mapinfoRoute, Sha256Hex(mapinfoBytes), mapinfoBytes.Length),
                        new DsCampaignCatalog.PinnedFile(mvarPin.Path, mvarPin.Sha256, mvarBytes.Length),
                    ],
                    DsSlots:
                    [
                        new DsCampaignCatalog.Slot(scnrDsRoute, "CONVERT_SCNR"),
                        new DsCampaignCatalog.Slot(emptyDsRoute, "EMPTY_DS_SLOT"),
                    ])
            ]);

        var baseCatalog = new OfficialDsBaseCatalog(
            Schema: "asarnexus-ds-base-catalog/1",
            Version: DsProfileDigests.ApprovedProfileId,
            DsExeSha256: exeSha,
            TotalBytes: exeBytes.Length,
            Records: [new OfficialDsBaseEntry("halo5server.exe", exeSha, exeBytes.Length)]);

        return new MiniBuildFixture(x1Root, dsRoot, catalog, baseCatalog, scnrDsRoute, x1AnyRoute);

        static void WriteFixtureFile(string dir, string rel, byte[] bytes)
        {
            var full = DsManifestStore.Child(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
    }

    private static DsRuntimeBuilder.BuildHooks CreateMiniHooks(
        MiniBuildFixture fixture,
        Func<string, (bool Ok, long AvailableBytes)>? queryAvailableFreeBytes = null,
        Func<string, CancellationToken, Task>? onItemExecutedAsync = null,
        Func<CancellationToken, Task>? beforePreCommitVerifyAsync = null,
        Func<CancellationToken, Task>? beforeCommitAsync = null,
        Func<Task>? afterCommitBeforeCleanupAsync = null)
    {
        return new DsRuntimeBuilder.BuildHooks(
            QueryAvailableFreeBytes: queryAvailableFreeBytes,
            ValidateOverlayManifest: static m =>
            {
                if (m.Schema != DsOverlayManifestDto.ExpectedSchema || m.Records.Length == 0 || m.Scenes.Length == 0)
                    throw new InvalidDataException("Invalid mini overlay manifest.");
            },
            ValidateStandaloneManifest: static m =>
            {
                if (m.Schema != DsStandaloneManifestDto.ExpectedSchema || m.Records.Length == 0 || m.Scenes.Length == 0)
                    throw new InvalidDataException("Invalid mini standalone manifest.");
            },
            OnItemExecutedAsync: onItemExecutedAsync,
            BeforePreCommitVerifyAsync: beforePreCommitVerifyAsync,
            BeforeCommitAsync: beforeCommitAsync,
            AfterCommitBeforeCleanupAsync: afterCommitBeforeCleanupAsync);
    }

    private static Task<DsBuildOutput> RunMiniOverlayBuildAsync(
        MiniBuildFixture fixture,
        string outputDir,
        bool allowReplace,
        DsRuntimeBuilder.BuildHooks? hooks = null,
        CancellationToken ct = default,
        IProgress<DsBuildProgress>? progress = null) =>
        DsRuntimeBuilder.BuildCoreAsync(
            DsRuntimeKind.Overlay,
            fixture.X1Root,
            dsRoot: null,
            outputDir,
            allowReplace,
            fixture.Catalog,
            baseCatalog: null,
            progress: progress,
            ct,
            hooks ?? CreateMiniHooks(fixture));

    private sealed class ThrowingProgress(Action<DsBuildProgress> onReport) : IProgress<DsBuildProgress>
    {
        public void Report(DsBuildProgress value) => onReport(value);
    }

    private static Task<DsBuildOutput> RunMiniStandaloneBuildAsync(
        MiniBuildFixture fixture,
        string outputDir,
        bool allowReplace,
        DsRuntimeBuilder.BuildHooks? hooks = null,
        CancellationToken ct = default) =>
        DsRuntimeBuilder.BuildCoreAsync(
            DsRuntimeKind.Standalone,
            fixture.X1Root,
            fixture.DsRoot,
            outputDir,
            allowReplace,
            fixture.Catalog,
            fixture.BaseCatalog,
            progress: null,
            ct,
            hooks ?? CreateMiniHooks(fixture));

    private static byte[] BuildMinimalAmd64ExePe()
    {
        // Minimal valid PE32+ AMD64 executable header (Machine=0x8664, Characteristics=0x0002 EXECUTABLE_IMAGE, PE32+ Magic=0x20B).
        var pe = new byte[512];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), 0x80); // e_lfanew = 0x80
        pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x84), 0x8664); // Machine = AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x86), 0);      // NumberOfSections = 0
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x94), 0xF0);   // SizeOfOptionalHeader = 240 (PE32+)
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x96), 0x0022); // Characteristics = EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x98), 0x020B); // OptionalHeader.Magic = PE32+
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0xB8), 0x1000); // SectionAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0xBC), 0x0200); // FileAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0xD0), 0x2000); // SizeOfImage
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0xD4), 0x0200); // SizeOfHeaders
        return pe;
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, string> SnapshotDirectoryHashes(string rootDir) =>
        Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            .ToDictionary(static f => f, DsManifestStore.ComputeFileSha256, StringComparer.OrdinalIgnoreCase);

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dst = Path.Combine(destDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    private static void DeleteDirectoryForce(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return;
        foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
            catch { }
        }
        Directory.Delete(rootDir, recursive: true);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static void WithTempDir(string tag, Action<string> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-dscache-{tag}-").FullName; try { body(root); } finally { DeleteDirectoryForce(root); } }
    private static async Task WithTempDirAsync(string tag, Func<string, Task> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-dscache-{tag}-").FullName; try { await body(root).ConfigureAwait(false); } finally { DeleteDirectoryForce(root); } }
    private static T AssertThrows<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T ex) { return ex; } throw new InvalidOperationException($"{message} (expected {typeof(T).Name})"); }
    private static async Task<T> AssertThrowsAsync<T>(Func<Task> action, string message) where T : Exception
    { try { await action().ConfigureAwait(false); } catch (T ex) { return ex; } throw new InvalidOperationException($"{message} (expected {typeof(T).Name})"); }
    private static void AssertDsCacheError(Action action, string code, string message) =>
        TestAssert.Equal(code, AssertThrows<DsCacheException>(action, message).ErrorCode, message);
    private static async Task AssertDsCacheErrorAsync(Func<Task> action, string code, string message)
    { try { await action().ConfigureAwait(false); } catch (DsCacheException ex) { TestAssert.Equal(code, ex.ErrorCode, message); return; } throw new InvalidOperationException($"{message} (expected DsCacheException:{code})"); }
    private static void WriteStruct(Stream s, ReadOnlySpan<byte> grp, uint strOff, uint assetLo, uint tagId)
    { var r = new byte[24]; grp.CopyTo(r); W32(r, 4, strOff); W32(r, 8, assetLo); W32(r, 16, tagId); WI32(r, 20, -1); s.Write(r); }
    private static void WriteBlock(Stream s, uint size, short sec, ulong start)
    { var r = new byte[16]; W32(r, 0, size); BinaryPrimitives.WriteInt16LittleEndian(r.AsSpan(6), sec); W64(r, 8, start); s.Write(r); }
    private static void WriteSection(Stream s, string idHex, uint kind, int tgt, int fld, uint off)
    { var r = new byte[32]; Convert.FromHexString(idHex).CopyTo(r); W32(r, 16, kind); WI32(r, 20, tgt); WI32(r, 24, fld); W32(r, 28, off); s.Write(r); }
    private static void WriteRef(Stream s, int blk, uint off, uint nameOff, int dep)
    { var r = new byte[16]; WI32(r, 0, blk); W32(r, 4, off); W32(r, 8, nameOff); WI32(r, 12, dep); s.Write(r); }
    private static void WriteTagRef(byte[] d, int at, uint tagId, ReadOnlySpan<byte> grp) { W32(d, at + 8, 16); W32(d, at + 12, tagId); grp.CopyTo(d.AsSpan(at + 24)); }
    private static void WriteNullTagRef(byte[] d, int at) { W32(d, at + 8, 0); d.AsSpan(at + 12, 16).Fill(0xFF); }
    private static void WI32(byte[] b, int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);
    private static void W32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void W64(byte[] b, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), v);
    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
