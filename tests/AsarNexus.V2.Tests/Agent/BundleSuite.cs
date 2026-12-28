using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Conversion;
using AsarNexus.DsCache;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.V2.Tests.DsCache;

namespace AsarNexus.V2.Tests.Agent;

internal static class BundleSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Agent", "BundleMaterializationAndFastPath", BundleMaterializationAndFastPath);
        registry.Add("Agent", "BundleRejectsPreviousConversionRulesAndIndex", BundleRejectsPreviousConversionRulesAndIndex);
        registry.Add("Agent", "DsQuickInspectAcceptsStandaloneWithoutVariants", DsQuickInspectFormats);
        registry.Add("Agent", "PackageManifestAndGraphics", PackageManifestAndGraphics);
        registry.Add("Agent", "TitlePatchAnchors", TitlePatchAnchors);
    }

    private static async Task BundleMaterializationAndFastPath()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-bundle-").FullName;
        try
        {
            const string package = "Forge fixture";
            const string modulePath = "deploy/pc/levels/fixture-rtx-1.module";
            // The four extra routes occupy sublevels of missions 0–3.
            var maps = Enumerable.Range(0, 19).Select(i =>
                (Map: (uint)(i + 100), Mission: i < 8 ? i / 2 : i - 4,
                 Sublevel: i < 8 ? i % 2 : 0, Name: $"levels/campaignworld/scene_{i:D2}")).ToArray();
            var names = Encoding.UTF8.GetBytes(string.Concat(maps.Select(map => map.Name + ".scenario\0")));
            var module = new byte[56 + maps.Length * 88 + names.Length];
            "mohd"u8.CopyTo(module);
            BinaryPrimitives.WriteInt32LittleEndian(module.AsSpan(4), 27);
            BinaryPrimitives.WriteInt32LittleEndian(module.AsSpan(16), maps.Length);
            BinaryPrimitives.WriteInt32LittleEndian(module.AsSpan(28), names.Length);
            names.CopyTo(module.AsSpan(56 + maps.Length * 88));
            var nameOffset = 0;
            for (var i = 0; i < maps.Length; i++)
            {
                var row = module.AsSpan(56 + i * 88, 88);
                BinaryPrimitives.WriteInt32LittleEndian(row, nameOffset);
                BinaryPrimitives.WriteInt32LittleEndian(row[4..], -1);
                BinaryPrimitives.WriteUInt32LittleEndian(row[44..], (uint)(700 + i));
                BinaryPrimitives.WriteUInt64LittleEndian(row[48..], (uint)(700 + i));
                "rncs"u8.CopyTo(row[64..]);
                nameOffset += maps[i].Name.Length + ".scenario\0".Length;
            }
            const string moduleCache = "campaign/modules/fixture.module";
            var moduleHash = Write(moduleCache, module);
            var baseFiles = AddFiles("base", "shared");
            var campaignFiles = AddFiles("campaign", "missions").Append(
                new SourceFile(modulePath, moduleCache, module.LongLength, moduleHash, "campaign")).ToArray();
            var shared = JsonSerializer.SerializeToUtf8Bytes(new SourceBaseSnapshot(1, package, "installed-forge", baseFiles),
                BundleJsonContext.Default.SourceBaseSnapshot);
            var basis = Hash(shared);
            Write($"base/manifests/{basis}.json", shared);

            var configFiles = new (string Kind, byte[] Bytes)[]
            {
                ("menu", MenuFixture(package)), ("display", DisplayFixture(package)),
                ("ui", MakeInput("H5UI", package, _ => { })),
                ("movie", MakeInput("H5MV", package, _ => { })),
                ("completion", MakeInput("H5CP", package, _ => { }))
            };
            var configurations = configFiles.Select(config =>
            {
                var cachePath = $"runtime/inputs/{config.Kind}/fixture.bin";
                return new SourceConfiguration(config.Kind, cachePath, config.Bytes.LongLength, Write(cachePath, config.Bytes));
            }).ToArray();
            var moduleList = "?pc\\levels\\fixture-rtx-\0<0>1\0"u8.ToArray();
            var sourceRoutes = maps.Select((route, i) =>
            {
                var metadata = $"campaign/metadata/scene-{i}.mapinfo";
                return new SourceRoute(route.Map, route.Name, route.Mission, route.Sublevel,
                    i + 1 == maps.Length ? uint.MaxValue : maps[i + 1].Map, metadata, Write(metadata, [(byte)i]),
                    [modulePath], true, moduleList);
            }).ToArray();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(
                new SourceCampaignManifest(2, "campaign", "English(US)", SnapshotRepository.Rules, package, basis,
                    campaignFiles, sourceRoutes, configurations, true),
                BundleJsonContext.Default.SourceCampaignManifest);
            var snapshot = Hash(manifest);
            Write($"runtime/inputs/playable-manifests/{snapshot}.json", manifest);
            Write("playable.json", Encoding.UTF8.GetBytes($$"""{"Id":"{{snapshot}}"}"""));
            var legacyIndex = $"runtime/v2-bundle-{snapshot}.json";
            var legacyInput = $"runtime/inputs/v2-prepared/{snapshot}/menu-coop-ui.bin";
            var legacyIndexBytes = Encoding.UTF8.GetBytes($$"""{"Format":3,"SnapshotId":"{{snapshot}}"}""");
            Write(legacyIndex, legacyIndexBytes);
            Write(legacyInput, [33]);
            var prepared = Path.Combine(root, "runtime", "inputs", "v2-prepared", snapshot, "v4");

            if (OperatingSystem.IsWindows())
            {
                await using var actor = new ForgeAgentActor();
                var epoch = actor.Snapshot.Agent!.SessionEpoch;
                var reply = await actor.RequestAsync(Guid.NewGuid(), new("inspect", ControlCommands.QueryEnvironment,
                    Environment: new(CacheRoot: root)));
                TestAssert.True(reply.Agent is { Environment.Campaign: { Ready: true, Materialized: false } },
                    "Environment inspection recognizes a usable cold cache without materializing it.");
                TestAssert.Equal(epoch, reply.Agent!.SessionEpoch, "Environment inspection preserves the session epoch.");
                TestAssert.True(!Directory.Exists(prepared), "Inspection writes no prepared files.");
            }

            var (first, cold) = CampaignBundleIndex.LoadOrMaterializeBundle(root);
            TestAssert.True(cold.Materialized && first.Format == 4 && first.Routes.Length == 19 && first.Routes[18].ScenarioTagId == 718,
                "First use extracts the v27 scenario tags and writes the bundle.");
            TestAssert.True(first.Routes[0].TargetModules.AsSpan().SequenceEqual(moduleList),
                "The encoded route uses the existing NUL-delimited engine dictionary.");
            TestAssert.Equal(3, Directory.GetFiles(prepared, "*.bin").Length, "Three static inputs were created.");
            var menu = File.ReadAllBytes(Path.Combine(prepared, "menu-coop-ui.bin"));
            TestAssert.True(menu.AsSpan().IndexOf("FilterKeys=\"Start\""u8) >= 0 &&
                menu.AsSpan().IndexOf("Borderless\0"u8) >= 0, "Both settings entry and localization were prepared.");

            TestAssert.True(File.Exists(Path.Combine(prepared, "bundle.json")) &&
                File.ReadAllBytes(Path.Combine(root, legacyIndex)).AsSpan().SequenceEqual(legacyIndexBytes) &&
                File.ReadAllBytes(Path.Combine(root, legacyInput)).AsSpan().SequenceEqual(new byte[] { 33 }),
                "Inspection and launch leave the previous launcher's index and inputs intact.");

            Array.Clear(module, 0, 4);
            Write(moduleCache, module);
            // Destroying the source header without changing its length proves that a hit
            // neither scans nor hashes the .module again.
            _ = CampaignBundleIndex.LoadOrMaterializeBundle(root);
            var times = Enumerable.Range(0, 7).Select(_ => CampaignBundleIndex.LoadOrMaterializeBundle(root).Status).ToArray();
            TestAssert.True(times.All(status => status.Ready && !status.Materialized), "Hits use the persisted index.");
            var median = times.Select(status => status.ElapsedMilliseconds).Order().ElementAt(3);
            Console.WriteLine($"Agent.Bundle warm median {median:F3} ms ({first.Assets.Length} assets)");
            TestAssert.True(median < 3, "Warm cache verification must complete within 3ms.");

            using (var file = new FileStream(Path.Combine(root, baseFiles[0].CachePath), FileMode.Append))
                file.WriteByte(0);
            try
            {
                _ = CampaignBundleIndex.LoadOrMaterializeBundle(root);
                throw new InvalidOperationException("Length tampering unexpectedly passed.");
            }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CACHE_SIZE_CHANGED", error.Code, "Fast path catches length tampering.");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        string Write(string relative, byte[] bytes)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return Hash(bytes);
        }

        SourceFile[] AddFiles(string owner, string name) => Enumerable.Range(0, 38).Select(i =>
        {
            var cachePath = $"{owner}/modules/{name}-{i}.module";
            byte[] bytes = [(byte)i];
            return new SourceFile($"deploy/pc/{name}/{i}.module", cachePath, bytes.Length, Write(cachePath, bytes), owner);
        }).ToArray();
    }

    private static void BundleRejectsPreviousConversionRulesAndIndex()
    {
        TestAssert.True(SourceGenerationProof.Supports("asar-source-generation-3") &&
            !SourceGenerationProof.Supports("asar-source-generation-1") && !SourceGenerationProof.Supports("asar-source-generation-2"),
            "Only generation proofs from the current identity namespace are supported.");
        var root = Directory.CreateTempSubdirectory("asarnexus-legacy-bundle-").FullName;
        try
        {
            var manifests = Directory.CreateDirectory(Path.Combine(root, "runtime", "inputs", "playable-manifests")).FullName;
            const string package = "Forge fixture";
            var manifest = JsonSerializer.SerializeToUtf8Bytes(
                new SourceCampaignManifest(2, "campaign", "English(US)", "asar-conversion-1", package, new string('0', 64), [], [], [], true),
                BundleJsonContext.Default.SourceCampaignManifest);
            var snapshot = Hash(manifest);
            File.WriteAllBytes(Path.Combine(manifests, $"{snapshot}.json"), manifest);
            File.WriteAllText(Path.Combine(root, "playable.json"), $$"""{"Id":"{{snapshot}}"}""");
            ExpectCacheError(root, "CACHE_FORMAT_UNSUPPORTED");

            var routes = Enumerable.Range(0, 19)
                .Select(i => new BundleRoute((uint)i, "fixture", i, 0, 0, 0, [], [])).ToArray();
            var inputs = Enumerable.Range(0, 7).Select(i => new BundleInput($"fixture-{i}", "runtime/inputs/fixture", 1)).ToArray();
            var index = new PreparedCampaignBundle(2, snapshot, package,
                [new BundleAsset("fixture.module", "campaign/fixture.module", 1, new string('0', 64))], routes, inputs);
            var currentPrepared = Directory.CreateDirectory(Path.Combine(root, "runtime", "inputs", "v2-prepared", snapshot, "v4")).FullName;
            File.WriteAllBytes(Path.Combine(currentPrepared, "bundle.json"),
                JsonSerializer.SerializeToUtf8Bytes(index, BundleJsonContext.Default.PreparedCampaignBundle));
            ExpectCacheError(root, "CACHE_INDEX_INVALID");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static void ExpectCacheError(string root, string code)
        {
            try
            {
                _ = CampaignBundleIndex.LoadOrMaterializeBundle(root);
                throw new InvalidOperationException($"Expected cache rejection {code}.");
            }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal(code, error.Code, "The former cache is rejected at its version boundary.");
            }
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void DsQuickInspectFormats()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-ds-index-").FullName;
        try
        {
            var x1 = Path.Combine(root, "x1");
            Directory.CreateDirectory(x1);
            var overlay = Path.Combine(root, "overlay-library");
            var dual = Path.Combine(root, "dual-manifests");

            var overlayDto = DsCacheSuite.BuildCanonicalOverlayFixture(overlay, x1, useLegacyLayout: true);
            DsManifestStore.SaveOverlay(Path.Combine(overlay, DsManifestStore.OverlayManifestFileName), overlayDto);
            File.WriteAllBytes(Path.Combine(overlay, DsRuntimeReader.RuntimeLockFileName), []);

            // Create a dual-manifest conflict directory containing BOTH ds-overlay-manifest.json and runtime-manifest.json.
            var dualDto = DsCacheSuite.BuildCanonicalOverlayFixture(dual, x1);
            DsManifestStore.SaveOverlay(Path.Combine(dual, DsManifestStore.OverlayManifestFileName), dualDto);
            File.WriteAllBytes(Path.Combine(dual, DsRuntimeReader.RuntimeLockFileName), []);
            File.WriteAllText(Path.Combine(dual, DsManifestStore.StandaloneManifestFileName), """{"schema":"asarnexus-ds-runtime/2"}""");

            TestAssert.Equal("DS_RUNTIME_NOT_CONFIGURED", DsRuntimeReader.InspectQuick(new DsServerSelection(null)).Error!,
                "Empty DS path reports DS_RUNTIME_NOT_CONFIGURED.");
            TestAssert.Equal(DsRuntimeKind.Overlay, DsRuntimeReader.InspectQuick(new DsServerSelection(overlay, OverlayProgramSource.UnpackedDirectory, null, x1)).Kind!.Value,
                "Overlay v2 validates its generation payload and canonical closure.");
            var inspectedOv = DsRuntimeReader.Inspect(new DsServerSelection(overlay, OverlayProgramSource.StorePackage, null, x1), checkProgramSource: false);
            TestAssert.True(inspectedOv.Ready &&
                inspectedOv.PayloadRoot!.EndsWith(Path.Combine("generations", "g1", "payload"), StringComparison.OrdinalIgnoreCase),
                "Canonical overlay v2 passes strict profile validation and isolates PayloadRoot under generations/g1/payload.");

            // Dual-manifest directory OR explicit file inside dual-manifest directory MUST report DS_RUNTIME_AMBIGUOUS_MANIFEST!
            var dualDirResult = DsRuntimeReader.Inspect(new DsServerSelection(dual, OverlayProgramSource.StorePackage, null, x1), checkProgramSource: false);
            TestAssert.True(!dualDirResult.Ready && dualDirResult.ErrorCode == "DS_RUNTIME_AMBIGUOUS_MANIFEST",
                $"Dual-manifest directory must fail with DS_RUNTIME_AMBIGUOUS_MANIFEST (got {dualDirResult.ErrorCode}).");
            var explicitOverlayInDual = DsRuntimeReader.Inspect(new DsServerSelection(Path.Combine(dual, DsManifestStore.OverlayManifestFileName), OverlayProgramSource.StorePackage, null, x1), checkProgramSource: false);
            TestAssert.True(!explicitOverlayInDual.Ready && explicitOverlayInDual.ErrorCode == "DS_RUNTIME_AMBIGUOUS_MANIFEST",
                "Explicit manifest path in dual-manifest directory must also fail with DS_RUNTIME_AMBIGUOUS_MANIFEST.");

            // Any non-current schema (historical /1, arbitrary unknown schema, or corrupt JSON) must fail uniformly with DS_RUNTIME_MANIFEST_INVALID.
            var legacyUwp = Path.Combine(root, "legacy-uwp");
            Directory.CreateDirectory(legacyUwp);
            File.WriteAllText(Path.Combine(legacyUwp, DsManifestStore.StandaloneManifestFileName),
                """{"schema":"asarnexus-ds-runtime/1","generation":"g0","records":[]}""");
            var uwpInspect = DsRuntimeReader.Inspect(new DsServerSelection(legacyUwp), checkProgramSource: false);
            TestAssert.True(!uwpInspect.Ready &&
                uwpInspect.ErrorCode == "DS_RUNTIME_MANIFEST_INVALID" &&
                !(uwpInspect.ErrorMessage?.Contains("migration", StringComparison.OrdinalIgnoreCase) ?? false),
                $"Non-current standalone schema must fail uniformly with DS_RUNTIME_MANIFEST_INVALID (got {uwpInspect.ErrorCode}).");

            var legacyOverlay = Path.Combine(root, "legacy-ov");
            Directory.CreateDirectory(legacyOverlay);
            File.WriteAllText(Path.Combine(legacyOverlay, DsManifestStore.OverlayManifestFileName),
                """{"schema":"asarnexus-ds-overlay/1","generation":"g0"}""");
            var legOvInspect = DsRuntimeReader.Inspect(new DsServerSelection(legacyOverlay), checkProgramSource: false);
            TestAssert.True(!legOvInspect.Ready &&
                legOvInspect.ErrorCode == "DS_RUNTIME_MANIFEST_INVALID" &&
                !(legOvInspect.ErrorMessage?.Contains("migration", StringComparison.OrdinalIgnoreCase) ?? false),
                $"Non-current overlay schema must fail uniformly with DS_RUNTIME_MANIFEST_INVALID (got {legOvInspect.ErrorCode}).");

            var unknownSchema = Path.Combine(root, "unknown-ov");
            Directory.CreateDirectory(unknownSchema);
            File.WriteAllText(Path.Combine(unknownSchema, DsManifestStore.OverlayManifestFileName),
                """{"schema":"asarnexus-ds-overlay/99","generation":"g1"}""");
            var unkInspect = DsRuntimeReader.Inspect(new DsServerSelection(unknownSchema), checkProgramSource: false);
            TestAssert.True(!unkInspect.Ready && unkInspect.ErrorCode == "DS_RUNTIME_MANIFEST_INVALID",
                $"Arbitrary unknown schema must fail identically with DS_RUNTIME_MANIFEST_INVALID (got {unkInspect.ErrorCode}).");

            // Missing runtime.lock or missing X1 root or tampered file length fails cleanly.
            File.Delete(Path.Combine(overlay, DsRuntimeReader.RuntimeLockFileName));
            TestAssert.Equal("DS_RUNTIME_MANIFEST_INVALID",
                DsRuntimeReader.Inspect(new DsServerSelection(overlay, OverlayProgramSource.StorePackage, null, x1), checkProgramSource: false).ErrorCode!,
                "Missing pre-created runtime.lock must fail with DS_RUNTIME_MANIFEST_INVALID.");
            File.WriteAllBytes(Path.Combine(overlay, DsRuntimeReader.RuntimeLockFileName), []);

            var fallback = DsRuntimeReader.Inspect(new DsServerSelection(overlay, OverlayProgramSource.StorePackage, null, Path.Combine(root, "missing-x1")), checkProgramSource: true,
                    storeStatusOverride: new GamePackageStatus(PackageAvailability.Ready, "Microsoft.Halo5LocalDS_8wekyb3d8bbwe", "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe", @"C:\FakeStore\LocalDS", @"C:\FakeLocal", "Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server"));
            TestAssert.True(fallback.Ready && fallback.X1Root == x1, "Missing configured X1 uses the manifest content root.");

            var mvarFull = DsManifestStore.Child(inspectedOv.PayloadRoot!, DsCampaignCatalog.MapVariant("w2_campsite").Path);
            var origMvar = File.ReadAllBytes(mvarFull);
            File.WriteAllBytes(mvarFull, [1, 2]);
            TestAssert.Equal("CACHE_SIZE_CHANGED",
                DsRuntimeReader.InspectQuick(new DsServerSelection(overlay, OverlayProgramSource.StorePackage, null, x1), checkProgramSource: false).Error!,
                "A changed overlay variant size invalidates quick inspection.");
            File.WriteAllBytes(mvarFull, origMvar);

            // Bounded DsSourceDiscovery checks: self, DUMP/, single-level package dir, ambiguity, and Store non-fallback.
            var emptyRoot = Path.Combine(root, "empty-src");
            Directory.CreateDirectory(emptyRoot);
            TestAssert.Equal("DS_PROGRAM_SOURCE_MISSING", DsSourceDiscovery.ResolveUnpackedSource(emptyRoot).ErrorCode!,
                "Empty directory must report DS_PROGRAM_SOURCE_MISSING.");

            var dumpContainer = Path.Combine(root, "ambig-src");
            Directory.CreateDirectory(Path.Combine(dumpContainer, "DUMP"));
            Directory.CreateDirectory(Path.Combine(dumpContainer, "Microsoft.Halo5LocalDS_pkg", "TempState", "DUMP"));
            File.WriteAllBytes(Path.Combine(dumpContainer, "DUMP", "halo5server.exe"), [1, 2]);
            File.WriteAllBytes(Path.Combine(dumpContainer, "Microsoft.Halo5LocalDS_pkg", "TempState", "DUMP", "halo5server.exe"), [3, 4]);
            var ambig = DsSourceDiscovery.ResolveUnpackedSource(dumpContainer);
            TestAssert.True(!ambig.Found && ambig.ErrorCode == "DS_PROGRAM_SOURCE_AMBIGUOUS" && ambig.Candidates?.Length == 2,
                "Multiple distinct halo5server.exe locations must fail with DS_PROGRAM_SOURCE_AMBIGUOUS.");

            var badPeDir = Path.Combine(root, "bad-pe-src");
            Directory.CreateDirectory(badPeDir);
            File.WriteAllBytes(Path.Combine(badPeDir, "halo5server.exe"), [1, 2, 3, 4]);
            var badSel = new DsServerSelection(overlay, OverlayProgramSource.UnpackedDirectory, badPeDir, x1);
            var brokenUnpacked = DsRuntimeReader.Inspect(
                badSel, checkProgramSource: true,
                storeStatusOverride: new GamePackageStatus(PackageAvailability.Ready, "Microsoft.Halo5LocalDS_8wekyb3d8bbwe", "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe", @"C:\FakeStore\LocalDS", @"C:\FakeLocal", "Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server"));
            TestAssert.True(!brokenUnpacked.Ready && brokenUnpacked.PlannedTransport == DsLaunchTransport.Win32OverlayVfs,
                "Invalid UnpackedDirectory must fail closed and NEVER silently fall back to StorePackage.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void PackageManifestAndGraphics()
    {
        if (!OperatingSystem.IsWindows()) return;
        TestAssert.True(WindowsPackages.DeclaresLocalDs("<Applications><Application Id=\"halo5server\" /></Applications>"u8),
            "LocalDS app ID found inside its Application start tag.");
        TestAssert.True(!WindowsPackages.DeclaresLocalDs("<Application OtherId=\"halo5server\" />"u8),
            "A different attribute does not establish a LocalDS app ID.");
        var root = Directory.CreateTempSubdirectory("asarnexus-graphics-").FullName;
        try
        {
            var path = Path.Combine(root, "graphics_settings");
            var expected = Enumerable.Repeat((byte)0x9a, 208).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(24), 8);
            File.WriteAllBytes(path, expected);
            WindowsPackages.WriteStartupResolution(path, 1080);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(188), 1920);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(192), 1080);
            TestAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected), "Only width and height bytes change.");

            var display = CampaignBootstrap.ValidateDisplay(new ForgeDisplayOptions(ResolutionHeight: 2160));
            WindowsPackages.WriteStartupResolution(path, display.ResolutionHeight);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(188), 3840);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(192), 2160);
            TestAssert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected), "A validated 4K request writes only the 3840 × 2160 dimensions.");
        }
        finally { Directory.Delete(root, recursive: true); }

        var started = DateTime.UtcNow.ToFileTimeUtc();
        TestAssert.True(WindowsPackages.IsActivatedCandidate(4200, started - TimeSpan.FromSeconds(30).Ticks, 4200, started),
            "Exact activation PID matches even if coarse kernel clock or UWP prelaunch predates started.");
        TestAssert.True(!WindowsPackages.IsActivatedCandidate(4201, started + 1000, 4200, started),
            "A different PID is rejected when activation returned an expected PID.");
        TestAssert.True(WindowsPackages.IsActivatedCandidate(4200, started - TimeSpan.FromMilliseconds(50).Ticks, 0, started),
            "Fallback explorer launch tolerates 15.6ms GetProcessTimes clock lag.");
        TestAssert.True(!WindowsPackages.IsActivatedCandidate(4200, started - TimeSpan.FromSeconds(5).Ticks, 0, started),
            "Fallback explorer launch still rejects stale processes older than the tolerance window.");
        TestAssert.True(WindowsPackages.ShouldDeferEncryptedImageVerification(
            FileAttributes.Archive | FileAttributes.Encrypted, new UnauthorizedAccessException()),
            "Store-encrypted Forge executable defers PE read verification until in-process native check.");
        TestAssert.True(!WindowsPackages.ShouldDeferEncryptedImageVerification(
            FileAttributes.Archive, new UnauthorizedAccessException()),
            "Non-encrypted access denial is not silently deferred.");
    }

    private static void TitlePatchAnchors()
    {
        const string native = """<game:DoLuaAction LuaLine="CheckIsOnline()" Hint=">" />""";
        var prefix = """<Page><EventTrigger RoutedEvent="FrameworkElement.Loaded">""";
        var rest = """<DoOther /></EventTrigger><EventTrigger RoutedEvent="KeyDown">""" + native + "</EventTrigger></Page>\0";
        var source = Encoding.UTF8.GetBytes(prefix + rest);
        var result = CampaignInputs.PatchTitleContinueXaml(source);
        TestAssert.True(result.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(prefix + native + rest)),
            "Copy the exact original action into the Loaded trigger without changing other bytes.");
        foreach (var invalid in new[] { result, Encoding.UTF8.GetBytes(prefix + "</EventTrigger></Page>\0") })
        {
            try
            {
                _ = CampaignInputs.PatchTitleContinueXaml(invalid);
                throw new InvalidOperationException("An invalid title patch unexpectedly passed.");
            }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_TITLE_SOURCE_INVALID", error.Code, "Duplicate and missing anchors are rejected.");
            }
        }
    }

    private static byte[] MakeInput(string magic, string package, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes(magic));
        writer.Write(1);
        Blob(writer, Encoding.UTF8.GetBytes(package));
        write(writer);
        return stream.ToArray();
    }

    private static void Blob(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] MenuFixture(string package) => MakeInput("H5MN", package, writer =>
    {
        Blob(writer, "deploy/pc/levels/ui-rtx-1.module"u8.ToArray());
        writer.Write(9);
        for (var i = 0; i < 9; i++)
        {
            writer.Write(new byte[20]);
            Blob(writer, "picture"u8.ToArray());
        }
        writer.Write(8);
        for (var role = 0; role < 8; role++)
        {
            writer.Write(role);
            writer.Write(new byte[20]);
            var size = role == 4 ? 168 : 192;
            writer.Write(size);
            Blob(writer, []);
            var blocks = new List<byte[]>();
            if (role != 5) blocks.Add(new byte[size]);
            var pointers = new List<(int Offset, int Target)>();
            if (role == 0)
            {
                using var lua = new MemoryStream();
                foreach (var word in new[] { "Anubis", "Lobby", "RequestGotoLobbyActivity", "Hui", "Import", "eLobbyMenuActivity", "k_OfflineCampaign" })
                {
                    var serialized = new byte[word.Length + 9];
                    BinaryPrimitives.WriteUInt64BigEndian(serialized, (ulong)word.Length + 1);
                    Encoding.ASCII.GetBytes(word, serialized.AsSpan(8));
                    lua.Write(serialized);
                }
                blocks.Add(lua.ToArray());
                pointers.Add((20, 1));
            }
            if (role is 1 or 3)
            {
                var (action, key) = role == 1 ? ("OnYButtonPress()", "Y") : ("OnBackButtonPress()", "Back");
                blocks.Add(Encoding.UTF8.GetBytes($"""
                    <Page><EventTrigger RoutedEvent="FrameworkElement.Loaded"><DoLuaAction LuaLine="OnListBoxSelectionChange()" /></EventTrigger>
                    <EventTrigger RoutedEvent="KeyDown"><DoLuaAction LuaLine="{action}" HaloConditional.FilterKeys="{key}" /></EventTrigger></Page>
                    """ + "\0"));
                pointers.Add((160, 1));
            }
            if (role == 4)
            {
                blocks.Add([]);
                blocks.Add([]);
                pointers.Add((16, 1));
                pointers.Add((72, 2));
            }
            writer.Write(blocks.Count);
            foreach (var block in blocks) Blob(writer, block);
            writer.Write(pointers.Count);
            foreach (var (offset, target) in pointers)
            {
                writer.Write(offset);
                writer.Write(target);
                writer.Write(-1);
            }
            writer.Write(0);
        }
        writer.Write(2);
        for (var graph = 0; graph < 2; graph++)
        {
            writer.Write(new byte[20]);
            Blob(writer, new byte[36]);
            Blob(writer, new byte[312]);
            writer.Write(2);
            Blob(writer, new byte[108]);
            Blob(writer, new byte[108]);
            writer.Write(1);
            writer.Write(new byte[20]);
        }
    });

    private static byte[] DisplayFixture(string package) => MakeInput("H5DS", package, writer =>
    {
        writer.Write(0x003d87f1);
        writer.Write(1ul);
        writer.Write(2ul);
        Blob(writer, [1, 2, 3]);
        var bytes = new byte[0xc000];
        var pairs = Convert.FromHexString(
            "2f7cb60025042f80980026142f84920882042f88980000002f8c980000002f9092088304" +
            "2f94980000002f98980000002f9c1e6604032fa0680400042fa4680001052fa84c000006" +
            "2fac32004c072fb0040402062fb41e5606052fb8680001062fbc4c0000072fc032004b08" +
            "2fc4040402072fc81e5607062fcc8004010437f09206830337fc0807ac00380039000700" +
            "38184c4a000490444c3c0004904808000401904c3900000090501a00010490541a020004" +
            "42c4b600bc0342c89800bd1442ccb600250442d09800261442d49208820442d898000000" +
            "42dc9800000042e03200830542e43200c10642e804080103");
        for (var i = 0; i < pairs.Length; i += 6)
            pairs.AsSpan(i + 2, 4).CopyTo(bytes.AsSpan(BinaryPrimitives.ReadUInt16BigEndian(pairs.AsSpan(i))));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x4328), 443);
        Convert.FromHexString("680001054C00000632005C07040402061E560605680001064C00000732005D08040402071E560706680001073200C4081E560807680001083200C5091E56090880080104")
            .CopyTo(bytes.AsSpan(10856));
        ReadOnlySpan<byte> name = [4, 0, 0, 0, 0, 0, 0, 0, 13, .. "IsFullscreen\0"u8];
        name.CopyTo(bytes.AsSpan(0x4f2c));
        name.CopyTo(bytes.AsSpan(0x9333));
        Blob(writer, bytes);
    });
}
