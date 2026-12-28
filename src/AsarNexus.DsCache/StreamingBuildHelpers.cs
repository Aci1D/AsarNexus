using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache;

internal static class StreamingBuildHelpers
{
    internal const int StreamBufferBytes = 2 * 1024 * 1024;
    internal const long MinimumDiskHeadroomBytes = 128L * 1024 * 1024;

    private const string OfficialBaseResourceName = "AsarNexus.DsCache.Profiles.official-ds-base-97230.json";

    internal static readonly OfficialDsBaseCatalog BaseCatalog = LoadOfficialBaseCatalog();

    internal static OfficialDsBaseCatalog LoadOfficialBaseCatalog()
    {
        using var stream = typeof(StreamingBuildHelpers).Assembly.GetManifestResourceStream(OfficialBaseResourceName)
            ?? throw new InvalidDataException("Missing embedded official DS base catalog.");
        var doc = JsonSerializer.Deserialize(stream, DsCacheJsonContext.Default.OfficialDsBaseCatalog)
            ?? throw new InvalidDataException("Failed to deserialize embedded official DS base catalog.");

        if (doc.Schema != "asarnexus-ds-base-catalog/1" ||
            doc.Version != DsProfileDigests.ApprovedProfileId ||
            doc.DsExeSha256 != DsProfileDigests.OfficialDsExeSha256 ||
            doc.TotalBytes != DsProfileDigests.ExpectedOfficialBaseBytes ||
            doc.Records.Length != DsProfileDigests.ExpectedOfficialBaseCount ||
            doc.Records.Sum(static r => r.Bytes) != DsProfileDigests.ExpectedOfficialBaseBytes)
        {
            throw new InvalidDataException("Embedded official DS base catalog failed integrity check.");
        }

        var globals = DsCampaignCatalog.EmbeddedCatalog.OfficialGlobals
            .Select(static g => g.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var digestLines = new List<string>(doc.Records.Length);
        foreach (var r in doc.Records)
        {
            if (r.Bytes < 0 ||
                !Regex.IsMatch(r.Sha256, "^[A-F0-9]{64}$") ||
                !seen.Add(r.Path) ||
                globals.Contains(r.Path) ||
                DsManifestValidator.IsMutableRoute(r.Path))
            {
                throw new InvalidDataException("Invalid entry in embedded official DS base catalog: " + r.Path);
            }
            digestLines.Add($"{r.Path.ToLowerInvariant()}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
        }

        if (DsProfileDigests.ComputeCanonicalLinesSha256(digestLines) != DsProfileDigests.OfficialBaseCatalogSha256)
            throw new InvalidDataException("Embedded official DS base catalog canonical digest mismatch.");

        var exe = doc.Records.SingleOrDefault(static r => r.Path == "halo5server.exe");
        if (exe is null || exe.Sha256 != DsProfileDigests.OfficialDsExeSha256)
            throw new InvalidDataException("Embedded official DS base catalog missing halo5server.exe hash match.");

        return doc;
    }

    internal static string ValidateInputRoot(string root, string label, bool expectVersionFile)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Missing {label} directory: {root}");
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(root);
        if (!expectVersionFile)
            return root;

        var resolved = ResolveX1MountRoot(root);
        StreamingVolumeAndLeaseHelpers.EnsureDirectoryNotReparse(resolved);
        if (!File.Exists(Path.Combine(resolved, "version.txt")))
            throw new FileNotFoundException($"Missing {label}/version.txt", Path.Combine(root, "version.txt"));
        return resolved;
    }

    private static string ResolveX1MountRoot(string rawPath)
    {
        var path = rawPath.Trim();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("X1 content requires a fully qualified local path.", nameof(rawPath));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetFileName(root).Equals("deploy", StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root) ?? root;
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            RejectReparsePoint(dir);

        if (!Directory.Exists(root) || IsContentRoot(root))
            return root;

        var mount = Path.Combine(root, "Mount");
        RejectReparsePoint(new DirectoryInfo(mount));
        if (IsContentRoot(mount))
            return mount;

        string? uniqueMount = null;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var child in new DirectoryInfo(root).EnumerateDirectories("*", options))
        {
            var nested = new DirectoryInfo(Path.Combine(child.FullName, "Mount"));
            if (IsReparsePoint(nested) || !IsContentRoot(nested.FullName))
                continue;
            if (uniqueMount is not null)
                return root;
            uniqueMount = nested.FullName;
        }
        return uniqueMount ?? root;
    }

    private static bool HasX1DeployAny(string root)
    {
        var deploy = new DirectoryInfo(Path.Combine(root, "deploy"));
        RejectReparsePoint(deploy);
        var any = new DirectoryInfo(Path.Combine(deploy.FullName, "any"));
        RejectReparsePoint(any);
        return any.Exists;
    }

    private static bool IsContentRoot(string root)
    {
        var version = new FileInfo(Path.Combine(root, "version.txt"));
        RejectReparsePoint(version);
        return HasX1DeployAny(root) || version.Exists;
    }

    private static bool IsReparsePoint(FileSystemInfo entry) =>
        entry.LinkTarget is not null ||
        entry.Attributes != (FileAttributes)(-1) && (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if (IsReparsePoint(entry))
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Reparse point is not allowed in the X1 content path: '{entry.FullName}'.");
    }

    internal static string CreatePartPath(string partsRoot, string relativeRoute)
    {
        var safe = relativeRoute.Replace('/', '_').Replace('\\', '_');
        return Path.Combine(partsRoot, $"{safe}.{Guid.NewGuid():N}.part");
    }

    internal static void MoveAtomic(string partPath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        if (File.Exists(targetPath) && File.GetAttributes(targetPath).HasFlag(FileAttributes.ReadOnly))
            RuntimeBuildDirectory.DeleteFile(targetPath);
        File.Move(partPath, targetPath, overwrite: true);
    }

    internal static void ApplyReadOnlyIfIsolated(string targetPath, string payloadRoot)
    {
        _ = StreamingVolumeAndLeaseHelpers.VerifyPhysicalFileContainment(targetPath, payloadRoot, requireSingleLink: true);
        File.SetAttributes(targetPath, File.GetAttributes(targetPath) | FileAttributes.ReadOnly);
    }

    internal static async Task<(string Sha256, long Bytes)> StreamCopyAndHashFromStreamAsync(
        FileStream src,
        string destPartPath,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPartPath)!);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var dst = new FileStream(destPartPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferBytes, FileOptions.SequentialScan);
            long total = 0;
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, StreamBufferBytes), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                total += read;
            }
            await dst.FlushAsync(ct).ConfigureAwait(false);
            return (Convert.ToHexString(hasher.GetHashAndReset()), total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task<string> StreamHashAsync(string sourcePath, CancellationToken ct)
    {
        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferBytes, FileOptions.SequentialScan);
        return await StreamHashStreamAsync(src, ct).ConfigureAwait(false);
    }

    internal static async Task<string> StreamHashStreamAsync(FileStream src, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, StreamBufferBytes), ct).ConfigureAwait(false)) > 0)
                hasher.AppendData(buffer, 0, read);
            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void Report(
        IProgress<DsBuildProgress>? progress,
        string stage,
        int stageIndex,
        int stageCount,
        long completed,
        long total,
        string? currentItem,
        string? message = null) =>
        progress?.Report(new DsBuildProgress(stage, stageIndex, stageCount, completed, total, currentItem, message ?? currentItem));
}
