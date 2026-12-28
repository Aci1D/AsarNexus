using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Converter;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Runtime;
using AsarNexus.Converter.Planning;
using AsarNexus.Converter.Storage;

namespace AsarNexus.V2.Tests.Converter;

internal static class ConverterSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Converter", "WinSqliteThreeDbBlobsAndRollback", WinSqliteThreeDbBlobsAndRollback);
        registry.Add("Converter", "ElevenCheckpointKeysSha256ZeroDrift", ElevenCheckpointKeysSha256ZeroDrift);
        registry.Add("Converter", "ConverterResourcesAndUtf8XmlReader", ConverterResourcesAndUtf8XmlReader);
        registry.Add("Converter", "MaterialShaderIdentityUsesAsarNamespaceAndAvoidsCollisions", MaterialShaderIdentityUsesAsarNamespaceAndAvoidsCollisions);
        registry.Add("Converter", "NativeShaderValidatorRealDll", NativeShaderValidatorRealDll);
        registry.Add("Converter", "SelfCheckStaleBundlesAndReparsePointGuard", SelfCheckStaleBundlesAndReparsePointGuard);
    }

    private static void MaterialShaderIdentityUsesAsarNamespaceAndAvoidsCollisions()
    {
        var source = new AssetReference("mats", "00112233", "0011223344556677");
        var assigned = MaterialShaderIdentities.Assign(source, _ => false, _ => false);
        TestAssert.Equal(new AssetReference("mats", "6ea37b09", "bc74bd736ea37b09"), assigned,
            "The AsarNexus namespace pins both parts of the cloned identity.");
        TestAssert.True(assigned.TagId != "f316bdac" && assigned.AssetId != "3c75f1f6f316bdac",
            "Neither identifier matches the previous namespace fixture.");
        TestAssert.Equal(assigned, MaterialShaderIdentities.Assign(source, _ => false, _ => false),
            "Repeated assignment has the same identity.");
        TestAssert.Equal(new AssetReference("mats", "48f39638", "90af65c048f39638"),
            MaterialShaderIdentities.Assign(source, tag => tag == 0x6ea37b09, asset => asset == 0xa711ec967df39cc1),
            "An occupied TagId and a separate occupied AssetId both advance the attempt.");
    }

    private static void WinSqliteThreeDbBlobsAndRollback() => WithTempDir("sqlite", root =>
    {
        WinSqliteDatabase.SelfCheckAot();

        var specs = new (string File, int AppId, int Ver, int WrongAppId)[]
        {
            ("catalog.sqlite", WinSqliteDatabase.CatalogAppId, WinSqliteDatabase.CatalogUserVersion, WinSqliteDatabase.ForgeAppId),
            ("forge.sqlite", WinSqliteDatabase.ForgeAppId, WinSqliteDatabase.ForgeUserVersion, WinSqliteDatabase.AnalysisAppId),
            ("analysis.sqlite", WinSqliteDatabase.AnalysisAppId, WinSqliteDatabase.AnalysisUserVersion, WinSqliteDatabase.CatalogAppId),
        };
        TestAssert.True(WinSqliteDatabase.CatalogAppId == 0x48354958 && WinSqliteDatabase.CatalogUserVersion == 2 &&
            WinSqliteDatabase.ForgeAppId == 0x48354647 && WinSqliteDatabase.ForgeUserVersion == 1 &&
            WinSqliteDatabase.AnalysisAppId == 0x4835504C && WinSqliteDatabase.AnalysisUserVersion == 1,
            "SQLite application_id and user_version constants must match H5IX/v2, H5FG/v1, H5PL/v1.");

        foreach (var (file, appId, ver, wrongAppId) in specs)
        {
            var dbPath = Path.Combine(root, file);
            using (var rw = WinSqliteDatabase.OpenReadWrite(dbPath))
            {
                rw.EnsureHeader(appId, ver);
                rw.Execute("CREATE TABLE Probe(Id INTEGER PRIMARY KEY, Tag TEXT NOT NULL);");
                TestAssert.Equal((long)appId, rw.ExecuteScalarInt64("PRAGMA application_id;"), $"{file}: PRAGMA application_id mismatch.");
                TestAssert.Equal((long)ver, rw.ExecuteScalarInt64("PRAGMA user_version;"), $"{file}: PRAGMA user_version mismatch.");
                TestAssert.Equal("wal", rw.ExecuteScalarString("PRAGMA journal_mode;")?.ToLowerInvariant(), $"{file}: journal_mode must be wal.");
            }

            using var ro = WinSqliteDatabase.OpenReadOnly(dbPath);
            TestAssert.True(ro.IsReadOnly && ro.ReadApplicationId() == appId && ro.ReadUserVersion() == ver &&
                string.Equals(ro.ExecuteScalarString("PRAGMA journal_mode;"), "wal", StringComparison.OrdinalIgnoreCase),
                $"{file}: RO header and WAL journal_mode must persist on disk.");
            ro.EnsureHeader(appId, ver);
            TestAssert.Equal("CACHE_DATABASE_UNSUPPORTED",
                AssertThrows<WinSqliteException>(() => ro.EnsureHeader(wrongAppId, ver), $"{file}: wrong app_id must fail.").Code,
                $"{file}: wrong application_id error code.");
            TestAssert.Equal("CACHE_DATABASE_UNSUPPORTED",
                AssertThrows<WinSqliteException>(() => ro.EnsureHeader(appId, ver + 1), $"{file}: wrong user_version must fail.").Code,
                $"{file}: wrong user_version error code.");
        }

        // 0-byte BLOB NOT NULL + 3 MiB random BLOB lossless roundtrip + uncommitted exception rollback on disk.
        var catalogPath = Path.Combine(root, "catalog.sqlite");
        var largeBlob = new byte[3 * 1024 * 1024];
        new Random(0x48354958).NextBytes(largeBlob);
        var largeSha = Sha256Hex(largeBlob);

        using (var db = WinSqliteDatabase.OpenReadWrite(catalogPath))
        {
            db.EnsureHeader(WinSqliteDatabase.CatalogAppId, WinSqliteDatabase.CatalogUserVersion);
            db.Execute("CREATE TABLE Blobs(Id INTEGER PRIMARY KEY, Payload BLOB NOT NULL);");
            db.Execute("CREATE TABLE RollbackRows(Id INTEGER PRIMARY KEY, Label TEXT NOT NULL);");

            using (var tx = db.BeginTransaction())
            using (var ins = db.Prepare("INSERT INTO Blobs(Id, Payload) VALUES($id, $payload);"))
            {
                ins.BindInt64("$id", 1); ins.BindBlob("$payload", Array.Empty<byte>()); ins.ExecuteNonQuery();
                ins.ClearBindings();
                ins.BindInt64("$id", 2); ins.BindBlob("$payload", largeBlob); ins.ExecuteNonQuery();
                tx.Commit();
            }

            var unwound = false;
            try
            {
                using var failingTx = db.BeginTransaction();
                using var ins = db.Prepare("INSERT INTO RollbackRows(Id, Label) VALUES($id, $label);");
                ins.BindInt64("$id", 10); ins.BindText("$label", "must-roll-back"); ins.ExecuteNonQuery();
                throw new InvalidOperationException("Simulated exception before Commit.");
            }
            catch (InvalidOperationException) { unwound = true; }
            TestAssert.True(unwound && db.ExecuteScalarInt64("SELECT count(*) FROM RollbackRows;") == 0L,
                "Uncommitted WinSqliteTransaction exception rollback must leave zero rows.");
        }

        using var verify = WinSqliteDatabase.OpenReadOnly(catalogPath);
        using var q = verify.Prepare("SELECT Id, Payload FROM Blobs ORDER BY Id;");
        TestAssert.True(q.Step() && q.GetInt64(0) == 1L && q.GetColumnType(1) == WinSqliteType.Blob &&
            !q.IsNull(1) && q.GetBlob(1).Length == 0,
            "0-byte BLOB NOT NULL must read back as WinSqliteType.Blob, IsNull==false, Length==0.");
        TestAssert.True(q.Step() && q.GetInt64(0) == 2L && q.GetColumnType(1) == WinSqliteType.Blob && !q.IsNull(1),
            "3 MiB BLOB row must exist as non-null WinSqliteType.Blob.");
        var readBack = q.GetBlob(1);
        TestAssert.True(readBack.Length == largeBlob.Length && Sha256Hex(readBack) == largeSha &&
            readBack.AsSpan().SequenceEqual(largeBlob) && !q.Step(),
            "3 MiB BLOB must round-trip losslessly with identical SHA-256 and no extra rows.");
        TestAssert.Equal(0L, verify.ExecuteScalarInt64("SELECT count(*) FROM RollbackRows;"),
            "Rolled-back rows must stay absent after reopening read-only.");
    });

    private static void ElevenCheckpointKeysSha256ZeroDrift()
    {
        var opts = ConverterJsonContext.Default.Options;
        TestAssert.True(opts.PropertyNamingPolicy is null && !opts.WriteIndented &&
            opts.DefaultIgnoreCondition == JsonIgnoreCondition.Never,
            "ConverterJsonContext must use unindented PascalCase defaults preserving nulls.");

        AssertGoldenKey("1.CatalogFingerprintKey",
            new CatalogFingerprintKey("SRC-ID-01", [new PlanInput("deploy/x1/a.module", "Module", 4096, "DIGEST01")]),
            ConverterJsonContext.Default.CatalogFingerprintKey,
            """{"Identity":"SRC-ID-01","Files":[{"Path":"deploy/x1/a.module","Kind":"Module","Length":4096,"Digest":"DIGEST01"}]}""");

        AssertGoldenKey("2.ForgeCatalogIdKey",
            new ForgeCatalogIdKey("forge-rules-2", "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe",
                [new ForgeModule("deploy/pc/levels/globals-rtx-1.module", 8192, "FG01", 23, 12, 1024)]),
            ConverterJsonContext.Default.ForgeCatalogIdKey,
            """{"Rules":"forge-rules-2","PackageFullName":"Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe","Modules":[{"Path":"deploy/pc/levels/globals-rtx-1.module","Length":8192,"Digest":"FG01","Revision":23,"Tags":12,"TableBytes":1024}]}""");

        AssertGoldenKey("3.NativeModuleCacheKey",
            new NativeModuleCacheKey("native-mod-1", "PkgFull", "deploy/pc/levels/globals-rtx-1.module", "DIG03", 123456, 133700000000000000L),
            ConverterJsonContext.Default.NativeModuleCacheKey,
            """{"Rules":"native-mod-1","PackageFullName":"PkgFull","Path":"deploy/pc/levels/globals-rtx-1.module","Digest":"DIG03","Length":123456,"LastWriteFileTime":133700000000000000}""");

        AssertGoldenKey("4.InputBatchKey",
            new InputBatchKey("input-pack-1", [new InputBatchKeyItem("H1", 64), new InputBatchKeyItem("H2", 128)]),
            ConverterJsonContext.Default.InputBatchKey,
            """{"Rules":"input-pack-1","Records":[{"Hash":"H1","Length":64},{"Hash":"H2","Length":128}]}""");

        AssertGoldenKey("5.ConvertedAssetBatchKey",
            new ConvertedAssetBatchKey("assets-3", "PLAN05", "deploy/x1/w1.module", "DIG05", true),
            ConverterJsonContext.Default.ConvertedAssetBatchKey,
            """{"Rules":"assets-3","Plan":"PLAN05","File":"deploy/x1/w1.module","Digest":"DIG05","StreamAssets":true}""");

        AssertGoldenKey("6.ChiefAnimationAssetKey",
            new ChiefAnimationAssetKey("BASEKEY06", "chief-anim-2"),
            ConverterJsonContext.Default.ChiefAnimationAssetKey,
            """{"InputKey":"BASEKEY06","AnimationRules":"chief-anim-2"}""");

        AssertGoldenKey("7.ModuleAssemblyKey",
            new ModuleAssemblyKey("asm-1", "PLAN07", "ASSETS07", "SHADERS07", "ORIG07",
                [1, 2, 3], [[4, 5, 6]], [7, 8, 9], [0, 2], 1),
            ConverterJsonContext.Default.ModuleAssemblyKey,
            """{"Rules":"asm-1","Plan":"PLAN07","Assets":"ASSETS07","Shaders":"SHADERS07","Original":"ORIG07","Header":"AQID","Entries":["BAUG"],"Strings":"BwgJ","Resources":[0,2],"ResourceBoundary":1}""");

        AssertGoldenKey("8.AudioPreparationKey",
            new AudioPreparationKey(
                "audio-3", "conv-1", "meter-1", "mix-1", "EFF08", "AST08", "PkgFull", "English(US)",
                [101u], [202u], [303u], [404u],
                [new AudioPackageProof("sound/win/SFX/soundbank.pck", 1000, "NATSHA", 11)],
                [new AudioPackageProof("sound/Durango/SFX/soundbank.pck", 2000, "SRCSHA", 22)],
                [new SourceAudioGap(505u, "gap_bank", "GAPSHA")],
                "source-audio-gaps-1"),
            ConverterJsonContext.Default.AudioPreparationKey,
            """{"Rules":"audio-3","Converter":"conv-1","Meter":"meter-1","Mix":"mix-1","EffectivePlanId":"EFF08","AssetsId":"AST08","PackageFullName":"PkgFull","Language":"English(US)","Required":[101],"Dialogue":[202],"Events":[303],"MissingEvents":[404],"Native":[{"Path":"sound/win/SFX/soundbank.pck","Length":1000,"TableSha256":"NATSHA","Modified":11}],"Source":[{"Path":"sound/Durango/SFX/soundbank.pck","Length":2000,"TableSha256":"SRCSHA","Modified":22}],"SourceGaps":[{"Id":505,"Name":"gap_bank","TagSha256":"GAPSHA"}],"GapRules":"source-audio-gaps-1"}""");

        AssertGoldenKey("9.MenuArtworkKey",
            new MenuArtworkKey("menu-art-1", "zlib-6", "EFF09",
                [new MenuArtworkTagKey("deploy/x1/ui.module", 7, "CHK09")], ["PAY09", null]),
            ConverterJsonContext.Default.MenuArtworkKey,
            """{"Rules":"menu-art-1","CompressionRecipe":"zlib-6","EffectivePlanId":"EFF09","Tags":[{"File":"deploy/x1/ui.module","Item":7,"Checksum":"CHK09"}],"Payloads":["PAY09",null]}""");

        AssertGoldenKey("10.MenuUpdateContextKey",
            new MenuUpdateContextKey("menu-upd-1", new MenuBuildContext("SP10", "FP10", "NM10", "SC10")),
            ConverterJsonContext.Default.MenuUpdateContextKey,
            """{"Rules":"menu-upd-1","Context":{"SourcePlanId":"SP10","InputFingerprint":"FP10","NativeManifestId":"NM10","SchemaId":"SC10"}}""");

        var scorch = new ScorchGradientKey(ScorchGradientCache.Rules, "SHA11", "RES11",
            new AssetIdentity("bitm", 0x6baf, 13971975917830605747ul), "fx/bitmaps/gradient/grad_assault_carbine_scorch",
            "deploy/pc/levels/globals-rtx-12720-1.module", "forge-1.194.6192.2", ModuleAssembly.Rules);
        var scorchExpected = "{\"Rules\":\"" + ScorchGradientCache.Rules +
            "\",\"Sha256\":\"SHA11\",\"Resource\":\"RES11\",\"Identity\":{\"Group\":\"bitm\",\"TagId\":27567,\"AssetId\":13971975917830605747},\"Name\":\"fx/bitmaps/gradient/grad_assault_carbine_scorch\",\"original\":\"deploy/pc/levels/globals-rtx-12720-1.module\",\"Schema\":\"forge-1.194.6192.2\",\"Compression\":\"" +
            ModuleAssembly.Rules + "\"}";
        var scorchActual = AssertGoldenKey("11.ScorchGradientKey", scorch, ConverterJsonContext.Default.ScorchGradientKey, scorchExpected);
        TestAssert.True(scorchActual.Contains("\"original\":", StringComparison.Ordinal) &&
            !scorchActual.Contains("\"Original\":", StringComparison.Ordinal),
            "ScorchGradientKey must serialize lowercase \"original\" property without PascalCase drift.");

        var nullPropManifest = new SnapshotManifest(2, "campaign", "English(US)", "FP", "R1", "Pkg", "Prof", "Base", [], [], [], true, Import: null);
        var manifestJson = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(nullPropManifest, ConverterJsonContext.Default.SnapshotManifest));
        TestAssert.True(manifestJson.Contains("\"Import\":null", StringComparison.Ordinal) && !manifestJson.Contains('\n'),
            "ConverterJsonContext must preserve explicit null properties in unindented PascalCase JSON.");
    }

    private static void ConverterResourcesAndUtf8XmlReader() => WithTempDir("xml-res", root =>
    {
        var checks = ConverterResources.VerifyAllPresent();
        TestAssert.True(ConverterResources.All.Count == 8 && checks.Count == 8 &&
            checks.All(static c => c.RawBytes > 0 && c.DecompressedBytes > 0) &&
            ConverterResources.ResolveLogicalName("material-layouts.json") == ConverterResources.MaterialLayouts &&
            ConverterResources.ReadAllDecompressedBytes(ConverterResources.Bundles).Length > 0,
            "All 8 embedded converter compatibility assets must be present and decompress cleanly.");

        const string validXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <!-- X1 Guardians manifest fixture -->
            <Package xmlns="http://schemas.microsoft.com/appx/2010/manifest" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
              <Identity Name="Halo5-Guardians" Publisher="CN=Microsoft" Version="1.1.31695.21" ProcessorArchitecture="x64" />
            </Package>
            """;
        var validWithBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(validXml)).ToArray();
        var parsed = SourceCatalog.ParseManifest(validWithBom);
        TestAssert.True(parsed.RootNamespace == SourceCatalog.AppxNamespace && parsed.Name == "Halo5-Guardians" &&
            parsed.Version == "1.1.31695.21" && parsed.ProcessorArchitecture == "x64",
            "Utf8XmlReader must parse valid X1 AppxManifest.xml with BOM, PI, comments, and namespace.");

        var validDir = Path.Combine(root, "valid");
        Directory.CreateDirectory(validDir);
        File.WriteAllBytes(Path.Combine(validDir, "AppxManifest.xml"), validWithBom);
        SourceCatalog.VerifySource(validDir);

        var rejected = new (string Tag, string Xml)[]
        {
            ("wrong-name", "<Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\"><Identity Name=\"Halo5-Forge\" Version=\"1.1.31695.21\" ProcessorArchitecture=\"x64\" /></Package>"),
            ("wrong-version", "<Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\"><Identity Name=\"Halo5-Guardians\" Version=\"1.1.31695.20\" ProcessorArchitecture=\"x64\" /></Package>"),
            ("wrong-arch", "<Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\"><Identity Name=\"Halo5-Guardians\" Version=\"1.1.31695.21\" ProcessorArchitecture=\"arm64\" /></Package>"),
            ("missing-arch", "<Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\"><Identity Name=\"Halo5-Guardians\" Version=\"1.1.31695.21\" /></Package>"),
            ("wrong-ns", "<Package xmlns=\"http://example.invalid/manifest\"><Identity Name=\"Halo5-Guardians\" Version=\"1.1.31695.21\" ProcessorArchitecture=\"x64\" /></Package>"),
            ("dtd-prohibited", "<!DOCTYPE Package><Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\"><Identity Name=\"Halo5-Guardians\" Version=\"1.1.31695.21\" ProcessorArchitecture=\"x64\" /></Package>"),
        };
        foreach (var (tag, xml) in rejected)
        {
            var dir = Path.Combine(root, tag);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "AppxManifest.xml"), xml, new UTF8Encoding(false));
            var ex = AssertThrows<CoreFailure>(() => SourceCatalog.VerifySource(dir), $"Case '{tag}' must be rejected.");
            TestAssert.Equal("CONVERSION_SOURCE_UNSUPPORTED", ex.Code, $"Case '{tag}' error code mismatch.");
        }

        foreach (var bad in new[] { "<!DOCTYPE x><a/>", "<a></b>", "<a x=\"1\" x=\"2\"/>", "<a><b/>", "<a/>\0" })
            _ = AssertThrows<FormatException>(() => Utf8XmlReader.ValidateWellFormed(Encoding.UTF8.GetBytes(bad)),
                $"Malformed XML '{bad}' must throw FormatException.");
    });

    private static void NativeShaderValidatorRealDll()
    {
        var shaderDir = LocateShaderToolsDirectory();
        var first = NativeShaderValidator.SelfCheckAot(shaderDir, requireHardwareDevice: false);
        var second = NativeShaderValidator.SelfCheckAot(shaderDir, requireHardwareDevice: false);
        TestAssert.True(first.SampleHashHex.Length == 32 && first.SampleHashHex.All(char.IsAsciiHexDigit) &&
            first.SampleHashHex == second.SampleHashHex,
            "NativeShaderValidator.SelfCheckAot must return a deterministic 32-char hex digest repeatable across calls.");

        using var validator = new NativeShaderValidator(shaderDir, openDeviceImmediately: false);
        TestAssert.True(!validator.HasOpenSession, "Session must start closed.");
        for (var cycle = 0; cycle < 3; cycle++)
        {
            if (first.HardwareDeviceAvailable)
            {
                validator.OpenSession();
                TestAssert.True(validator.HasOpenSession, $"Cycle {cycle}: OpenSession must open D3D11 session.");
                validator.OpenSession();
                validator.CloseSession();
                TestAssert.True(!validator.HasOpenSession, $"Cycle {cycle}: CloseSession must clear D3D11 session.");
                validator.CloseSession();
            }
            else
            {
                TestAssert.Equal("SHADER_DEVICE_UNAVAILABLE",
                    AssertThrows<NativeShaderException>(() => validator.OpenSession(), "No GPU must fail cleanly.").Code,
                    "Unavailable GPU error code mismatch.");
                validator.CloseSession();
                TestAssert.True(!validator.HasOpenSession, "Session must stay closed.");
            }
        }

        TestAssert.Equal("SHADER_CONTAINER_INVALID",
            AssertThrows<NativeShaderException>(() => _ = validator.HashBytes(new byte[16]), "Short container must throw.").Code,
            "Truncated container error code.");

        var badMagic = new byte[32];
        "NOPE"u8.CopyTo(badMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(badMagic.AsSpan(24, 4), 32u);
        TestAssert.Equal("SHADER_CONTAINER_INVALID",
            AssertThrows<NativeShaderException>(() => _ = validator.HashBytes(badMagic), "Wrong magic must throw.").Code,
            "Bad magic error code.");

        var badLen = BuildMinimalDxbcContainer();
        BinaryPrimitives.WriteUInt32LittleEndian(badLen.AsSpan(24, 4), 128u);
        TestAssert.Equal("SHADER_CONTAINER_INVALID",
            AssertThrows<NativeShaderException>(() => _ = validator.HashBytes(badLen), "Bad length must throw.").Code,
            "Bad declared length error code.");

        var validDxbc = BuildMinimalDxbcContainer();
        validator.HashBytes(validDxbc).CopyTo(validDxbc.AsSpan(4, 16));
        validator.VerifyContainerHash(validDxbc);
        validDxbc[4] ^= 0xFF;
        TestAssert.Equal("SHADER_SOURCE_CHECKSUM",
            AssertThrows<NativeShaderException>(() => validator.VerifyContainerHash(validDxbc), "Corrupt hash must throw.").Code,
            "Corrupt checksum error code.");
    }

    private static void SelfCheckStaleBundlesAndReparsePointGuard() => WithTempDir("retention", root =>
    {
        var shaderDir = LocateShaderToolsDirectory();
        var check = CampaignConversionEngine.SelfCheckAot(shaderDir, requireHardwareGpu: false);
        TestAssert.True(check.EmbeddedResourceCount == 8 && !string.IsNullOrWhiteSpace(check.SqliteVersion) &&
            check.SqliteVersion != "unknown" && check.ScorchKeyJsonSample.Contains("\"original\":", StringComparison.Ordinal) &&
            !check.ScorchKeyJsonSample.Contains("\"Original\":", StringComparison.Ordinal) &&
            check.ShaderCheck is { SampleHashHex.Length: 32 },
            "CampaignConversionEngine.SelfCheckAot must validate resources, winsqlite3, ScorchGradientKey, and shader DLL.");

        var cacheRoot = Path.Combine(root, "cache");
        SnapshotPublisher.Initialize(cacheRoot);
        var activeId = new string('a', 64);
        var inUseId = new string('b', 64);
        var staleId = new string('c', 64);
        var runtimeDir = Path.Combine(cacheRoot, "runtime");
        var preparedRoot = Path.Combine(runtimeDir, "inputs", "v2-prepared");
        Directory.CreateDirectory(preparedRoot);

        using (var proc = Process.GetCurrentProcess())
            CampaignCacheUsage.Record(cacheRoot, inUseId, proc.Id, proc.StartTime.ToUniversalTime().ToFileTimeUtc());

        foreach (var id in new[] { activeId, inUseId, staleId })
        {
            File.WriteAllText(Path.Combine(runtimeDir, $"v2-bundle-{id}.json"), "{}");
            var dir = Path.Combine(preparedRoot, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "marker.txt"), id);
        }

        SnapshotPublisher.CleanStaleV2Bundles(cacheRoot, activeId);
        TestAssert.True(File.Exists(Path.Combine(runtimeDir, $"v2-bundle-{activeId}.json")) &&
            File.Exists(Path.Combine(runtimeDir, $"v2-bundle-{inUseId}.json")) &&
            !File.Exists(Path.Combine(runtimeDir, $"v2-bundle-{staleId}.json")) &&
            Directory.Exists(Path.Combine(preparedRoot, activeId)) &&
            Directory.Exists(Path.Combine(preparedRoot, inUseId)) &&
            !Directory.Exists(Path.Combine(preparedRoot, staleId)),
            "CleanStaleV2Bundles must remove stale bundle/prepared dirs while retaining active and in-use snapshots.");

        // CampaignOutputRetention.Collect + NTFS directory junction ReparsePoint guard.
        var retRoot = Path.Combine(root, "retention-cache");
        SnapshotPublisher.Initialize(retRoot);
        var keepRel = $"campaign/modules/{new string('1', 64)}/keep.module";
        var staleRel = $"campaign/modules/{new string('2', 64)}/stale.module";
        var keepBytes = Encoding.UTF8.GetBytes("active-module-bytes");
        var staleBytes = Encoding.UTF8.GetBytes("stale-module-bytes-to-collect");
        Directory.CreateDirectory(Path.GetDirectoryName(Paths.Child(retRoot, keepRel))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Paths.Child(retRoot, staleRel))!);
        File.WriteAllBytes(Paths.Child(retRoot, keepRel), keepBytes);
        File.WriteAllBytes(Paths.Child(retRoot, staleRel), staleBytes);

        var manifest = new SnapshotManifest(2, "campaign", "English(US)", activeId, "rules-1", "Pkg", "Prof", activeId,
            [new SnapshotFile("deploy/x1/keep.module", keepRel, keepBytes.Length, Sha256Hex(keepBytes), "module", "campaign")],
            [], [], Complete: true);
        TestAssert.Equal((long)staleBytes.Length, CampaignOutputRetention.Collect(retRoot, activeId, manifest),
            "CampaignOutputRetention.Collect must free stale module bytes.");
        TestAssert.True(File.Exists(Paths.Child(retRoot, keepRel)) && !File.Exists(Paths.Child(retRoot, staleRel)),
            "Retention must keep active module and delete stale module.");

        var outsideDir = Path.Combine(root, "outside-target");
        Directory.CreateDirectory(outsideDir);
        var outsideSentinel = Path.Combine(outsideDir, "sentinel.module");
        File.WriteAllBytes(outsideSentinel, [0xDE, 0xAD, 0xBE, 0xEF]);
        var junctionPath = Path.Combine(retRoot, "campaign", "modules", new string('3', 64));
        CreateDirectoryJunction(junctionPath, outsideDir);
        try
        {
            TestAssert.True((File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0, "Junction must carry ReparsePoint flag.");
            var rpEx = AssertThrows<CoreFailure>(() => _ = CampaignOutputRetention.Collect(retRoot, activeId, manifest),
                "CampaignOutputRetention.Collect must reject directory junctions.");
            TestAssert.Equal("CACHE_REPARSE_POINT", rpEx.Code, "Reparse point guard must report CACHE_REPARSE_POINT.");
            TestAssert.True(File.Exists(outsideSentinel), "Reparse point target file must remain untouched.");
        }
        finally { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); }
    });

    private static string AssertGoldenKey<T>(string label, T value, JsonTypeInfo<T> typeInfo, string expectedJson)
    {
        var actualBytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var actualJson = Encoding.UTF8.GetString(actualBytes);
        TestAssert.True(!actualJson.Contains('\n') && !actualJson.Contains('\r'), $"{label}: JSON must be unindented.");
        TestAssert.Equal(expectedJson, actualJson, $"{label}: UTF-8 JSON drifted from V1 wire format.");
        TestAssert.Equal(Sha256Hex(Encoding.UTF8.GetBytes(expectedJson)), Sha256Hex(actualBytes), $"{label}: SHA-256 digest drifted.");
        return actualJson;
    }

    private static byte[] BuildMinimalDxbcContainer()
    {
        var b = new byte[32];
        "DXBC"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24, 4), 32u);
        return b;
    }

    private static string LocateShaderToolsDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "AsarNexus.slnx"))) continue;
            string[] candidates =
            [
                Path.Combine(dir.FullName, "artifacts", "native", "injector", "Release"),
                Path.Combine(dir.FullName, "artifacts", "native", "shader_tools", "Release"),
                Path.Combine(dir.FullName, "artifacts", "native", "Release"),
            ];
            foreach (var candidate in candidates)
                if (File.Exists(Path.Combine(candidate, NativeShaderValidator.DllFileName))) return candidate;
            break;
        }
        throw new FileNotFoundException($"Could not locate built {NativeShaderValidator.DllFileName} relative to repository root.");
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })
            ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException($"mklink /J failed (exit={proc.ExitCode}): {stdout} {stderr}");
    }

    private static void WithTempDir(string tag, Action<string> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-converter-{tag}-").FullName; try { body(root); } finally { Directory.Delete(root, recursive: true); } }
    private static T AssertThrows<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T ex) { return ex; } throw new InvalidOperationException($"{message} (expected {typeof(T).Name})"); }
    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
