using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.DsCache;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.V2.Tests.DsCache;

internal static class Step05ContractsSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Step05Contracts", "OverlayX1RelativeRootCrossVolumeAndSecurityGuards", OverlayX1RelativeRootCrossVolumeAndSecurityGuards);
        registry.Add("Step05Contracts", "R02U1_OverlayReadinessRequiresBoundX1Files", R02U1_OverlayReadinessRequiresBoundX1Files);
        registry.Add("Step05Contracts", "ForgeControlValidationKeys", ForgeControlValidationKeys);
        registry.Add("Step05Contracts", "WorkerAndControlJsonContextsAotRoundtrip", WorkerAndControlJsonContextsAotRoundtrip);
        registry.Add("Step05Contracts", "ForgeAgentConversionAndSliceOfflineGuards", ForgeAgentConversionAndSliceOfflineGuards);
    }

    private static void OverlayX1RelativeRootCrossVolumeAndSecurityGuards()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-s5-x1root-").FullName;
        try
        {
            var x1Dir = Path.Combine(root, "x1");
            var absX1Dir = Path.Combine(root, "external-volume", "x1-mount");
            var overlayDir = Path.Combine(root, "overlay-pkg");
            Directory.CreateDirectory(x1Dir);
            Directory.CreateDirectory(Path.Combine(absX1Dir, "deploy", "any"));

            // Pure local path guard on DsRuntimeReader.IsAllowedLocalRoot.
            TestAssert.True(DsRuntimeReader.IsAllowedLocalRoot(x1Dir), "Canonical local directory path must be allowed.");
            TestAssert.True(DsRuntimeReader.IsAllowedLocalRoot(absX1Dir), "Canonical cross-volume local path must be allowed.");
            foreach (var bad in new[] { null, "", "   ", "bad\0path", @"\\server\share\x1", "//server/share/x1", @"C:relative\x1", @"\rooted\without\drive", @"..\x1", "../x1" })
                TestAssert.True(!DsRuntimeReader.IsAllowedLocalRoot(bad), $"Non-local or relative X1 root '{bad ?? "<null>"}' must be rejected.");

            var baseOverlay = DsCacheSuite.BuildCanonicalOverlayFixture(overlayDir, x1Dir);
            DsManifestStore.SaveOverlay(Path.Combine(overlayDir, DsManifestStore.OverlayManifestFileName), baseOverlay);
            File.WriteAllBytes(Path.Combine(overlayDir, DsManifestStore.RuntimeLockFileName), []);

            var sel1 = new DsServerSelection(overlayDir, OverlayProgramSource.UnpackedDirectory, null, x1Dir);
            var relInspect = DsRuntimeReader.Inspect(sel1, checkProgramSource: false);
            TestAssert.True(relInspect.Ready && relInspect.Kind == DsRuntimeKind.Overlay &&
                string.Equals(relInspect.X1Root, Path.GetFullPath(x1Dir), StringComparison.OrdinalIgnoreCase),
                $"Valid explicit X1 root must pass DsRuntimeReader (err={relInspect.ErrorCode}: {relInspect.ErrorMessage}).");

            var selAbs = new DsServerSelection(overlayDir, OverlayProgramSource.UnpackedDirectory, null, absX1Dir);
            var absInspect = DsRuntimeReader.Inspect(selAbs, checkProgramSource: false);
            TestAssert.True(absInspect.Ready && absInspect.Kind == DsRuntimeKind.Overlay &&
                string.Equals(absInspect.X1Root, Path.GetFullPath(absX1Dir), StringComparison.OrdinalIgnoreCase),
                $"Explicit external X1 root must pass without mutating manifest (err={absInspect.ErrorCode}: {absInspect.ErrorMessage}).");

            var missingX1 = new DsServerSelection(overlayDir, OverlayProgramSource.UnpackedDirectory, null, Path.Combine(root, "missing-x1-dir"));
            var missingInspect = DsRuntimeReader.Inspect(missingX1, checkProgramSource: false);
            TestAssert.True(missingInspect.Ready && missingInspect.X1Root == x1Dir, "A missing configured root falls back to the manifest binding.");

            foreach (var rejectedRoot in new[] { @"\\server\share\x1", "//server/share/x1", @"C:relative\x1", @"\no-drive\x1" })
            {
                var badSel = new DsServerSelection(overlayDir, OverlayProgramSource.UnpackedDirectory, null, rejectedRoot);
                var result = DsRuntimeReader.Inspect(badSel, checkProgramSource: false);
                TestAssert.True(!result.Ready, $"X1 root '{rejectedRoot}' must fail inspection.");
                TestAssert.Equal("DS_RUNTIME_X1_MISSING", result.ErrorCode!,
                    $"X1 root '{rejectedRoot}' must report DS_RUNTIME_X1_MISSING.");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void R02U1_OverlayReadinessRequiresBoundX1Files()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-r02-u1-x1-");
        try
        {
            var extraction = root.CreateSubdirectory("extraction");
            var mount = extraction.CreateSubdirectory("Mount").FullName;
            var overlay = Path.Combine(root.FullName, "overlay");
            var manifest = DsCacheSuite.BuildCanonicalOverlayFixture(overlay, mount);
            DsManifestStore.SaveOverlay(Path.Combine(overlay, DsManifestStore.OverlayManifestFileName), manifest);
            File.WriteAllBytes(Path.Combine(overlay, DsManifestStore.RuntimeLockFileName), []);
            var store = new GamePackageStatus(PackageAvailability.Ready, "LocalDS", "LocalDS_Fixture",
                Path.Combine(root.FullName, "store"));
            var selection = new DsServerSelection(overlay, OverlayProgramSource.StorePackage, null, extraction.FullName);

            foreach (var path in new[] { extraction.FullName, mount, Path.Combine(mount, "deploy"), null })
            {
                var chosen = selection with { OverlayX1SourceRoot = path };
                var inspected = DsRuntimeReader.Inspect(chosen, storeStatusOverride: store);
                TestAssert.True(inspected.Ready && inspected.X1Root == mount,
                    $"The real Overlay content root resolves through '{path ?? "(manifest)"}' ({inspected.ErrorCode}).");
                var level = CampaignCatalog.BuiltIn.PlayableLevels.First(static l => l.SceneName == "w2_campsite");
                using var lease = AsarNexus.Probe.Core.Host.DsRuntimeLease.Acquire(chosen, level,
                    DsLeaseVerificationDepth.LaunchFastVerify, store);
                TestAssert.Equal(mount, lease.X1Root, "Lease and readiness use the same content root.");
            }

            var source = manifest.X1AnyRecords[0];
            using (var edited = File.OpenWrite(Path.Combine(mount, source.Path)))
                edited.SetLength(source.Bytes - 1);
            var staleSource = DsRuntimeReader.Inspect(selection, storeStatusOverride: store);
            TestAssert.True(!staleSource.Ready, "An explicit bound root is insufficient when the pinned source size has changed.");
            TestAssert.Equal("DS_RUNTIME_X1_SIZE_CHANGED", staleSource.ErrorCode, "Preflight and launch use the same size error.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void ForgeControlValidationKeys()
    {
        TestAssert.True(ForgeControlValidation.IsSupportedKey("x") && ForgeControlValidation.IsSupportedKey("9") &&
            ForgeControlValidation.IsSupportedKey("w"), "All single letters and digits are supported.");
        TestAssert.True(!ForgeControlValidation.IsSupportedKey("X") && !ForgeControlValidation.IsSupportedKey("xx") &&
            !ForgeControlValidation.IsSupportedKey("") && !ForgeControlValidation.IsSupportedKey(null) &&
            !ForgeControlValidation.IsSupportedKey("-"), "Uppercase, punctuation, and non-single keys are unsupported.");
    }

    private static void WorkerAndControlJsonContextsAotRoundtrip()
    {
        var sha = new string('a', 64);
        var created = new DateTimeOffset(2026, 11, 22, 8, 30, 0, TimeSpan.Zero);

        // 1. All 5 active WorkerJobRequest commands through WorkerJsonContext.
        var requests = new[]
        {
            new WorkerJobRequest("job-1", WorkerCommands.ConvertPc,
                ConvertPc: new(@"C:\X1Mount", @"C:\Cache", @"C:\Forge", "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe",
                    "English(US)", KeepRebuildData: true, AgentPipeName: "asarnexus-agent-pipe", InjectorDirectory: @"C:\Native", AllowReplace: true)),
            new WorkerJobRequest("job-2", WorkerCommands.BuildDsOverlay,
                BuildDs: new(@"C:\X1Mount", @"C:\DsOverlay", AllowReplace: false)),
            new WorkerJobRequest("job-3", WorkerCommands.BuildDsStandalone,
                BuildDs: new(@"C:\X1Mount", @"C:\DsStandalone", AllowReplace: true)),
            new WorkerJobRequest("job-5", WorkerCommands.VerifyCache,
                VerifyCache: new(WorkerVerifyKind.DsOverlay, @"C:\DsOverlay", Full: true, X1SourceRoot: @"C:\X1Mount")),
            new WorkerJobRequest("job-6", WorkerCommands.WgsSaves,
                WgsSave: new(WgsSaveAction.ControlsApply, @"C:\Backups", SaveLocationPath: @"C:\Wgs", SaveLocationId: "loc-1",
                    BackupId: "bk-1", BackupLabel: "pre-apply", RecoveryId: "rec-1", CacheIdentity: sha, PackageVersion: "1.194.6192.2",
                    Controls: new("revision", "x", "c", Overwrite: true))),
        };
        foreach (var req in requests)
        {
            var json = JsonSerializer.Serialize(req, WorkerJsonContext.Default.WorkerJobRequest);
            TestAssert.True(json.Contains($"\"command\":\"{req.Command}\"", StringComparison.Ordinal),
                $"Serialized WorkerJobRequest must emit camelCase command '{req.Command}'.");
            var parsed = JsonSerializer.Deserialize(json, WorkerJsonContext.Default.WorkerJobRequest);
            TestAssert.True(parsed is not null && parsed.JobId == req.JobId && parsed.Command == req.Command &&
                parsed.ProtocolVersion == req.ProtocolVersion,
                $"WorkerJobRequest '{req.Command}' failed header round-trip.");
            TestAssert.Equal(req.ConvertPc, parsed!.ConvertPc, "ConvertPc payload mismatch.");
            TestAssert.Equal(req.BuildDs, parsed.BuildDs, "BuildDs payload mismatch.");
            TestAssert.Equal(req.VerifyCache, parsed.VerifyCache, "VerifyCache payload mismatch.");
            TestAssert.Equal(req.WgsSave, parsed.WgsSave, "WgsSave payload mismatch.");
        }

        // 2. WorkerJobReply (success + error/cancelled), ConversionProgressFrame, WorkerCancelFrame.
        var wgsResult = new WgsSaveResult(
            WgsSaveAction.ControlsApply,
            [new SaveLocation("loc-1", @"C:\Wgs", ["default"], true, 3, 4096)],
            [new BackupSummary("bk-1", "Campaign", "Manual", created, 2, 2048)],
            [new SaveRecovery("rec-1", "loc-1", "bk-safe", "Pending")],
            @"C:\Backups",
            [],
            SelectedLocationId: "loc-1",
            CreatedBackupId: "bk-1",
            SafetyBackupId: "bk-safe",
            ControlsWrite: new ForgeControlWriteSummary("default", @"C:\Wgs\blob", @"C:\Backups", true, sha, sha, new("revision", "x", "c")));

        var replies = new[]
        {
            new WorkerJobReply("job-1", true, ConvertPc: new(@"C:\Cache", sha, "pkg", 19, 42, MenuOnlyUpdate: false)),
            new WorkerJobReply("job-2", true, DsBuild: new(DsRuntimeKind.Overlay, @"C:\DsOverlay", @"C:\DsOverlay\ds-overlay-manifest.json",
                @"C:\DsOverlay\payload", sha, 15, 317, 134_000_000L, 4096L, Warnings: ["Sample warning"], X1Root: @"C:\X1\Mount")),
            new WorkerJobReply("job-4", true, VerifyCache: new(WorkerVerifyKind.DsStandalone, @"C:\DsStandalone", true, true, 602, "g0", "OK")),
            new WorkerJobReply("job-5", true, WgsSave: wgsResult),
            new WorkerJobReply("job-6", false, Cancelled: true, Error: new ControlError("CANCELLED", "Stopped by user", "detail"), Message: "cancelled"),
        };
        foreach (var reply in replies)
        {
            var json = JsonSerializer.Serialize(reply, WorkerJsonContext.Default.WorkerJobReply);
            var parsed = JsonSerializer.Deserialize(json, WorkerJsonContext.Default.WorkerJobReply);
            TestAssert.True(parsed is not null && parsed.JobId == reply.JobId && parsed.Ok == reply.Ok &&
                parsed.Cancelled == reply.Cancelled && parsed.Error == reply.Error && parsed.Message == reply.Message,
                $"WorkerJobReply '{reply.JobId}' failed round-trip.");
            TestAssert.Equal(reply.ConvertPc, parsed!.ConvertPc, "WorkerConvertPcResult mismatch.");
            TestAssert.Equal(reply.VerifyCache, parsed.VerifyCache, "WorkerVerifyCacheResult mismatch.");
            if (reply.DsBuild is not null)
                TestAssert.True(parsed.DsBuild is not null && parsed.DsBuild.Kind == reply.DsBuild.Kind &&
                    parsed.DsBuild.X1Root == reply.DsBuild.X1Root &&
                    parsed.DsBuild.Warnings is ["Sample warning"] &&
                    !json.Contains("overlayManifest", StringComparison.OrdinalIgnoreCase) &&
                    !json.Contains("standaloneManifest", StringComparison.OrdinalIgnoreCase),
                    "WorkerDsBuildResult summary round-trip mismatch or unexpected manifest payload.");
            if (reply.WgsSave is not null)
                TestAssert.True(parsed.WgsSave is not null && parsed.WgsSave.Locations.Length == 1 &&
                    parsed.WgsSave.ControlsWrite == reply.WgsSave.ControlsWrite, "WgsSaveResult mismatch.");
        }

        var progress = new ConversionProgressFrame("job-2", "convert-scnr", 2, 4, 10, 285, 0.35, "w3_halsey", "Converting", IsIndeterminate: false);
        TestAssert.Equal(progress,
            JsonSerializer.Deserialize(JsonSerializer.Serialize(progress, WorkerJsonContext.Default.ConversionProgressFrame),
                WorkerJsonContext.Default.ConversionProgressFrame),
            "ConversionProgressFrame must round-trip.");

        var cancel = new WorkerCancelFrame("job-2", "user-requested");
        TestAssert.Equal(cancel,
            JsonSerializer.Deserialize(JsonSerializer.Serialize(cancel, WorkerJsonContext.Default.WorkerCancelFrame),
                WorkerJsonContext.Default.WorkerCancelFrame),
            "WorkerCancelFrame must round-trip.");

        // 3. ControlJsonContext round-trip for ForgeConversionCaptureRequest/Result and ForgeSliceRequest/Result.
        var captureReq = new ControlRequest("cap-1", ControlCommands.CaptureForgeConversionInputs,
            ConversionCapture: new ForgeConversionCaptureRequest(@"C:\Cache", ["sound/win/SFX/soundbank.pck"],
                CaptureNativeSchemas: true, CaptureSourceRegistry: true, CaptureExecutableSha256: true,
                StagedMaps: [new ForgeStagedMapInfo("__cms__/rtx/m.mapinfo", "campaign/meta/m.mapinfo", sha)],
                ActivateIfNotRunning: false));
        var captureReqParsed = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(captureReq, ControlJsonContext.Default.ControlRequest),
            ControlJsonContext.Default.ControlRequest);
        TestAssert.True(captureReqParsed is { ConversionCapture: not null } &&
            captureReqParsed.ConversionCapture.CacheRoot == @"C:\Cache" &&
            captureReqParsed.ConversionCapture.StagedMaps is [{ CachePath: "campaign/meta/m.mapinfo" }] &&
            captureReqParsed.ConversionCapture.AudioPackagePaths is ["sound/win/SFX/soundbank.pck"] &&
            !captureReqParsed.ConversionCapture.ActivateIfNotRunning,
            "ControlRequest with ForgeConversionCaptureRequest must round-trip.");

        var captureReply = new ControlReply("cap-1", true, ConversionCapture: new ForgeConversionCaptureResult(
            "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe", @"C:\Forge", sha, 123_456_789L,
            $"archive/converter/generated/native-schemas/{sha}.json", sha, 4200,
            [new ForgeSourceRegistrySlot(0, 158432u, 2, 0, [1, 2, 3, 4])],
            [new ForgeAudioHeaderSnapshot("sound/win/SFX/soundbank.pck", 500_000, 133_000_000, "archive/converter/generated/native-audio-tables/a.bin", sha, 4096)]));
        var captureReplyParsed = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(captureReply, ControlJsonContext.Default.ControlReply),
            ControlJsonContext.Default.ControlReply);
        TestAssert.True(captureReplyParsed is { ConversionCapture: { } capRes } &&
            capRes.NativeSchemaCount == 4200 && capRes.ExecutableLength == 123_456_789L &&
            capRes.SourceRegistrySlots is [{ Index: 0, MapId: 158432u, Modules: [1, 2, 3, 4] }] &&
            capRes.AudioHeaderSnapshots is [{ TableLength: 4096 }],
            "ControlReply with ForgeConversionCaptureResult must round-trip.");

        var sliceReq = new ControlRequest("slice-1", ControlCommands.ReadForgeSlice,
            ForgeSlice: new ForgeSliceRequest(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, @"C:\Cache\globals.module"));
        var sliceReqParsed = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(sliceReq, ControlJsonContext.Default.ControlRequest),
            ControlJsonContext.Default.ControlRequest);
        TestAssert.Equal(sliceReq.ForgeSlice, sliceReqParsed?.ForgeSlice, "ForgeSliceRequest with DestinationPath must round-trip.");

        var sliceReply = new ControlReply("slice-1", true,
            ForgeSlice: new ForgeSliceResult(ForgeSliceKind.PackageFile, 133_000_000UL, 987_654UL, [], @"C:\Cache\globals.module", 133_000_000L, sha));
        var sliceReplyParsed = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(sliceReply, ControlJsonContext.Default.ControlReply),
            ControlJsonContext.Default.ControlReply);
        TestAssert.True(sliceReplyParsed is { ForgeSlice: { } fs } && fs.WrittenPath == @"C:\Cache\globals.module" &&
            fs.LastWriteFileTime == 133_000_000L && fs.Sha256 == sha && fs.Length == 987_654UL && fs.Bytes.Length == 0,
            "ForgeSliceResult with WrittenPath must round-trip.");
    }

    private static async Task ForgeAgentConversionAndSliceOfflineGuards()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 1. IsAllowedBulkGlobalModulePath allowlist checks.
        foreach (var allowed in new[] { "globals.module", "globals-rtx-1.module", "deploy/pc/levels/globals-rtx-1.module", "deploy/any/globals-rtx-97230-1.module" })
            TestAssert.True(ForgeAgentActor.IsAllowedBulkGlobalModulePath(allowed), $"Allowlisted bulk global path '{allowed}' must pass.");
        foreach (var denied in new[]
        {
            null, "", "   ", "deploy/pc/levels/w3_halsey-rtx-1.module", "deploy/pc/levels/globals-rtx-1.bin",
            "other/pc/globals-rtx-1.module", "deploy/../globals-rtx-1.module", @"deploy\pc\globals-rtx-1.module",
            "/deploy/pc/globals-rtx-1.module", "C:/deploy/globals-rtx-1.module", "deploy/pc/globals_bad.module", "globals\0.module"
        })
            TestAssert.True(!ForgeAgentActor.IsAllowedBulkGlobalModulePath(denied), $"Disallowed bulk global path '{denied ?? "<null>"}' must fail.");

        // 2. ValidateSliceRequest direct checks.
        var tempDest = Path.Combine(Path.GetTempPath(), "asarnexus-bulk-slice.module");
        ForgeAgentActor.ValidateSliceRequest(new(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, tempDest));
        ForgeAgentActor.ValidateSliceRequest(new(ForgeSliceKind.PackageFile, "sound/win/SFX/soundbank.pck", 0, 256 * 1024, null));
        ForgeAgentActor.ValidateSliceRequest(new(ForgeSliceKind.ImageHeaders));
        ForgeAgentActor.ValidateSliceRequest(new(ForgeSliceKind.Exports, Offset: 0, Count: 64));
        ForgeAgentActor.ValidateSliceRequest(new(ForgeSliceKind.SourceRegistry, Offset: 18));

        foreach (var badSlice in new ForgeSliceRequest[]
        {
            new(ForgeSliceKind.PackageFile, "deploy/pc/levels/w3_halsey-rtx-1.module", 0, 65536, tempDest),
            new(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 16, 65536, tempDest),
            new(ForgeSliceKind.ImageHeaders, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, tempDest),
            new(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, "relative/out.module"),
            new(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, @"\\server\share\out.module"),
            new(ForgeSliceKind.PackageFile, "deploy/pc/levels/globals-rtx-1.module", 0, 65536, @"C:rel\out.module"),
            new(ForgeSliceKind.PackageFile, "../secret.bin", 0, 64, null),
            new(ForgeSliceKind.PackageFile, @"deploy\pc\x.module", 0, 64, null),
            new(ForgeSliceKind.PackageFile, "deploy/pc/x.module", 0, 0, null),
            new(ForgeSliceKind.PackageFile, "deploy/pc/x.module", 0, 256 * 1024 + 1, null),
            new(ForgeSliceKind.Exports, Offset: 0, Count: 0),
            new(ForgeSliceKind.Exports, Offset: 0, Count: 65),
            new(ForgeSliceKind.SourceRegistry, Offset: 19),
        })
        {
            var threw = false;
            try { ForgeAgentActor.ValidateSliceRequest(badSlice); }
            catch (ForgeOperationException ex)
            {
                TestAssert.Equal("FORGE_SLICE_INVALID", ex.Code, $"Invalid slice {badSlice} must fail with FORGE_SLICE_INVALID.");
                threw = true;
            }
            TestAssert.True(threw, $"Invalid slice {badSlice} must throw ForgeOperationException.");
        }

        // 3. Offline ForgeAgentActor command guards (rejected synchronously before StartOperation; never launches Forge).
        await using var actor = new ForgeAgentActor();
        var conn = Guid.NewGuid();
        var validCacheRoot = Path.GetFullPath(Path.GetTempPath());

        var nullSliceReply = await actor.RequestAsync(conn, new("s-null", ControlCommands.ReadForgeSlice, ForgeSlice: null));
        TestAssert.True(!nullSliceReply.Ok && nullSliceReply.Error?.Code == "FORGE_SLICE_INVALID", "Null ForgeSlice must fail.");

        var badBulkReply = await actor.RequestAsync(conn, new("s-bulk", ControlCommands.ReadForgeSlice,
            ForgeSlice: new(ForgeSliceKind.PackageFile, "deploy/pc/not-globals.module", 0, 65536, tempDest)));
        TestAssert.True(!badBulkReply.Ok && badBulkReply.Error?.Code == "FORGE_SLICE_INVALID", "Non-globals bulk slice must fail.");

        var nullCapReply = await actor.RequestAsync(conn, new("c-null", ControlCommands.CaptureForgeConversionInputs, ConversionCapture: null));
        TestAssert.True(!nullCapReply.Ok && nullCapReply.Error?.Code == "CONVERSION_CAPTURE_INVALID", "Null ConversionCapture must fail.");

        foreach (var badCache in new[] { "", "relative-cache", @"\\server\share\cache", @"C:relative\cache" })
        {
            var reply = await actor.RequestAsync(conn, new("c-path", ControlCommands.CaptureForgeConversionInputs,
                ConversionCapture: new(badCache, CaptureSourceRegistry: false)));
            TestAssert.True(!reply.Ok && reply.Error?.Code == "CONVERSION_CAPTURE_INVALID",
                $"Invalid CacheRoot '{badCache}' must fail with CONVERSION_CAPTURE_INVALID (got {reply.Error?.Code}).");
        }

        var badMapsReply = await actor.RequestAsync(conn, new("c-maps", ControlCommands.CaptureForgeConversionInputs,
            ConversionCapture: new(validCacheRoot, CaptureSourceRegistry: true, StagedMaps: [])));
        TestAssert.True(!badMapsReply.Ok && badMapsReply.Error?.Code == "CONVERSION_METADATA_INVALID",
            "CaptureSourceRegistry without 19 staged maps must fail with CONVERSION_METADATA_INVALID.");

        foreach (var badAudio in new[] { "sound/win/SFX/other.pck", "sound/win/../soundvoice.pck", "sound/win/bad lang!/soundvoice.pck" })
        {
            var reply = await actor.RequestAsync(conn, new("c-audio", ControlCommands.CaptureForgeConversionInputs,
                ConversionCapture: new(validCacheRoot, AudioPackagePaths: [badAudio], CaptureSourceRegistry: false)));
            TestAssert.True(!reply.Ok && reply.Error?.Code == "CONVERSION_AUDIO_PATH_INVALID",
                $"Invalid audio path '{badAudio}' must fail with CONVERSION_AUDIO_PATH_INVALID (got {reply.Error?.Code}).");
        }
    }
}
