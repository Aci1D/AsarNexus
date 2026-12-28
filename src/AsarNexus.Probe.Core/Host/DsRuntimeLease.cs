using System.Runtime.Versioning;
using System.Security.Cryptography;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Host;

internal sealed record DsVerifiedFileEntry(string RootKind, string Route, string Sha256, long Bytes, string FinalPath);

/// <summary>
/// Read-only LocalDS runtime manifest lease backed by <see cref="DsRuntimeReader"/>.
/// Holds a shared OS read lock on <c>&lt;ArtifactRoot&gt;\runtime.lock</c> for the entire physical run,
/// re-reads the manifest inside the lock, enforces canonical profile closure and dual-tier
/// (<see cref="DsLeaseVerificationDepth.LaunchFastVerify"/> vs <see cref="DsLeaseVerificationDepth.FullContentVerify"/>)
/// content verification, and retains anti-TOCTOU read-share handles on critical readable files.
/// </summary>
internal sealed class DsRuntimeLease : IDisposable
{
    private FileStream? lockStream;
    private readonly List<FileStream> pinnedInputHandles;
    private readonly DsOverlayManifestDto? overlayManifest;
    private readonly DsStandaloneManifestDto? standaloneManifest;

    private DsRuntimeLease(
        DsRuntimeKind kind,
        string artifactRoot,
        string manifestPath,
        string payloadRoot,
        string manifestSha256,
        string? x1Root,
        DsProgramSourceDiscovery programSource,
        DsLaunchTransport plannedTransport,
        DsLeaseVerificationDepth verificationDepth,
        string lockFilePath,
        CampaignLevel targetLevel,
        DsVerifiedFileEntry[] verifiedEntries,
        int enumeratedUninspectedStoreEntries,
        FileStream lockStream,
        List<FileStream> pinnedInputHandles,
        DsOverlayManifestDto? overlayManifest = null,
        DsStandaloneManifestDto? standaloneManifest = null)
    {
        Kind = kind;
        ManifestDirectory = artifactRoot;
        ArtifactRoot = artifactRoot;
        ManifestPath = manifestPath;
        PayloadRoot = payloadRoot;
        ManifestSha256 = manifestSha256;
        X1Root = x1Root;
        ProgramSource = programSource;
        PlannedTransport = plannedTransport;
        VerificationDepth = verificationDepth;
        LockFilePath = lockFilePath;
        TargetLevel = targetLevel;
        VerifiedEntries = verifiedEntries;
        EnumeratedUninspectedStoreEntries = enumeratedUninspectedStoreEntries;
        this.lockStream = lockStream;
        this.pinnedInputHandles = pinnedInputHandles;
        this.overlayManifest = overlayManifest;
        this.standaloneManifest = standaloneManifest;
    }

    internal DsRuntimeKind Kind { get; }
    internal string ArtifactRoot { get; }
    internal string ManifestDirectory { get; }
    internal string ManifestPath { get; }
    internal string PayloadRoot { get; }
    internal string ManifestSha256 { get; }
    internal string? OverlayDirectory => Kind == DsRuntimeKind.Overlay ? PayloadRoot : null;
    internal string? RuntimeDirectory => Kind == DsRuntimeKind.Standalone ? PayloadRoot : null;
    internal string? X1Root { get; }
    internal DsProgramSourceDiscovery ProgramSource { get; }
    internal DsLaunchTransport PlannedTransport { get; }
    internal DsLeaseVerificationDepth VerificationDepth { get; }
    internal string LockFilePath { get; }
    internal CampaignLevel TargetLevel { get; }
    internal DsVerifiedFileEntry[] VerifiedEntries { get; }
    internal IEnumerable<string> PayloadRoutes => (overlayManifest?.Records ??
        DsManifestValidator.StandaloneCoreRecords(standaloneManifest!.Records)).Select(static record => record.Path);
    internal int EnumeratedUninspectedStoreEntries { get; }
    internal bool IsDisposed => Volatile.Read(ref lockStream) is null;

    internal void VerifySceneAvailable(CampaignLevel level)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DsManifestRecordDto[] records;
        string receipt;
        if (overlayManifest is { } overlay)
        {
            var scene = overlay.Scenes.FirstOrDefault(s => s.MapId == level.MapId &&
                string.Equals(s.Scenario, level.Scenario, StringComparison.OrdinalIgnoreCase)) ?? throw MissingScene();
            routes.UnionWith([scene.MainModulePath, scene.MetadataPath, scene.VariantPath]);
            records = overlay.Records;
            receipt = scene.Receipt;
        }
        else if (standaloneManifest is { } standalone)
        {
            var scene = standalone.Scenes.FirstOrDefault(s => s.MapId == level.MapId &&
                string.Equals(s.Scenario, level.Scenario, StringComparison.OrdinalIgnoreCase)) ?? throw MissingScene();
            routes.UnionWith(scene.ModulePaths);
            routes.UnionWith([scene.MetadataPath, scene.VariantPath]);
            records = standalone.Records;
            receipt = scene.Receipt;
        }
        else
        {
            throw MissingScene();
        }

        var payloadPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(PayloadRoot);
        var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (!routes.Remove(record.Path))
                continue;
            var path = CampaignBundleIndex.Child(PayloadRoot, record.Path);
            var identity = DsSourceDiscovery.VerifyFileInRoot(path, PayloadRoot, payloadPrefix, checkedDirs);
            if (identity.Length != record.Bytes)
                throw new ForgeOperationException("DS_SCENE_NOT_FOUND", $"Runtime scene asset '{record.Path}' changed size.");
        }
        if (routes.Count != 0)
            throw MissingScene();
        _ = DsSourceDiscovery.VerifyFileInRoot(CampaignBundleIndex.Child(ArtifactRoot, receipt), ArtifactRoot,
            DsSourceDiscovery.GetCanonicalRootPrefix(ArtifactRoot), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        ForgeOperationException MissingScene() =>
            new("DS_SCENE_NOT_FOUND", $"Scenario '{level.Scenario}' is missing from the current LocalDS lease.");
    }

    internal static DsRuntimeLease Acquire(
        string runtimeRootOrManifest,
        CampaignLevel targetLevel,
        DsLeaseVerificationDepth depth = DsLeaseVerificationDepth.LaunchFastVerify) =>
        Acquire(new DsServerSelection(runtimeRootOrManifest), targetLevel, depth);

    internal static DsRuntimeLease Acquire(
        DsServerSelection selection,
        CampaignLevel targetLevel,
        DsLeaseVerificationDepth depth = DsLeaseVerificationDepth.LaunchFastVerify,
        CancellationToken ct = default) =>
        Acquire(selection, targetLevel, depth, storeStatusOverride: null, ct);

    internal static DsRuntimeLease Acquire(
        DsServerSelection selection,
        CampaignLevel targetLevel,
        DsLeaseVerificationDepth depth,
        GamePackageStatus? storeStatusOverride,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(targetLevel);

        if (string.IsNullOrWhiteSpace(selection.RuntimeRoot))
            throw new ForgeOperationException("DS_RUNTIME_NOT_CONFIGURED", "LocalDS runtime root is required.");

        var preDir = ResolveArtifactRootPreLock(selection.RuntimeRoot);
        var lockPath = Path.Combine(preDir, DsRuntimeReader.RuntimeLockFileName);
        if (!File.Exists(lockPath))
        {
            throw new ForgeOperationException(
                "DS_RUNTIME_MANIFEST_INVALID",
                $"Missing required '{DsRuntimeReader.RuntimeLockFileName}' in artifact root '{preDir}'.");
        }
        if (DsSourceDiscovery.HasReparsePointOrEscape(lockPath, preDir))
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"'{lockPath}' must not be a reparse point.");

        var stream = AcquireSharedReadLock(lockPath);
        var pinned = new List<FileStream>(64);
        try
        {
            ct.ThrowIfCancellationRequested();
            // Authoritative re-read inside the held shared runtime.lock.
            var inspection = DsRuntimeReader.Inspect(selection, checkProgramSource: true, storeStatusOverride, pinned);
            if (!inspection.Ready ||
                inspection.Kind is not { } kind ||
                string.IsNullOrWhiteSpace(inspection.ArtifactRoot) ||
                string.IsNullOrWhiteSpace(inspection.ManifestPath) ||
                string.IsNullOrWhiteSpace(inspection.PayloadRoot) ||
                string.IsNullOrWhiteSpace(inspection.ManifestSha256) ||
                inspection.ProgramSource is not { Found: true } programSource ||
                inspection.PlannedTransport is not { } transport)
            {
                throw new ForgeOperationException(
                    inspection.ErrorCode ?? "DS_RUNTIME_MANIFEST_INVALID",
                    inspection.ErrorMessage ?? "LocalDS runtime manifest validation failed.");
            }

            if (!string.Equals(inspection.ArtifactRoot, preDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new ForgeOperationException("DS_RUNTIME_MANIFEST_INVALID", "Resolved artifact root moved under lock.");
            }

            var verifiedEntries = new List<DsVerifiedFileEntry>(kind == DsRuntimeKind.Standalone ? 1440 : 620);
            var unreadableStoreCount = 0;

            if (kind == DsRuntimeKind.Overlay)
            {
                if (string.IsNullOrWhiteSpace(inspection.X1Root))
                    throw new ForgeOperationException("DS_RUNTIME_X1_MISSING", "Overlay runtime requires a usable X1 content root.");
                VerifyOverlayInLock(inspection, targetLevel, depth, verifiedEntries, pinned, ct);
            }
            else
            {
                VerifyStandaloneInLock(inspection, targetLevel, depth, verifiedEntries, pinned, ct);
            }

            VerifyProgramInLock(inspection, verifiedEntries, ref unreadableStoreCount, ct);

            var adopted = stream;
            stream = null;
            return new DsRuntimeLease(
                kind,
                inspection.ArtifactRoot,
                inspection.ManifestPath,
                inspection.PayloadRoot,
                inspection.ManifestSha256,
                inspection.X1Root,
                programSource,
                transport,
                depth,
                lockPath,
                targetLevel,
                [.. verifiedEntries],
                unreadableStoreCount,
                adopted,
                pinned,
                inspection.OverlayManifest,
                inspection.StandaloneManifest);
        }
        catch
        {
            foreach (var h in pinned) h.Dispose();
            stream?.Dispose();
            throw;
        }
    }

    internal static DsRuntimeLease AcquireLockOnlyForTest(
        string runtimeRootOrManifest,
        CampaignLevel targetLevel,
        DsRuntimeKind kind = DsRuntimeKind.Standalone,
        DsVerifiedFileEntry[]? verifiedEntries = null,
        string? x1Root = null,
        DsProgramSourceDiscovery? programSource = null,
        DsLaunchTransport? plannedTransport = null,
        int enumeratedUninspectedStoreEntries = 0,
        DsStandaloneManifestDto? standaloneManifest = null,
        DsOverlayManifestDto? overlayManifest = null)
    {
        var preDir = ResolveArtifactRootPreLock(runtimeRootOrManifest);
        var lockPath = Path.Combine(preDir, DsRuntimeReader.RuntimeLockFileName);
        if (!File.Exists(lockPath))
            File.WriteAllBytes(lockPath, []);
        var stream = AcquireSharedReadLock(lockPath);
        var payloadRoot = Path.Combine(preDir, "runtime");
        if (!Directory.Exists(payloadRoot))
            payloadRoot = Path.Combine(preDir, "generations", "g1", "payload");
        var prog = programSource ?? new DsProgramSourceDiscovery(true, OverlayProgramSource.UnpackedDirectory, payloadRoot, payloadRoot, Path.Combine(payloadRoot, "halo5server.exe"));
        return new DsRuntimeLease(
            kind,
            preDir,
            File.Exists(runtimeRootOrManifest) ? Path.GetFullPath(runtimeRootOrManifest) : Path.Combine(preDir, DsRuntimeReader.StandaloneManifestFileName),
            payloadRoot,
            new string('0', 64),
            x1Root,
            prog,
            plannedTransport ?? DsLaunchTransport.Win32Standalone,
            DsLeaseVerificationDepth.LaunchFastVerify,
            lockPath,
            targetLevel,
            verifiedEntries ?? [],
            enumeratedUninspectedStoreEntries,
            stream,
            [],
            overlayManifest: overlayManifest,
            standaloneManifest: standaloneManifest);
    }

    public void Dispose()
    {
        foreach (var h in pinnedInputHandles)
        {
            try { h.Dispose(); } catch { }
        }
        pinnedInputHandles.Clear();
        var stream = Interlocked.Exchange(ref lockStream, null);
        stream?.Dispose();
    }

    private static string ResolveArtifactRootPreLock(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (File.Exists(full))
            return Path.GetDirectoryName(full) ?? throw new ForgeOperationException("DS_RUNTIME_MANIFEST_INVALID", "Manifest path has no parent directory.");
        if (!Directory.Exists(full))
            throw new ForgeOperationException("DS_RUNTIME_MANIFEST_MISSING", $"LocalDS runtime directory does not exist: {full}");
        return full;
    }

    internal static FileStream AcquireSharedReadLock(string lockPath)
    {
        const int maxAttempts = 5;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (attempt < maxAttempts)
                    Thread.Sleep(15);
            }
        }

        throw new ForgeOperationException(
            "DS_RUNTIME_LOCK_CONFLICT",
            $"Could not acquire shared read lock on '{lockPath}': {lastError?.Message}",
            lastError);
    }

    private static void VerifyOverlayInLock(
        DsRuntimeInspection inspection,
        CampaignLevel targetLevel,
        DsLeaseVerificationDepth depth,
        List<DsVerifiedFileEntry> verified,
        List<FileStream> pinned,
        CancellationToken ct)
    {
        var manifest = inspection.OverlayManifest!;
        var scene = manifest.Scenes.FirstOrDefault(s => string.Equals(s.Scenario, targetLevel.Scenario, StringComparison.OrdinalIgnoreCase))
            ?? throw new ForgeOperationException("DS_SCENE_NOT_FOUND", $"Scenario '{targetLevel.Scenario}' missing from overlay manifest.");
        if (scene.MapId != targetLevel.MapId)
            throw new ForgeOperationException("DS_SCENE_NOT_FOUND", $"MapId mismatch for '{targetLevel.Scenario}'.");

        var payloadRoot = inspection.PayloadRoot!;
        var artifactRoot = inspection.ArtifactRoot!;
        var x1Root = inspection.X1Root!;
        var payloadRootPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(payloadRoot);
        var artifactRootPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(artifactRoot);
        var x1RootPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(x1Root);
        var payloadVerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifactVerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var x1VerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in manifest.Records)
        {
            ct.ThrowIfCancellationRequested();
            var isTargetAsset = rec.Path.Equals(scene.MainModulePath, StringComparison.OrdinalIgnoreCase) ||
                                rec.Path.Equals(scene.MetadataPath, StringComparison.OrdinalIgnoreCase) ||
                                rec.Path.Equals(scene.VariantPath, StringComparison.OrdinalIgnoreCase) ||
                                rec.Origin == "campaign-variant";
            var hashNow = depth == DsLeaseVerificationDepth.FullContentVerify || isTargetAsset;
            var requireSingleLink = depth == DsLeaseVerificationDepth.FullContentVerify || isTargetAsset;
            var keepHandle = isTargetAsset;
            var entry = VerifyFileEntry(
                "overlay", rec.Path, CampaignBundleIndex.Child(payloadRoot, rec.Path), payloadRoot, payloadRootPrefix, payloadVerifiedDirs,
                rec.Bytes, rec.Sha256, hashNow, requireSingleLink, keepHandle, pinned);
            if (entry is not null)
                verified.Add(entry);
        }

        foreach (var x in manifest.X1AnyRecords)
        {
            ct.ThrowIfCancellationRequested();
            var hashNow = depth == DsLeaseVerificationDepth.FullContentVerify;
            var full = CampaignBundleIndex.Child(x1Root, x.Path);
            if (!File.Exists(full))
                throw new ForgeOperationException("DS_RUNTIME_X1_FILE_MISSING", $"Required X1 overlay file missing: {x.Path}");
            var entry = VerifyFileEntry(
                "x1-any", x.Path, full, x1Root, x1RootPrefix, x1VerifiedDirs, x.Bytes, x.Sha256,
                hashNow, requireSingleLink: false, keepHandle: false, pinned, sizeErrorCode: "DS_RUNTIME_X1_SIZE_CHANGED");
            if (entry is not null)
                verified.Add(entry);
        }

        // Verify scene receipts.
        foreach (var sc in manifest.Scenes)
        {
            ct.ThrowIfCancellationRequested();
            var isTargetReceipt = string.Equals(sc.Name, scene.Name, StringComparison.OrdinalIgnoreCase);
            var receiptPath = CampaignBundleIndex.Child(artifactRoot, sc.Receipt);
            if (!File.Exists(receiptPath))
                throw new ForgeOperationException("CACHE_PAYLOAD_MISSING", $"Missing DS scene receipt: {sc.Receipt}");
            var receiptBytes = new FileInfo(receiptPath).Length;
            var entry = VerifyFileEntry(
                "receipt", sc.Receipt, receiptPath, artifactRoot, artifactRootPrefix, artifactVerifiedDirs, receiptBytes, sc.ReceiptSha256,
                hashNow: depth == DsLeaseVerificationDepth.FullContentVerify || isTargetReceipt,
                requireSingleLink: depth == DsLeaseVerificationDepth.FullContentVerify || isTargetReceipt,
                keepHandle: false, pinned);
            if (entry is not null)
                verified.Add(entry);
        }
    }

    private static void VerifyProgramInLock(
        DsRuntimeInspection inspection,
        List<DsVerifiedFileEntry> verified,
        ref int unreadableStoreCount,
        CancellationToken ct)
    {
        if (inspection.ProgramSource?.SourceKind == OverlayProgramSource.UnpackedDirectory)
        {
            var progRoot = inspection.ProgramSource!.ResolvedRoot!;
            var progPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(progRoot);
            var progVerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var exePath = Path.Combine(progRoot, "halo5server.exe");
            var exeId = DsSourceDiscovery.VerifyFileInRoot(exePath, progRoot, progPrefix, progVerifiedDirs);
            verified.Add(new DsVerifiedFileEntry("program-exe", "halo5server.exe", inspection.ProgramSource.ExecutableSha256!, exeId.Length, exeId.FinalPath));
            VerifyReadableProgramDlls(progRoot, progPrefix, progVerifiedDirs, verified, ct);
        }
        else if (inspection.ProgramSource?.ResolvedRoot is { } storeDir)
        {
            unreadableStoreCount = CountStoreProtectedEntries(storeDir);
        }
    }

    private static void VerifyStandaloneInLock(
        DsRuntimeInspection inspection,
        CampaignLevel targetLevel,
        DsLeaseVerificationDepth depth,
        List<DsVerifiedFileEntry> verified,
        List<FileStream> pinned,
        CancellationToken ct)
    {
        var manifest = inspection.StandaloneManifest!;
        var scene = manifest.Scenes.FirstOrDefault(s => string.Equals(s.Scenario, targetLevel.Scenario, StringComparison.OrdinalIgnoreCase))
            ?? throw new ForgeOperationException("DS_SCENE_NOT_FOUND", $"Scenario '{targetLevel.Scenario}' missing from standalone manifest.");
        if (scene.MapId != targetLevel.MapId)
            throw new ForgeOperationException("DS_SCENE_NOT_FOUND", $"MapId mismatch for '{targetLevel.Scenario}'.");

        var payloadRoot = inspection.PayloadRoot!;
        var artifactRoot = inspection.ArtifactRoot!;
        var payloadRootPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(payloadRoot);
        var artifactRootPrefix = DsSourceDiscovery.GetCanonicalRootPrefix(artifactRoot);
        var payloadVerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifactVerifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetHotAssets = new HashSet<string>(
            scene.ModulePaths.Where(static p => p.StartsWith("deploy/ds/", StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase)
        {
            scene.MetadataPath,
            scene.VariantPath,
        };

        foreach (var rec in DsManifestValidator.StandaloneCoreRecords(manifest.Records))
        {
            ct.ThrowIfCancellationRequested();
            var isHotAsset = targetHotAssets.Contains(rec.Path) || rec.Origin == "campaign-variant";
            var hashNow = depth == DsLeaseVerificationDepth.FullContentVerify || isHotAsset;

            var full = CampaignBundleIndex.Child(payloadRoot, rec.Path);
            var entry = VerifyFileEntry(
                rec.Origin, rec.Path, full, payloadRoot, payloadRootPrefix, payloadVerifiedDirs, rec.Bytes, rec.Sha256,
                hashNow, requireSingleLink: hashNow, keepHandle: isHotAsset, pinned);
            if (entry is not null)
                verified.Add(entry);
        }

        foreach (var sc in manifest.Scenes)
        {
            ct.ThrowIfCancellationRequested();
            var isTargetReceipt = string.Equals(sc.Name, scene.Name, StringComparison.OrdinalIgnoreCase);
            var receiptPath = CampaignBundleIndex.Child(artifactRoot, sc.Receipt);
            if (!File.Exists(receiptPath))
                throw new ForgeOperationException("CACHE_PAYLOAD_MISSING", $"Missing DS scene receipt: {sc.Receipt}");
            var receiptBytes = new FileInfo(receiptPath).Length;
            var entry = VerifyFileEntry(
                "receipt", sc.Receipt, receiptPath, artifactRoot, artifactRootPrefix, artifactVerifiedDirs, receiptBytes, sc.ReceiptSha256,
                hashNow: depth == DsLeaseVerificationDepth.FullContentVerify || isTargetReceipt,
                requireSingleLink: depth == DsLeaseVerificationDepth.FullContentVerify || isTargetReceipt,
                keepHandle: false, pinned);
            if (entry is not null)
                verified.Add(entry);
        }
    }

    private static DsVerifiedFileEntry? VerifyFileEntry(
        string rootKind,
        string route,
        string fullPath,
        string containerRoot,
        string? containerPrefix,
        HashSet<string> verifiedDirs,
        long expectedBytes,
        string expectedSha256,
        bool hashNow,
        bool requireSingleLink,
        bool keepHandle,
        List<FileStream> pinned,
        string sizeErrorCode = "CACHE_SIZE_CHANGED")
    {
        if (!File.Exists(fullPath))
            throw new ForgeOperationException("CACHE_PAYLOAD_MISSING", $"Missing DS file: {route}");

        var identity = DsSourceDiscovery.VerifyFileInRoot(fullPath, containerRoot, containerPrefix, verifiedDirs);

        if (identity.Length != expectedBytes)
            throw new ForgeOperationException(sizeErrorCode, $"Length mismatch for '{route}': expected {expectedBytes}, got {identity.Length}.");

        if (requireSingleLink && OperatingSystem.IsWindows() && identity.NumberOfLinks != 1)
        {
            throw new ForgeOperationException(
                "DS_PHYSICAL_INDEPENDENCE_FAILED",
                $"File '{route}' has NumberOfLinks={identity.NumberOfLinks}; isolated physical copy required.");
        }

        string? computedSha = null;
        if (hashNow || keepHandle)
        {
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (hashNow)
                {
                    computedSha = route.Equals("halo5server.exe", StringComparison.OrdinalIgnoreCase)
                        ? DsSourceDiscovery.VerifyLocalDsExecutablePeAndHash(stream)
                        : Convert.ToHexString(SHA256.HashData(stream));
                    if (!string.Equals(computedSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ForgeOperationException(
                            "CACHE_HASH_MISMATCH",
                            $"Content SHA-256 mismatch for '{route}': expected {expectedSha256}, got {computedSha}.");
                    }
                }

                if (keepHandle)
                    pinned.Add(stream);
                else
                    stream.Dispose();
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        return computedSha is not null
            ? new DsVerifiedFileEntry(rootKind, route, computedSha, expectedBytes, identity.FinalPath)
            : null;
    }

    private static void VerifyReadableProgramDlls(
        string progRoot,
        string? progPrefix,
        HashSet<string> verifiedDirs,
        List<DsVerifiedFileEntry> verified,
        CancellationToken ct)
    {
        foreach (var full in Directory.EnumerateFiles(progRoot, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var dll = Path.GetFileName(full);
            var id = DsSourceDiscovery.VerifyFileInRoot(full, progRoot, progPrefix, verifiedDirs);
            using var s = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            var sha = Convert.ToHexString(SHA256.HashData(s));
            verified.Add(new DsVerifiedFileEntry("program-dll", dll, sha, id.Length, id.FinalPath));
        }
    }

    private static int CountStoreProtectedEntries(string storeDir)
    {
        try
        {
            return Directory.EnumerateFiles(storeDir, "*", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true }).Count();
        }
        catch
        {
            return 1;
        }
    }
}
