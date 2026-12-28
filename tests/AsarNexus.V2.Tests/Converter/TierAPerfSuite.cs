using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.V2.Tests.Converter;

internal static class TierAPerfSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("TierAPerf", "PcReplacementRequiresConsentAndUnusedCache", PcReplacementRequiresConsentAndUnusedCache);
        registry.Add("TierAPerf", "PcModuleExactRemovalReuseCorruptionAndMenuUpdate", PcModuleExactRemovalReuseCorruptionAndMenuUpdate);
        registry.Add("TierAPerf", "AssetBlockCountsExactAndCorruptFallback", AssetBlockCountsExactAndCorruptFallback);
        registry.Add("TierAPerf", "ModuleWriterSinglePassPathsByteForByteParity", ModuleWriterSinglePassPathsByteForByteParity);
        registry.Add("TierAPerf", "ConversionStageProgressAndModuleReuseStoreConcurrency", ConversionStageProgressAndModuleReuseStoreConcurrency);
        registry.Add("TierAPerf", "AppContainerChildAclHealingAndReleaseCaptureContract", AppContainerChildAclHealingAndReleaseCaptureContract);
    }

    private static Task PcReplacementRequiresConsentAndUnusedCache() => WithTempDirAsync("pc-replace", async root =>
    {
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "AppxManifest.xml"),
            """<Package xmlns="http://schemas.microsoft.com/appx/2010/manifest"><Identity Name="Halo5-Guardians" Version="1.1.31695.21" ProcessorArchitecture="x64" /></Package>""");
        var cache = Path.Combine(root, "cache");
        SnapshotPublisher.Initialize(cache);
        var pointer = Paths.Child(cache, "playable.json");
        var oldId = new string('a', 64);
        Paths.AtomicJson(pointer, new PlayablePointerRecord(oldId), ConverterJsonContext.Default.PlayablePointerRecord);
        var sentinel = Path.Combine(cache, "keep.txt");
        File.WriteAllText(sentinel, "not a generated resource");
        var input = new ConverterInput(SourceRoot: source, CacheRoot: cache);
        var converter = new SourceCacheConverter();

        async Task<string> Rejection(ConverterInput request)
        {
            try
            {
                // The real converter must reject before indexing or contacting Forge.
                await converter.RunAsync(request, null!, null, "test", _ => { }, CancellationToken.None);
                throw new InvalidOperationException("Expected conversion rejection.");
            }
            catch (CoreFailure ex) { return ex.Code; }
        }

        TestAssert.Equal("CACHE_REPLACE_REQUIRED", await Rejection(input), "Existing published resources require consent.");
        using var process = Process.GetCurrentProcess();
        CampaignCacheUsage.Record(cache, oldId, process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc());
        TestAssert.Equal("CACHE_IN_USE", await Rejection(input with { AllowReplace = true }), "Consent cannot replace live resources.");
        TestAssert.Equal(oldId, ContentStore.ReadJson(cache, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096).Id,
            "Rejected rebuild must leave the published pointer untouched.");
        TestAssert.Equal("not a generated resource", File.ReadAllText(sentinel), "Rejected rebuild must not delete unrelated files.");
    });

    // T-PC1: ModuleAssembly no longer reads/writes conversion-checkpoints/modules.json;
    // ModuleReuseStore (interrupt/retry, receipt hit, missing receipt, same-length corruption),
    // explicit full rebuild, no watermark, MenuCacheUpdate.ReplaceUi, and active retention.
    private static void PcModuleExactRemovalReuseCorruptionAndMenuUpdate() => WithTempDir("t-pc1", root =>
    {
        var cacheRoot = Path.Combine(root, "pc-cache");
        SnapshotPublisher.Initialize(cacheRoot);

        // Pre-plant a legacy modules.json sentinel — must be naturally ignored (never read, rewritten, or deleted).
        var legacyModulesCheckpoint = Paths.Child(cacheRoot, "conversion-checkpoints/modules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyModulesCheckpoint)!);
        var legacySentinelBytes = Encoding.UTF8.GetBytes("""{"Format":1,"Stage":"modules","State":"LegacySentinel"}""");
        File.WriteAllBytes(legacyModulesCheckpoint, legacySentinelBytes);

        var key = ContentStore.Hash(Encoding.UTF8.GetBytes("t-pc1-module-key-0"));
        var rel = $"campaign/modules/{key.ToLowerInvariant()}/w1_mission.module";
        var orig = "deploy/pc/levels/w1_mission.module";
        var fullPath = SafePaths.Child(cacheRoot, rel);
        var receiptFull = SafePaths.Child(cacheRoot, ModuleReuseStore.ReceiptPath(key));

        // 1) Mid-module interruption leaves no receipt; retry generates cleanly and writes receipt.
        var store = new ModuleReuseStore(cacheRoot);
        var genCount = 0;
        var cancelled = false;
        try
        {
            _ = store.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false, () =>
            {
                genCount++;
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, [0x4D, 0x4F, 0x48, 0x44]); // Partial aborted output
                throw new OperationCanceledException("Simulated mid-module interrupt.");
            }, CancellationToken.None);
        }
        catch (OperationCanceledException) { cancelled = true; }
        TestAssert.True(cancelled && genCount == 1 && !File.Exists(receiptFull),
            "Interrupted module build must not persist a receipt.");

        var (builtMod, reusedOnRetry) = store.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false, () =>
        {
            genCount++;
            return WriteTinyModule(fullPath, seed: 901);
        }, CancellationToken.None);
        TestAssert.True(!reusedOnRetry && genCount == 2 && File.Exists(receiptFull),
            "Retry after interrupted module build must generate cleanly and write receipt.");

        // 2) Receipt hit skips regeneration.
        var (hitMod, reusedOnHit) = store.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false,
            () => throw new InvalidOperationException("Receipt hit must not invoke generator."),
            CancellationToken.None);
        TestAssert.True(reusedOnHit && hitMod.Verified.Sha256 == builtMod.Verified.Sha256,
            "Valid receipt + verified module bytes must reuse without regeneration.");

        // 3) Same-length byte corruption inside existing module rejects reuse and rebuilds cleanly.
        var bytes = File.ReadAllBytes(fullPath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(fullPath, bytes);
        var (rebuiltMod, reusedOnCorrupt) = store.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false, () =>
        {
            genCount++;
            return WriteTinyModule(fullPath, seed: 902);
        }, CancellationToken.None);
        TestAssert.True(!reusedOnCorrupt && genCount == 3 && rebuiltMod.Verified.Sha256 != builtMod.Verified.Sha256,
            "Same-length byte corruption must reject reuse via full SHA-256 and rebuild module.");
        var (_, reusedAfterRebuild) = store.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false,
            () => throw new InvalidOperationException("Updated receipt must hit on next pass."),
            CancellationToken.None);
        TestAssert.True(reusedAfterRebuild, "Updated receipt must hit after corruption rebuild.");

        // 4) Only the current verified receipt permits reuse. A legacy receipt or a
        // published snapshot is not an alternate resume protocol.
        var menuBytes = Encoding.UTF8.GetBytes("old-menu-artwork");
        var menuRel = $"campaign/modules/{new string('9', 64)}/h5solo-menu.module";
        Directory.CreateDirectory(Path.GetDirectoryName(SafePaths.Child(cacheRoot, menuRel))!);
        File.WriteAllBytes(SafePaths.Child(cacheRoot, menuRel), menuBytes);
        var menuFile = new SnapshotFile(MenuCacheUpdate.ArtworkPath, menuRel, menuBytes.Length, ContentStore.Hash(menuBytes), "Module", "campaign");
        var campFile = new SnapshotFile(orig, rel, rebuiltMod.Verified.Bytes, rebuiltMod.Verified.Sha256, "Module", "campaign");
        var manifest = new SnapshotManifest(2, "campaign", "English(US)", key, SnapshotRepository.Rules,
            "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe", key, key,
            [campFile, menuFile],
            [],
            [
                new SnapshotConfiguration("menu", "runtime/inputs/menu/old.bin", 4, key),
                new SnapshotConfiguration("ui", "runtime/inputs/ui/old.bin", 4, key),
                new SnapshotConfiguration("movie", "runtime/inputs/movie/keep.bin", 4, key),
            ],
            Complete: true,
            Import: new("source-generated", "runtime/inputs/conversion-proofs/p.json", key));
        var snap = ContentStore.WriteJson(cacheRoot, "runtime/inputs/playable-manifests", manifest, ConverterJsonContext.Default.SnapshotManifest);
        Paths.AtomicJson(SafePaths.Child(cacheRoot, "playable.json"), new PlayablePointerRecord(snap.Id), ConverterJsonContext.Default.PlayablePointerRecord);

        File.Delete(receiptFull);
        InputFiles.Write(cacheRoot, InputFiles.PathFor("module-checkpoints", key),
            JsonSerializer.SerializeToUtf8Bytes(rebuiltMod, ConverterJsonContext.Default.AssembledModule));
        var (_, reusedWithoutReceipt) = new ModuleReuseStore(cacheRoot).GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false,
            () => { genCount++; return WriteTinyModule(fullPath, seed: 902); }, CancellationToken.None);
        TestAssert.True(!reusedWithoutReceipt && genCount == 4 && File.Exists(receiptFull),
            "Missing current receipt must regenerate, not fall back to a legacy checkpoint or published snapshot.");

        // Confirmed rebuild must run the generator even with a valid receipt and published manifest.
        var forcedStore = new ModuleReuseStore(cacheRoot, rebuild: true);
        var (forced, forcedReused) = forcedStore.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false,
            () => { genCount++; return WriteTinyModule(fullPath, seed: 902); }, CancellationToken.None);
        TestAssert.True(!forcedReused && genCount == 5 && forced.Verified.Sha256 == rebuiltMod.Verified.Sha256,
            "Confirmed rebuild regenerates a module instead of reusing old bytes.");
        TestAssert.Equal(snap.Id, ContentStore.ReadJson(cacheRoot, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096).Id,
            "Module generation alone must not replace the published pointer.");

        // 5) MenuCacheUpdate.ReplaceUi updates ONLY menu artwork + menu/ui configs while preserving campaign modules & movie config.
        var newMenuRel = $"campaign/modules/{new string('8', 64)}/h5solo-menu.module";
        var newMenuFile = new SnapshotFile(MenuCacheUpdate.ArtworkPath, newMenuRel, 32, new string('E', 64), "Module", "campaign");
        var updatedManifest = MenuCacheUpdate.ReplaceUi(manifest, newMenuFile,
        [
            new SnapshotConfiguration("menu", "runtime/inputs/menu/new.bin", 8, new string('1', 64)),
            new SnapshotConfiguration("ui", "runtime/inputs/ui/new.bin", 8, new string('2', 64)),
        ]);
        TestAssert.True(updatedManifest.Files.Length == 2 &&
            updatedManifest.Files[0] == campFile &&
            updatedManifest.Files[1] == newMenuFile &&
            updatedManifest.Configurations.Single(c => c.Kind == "menu").CachePath == "runtime/inputs/menu/new.bin" &&
            updatedManifest.Configurations.Single(c => c.Kind == "ui").CachePath == "runtime/inputs/ui/new.bin" &&
            updatedManifest.Configurations.Single(c => c.Kind == "movie").CachePath == "runtime/inputs/movie/keep.bin",
            "MenuCacheUpdate.ReplaceUi must update only menu artwork and menu/ui configs without altering campaign modules.");
        var badUiEx = AssertThrows<CoreFailure>(
            () => _ = MenuCacheUpdate.ReplaceUi(manifest, campFile, [new SnapshotConfiguration("menu", "a", 1, "b")]),
            "ReplaceUi must reject non-menu artwork replacement.");
        TestAssert.Equal("CAMPAIGN_UI_UPDATE_INVALID", badUiEx.Code, "Invalid UI update error code mismatch.");

        // 6) Active retention keeps active modules, and legacy modules.json sentinel stays untouched (no scan/migration).
        _ = CampaignOutputRetention.Collect(cacheRoot, snap.Id, manifest);
        TestAssert.True(File.Exists(fullPath) && File.Exists(SafePaths.Child(cacheRoot, menuRel)),
            "Active retention must keep published campaign and menu modules.");
        TestAssert.True(File.Exists(legacyModulesCheckpoint) &&
            File.ReadAllBytes(legacyModulesCheckpoint).SequenceEqual(legacySentinelBytes),
            "Pre-existing legacy conversion-checkpoints/modules.json must be naturally ignored without migration or modification.");

        // 7) Fresh module generation does not create any cursor.
        var freshRoot = Path.Combine(root, "fresh-cache");
        SnapshotPublisher.Initialize(freshRoot);
        var freshStore = new ModuleReuseStore(freshRoot);
        _ = freshStore.GetOrWrite(key, orig, rel, ["w1_campsite"], shared: false,
            () => WriteTinyModule(SafePaths.Child(freshRoot, rel), seed: 903), CancellationToken.None);
        TestAssert.True(!File.Exists(Paths.Child(freshRoot, "conversion-checkpoints/assets.json")),
            "Fresh cache must not persist an asset watermark.");
        TestAssert.True(!File.Exists(Paths.Child(freshRoot, "conversion-checkpoints/modules.json")),
            "Fresh cache must never create conversion-checkpoints/modules.json.");
    });

    private static void AssetBlockCountsExactAndCorruptFallback() => WithTempDir("block-counts", root =>
    {
        TestAssert.Equal(0, AssetBlockCounts.CountBlocks(ReadOnlySpan<byte>.Empty), "Empty span must count 0 blocks.");
        TestAssert.Equal(1, AssetBlockCounts.CountBlocks(new byte[37]), "Small raw payload must count 1 block.");
        TestAssert.Equal(1, AssetBlockCounts.CountBlocks(new byte[ModuleWriter.PieceBytes]), "Exact 4 MiB raw payload must count 1 block.");
        TestAssert.Equal(2, AssetBlockCounts.CountBlocks(new byte[ModuleWriter.PieceBytes + 1]), "> 4 MiB raw payload must count 2 blocks.");

        TestAssert.Equal(1, AssetBlockCounts.CountBlocks(BuildUcshPayload(96, 0, 0, seed: 1)), "Header-only ucsh must count 1 block.");
        TestAssert.Equal(3, AssetBlockCounts.CountBlocks(BuildUcshPayload(96, 1024, 2048, seed: 2)), "Header+Data+Resource ucsh must count 3 blocks.");
        TestAssert.Equal(5, AssetBlockCounts.CountBlocks(BuildUcshPayload(96, ModuleWriter.PieceBytes + 17, ModuleWriter.PieceBytes + 33, seed: 3)),
            "Header + >4MiB Data + >4MiB Resource ucsh must count 5 blocks.");

        var malformedUcsh = new byte[200];
        "ucsh"u8.CopyTo(malformedUcsh);
        W(malformedUcsh, 60, 96u); W(malformedUcsh, 64, 10u); W(malformedUcsh, 68, 10u);
        TestAssert.Equal(1, AssetBlockCounts.CountBlocks(malformedUcsh), "Malformed ucsh lengths must fall back to raw block count.");

        var batchKey = new string('a', 64);
        (int Item, int BlockCount)[] entries = [(0, 1), (4, 5), (9, 0)];
        AssetBlockCounts.Write(root, batchKey, entries);
        AssetBlockCounts.Write(root, batchKey, entries);

        var roundTripped = AssetBlockCounts.TryRead(root, batchKey);
        TestAssert.True(roundTripped is { Count: 3 } && roundTripped[0] == 1 && roundTripped[4] == 5 && roundTripped[9] == 0,
            "AssetBlockCounts.Write + TryRead must round-trip all entries.");

        var binPath = SafePaths.Child(root, InputFiles.PathFor(AssetBlockCounts.Folder, batchKey, ".bin"));
        var original = File.ReadAllBytes(binPath);
        foreach (var flipIndex in new[] { 12, original.Length - 1 })
        {
            var corrupt = (byte[])original.Clone();
            corrupt[flipIndex] ^= 0x01;
            File.WriteAllBytes(binPath, corrupt);
            TestAssert.True(AssetBlockCounts.TryRead(root, batchKey) is null,
                $"1-byte flip at offset {flipIndex} must make TryRead return null without throwing.");
        }
        TestAssert.True(AssetBlockCounts.TryRead(root, "not-a-valid-hex-key") is null, "Invalid key must return null cleanly.");
    });

    private static void ModuleWriterSinglePassPathsByteForByteParity() => WithTempDir("module-parity", root =>
    {
        var tag0 = BuildUcshPayload(96, 96 * 1024, 32 * 1024, seed: 101);
        var tag1 = BuildUcshPayload(96, 128 * 1024, 0, seed: 202);
        var tag2 = BuildUcshPayload(96, 64 * 1024, 16 * 1024, seed: 303);

        // Multi-chunk raw resources mixing compressible & incompressible pieces (raw6 > 16 MiB exercises WriteLargeAsset).
        var raw5 = new byte[ModuleWriter.PieceBytes + 256 * 1024];
        FillCompressible(raw5.AsSpan(0, ModuleWriter.PieceBytes), 0x3A);
        new Random(505).NextBytes(raw5.AsSpan(ModuleWriter.PieceBytes));

        var raw6 = new byte[4 * ModuleWriter.PieceBytes + 64 * 1024];
        FillCompressible(raw6.AsSpan(0, 4 * ModuleWriter.PieceBytes), 0x5C);
        new Random(606).NextBytes(raw6.AsSpan(4 * ModuleWriter.PieceBytes));

        var manifestLogical = new byte[64 * 4];
        for (var i = 0; i < 64; i++) W(manifestLogical, i * 4, 0x1000u + (uint)i);
        var manifestStored = CompressZlib(manifestLogical);
        TestAssert.True(manifestStored.Length < manifestLogical.Length, "Synthetic loadmanifest must compress cleanly.");

        int[] exactCounts =
        [
            AssetBlockCounts.CountBlocks(tag0), AssetBlockCounts.CountBlocks(tag1), 0, 0,
            AssetBlockCounts.CountBlocks(tag2), AssetBlockCounts.CountBlocks(raw5), AssetBlockCounts.CountBlocks(raw6), 0,
        ];
        TestAssert.Equal(15, exactCounts.Sum(), "Synthetic layout exact block count sum must be 15.");

        ModuleWriteLayout BuildLayout(Func<int, int> hint)
        {
            using var strings = new MemoryStream();
            int AddString(string value) { var off = checked((int)strings.Position); strings.Write(Encoding.UTF8.GetBytes(value)); strings.WriteByte(0); return off; }
            var header = new byte[56];
            "mohd"u8.CopyTo(header); W(header, 4, 27u);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), 0x1122334455667788ul);
            W(header, 20, (uint)(manifestLogical.Length / 4));

            var entries = new ModuleWriteEntry[]
            {
                new(MakeEntryRow(AddString("tags/alpha.bitm"), -1, 1, 0, "bitm", 0x1001u, 0xA001ul, tag0.Length), () => new(tag0), hint(0)),
                new(MakeEntryRow(AddString("tags/beta.bitm"), -1, 1, 1, "bitm", 0x1002u, 0xA002ul, tag1.Length), () => new(tag1), hint(1)),
                new(MakeEntryRow(AddString("tags/stripped.null"), -1, 0, 0, "null", 0x1003u, 0xA003ul, 0), static () => null, hint(2)),
                new(MakeManifestRow(AddString("loadmanifest"), manifestStored.Length, manifestLogical.Length), () => new(manifestLogical, manifestStored), hint(3)),
                new(MakeEntryRow(AddString("tags/gamma.bitm"), -1, 1, 2, "bitm", 0x1004u, 0xA004ul, tag2.Length), () => new(tag2, RehashAsset: true), hint(4)),
                new(MakeEntryRow(AddString("res/alpha_res"), 0, 0, 0, "raw ", 0x2001u, 0xB001ul, raw5.Length), () => new(raw5), hint(5)),
                new(MakeEntryRow(AddString("res/beta_large"), 1, 0, 0, "raw ", 0x2002u, 0xB002ul, raw6.Length), () => new(raw6), hint(6)),
                new(MakeEntryRow(AddString("res/stripped_res"), 4, 0, 0, "raw ", 0x2003u, 0xB003ul, 0), static () => null, hint(7)),
            };
            return new ModuleWriteLayout(header, entries, strings.ToArray(), [5, 6, 7], ResourceBoundary: 5);
        }

        string pathB = Path.Combine(root, "baseline-path-b.module"), pathADirect = Path.Combine(root, "path-a-direct.module");
        string pathAReadback = Path.Combine(root, "path-a-readback.module"), pathARelocOver = Path.Combine(root, "path-a-reloc-over.module");
        var pathARelocUnder = Path.Combine(root, "path-a-reloc-under.module");
        bool directRelocated = false, relocOverTriggered = false, relocUnderTriggered = false;

        var resB = ModuleWriter.WriteWithWorkers(pathB, BuildLayout(_ => -1), compressionWorkers: 1, verifyReadback: true);
        var resADirect = ModuleWriter.WriteWithWorkers(pathADirect, BuildLayout(i => exactCounts[i]), compressionWorkers: 4,
            progress: p => { if (p.Stage.StartsWith("Relocating", StringComparison.Ordinal)) directRelocated = true; }, verifyReadback: false);
        var resAReadback = ModuleWriter.WriteWithWorkers(pathAReadback, BuildLayout(i => exactCounts[i]), compressionWorkers: 4,
            progress: p => { if (p.Stage.StartsWith("Relocating", StringComparison.Ordinal)) directRelocated = true; }, verifyReadback: true);
        var resARelocOver = ModuleWriter.WriteWithWorkers(pathARelocOver, BuildLayout(i => i == 0 ? exactCounts[i] + 2 : exactCounts[i]), compressionWorkers: 4,
            progress: p => { if (p.Stage.StartsWith("Relocating", StringComparison.Ordinal)) relocOverTriggered = true; }, verifyReadback: true);
        var resARelocUnder = ModuleWriter.WriteWithWorkers(pathARelocUnder, BuildLayout(i => i == 0 ? exactCounts[i] - 2 : exactCounts[i]), compressionWorkers: 4,
            progress: p => { if (p.Stage.StartsWith("Relocating", StringComparison.Ordinal)) relocUnderTriggered = true; }, verifyReadback: true);

        TestAssert.True(!directRelocated && relocOverTriggered && relocUnderTriggered,
            "Exact-hint Path A must not relocate; over- and under-reserved mismatched hints must trigger .reloc.tmp fallback.");
        TestAssert.True(resB.Blocks == 15 && resB.VerifiedPayloads == 6 && resB.Entries == 8, "Baseline counts mismatch.");

        var bytesB = File.ReadAllBytes(pathB);
        TestAssert.Equal(Convert.ToHexString(SHA256.HashData(bytesB)), resB.Sha256, "Baseline digest must match bytes.");
        foreach (var (label, res, path) in new[]
        {
            ("Path A Direct", resADirect, pathADirect),
            ("Path A Direct + Readback", resAReadback, pathAReadback),
            ("Path A Mismatched-Hint Over", resARelocOver, pathARelocOver),
            ("Path A Mismatched-Hint Under", resARelocUnder, pathARelocUnder),
        })
        {
            TestAssert.Equal(resB, res, $"{label}: ModuleWriteResult must match Baseline Path B.");
            TestAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytesB), $"{label}: bytes must be 100% identical to Baseline.");
        }
        TestAssert.Equal(0, Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length, "Zero leftover .tmp files allowed.");
    });

    private static Task ConversionStageProgressAndModuleReuseStoreConcurrency() => WithTempDirAsync("concurrency", async root =>
    {
        const int workerCount = 8;
        int inCallback = 0, overlaps = 0, callbackCount = 0;
        ConversionProgress? lastObserved = null;
        var stageProgress = new ConversionStageProgress("tier-a-job", value =>
        {
            if (Interlocked.Increment(ref inCallback) != 1) Interlocked.Increment(ref overlaps);
            try
            {
                if ((Interlocked.Increment(ref callbackCount) & 7) == 0) Thread.SpinWait(50);
                lastObserved = value;
            }
            finally { Interlocked.Decrement(ref inCallback); }
        }, uiOnly: true);

        using (var start = new Barrier(workerCount))
            await Task.WhenAll(Enumerable.Range(0, workerCount).Select(tid => Task.Run(() =>
            {
                start.SignalAndWait();
                var stages = new[] { ConversionStage.Dependencies, ConversionStage.Inputs, ConversionStage.Shaders, ConversionStage.Audio };
                for (var i = 0; i < 40; i++)
                {
                    if ((i & 7) == 0) stageProgress.Begin(stages[(tid + i) % stages.Length], "Checking indexed files", 2);
                    if ((i & 7) == 2) stageProgress.Step(1, "Preparing campaign audio");
                    if (tid == 0 && i == 10) stageProgress.UseFullConversion();
                    stageProgress.Report(new("tier-a-job", "Checking indexed files", i, 40, OverallCompleted: i, OverallTotal: 40));
                    if ((i & 15) == 15) stageProgress.Complete();
                }
            }))).ConfigureAwait(false);

        stageProgress.UseFullConversion();
        stageProgress.Begin(ConversionStage.Publication, "Publishing snapshot", 1);
        stageProgress.Complete();
        TestAssert.Equal(0, overlaps, "ConversionStageProgress callbacks must be strictly serialized.");
        TestAssert.True(callbackCount >= workerCount * 40 && lastObserved is { Stage: 10, Stages: 10, StageCompleted: 1, StageTotal: 1, StageIndeterminate: false },
            "ConversionStageProgress must deliver clean final completion state.");

        var cacheRoot = Path.Combine(root, "reuse-cache");
        SnapshotPublisher.Initialize(cacheRoot);
        var keys = Enumerable.Range(0, workerCount).Select(i => ContentStore.Hash(Encoding.UTF8.GetBytes($"reuse-key-{i}"))).ToArray();
        var relPaths = keys.Select((k, i) => $"campaign/modules/{k.ToLowerInvariant()}/mod_{i}.module").ToArray();
        var origPaths = Enumerable.Range(0, workerCount).Select(i => $"deploy/pc/levels/mod_{i}.module").ToArray();

        // Seed one complete module through the current receipt path.
        var reuseStore = new ModuleReuseStore(cacheRoot);
        _ = reuseStore.GetOrWrite(keys[0], origPaths[0], relPaths[0], ["w1_campsite"], shared: false,
            () => WriteTinyModule(SafePaths.Child(cacheRoot, relPaths[0]), seed: 700), CancellationToken.None);

        var genCounts = new int[workerCount];
        var wave1Reused = new bool[workerCount];
        using (var b1 = new Barrier(workerCount))
            await Task.WhenAll(Enumerable.Range(0, workerCount).Select(i => Task.Run(() =>
            {
                b1.SignalAndWait();
                wave1Reused[i] = reuseStore.GetOrWrite(keys[i], origPaths[i], relPaths[i], ["w1_campsite"], shared: false, () =>
                {
                    Interlocked.Increment(ref genCounts[i]);
                    return WriteTinyModule(SafePaths.Child(cacheRoot, relPaths[i]), seed: 700 + i);
                }, CancellationToken.None).Reused;
            }))).ConfigureAwait(false);

        TestAssert.True(wave1Reused[0] && genCounts[0] == 0 && wave1Reused.Skip(1).All(static r => !r) && genCounts.Skip(1).All(static c => c == 1),
            "Wave 1 must reuse the verified receipt for key 0 and generate keys 1..7 once each.");

        var wave2Reused = new bool[workerCount];
        using (var b2 = new Barrier(workerCount))
            await Task.WhenAll(Enumerable.Range(0, workerCount).Select(i => Task.Run(() =>
            {
                b2.SignalAndWait();
                wave2Reused[i] = reuseStore.GetOrWrite(keys[i], origPaths[i], relPaths[i], ["w1_campsite"], shared: false,
                    () => { Interlocked.Increment(ref genCounts[i]); throw new InvalidOperationException("Unexpected wave 2 rebuild."); },
                    CancellationToken.None).Reused;
            }))).ConfigureAwait(false);

        TestAssert.True(wave2Reused.All(static r => r) && genCounts[0] == 0 && genCounts.Skip(1).All(static c => c == 1),
            "Wave 2 must reuse all 8 saved receipts concurrently with zero regenerations.");
        TestAssert.Equal(0, Directory.GetFiles(cacheRoot, "*.tmp", SearchOption.AllDirectories).Length, "Zero leftover .tmp files.");
    });

    private static async Task AppContainerChildAclHealingAndReleaseCaptureContract()
    {
        TestAssert.True(!new WorkerConvertPcRequest("src", "cache").KeepRebuildData &&
            !new PcConversionOptions("src", "cache").KeepRebuildData && !new ConverterInput().KeepRebuildData,
            "KeepRebuildData must default to false across worker and converter contracts.");

        var defaultRelease = new ForgeReleaseCaptureRequest(4242, 133800000000000000L);
        TestAssert.Equal(10000, defaultRelease.GracefulTimeoutMs, "ForgeReleaseCaptureRequest default timeout must be 10000ms.");
        var releaseJson = JsonSerializer.SerializeToUtf8Bytes(defaultRelease, ControlJsonContext.Default.ForgeReleaseCaptureRequest);
        TestAssert.Equal(defaultRelease, JsonSerializer.Deserialize(releaseJson, ControlJsonContext.Default.ForgeReleaseCaptureRequest),
            "ForgeReleaseCaptureRequest must round-trip via ControlJsonContext.");

        var ctrlReq = new ControlRequest("rel-1", ControlCommands.ReleaseConversionForge,
            ReleaseConversionForge: new(7777, 133812345678900000L, 6500));
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, ctrlReq, ControlJsonContext.Default.ControlRequest);
        TestAssert.Equal(ctrlReq, DuplexControlProtocol.Decode(frame.AsSpan(DuplexFrameHeader.Size), ControlJsonContext.Default.ControlRequest),
            "ControlRequest(ReleaseConversionForge) must round-trip via DuplexControlProtocol.");

        var captureRes = new ForgeConversionCaptureResult("Pkg", "C:/Fake", null, 100, null, null, 0, [], [],
            ActivatedByCapture: true, CapturedForgePid: 7777, CapturedForgeCreationFileTime: 133812345678900000L);
        var capDecoded = JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(captureRes, ControlJsonContext.Default.ForgeConversionCaptureResult),
            ControlJsonContext.Default.ForgeConversionCaptureResult);
        TestAssert.True(capDecoded is { ActivatedByCapture: true, CapturedForgePid: 7777, CapturedForgeCreationFileTime: 133812345678900000L },
            "ForgeConversionCaptureResult trailing ownership fields must round-trip cleanly.");

        if (!OperatingSystem.IsWindows()) return;

        var temp = Directory.CreateTempSubdirectory("asarnexus-tier-a-acl-").FullName;
        var junctionPath = Path.Combine(temp, "cache", "campaign", "outside-junction");
        try
        {
            string cache = Path.Combine(temp, "cache"), outside = Path.Combine(temp, "outside");
            string campSub = Path.Combine(cache, "campaign", "modules", "sub"), inputSub = Path.Combine(cache, "runtime", "inputs", "nested");
            Directory.CreateDirectory(campSub); Directory.CreateDirectory(Path.Combine(cache, "base"));
            Directory.CreateDirectory(inputSub); Directory.CreateDirectory(outside);

            var forgeSid = AppContainerSecurity.DeriveForgeSid();
            AppContainerSecurity.EnsureCacheDirectoriesReadable(cache, forgeSid);

            string srcCamp = Path.Combine(outside, "moved-campaign.module"), srcInput = Path.Combine(outside, "moved-input.bin");
            var outsideUntouched = Path.Combine(outside, "untouched.bin");
            File.WriteAllBytes(srcCamp, [1, 2, 3, 4]); File.WriteAllBytes(srcInput, [5, 6, 7, 8]); File.WriteAllBytes(outsideUntouched, [9, 10, 11, 12]);

            string movedCamp = Path.Combine(campSub, "moved-campaign.module"), movedInput = Path.Combine(inputSub, "moved-input.bin");
            File.Move(srcCamp, movedCamp);
            File.Move(srcInput, movedInput);
            CreateJunction(junctionPath, outside);

            TestAssert.True(!HasAllowReadAce(movedCamp, forgeSid) && !HasAllowReadAce(movedInput, forgeSid) && !HasAllowReadAce(outsideUntouched, forgeSid),
                "Same-volume moved files and outside sentinel must lack Forge Read ACE prior to healing.");

            AppContainerSecurity.EnsureCacheDirectoriesReadable(cache, forgeSid);
            TestAssert.True(HasAllowReadAce(movedCamp, forgeSid), "Healer must add Forge Read ACE on campaign/ child file.");
            TestAssert.True(HasAllowReadAce(movedInput, forgeSid), "Healer must add Forge Read ACE on runtime/inputs/ child file.");
            TestAssert.True(!HasAllowReadAce(outsideUntouched, forgeSid), "Healer must not follow reparse points outside cache.");
        }
        finally
        {
            if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false);
            Directory.Delete(temp, recursive: true);
        }

        await using var agent = new ForgeAgentActor();
        var client = Guid.NewGuid();
        using var self = Process.GetCurrentProcess();
        var selfCreation = self.StartTime.ToUniversalTime().ToFileTimeUtc();

        var noopOwned = await agent.RequestAsync(client, new ControlRequest("rel-noop-self", ControlCommands.ReleaseConversionForge,
            ReleaseConversionForge: new(self.Id, selfCreation, 5000))).ConfigureAwait(false);
        TestAssert.True(noopOwned is { Ok: true, Outcome: CommandOutcomeKind.Applied, Agent: { Phase: "Detached", OperationActive: false } },
            "ReleaseConversionForge without capture-owned Forge must return Applied no-op without touching unmatched process.");
        var noopNull = await agent.RequestAsync(client, new ControlRequest("rel-noop-null", ControlCommands.ReleaseConversionForge)).ConfigureAwait(false);
        TestAssert.True(noopNull is { Ok: true, Outcome: CommandOutcomeKind.Applied, Agent: { Phase: "Detached", OperationActive: false } },
            "ReleaseConversionForge with null payload must return Applied no-op.");
    }

    private static byte[] BuildUcshPayload(int headerSize, int dataSize, int resourceSize, int seed)
    {
        var bytes = new byte[checked(headerSize + dataSize + resourceSize)];
        "ucsh"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), 0x0102030405060708ul + (ulong)seed);
        W(bytes, 60, (uint)headerSize); W(bytes, 64, (uint)dataSize); W(bytes, 68, (uint)resourceSize);
        bytes[72] = 1; bytes[73] = 2; bytes[74] = 3;
        if (dataSize > 0) FillCompressible(bytes.AsSpan(headerSize, dataSize), (byte)(seed & 0xFF));
        if (resourceSize > 0) new Random(seed).NextBytes(bytes.AsSpan(headerSize + dataSize, resourceSize));
        return bytes;
    }

    private static void FillCompressible(Span<byte> target, byte seed)
    { for (var i = 0; i < target.Length; i++) target[i] = (byte)((seed + (i & 0x0F)) & 0xFF); }

    private static byte[] CompressZlib(byte[] data)
    { using var ms = new MemoryStream(); using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data); return ms.ToArray(); }

    private static byte[] MakeEntryRow(int nameOffset, int parent, int resourceCount, int resourceIndex, string group, uint tagId, ulong assetId, int logicalSize)
    {
        var row = new byte[88];
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(0), nameOffset);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(4), parent);
        W(row, 8, (uint)resourceCount); W(row, 12, (uint)resourceIndex); W(row, 36, (uint)logicalSize); W(row, 44, tagId);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(48), assetId);
        var rev = Encoding.ASCII.GetBytes(group); Array.Reverse(rev); rev.CopyTo(row.AsSpan(64));
        return row;
    }

    private static byte[] MakeManifestRow(int nameOffset, int storedSize, int logicalSize)
    { var row = MakeEntryRow(nameOffset, -1, 0, 0, "load", uint.MaxValue, 0ul, logicalSize); W(row, 32, (uint)storedSize); row[43] = 5; return row; }

    private static ModuleWriteResult WriteTinyModule(string destination, int seed)
    {
        var payload = BuildUcshPayload(96, 512, 0, seed);
        var header = new byte[56]; "mohd"u8.CopyTo(header); W(header, 4, 27u);
        var row = MakeEntryRow(0, -1, 0, 0, "bitm", (uint)(0x3000 + seed), (ulong)(0xC000 + seed), payload.Length);
        return ModuleWriter.WriteWithWorkers(destination, new(header, [new(row, () => new(payload), AssetBlockCounts.CountBlocks(payload))],
            "tags/tiny.bitm\0"u8.ToArray(), [], 1), compressionWorkers: 1, verifyReadback: false);
    }

    [SupportedOSPlatform("windows")]
    private static bool HasAllowReadAce(string filePath, SecurityIdentifier sid)
    {
        var required = FileSystemRights.Read | FileSystemRights.Synchronize;
        foreach (FileSystemAccessRule rule in new FileInfo(filePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (sid.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & required) == required)
                return true;
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"""/d /v:off /c mklink /J "{linkPath}" "{targetPath}" """)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })
            ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J.");
        string stdout = proc.StandardOutput.ReadToEnd(), stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException($"mklink /J failed (exit={proc.ExitCode}): {stdout} {stderr}");
    }

    private static T AssertThrows<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T ex) { return ex; } throw new InvalidOperationException($"{message} (expected {typeof(T).Name})"); }
    private static void W(byte[] b, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);
    private static void WithTempDir(string tag, Action<string> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-tier-a-{tag}-").FullName; try { body(root); } finally { Directory.Delete(root, recursive: true); } }
    private static async Task WithTempDirAsync(string tag, Func<string, Task> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-tier-a-{tag}-").FullName; try { await body(root).ConfigureAwait(false); } finally { Directory.Delete(root, recursive: true); } }
}
