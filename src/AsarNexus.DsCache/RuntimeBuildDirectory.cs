using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.DsCache;

/// <summary>Owns a staged build and its reversible file publication under runtime.lock.</summary>
internal sealed partial class RuntimeBuildDirectory(string artifactRoot, FileStream lease) : IDisposable
{
    internal const string PayloadRoute = "payload";
    internal const string ReceiptsRoute = "receipts";
    private const string StagingRoute = ".staging";
    private const string OverlayManifest = DsManifestStore.OverlayManifestFileName;
    private const string StandaloneManifest = DsManifestStore.StandaloneManifestFileName;

    internal sealed record PreparedBuild(string StagingRoot, string WorkRoot, string PayloadRoot, string PartsRoot,
        string TargetManifestPath);

    internal static RuntimeBuildDirectory Open(string output, params string[] inputs)
    {
        output = PortableManifestPaths.Absolute(output);
        AssertSafeOutputDirectory(output, inputs);
        EnsureDirectory(output);
        var lockPath = Path.Combine(output, DsManifestStore.RuntimeLockFileName);
        CheckFilePath(lockPath);
        return new(output, DsManifestStore.AcquireExclusiveLock(lockPath));
    }

    internal string CheckTarget(DsRuntimeKind kind, bool allowReplace)
    {
        var manifestPath = Path.Combine(artifactRoot, kind == DsRuntimeKind.Overlay ? OverlayManifest : StandaloneManifest);
        var otherPath = Path.Combine(artifactRoot, kind == DsRuntimeKind.Overlay ? StandaloneManifest : OverlayManifest);
        CheckFilePath(manifestPath);
        CheckFilePath(otherPath);
        if (File.Exists(otherPath))
        {
            var code = File.Exists(manifestPath) ? DsCacheErrorCodes.AmbiguousManifest : DsCacheErrorCodes.ArtifactKindMismatch;
            throw new DsCacheException(code, $"Artifact root '{artifactRoot}' contains a manifest for another DS runtime kind.");
        }

        var payload = Path.Combine(artifactRoot, PayloadRoute);
        var receipts = Path.Combine(artifactRoot, ReceiptsRoute);
        CheckDirectoryPath(payload);
        CheckDirectoryPath(receipts);
        if (!allowReplace && (File.Exists(manifestPath) || Directory.Exists(payload) || Directory.Exists(receipts)))
            throw new DsCacheException(DsCacheErrorCodes.OutputReplaceRequired,
                $"Confirm replacement of existing DS artifacts in '{artifactRoot}'.");
        return manifestPath;
    }

    internal PreparedBuild Stage(string manifestPath)
    {
        var staging = Path.Combine(artifactRoot, StagingRoute);
        EnsureDirectory(staging);
        var work = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(work, PayloadRoute);
        var parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(parts);
        return new(staging, work, payload, parts, manifestPath);
    }

    internal void Publish(PreparedBuild build, DsRuntimeKind kind, bool allowReplace,
        IEnumerable<string> candidateRoutes, byte[] manifestBytes)
    {
        CheckTarget(kind, allowReplace);
        var incoming = new HashSet<string>(candidateRoutes, StringComparer.OrdinalIgnoreCase);
        var existing = ReadPriorRoutes(build.TargetManifestPath, kind);
        var stageManifest = Path.Combine(build.WorkRoot, Path.GetFileName(build.TargetManifestPath));
        DsManifestStore.WriteAtomicBytes(stageManifest, manifestBytes);
        var restoredBy = new Stack<(string Current, string Previous)>();

        // Move names that belong to either manifest, preserving everything else in shared directories.
        var affected = incoming.Concat(existing).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var route in affected)
        {
            var target = DsManifestStore.Child(artifactRoot, route);
            CheckDirectoryPath(Path.GetDirectoryName(target)!);
            CheckFilePath(target);
        }

        try
        {
            foreach (var route in affected)
            {
                var target = DsManifestStore.Child(artifactRoot, route);
                if (File.Exists(target))
                {
                    var backup = DsManifestStore.Child(build.WorkRoot, "previous/" + route);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Move(target, backup);
                    restoredBy.Push((backup, target));
                }

                if (incoming.Contains(route))
                {
                    var source = DsManifestStore.Child(build.WorkRoot, route);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(source, target);
                    restoredBy.Push((target, source));
                }
            }
            File.Move(stageManifest, build.TargetManifestPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                while (restoredBy.TryPop(out var move))
                    File.Move(move.Current, move.Previous);
            }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
            {
                // Keep the backups when a second filesystem failure prevents rollback.
                throw new AggregateException($"DS publication could not be restored. Backups remain in '{build.WorkRoot}'.",
                    error, rollbackError);
            }
            throw;
        }
    }

    private IEnumerable<string> ReadPriorRoutes(string manifestPath, DsRuntimeKind kind)
    {
        if (!File.Exists(manifestPath))
            return [];
        try
        {
            if (kind == DsRuntimeKind.Overlay)
            {
                var prior = DsManifestStore.ReadOverlay(manifestPath);
                return ManagedRoutes(prior.PayloadRoot, prior.ReceiptsRoot,
                    prior.Records.Select(r => prior.PayloadRoot + "/" + r.Path), prior.Scenes.Select(s => s.Receipt));
            }
            var standalone = DsManifestStore.ReadStandalone(manifestPath);
            return ManagedRoutes(standalone.PayloadRoot, standalone.ReceiptsRoot,
                standalone.Records.Select(r => standalone.PayloadRoot + "/" + r.Path), standalone.Scenes.Select(s => s.Receipt));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // An invalid prior manifest cannot establish ownership of any obsolete files.
            return [];
        }
    }

    private static IEnumerable<string> ManagedRoutes(string payload, string receipts,
        IEnumerable<string> payloadFiles, IEnumerable<string> receiptFiles)
    {
        if (payload == PayloadRoute && receipts == ReceiptsRoute)
            return payloadFiles.Concat(receiptFiles);

        var segments = payload.Split('/');
        return segments is ["generations", _, PayloadRoute] && receipts == $"generations/{segments[1]}/{ReceiptsRoute}"
            ? payloadFiles.Concat(receiptFiles) : [];
    }

    internal static void Cleanup(PreparedBuild build)
    {
        void RemoveOwnedTree(DirectoryInfo folder)
        {
            if (IsLinkOrReparsePoint(folder))
                throw new IOException($"Staging directory changed identity: '{folder.FullName}'.");
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (IsLinkOrReparsePoint(entry))
                    throw new IOException($"Staging entry changed identity: '{entry.FullName}'.");
                if (entry is DirectoryInfo child)
                    RemoveOwnedTree(child);
                else
                    DeleteFile(entry.FullName);
            }
            folder.Delete();
        }

        RemoveOwnedTree(new DirectoryInfo(build.WorkRoot));
        if (!Directory.EnumerateFileSystemEntries(build.StagingRoot).Any())
            Directory.Delete(build.StagingRoot);
    }

    private static void EnsureDirectory(string path)
    {
        CheckDirectoryPath(path);
        Directory.CreateDirectory(path);
        CheckDirectoryPath(path);
    }

    private static void CheckDirectoryPath(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
        {
            if (IsLinkOrReparsePoint(dir))
                throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Refusing reparse directory: '{dir.FullName}'.");
            if (File.Exists(dir.FullName))
                throw new IOException($"Expected a regular directory at '{dir.FullName}'.");
        }
    }

    private static void CheckFilePath(string path)
    {
        if (IsLinkOrReparsePoint(new FileInfo(path)))
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Refusing reparse file: '{path}'.");
        if (Directory.Exists(path))
            throw new IOException($"Expected a regular file at '{path}'.");
    }

    private static bool IsLinkOrReparsePoint(FileSystemInfo info) =>
        info.LinkTarget is not null ||
        info.Attributes != (FileAttributes)(-1) && (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static DsCacheException Unmanaged(string path) =>
        new(DsCacheErrorCodes.OutputNotManaged, $"Refusing to modify the protected output directory '{path}'.");

    private static void AssertSafeOutputDirectory(string output, params string[] inputs)
    {
        if (string.Equals(Path.GetPathRoot(output), output, StringComparison.OrdinalIgnoreCase))
            throw Unmanaged(output);

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.LocalApplicationData,
        })
        {
            var special = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(special))
            {
                var cleanSpecial = PortableManifestPaths.Absolute(special);
                if (PortableManifestPaths.Contains(output, cleanSpecial))
                    throw Unmanaged(output);
            }
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
        })
        {
            var special = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(special))
            {
                var cleanSpecial = PortableManifestPaths.Absolute(special);
                if (PortableManifestPaths.Contains(cleanSpecial, output) || PortableManifestPaths.Contains(output, cleanSpecial))
                    throw Unmanaged(output);
            }
        }

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir) && Path.IsPathFullyQualified(baseDir))
        {
            var cleanBase = PortableManifestPaths.Absolute(baseDir);
            if (PortableManifestPaths.Contains(cleanBase, output) || PortableManifestPaths.Contains(output, cleanBase))
                throw Unmanaged(output);
        }

        var outputPhysical = StreamingVolumeAndLeaseHelpers.ResolveCanonicalPhysicalPath(output);
        var hasOutputId = StreamingVolumeAndLeaseHelpers.TryQueryDirectoryIdentity(output, out var outputId);

        foreach (var input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input))
                continue;
            var cleanInput = PortableManifestPaths.Absolute(input);
            if (PortableManifestPaths.Contains(cleanInput, output) || PortableManifestPaths.Contains(output, cleanInput))
                throw new DsCacheException(DsCacheErrorCodes.OutputNotManaged, "Output directory and input roots must be disjoint: " + input);

            var inputPhysical = StreamingVolumeAndLeaseHelpers.ResolveCanonicalPhysicalPath(cleanInput);
            if (PortableManifestPaths.Contains(inputPhysical, outputPhysical) || PortableManifestPaths.Contains(outputPhysical, inputPhysical))
                throw new DsCacheException(DsCacheErrorCodes.OutputNotManaged, "Output directory physically overlaps input root: " + input);

            if (hasOutputId &&
                StreamingVolumeAndLeaseHelpers.TryQueryDirectoryIdentity(cleanInput, out var inputId) &&
                outputId.VolumeSerialNumber == inputId.VolumeSerialNumber &&
                outputId.FileIndex == inputId.FileIndex)
            {
                throw new DsCacheException(DsCacheErrorCodes.OutputNotManaged, "Output directory aliases input physical identity: " + input);
            }
        }

        for (var ancestor = new DirectoryInfo(output); ancestor is not null; ancestor = ancestor.Parent)
        {
            var isPcCache = File.Exists(Path.Combine(ancestor.FullName, "cache.json")) ||
                File.Exists(Path.Combine(ancestor.FullName, "playable.json")) ||
                File.Exists(Path.Combine(ancestor.FullName, "layout-v3.json"));
            if (!isPcCache) continue;

            var route = Path.GetRelativePath(ancestor.FullName, output);
            var first = route.Split(Path.DirectorySeparatorChar, 2)[0];
            if (route == "." || first.Equals("campaign", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("base", StringComparison.OrdinalIgnoreCase) || first.Equals("runtime", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("archive", StringComparison.OrdinalIgnoreCase) || first.Equals("multiplayer", StringComparison.OrdinalIgnoreCase))
                throw Unmanaged(output);
        }
    }

    internal static void DeleteFile(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
        {
            File.Delete(path);
            return;
        }

        // Preserve read-only delete safety without mutating attributes through a link.
        const uint deleteAccess = 0x00010000;
        const uint openExisting = 3;
        const uint openLinkEntry = 0x00200000;
        const int fileDispositionInfoEx = 21;
        uint flags = 0x01 | 0x02 | 0x10;
        using var handle = CreateFileW(StreamingVolumeAndLeaseHelpers.Win32Path(path), deleteAccess, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            openExisting, openLinkEntry, IntPtr.Zero);
        if (handle.IsInvalid || !SetFileInformationByHandle(handle, fileDispositionInfoEx, ref flags, sizeof(uint)))
            throw new IOException("Could not remove owned read-only file: " + path, new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    public void Dispose() => lease.Dispose();

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare sharing,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref uint flags, uint size);
}
