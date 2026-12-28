using System.Buffers.Binary;
using System.Text;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Saves;
using AsarNexus.Converter.Storage;
using AsarNexus.DsCache;
using AsarNexus.DsCache.Formats;
using AsarNexus.DsCache.Scnr;
using AsarNexus.V2.Tests.DsCache;

namespace AsarNexus.V2.Tests.Converter;

public static class Wave60ConverterDsCacheP0Suite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Wave60.P0", "PathsAndSafePathsDriveRootAndTraversalGuards",
            PathsAndSafePathsDriveRootAndTraversalGuards);
        registry.Add("Wave60.P0", "DsRuntimeReplaceSucceedsAfterDsMutableWritesCrashNewAndEmptyMode",
            DsRuntimeReplaceSucceedsAfterDsMutableWritesCrashNewAndEmptyMode);
        registry.Add("Wave60.P0", "ConverterAndDsCacheBinaryBoundsAndWgsRecoveryGuards",
            ConverterAndDsCacheBinaryBoundsAndWgsRecoveryGuards);
    }

    private static Task PathsAndSafePathsDriveRootAndTraversalGuards()
    {
        // Drive-root containment in Paths (previously "C:\" + '\' -> "C:\\" returned false!).
        TestAssert.True(Paths.Contains(@"C:\", @"C:\foo"), @"Paths.Contains(C:\, C:\foo) must be true");
        TestAssert.True(Paths.Contains(@"C:\", @"C:\"), @"Paths.Contains(C:\, C:\) must be true");
        TestAssert.True(!Paths.Contains(@"C:\foo", @"C:\foobar"), @"Paths.Contains(C:\foo, C:\foobar) must be false");
        TestAssert.Equal(@"C:\foo\bar", Paths.Child(@"C:\", "foo/bar"), @"Paths.Child(C:\, foo/bar) must succeed");

        var overlap = AssertThrows<CoreFailure>(() => Paths.Separate(@"C:\", @"C:\foo"),
            @"Paths.Separate(C:\, C:\foo) must detect drive-root overlap");
        TestAssert.Equal("PATH_OVERLAP", overlap.Code, "Paths.Separate drive-root overlap error code");

        // SafePaths drive-root, canonicalization, and invalid-segment parity with Paths.
        TestAssert.True(SafePaths.Within(@"C:\", @"C:\foo"), @"SafePaths.Within(C:\, C:\foo) must be true");
        TestAssert.Equal(@"C:\foo\bar", SafePaths.Child(@"C:\", "foo/bar"), @"SafePaths.Child(C:\, foo/bar) must succeed");

        foreach (var badRel in new[] { "../escape", "sub/../escape", "CON", "aux.txt", "a:b", "a\0b", @"a\b" })
        {
            var ex = AssertThrows<CacheException>(() => _ = SafePaths.Child(@"C:\root", badRel),
                $"SafePaths.Child must reject '{badRel}'");
            TestAssert.Equal("PATH_INVALID", ex.Code, $"SafePaths.Child error code for '{badRel}'");
        }

        // SafePaths.Separate must canonicalize non-canonical source before overlap check.
        var sepEx = AssertThrows<CacheException>(
            () => SafePaths.Separate(@"C:\work\cache", @"C:\work\other\..\cache\sub", null),
            "SafePaths.Separate must canonicalize source and reject overlap");
        TestAssert.Equal("CACHE_OVERLAPS_SOURCE", sepEx.Code, "SafePaths.Separate overlap code");

        // PortableManifestPaths.ResolveAnchored(..., allowParentTraversal: false) must reject absolute escapes!
        _ = AssertThrows<InvalidDataException>(
            () => _ = PortableManifestPaths.ResolveAnchored(@"C:\outside\secret.bin", @"C:\anchor", allowParentTraversal: false),
            "ResolveAnchored(allowParentTraversal: false) must reject rooted path outside anchor");
        var inside = PortableManifestPaths.ResolveAnchored(@"C:\anchor\sub\ok.bin", @"C:\anchor", allowParentTraversal: false);
        TestAssert.Equal(@"C:\anchor\sub\ok.bin", inside, "ResolveAnchored(allowParentTraversal: false) accepts rooted child");

        return Task.CompletedTask;
    }

    private static Task DsRuntimeReplaceSucceedsAfterDsMutableWritesCrashNewAndEmptyMode()
    {
        var root = CreateTempDir("ds-replace-mutable");
        try
        {
            var pkgDir = Path.Combine(root, "ds-pkg");
            var x1Dir = Path.Combine(root, "x1");
            Directory.CreateDirectory(x1Dir);
            var manifest = DsCacheSuite.BuildCanonicalOverlayFixture(pkgDir, x1Dir);
            DsManifestStore.SaveOverlay(Path.Combine(pkgDir, DsManifestStore.OverlayManifestFileName), manifest);
            File.WriteAllBytes(Path.Combine(pkgDir, DsManifestStore.RuntimeLockFileName), []);

            var staleManifest = Path.Combine(pkgDir, DsManifestStore.OverlayManifestFileName + ".new");
            File.WriteAllText(staleManifest, "{truncated");
            var legacyStaging = Directory.CreateDirectory(Path.Combine(pkgDir, ".staging"));
            var legacyCheckpoint = Path.Combine(legacyStaging.FullName, "checkpoint.jsonl");
            File.WriteAllText(legacyCheckpoint, "keep");

            using var directory = RuntimeBuildDirectory.Open(pkgDir);
            var target = directory.CheckTarget(DsRuntimeKind.Overlay, allowReplace: true);
            var prepared = directory.Stage(target);
            TestAssert.True(Directory.Exists(prepared.PartsRoot) && File.Exists(target),
                "The new build stages while the existing runtime remains visible.");
            RuntimeBuildDirectory.Cleanup(prepared);
            TestAssert.True(File.Exists(staleManifest) && File.ReadAllText(legacyCheckpoint) == "keep",
                "Cleaning a job preserves unknown staging files and stale sidecars.");

        }
        finally
        {
            CleanupTempDir(root);
        }

        return Task.CompletedTask;
    }

    private static Task ConverterAndDsCacheBinaryBoundsAndWgsRecoveryGuards()
    {
        var root = CreateTempDir("bounds-wgs");
        try
        {
            // 1. NativeShaderValidator.SignAndValidate rejects <32B input with SHADER_CONTAINER_INVALID (NOT ArgumentOutOfRangeException).
            var shaderDir = TryLocateShaderToolsDirectory();
            if (shaderDir is not null)
            {
                using var validator = new NativeShaderValidator(shaderDir, openDeviceImmediately: false);
                var shortEx = AssertThrows<NativeShaderException>(
                    () => _ = validator.SignAndValidate(new byte[10], expectedVersion: 0, ReadOnlySpan<ShaderBindingNative>.Empty),
                    "SignAndValidate must reject <32B container with NativeShaderException");
                TestAssert.Equal("SHADER_CONTAINER_INVALID", shortEx.Code, "Short container error code");
            }

            // 2. AudioPackage rejects 32-bit block*blockSize multiplication overflow (negative long offset with payloadSize==0).
            var akpk = new byte[28 + 4 + 20];
            "AKPK"u8.CopyTo(akpk);
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(4), (uint)(akpk.Length - 8));
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(8), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(16), 24u); // bank table = 4 + 20
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(28), 1u);  // 1 bank entry
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(32), 101u); // id
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(36), 0x80000001u); // block
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(40), 0u); // payloadSize == 0
            BinaryPrimitives.WriteUInt32LittleEndian(akpk.AsSpan(44), 0xFFFFFFFFu); // multiplier -> overflows signed 64-bit if unchecked
            using (var ms = new MemoryStream(akpk))
            {
                var audioEx = AssertThrows<CoreFailure>(() => _ = new AudioPackage(ms),
                    "AudioPackage must reject overflowing block*multiplier offset");
                TestAssert.Equal("AUDIO_PACKAGE_INVALID", audioEx.Code, "AudioPackage overflow error code");
            }

            // 3. ModuleConverter.ReadHeader rejects overflowing tag count with InvalidDataException (not OverflowException/OOM).
            var badMohd = new byte[56];
            "mohd"u8.CopyTo(badMohd);
            BinaryPrimitives.WriteInt32LittleEndian(badMohd.AsSpan(4), 23);
            BinaryPrimitives.WriteInt32LittleEndian(badMohd.AsSpan(16), int.MaxValue / 2);
            using (var ms = new MemoryStream(badMohd))
            {
                _ = AssertThrows<InvalidDataException>(() => _ = ModuleConverter.ReadHeader(ms),
                    "ModuleConverter.ReadHeader must reject huge tag count with InvalidDataException");
            }

            // 4. UcshHeadLayout.Parse preserves logical x1: identifiers without prepending CWD.
            var minUcsh = new byte[80];
            "ucsh"u8.CopyTo(minUcsh);
            BinaryPrimitives.WriteInt32LittleEndian(minUcsh.AsSpan(4), 27);
            BinaryPrimitives.WriteUInt32LittleEndian(minUcsh.AsSpan(60), 80u); // dataStart = 80
            var parsedUcsh = UcshHeadLayout.Parse(minUcsh, "x1:deploy/x1/test.module#tag[0]");
            TestAssert.Equal("x1:deploy/x1/test.module#tag[0]", parsedUcsh.Input.Path,
                "UcshHeadLayout must preserve logical x1: identifier without CWD leakage");

            // 5. RestoreTransaction.ListPending skips non-GUID stray dirs and other accounts' journals.
            var txRoot = Path.Combine(root, "transactions");
            Directory.CreateDirectory(Path.Combine(txRoot, "not-a-guid-stray"));
            var otherTxId = Guid.NewGuid().ToString("N");
            var ownTxId = Guid.NewGuid().ToString("N");
            var safetyId = Guid.NewGuid().ToString("N");
            RestoreTransaction.WriteJournal(txRoot, otherTxId, new RestoreJournal(
                1, "other-account", Path.Combine(root, "wgs-other"), "loc-1", safetyId, "Prepared"));
            RestoreTransaction.WriteJournal(txRoot, ownTxId, new RestoreJournal(
                1, "current-account", Path.Combine(root, "wgs-own"), "loc-2", safetyId, "Prepared"));

            var pending = RestoreTransaction.ListPending(txRoot, "current-account");
            TestAssert.Equal(1, pending.Length, "ListPending returns only current account's pending journal");
            TestAssert.Equal(ownTxId, pending[0].Id, "ListPending matched current account's journal ID");

            // 6. Shared WGS save.lock: holding <backupDir>\save.lock causes ForgeControlStore (with lockDirectory) to throw SAVE_BUSY.
            var backupDir = Path.Combine(root, "wgs-backups");
            var controlBackupDir = Path.Combine(backupDir, "control-backups");
            var fakeWgsDir = Path.Combine(root, "fake-wgs");
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(fakeWgsDir);
            using (new FileStream(Path.Combine(backupDir, "save.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var controlStore = new ForgeControlStore(new AlwaysClosedGate(), lockDirectory: backupDir);
                var busyEx = AssertThrows<CoreFailure>(
                    () => _ = controlStore.Apply(fakeWgsDir, controlBackupDir, new ForgeControlEdit("fixture", SquadCommandKey: "x")),
                    "ForgeControlStore sharing backupDir save.lock must fail with SAVE_BUSY when SaveArchiveStore lock is held");
                TestAssert.Equal("SAVE_BUSY", busyEx.Code, "Shared WGS save.lock error code");
            }
        }
        finally
        {
            CleanupTempDir(root);
        }

        return Task.CompletedTask;
    }

    private static void WriteFile(string root, string rel, int size)
    {
        var full = DsManifestStore.Child(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[size]);
    }

    private static string? TryLocateShaderToolsDirectory()
    {
        for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor is not null; cursor = cursor.Parent)
        {
            var candidate = Path.Combine(cursor.FullName, "artifacts", "native", "Release");
            if (File.Exists(Path.Combine(candidate, NativeShaderValidator.DllFileName)))
                return candidate;
        }
        return null;
    }

    private static T AssertThrows<T>(Action action, string label) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}: expected {typeof(T).Name} but threw {ex.GetType().Name}: {ex.Message}", ex);
        }

        throw new InvalidOperationException($"{label}: expected {typeof(T).Name} but succeeded.");
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"asarnexus-w60-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class AlwaysClosedGate : IGameProcessGate
    {
        public bool IsForgeRunning() => false;
        public void EnsureForgeClosed() { }
    }
}
