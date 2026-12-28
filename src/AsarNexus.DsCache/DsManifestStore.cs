using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;

namespace AsarNexus.DsCache;

/// <summary>
/// Atomic manifest storage, strict schema/2 validation, physical independence verification,
/// and OS <c>runtime.lock</c> concurrency guard for LocalDS Overlay and Standalone runtimes.
/// Uses <see cref="AsarNexus.Contracts.Coop"/> DTOs directly with zero sidecar hash files.
/// </summary>
public static class DsManifestStore
{
    public const string DsExeSha256 = DsProfileDigests.OfficialDsExeSha256;
    public const string OverlayManifestFileName = "ds-overlay-manifest.json";
    public const string StandaloneManifestFileName = "runtime-manifest.json";
    public const string RuntimeLockFileName = "runtime.lock";

    public static string[] DefaultMutableFiles =>
        DsManifestValidator.DefaultMutableRoutes.ToArray();

    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    public static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default) =>
        StreamingBuildHelpers.StreamHashAsync(path, ct);

    public static string Child(string root, string relative)
    {
        if (!DsManifestValidator.IsValidCanonicalRelativeRoute(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Noncanonical runtime route: " + relative);

        var resolvedRoot = PortableManifestPaths.Absolute(root);
        var sepRoot = resolvedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? resolvedRoot
            : resolvedRoot + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(relative.Replace('/', Path.DirectorySeparatorChar), resolvedRoot);
        if (!path.StartsWith(sepRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Runtime route escaped package: " + relative);
        return path;
    }

    /// <summary>
    /// Acquires an exclusive OS write lock on <paramref name="lockPath"/> (<c>FileShare.None</c>),
    /// mutually excluding any active LocalDS reader (<c>DsRuntimeLease</c> holding <c>FileShare.Read</c>)
    /// or concurrent builder. Throws <see cref="DsCacheException"/> with code <c>DS_RUNTIME_IN_USE</c>
    /// immediately on sharing or lock violation.
    /// </summary>
    public static FileStream AcquireExclusiveLock(string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            throw new DsCacheException(
                DsCacheErrorCodes.RuntimeInUse,
                $"Runtime lock is already held by an active LocalDS or build process: {lockPath}",
                ex);
        }
    }

    public static void SaveOverlay(string manifestPath, DsOverlayManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        DsManifestValidator.ValidateOverlay(manifest);
        WriteAtomic(manifestPath, manifest, DsCacheJsonContext.Default.DsOverlayManifestDto);
    }

    public static void SaveStandalone(string manifestPath, DsStandaloneManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        DsManifestValidator.ValidateStandalone(manifest);
        WriteAtomic(manifestPath, manifest, DsCacheJsonContext.Default.DsStandaloneManifestDto);
    }

    public static DsOverlayManifestDto ReadOverlay(string manifestOrDirPath)
    {
        var manifestPath = ResolveSingleManifestFile(manifestOrDirPath, expectedOverlay: true);
        var json = File.ReadAllText(manifestPath);
        var m = JsonSerializer.Deserialize(json, DsCacheJsonContext.Default.DsOverlayManifestDto)
            ?? throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay manifest missing: " + manifestPath);

        DsManifestValidator.ValidateOverlay(m);
        return m;
    }

    public static DsStandaloneManifestDto ReadStandalone(string manifestOrDirPath)
    {
        var manifestPath = ResolveSingleManifestFile(manifestOrDirPath, expectedOverlay: false);
        var json = File.ReadAllText(manifestPath);
        var m = JsonSerializer.Deserialize(json, DsCacheJsonContext.Default.DsStandaloneManifestDto)
            ?? throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone manifest missing: " + manifestPath);

        DsManifestValidator.ValidateStandalone(m);
        return m;
    }

    public static OverlayIntegrityResult VerifyOverlay(
        string manifestOrDirPath,
        string? x1SourceRoot = null,
        bool full = true,
        bool verifyModuleReadback = false) =>
        VerifyOverlayAsync(manifestOrDirPath, x1SourceRoot, full, verifyModuleReadback).GetAwaiter().GetResult();

    public static RuntimeIntegrityResult VerifyStandalone(
        string manifestOrDirPath,
        bool full = true,
        bool verifyModuleReadback = false) =>
        VerifyStandaloneAsync(manifestOrDirPath, full, verifyModuleReadback).GetAwaiter().GetResult();

    public static async Task<OverlayIntegrityResult> VerifyOverlayAsync(
        string manifestOrDirPath,
        string? x1SourceRoot = null,
        bool full = true,
        bool verifyModuleReadback = false,
        IProgress<DsBuildProgress>? progress = null,
        CancellationToken ct = default,
        bool verifyX1 = true)
    {
        var manifestPath = ResolveSingleManifestFile(manifestOrDirPath, expectedOverlay: true);
        var artifactRoot = Path.GetDirectoryName(manifestPath)!;
        using var runtimeLock = AcquireSharedLock(artifactRoot);
        var m = ReadOverlay(manifestPath);

        var payloadRoot = Child(artifactRoot, m.PayloadRoot);
        if (!Directory.Exists(payloadRoot))
            throw new InvalidDataException("Overlay payload directory missing: " + m.PayloadRoot);
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(artifactRoot);
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(payloadRoot);

        var effectiveX1Raw = !string.IsNullOrWhiteSpace(x1SourceRoot) ? x1SourceRoot : m.SuggestedX1Root;
        string? resolvedX1 = null;
        if (verifyX1 && !string.IsNullOrWhiteSpace(effectiveX1Raw))
        {
            var absX1 = PortableManifestPaths.ResolveManifestPath(effectiveX1Raw, artifactRoot, allowParentTraversal: true);
            resolvedX1 = StreamingBuildHelpers.ValidateInputRoot(absX1, "x1Root", expectVersionFile: true);
        }

        var checkX1 = resolvedX1 is not null;
        long totalItems = m.Records.Length + (checkX1 ? m.X1AnyRecords.Length : 0) + m.Scenes.Length;
        long completed = 0;

        var payloadPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(payloadRoot);
        var artifactPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(artifactRoot);
        var payloadDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifactDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in m.Records)
        {
            ct.ThrowIfCancellationRequested();
            var path = Child(payloadRoot, r.Path);
            var id = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(path, payloadRoot, requireSingleLink: true, payloadPrefix, payloadDirs);
            if (id.Length != r.Bytes)
                throw new InvalidDataException("Overlay file size changed: " + r.Path);
            if (full && await ComputeFileSha256Async(path, ct).ConfigureAwait(false) != r.Sha256)
                throw new InvalidDataException("Overlay file hash changed: " + r.Path);
            if (verifyModuleReadback && r.Origin == "ds-converted")
                _ = StandaloneReadback.VerifyConvertedModuleStructure(path);
            StreamingBuildHelpers.Report(progress, "verify-overlay", 1, 1, ++completed, totalItems, r.Path);
        }

        if (checkX1)
        {
            var x1Prefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(resolvedX1!);
            var x1Dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in m.X1AnyRecords)
            {
                ct.ThrowIfCancellationRequested();
                var path = Child(resolvedX1!, x.Path);
                var id = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(path, resolvedX1!, requireSingleLink: false, x1Prefix, x1Dirs);
                if (id.Length != x.Bytes)
                    throw new InvalidDataException("Overlay x1-any file size changed: " + x.Path);
                if (full && await ComputeFileSha256Async(path, ct).ConfigureAwait(false) != x.Sha256)
                    throw new InvalidDataException("Overlay x1-any file hash changed: " + x.Path);
                StreamingBuildHelpers.Report(progress, "verify-overlay", 1, 1, ++completed, totalItems, x.Path);
            }
        }

        foreach (var s in m.Scenes)
        {
            ct.ThrowIfCancellationRequested();
            var receiptPath = Child(artifactRoot, s.Receipt);
            _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(receiptPath, artifactRoot, requireSingleLink: true, artifactPrefix, artifactDirs);
            if (full && await ComputeFileSha256Async(receiptPath, ct).ConfigureAwait(false) != s.ReceiptSha256)
                throw new InvalidDataException("Overlay scene receipt hash changed: " + s.Name);
            StreamingBuildHelpers.Report(progress, "verify-overlay", 1, 1, ++completed, totalItems, s.Receipt);
        }

        var manifestHash = await ComputeFileSha256Async(manifestPath, ct).ConfigureAwait(false);
        return new OverlayIntegrityResult(
            "OVERLAY_INTEGRITY_PASS",
            "overlay",
            artifactRoot,
            payloadRoot,
            m.Records.Length,
            checkX1 ? m.X1AnyRecords.Length : 0,
            m.Records.Sum(static r => r.Bytes),
            checkX1 ? m.X1AnyRecords.Sum(static r => r.Bytes) : 0L,
            full,
            PhysicalIndependenceVerified: true,
            manifestHash);
    }

    public static async Task<RuntimeIntegrityResult> VerifyStandaloneAsync(
        string manifestOrDirPath,
        bool full = true,
        bool verifyModuleReadback = false,
        IProgress<DsBuildProgress>? progress = null,
        CancellationToken ct = default)
    {
        var manifestPath = ResolveSingleManifestFile(manifestOrDirPath, expectedOverlay: false);
        var artifactRoot = Path.GetDirectoryName(manifestPath)!;
        using var runtimeLock = AcquireSharedLock(artifactRoot);
        var m = ReadStandalone(manifestPath);

        var payloadRoot = Child(artifactRoot, m.PayloadRoot);
        if (!Directory.Exists(payloadRoot))
            throw new InvalidDataException("Standalone payload directory missing: " + m.PayloadRoot);
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(artifactRoot);
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(payloadRoot);

        var records = DsManifestValidator.StandaloneCoreRecords(m.Records);
        long totalItems = records.Length + m.Scenes.Length;
        long completed = 0;

        var payloadPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(payloadRoot);
        var artifactPrefix = StreamingVolumeAndLeaseHelpers.TryGetRootFinalPrefix(artifactRoot);
        var payloadDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifactDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in records)
        {
            ct.ThrowIfCancellationRequested();
            var path = Child(payloadRoot, r.Path);
            var id = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(path, payloadRoot, requireSingleLink: true, payloadPrefix, payloadDirs);
            if (id.Length != r.Bytes)
                throw new InvalidDataException("Standalone file size changed: " + r.Path);
            if (full && await ComputeFileSha256Async(path, ct).ConfigureAwait(false) != r.Sha256)
                throw new InvalidDataException("Standalone file hash changed: " + r.Path);
            if (verifyModuleReadback && r.Origin == "ds-converted")
                _ = StandaloneReadback.VerifyConvertedModuleStructure(path);
            StreamingBuildHelpers.Report(progress, "verify-standalone", 1, 1, ++completed, totalItems, r.Path);
        }

        foreach (var s in m.Scenes)
        {
            ct.ThrowIfCancellationRequested();
            var receiptPath = Child(artifactRoot, s.Receipt);
            _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(receiptPath, artifactRoot, requireSingleLink: true, artifactPrefix, artifactDirs);
            if (full && await ComputeFileSha256Async(receiptPath, ct).ConfigureAwait(false) != s.ReceiptSha256)
                throw new InvalidDataException("Standalone scene receipt hash changed: " + s.Name);
            StreamingBuildHelpers.Report(progress, "verify-standalone", 1, 1, ++completed, totalItems, s.Receipt);
        }

        var manifestHash = await ComputeFileSha256Async(manifestPath, ct).ConfigureAwait(false);
        return new RuntimeIntegrityResult(
            "RUNTIME_INTEGRITY_PASS",
            artifactRoot,
            payloadRoot,
            records.Length,
            records.Sum(static r => r.Bytes),
            full,
            PhysicalIndependenceVerified: true,
            manifestHash);
    }

    internal static void WriteAtomic<T>(string manifestPath, T data, JsonTypeInfo<T> typeInfo)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(data, typeInfo);
        WriteAtomicBytes(manifestPath, utf8);
    }

    internal static void WriteAtomicBytes(string manifestPath, byte[] utf8Bytes)
    {
        var fullPath = PortableManifestPaths.Absolute(manifestPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = fullPath + $".{Guid.NewGuid():N}.new";
        var ownsTemp = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                stream.Write(utf8Bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (ownsTemp && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static FileStream AcquireSharedLock(string artifactRoot)
    {
        var lockPath = Path.Combine(artifactRoot, RuntimeLockFileName);
        if (!File.Exists(lockPath))
            throw new InvalidDataException($"Runtime lock '{RuntimeLockFileName}' missing in artifact root: {artifactRoot}");
        if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Runtime lock must not be a reparse point: {lockPath}");
        try
        {
            return new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            throw new DsCacheException(DsCacheErrorCodes.RuntimeInUse, $"A build is using '{lockPath}'.", error);
        }
    }

    internal static void ValidateDsPe(string dsExePath)
    {
        if (!File.Exists(dsExePath))
            throw new InvalidDataException("DS PE missing: " + dsExePath);
        try
        {
            using var exeStream = new FileStream(dsExePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(exeStream);
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.IsDll)
                throw new InvalidDataException("DS PE invalid architecture.");
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("DS PE header invalid.", error);
        }
    }

    private static string ResolveSingleManifestFile(string manifestOrDirPath, bool expectedOverlay)
    {
        var resolved = PortableManifestPaths.ResolveCliPath(manifestOrDirPath);
        var defaultFile = expectedOverlay ? OverlayManifestFileName : StandaloneManifestFileName;
        var siblingFile = expectedOverlay ? StandaloneManifestFileName : OverlayManifestFileName;

        string artifactRoot;
        string targetManifest;
        if (Directory.Exists(resolved))
        {
            artifactRoot = resolved;
            targetManifest = Path.Combine(resolved, defaultFile);
        }
        else
        {
            artifactRoot = Path.GetDirectoryName(resolved)
                ?? throw new InvalidDataException("Manifest path has no parent directory: " + resolved);
            targetManifest = resolved;
        }

        if (File.Exists(Path.Combine(artifactRoot, defaultFile)) &&
            File.Exists(Path.Combine(artifactRoot, siblingFile)))
        {
            throw new DsCacheException(
                DsCacheErrorCodes.AmbiguousManifest,
                $"Directory '{artifactRoot}' contains both {OverlayManifestFileName} and {StandaloneManifestFileName}.");
        }

        return targetManifest;
    }
}
