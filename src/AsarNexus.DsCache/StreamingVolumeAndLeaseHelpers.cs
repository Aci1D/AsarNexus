using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.DsCache;

internal readonly record struct PhysicalFileIdentity(
    uint VolumeSerialNumber,
    ulong FileIndex,
    uint NumberOfLinks,
    long Length,
    string FinalPath);

internal static partial class StreamingVolumeAndLeaseHelpers
{
    private const uint FileReadAttributes = 0x0080;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    internal static void EnsureAvailableDiskSpace(
        string output,
        long requiredBytes,
        Func<string, (bool Ok, long AvailableBytes)>? queryAvailable = null)
    {
        if (requiredBytes <= 0)
            return;

        bool ok;
        long availableBytes;
        if (queryAvailable is not null)
        {
            (ok, availableBytes) = queryAvailable(output);
        }
        else
        {
            ok = VolumeFreeSpace.TryQueryAvailableFreeBytes(output, out availableBytes);
        }

        if (!ok)
            return;

        if (availableBytes < requiredBytes)
        {
            var displayRoot = Path.GetPathRoot(output) ?? output;
            throw new DsCacheException(
                DsCacheErrorCodes.InsufficientDiskSpace,
                $"Volume {displayRoot} has {availableBytes / (1024.0 * 1024.0):F0} MiB free, " +
                $"requires at least {requiredBytes / (1024.0 * 1024.0):F0} MiB.");
        }
    }

    internal static bool TryQueryDirectoryIdentity(string directoryPath, out PhysicalFileIdentity identity)
    {
        identity = default;
        var canonical = PortableManifestPaths.Absolute(directoryPath);
        if (!OperatingSystem.IsWindows() || !Directory.Exists(canonical))
            return false;

        using var handle = OpenNoFollowHandle(canonical, isDirectory: true);
        EnsureNotReparsePoint(handle, canonical);
        identity = QueryHandleInformation(handle, canonical);
        return true;
    }

    internal static string ResolveCanonicalPhysicalPath(string path)
    {
        var canonical = PortableManifestPaths.Absolute(path);
        if (!OperatingSystem.IsWindows())
            return canonical;

        var tailSegments = new Stack<string>();
        var cursor = canonical;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor) && !File.Exists(cursor))
        {
            var leaf = Path.GetFileName(cursor);
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(leaf) || string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                return canonical;
            tailSegments.Push(leaf);
            cursor = parent;
        }

        if (string.IsNullOrEmpty(cursor))
            return canonical;

        using var handle = OpenNoFollowHandle(cursor, isDirectory: Directory.Exists(cursor));
        var resolved = Path.TrimEndingDirectorySeparator(GetFinalPath(handle));
        while (tailSegments.Count > 0)
            resolved = Path.Combine(resolved, tailSegments.Pop());
        return PortableManifestPaths.Absolute(resolved);
    }

    internal static PhysicalFileIdentity VerifyPhysicalFileContainment(
        string filePath,
        string containingRoot,
        bool requireSingleLink,
        string? cachedRootFinalPrefix = null,
        HashSet<string>? verifiedDirs = null)
    {
        var fullFile = PortableManifestPaths.Absolute(filePath);
        var fullRoot = PortableManifestPaths.Absolute(containingRoot);
        if (!PortableManifestPaths.Contains(fullRoot, fullFile))
            throw new InvalidDataException($"File path escaped container '{fullRoot}': {fullFile}");

        if (!OperatingSystem.IsWindows())
        {
            var fi = new FileInfo(fullFile);
            if (!fi.Exists)
                throw new FileNotFoundException($"Missing file: {fullFile}", fullFile);
            return new PhysicalFileIdentity(0, 0, 1, fi.Length, fullFile);
        }

        // Check every directory segment from containingRoot down to parent of filePath for reparse points.
        var relative = Path.GetRelativePath(fullRoot, fullFile);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string rootFinalPrefix;
        if (cachedRootFinalPrefix is not null)
        {
            rootFinalPrefix = cachedRootFinalPrefix;
        }
        else
        {
            using var rootHandle = OpenNoFollowHandle(fullRoot, isDirectory: true);
            EnsureNotReparsePoint(rootHandle, fullRoot);
            rootFinalPrefix = NormalizeFinalPrefix(GetFinalPath(rootHandle));
        }

        var cursor = fullRoot;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            cursor = Path.Combine(cursor, parts[i]);
            if (verifiedDirs is not null && verifiedDirs.Contains(cursor))
                continue;
            using var dirHandle = OpenNoFollowHandle(cursor, isDirectory: true);
            EnsureNotReparsePoint(dirHandle, cursor);
            var dirFinal = NormalizeFinalPrefix(GetFinalPath(dirHandle));
            if (!dirFinal.StartsWith(rootFinalPrefix, StringComparison.OrdinalIgnoreCase))
                throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Directory final path escaped container: {cursor}");
            verifiedDirs?.Add(cursor);
        }

        using var fileHandle = OpenNoFollowHandle(fullFile, isDirectory: false);
        EnsureNotReparsePoint(fileHandle, fullFile);
        var identity = QueryHandleInformation(fileHandle, fullFile);
        if (!identity.FinalPath.StartsWith(rootFinalPrefix, StringComparison.OrdinalIgnoreCase))
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"File final path escaped container: {fullFile}");
        if (requireSingleLink && identity.NumberOfLinks != 1)
        {
            throw new DsCacheException(
                DsCacheErrorCodes.PhysicalIndependenceFailed,
                $"File '{fullFile}' has NumberOfLinks={identity.NumberOfLinks}; expected isolated physical copy (1).");
        }
        return identity;
    }

    internal static string? TryGetRootFinalPrefix(string root)
    {
        var fullRoot = PortableManifestPaths.Absolute(root);
        if (!OperatingSystem.IsWindows())
            return null;
        using var rootHandle = OpenNoFollowHandle(fullRoot, isDirectory: true);
        EnsureNotReparsePoint(rootHandle, fullRoot);
        return NormalizeFinalPrefix(GetFinalPath(rootHandle));
    }

    internal static void EnsureDirectoryNotReparse(string directoryPath)
    {
        var full = PortableManifestPaths.Absolute(directoryPath);
        if (!Directory.Exists(full) || !OperatingSystem.IsWindows())
            return;
        using var handle = OpenNoFollowHandle(full, isDirectory: true);
        EnsureNotReparsePoint(handle, full);
    }

    internal static string Win32Path(string path) =>
        path.Length >= 260 && !path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\" + path.Replace('/', '\\') : path;

    internal static SafeFileHandle OpenNoFollowHandle(string path, bool isDirectory)
    {
        var flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0u);
        var handle = CreateFileW(Win32Path(path), FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (err == 5)
                throw new UnauthorizedAccessException($"Access denied opening '{path}' (Win32=5).", new Win32Exception(err));
            if (err is 2 or 3)
                throw new FileNotFoundException($"Path not found: '{path}'.", path);
            throw new IOException($"CreateFileW failed for '{path}' (Win32={err}).", new Win32Exception(err));
        }
        return handle;
    }

    private static void EnsureNotReparsePoint(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"GetFileInformationByHandle failed for '{path}' (Win32={Marshal.GetLastPInvokeError()}).");
        if ((info.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Reparse point / junction / symlink is forbidden: {path}");
    }

    internal static PhysicalFileIdentity QueryHandleInformation(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"GetFileInformationByHandle failed for '{path}' (Win32={Marshal.GetLastPInvokeError()}).");
        if ((info.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new DsCacheException(DsCacheErrorCodes.ReparsePointDetected, $"Reparse point is forbidden: {path}");
        var length = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        var fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        return new PhysicalFileIdentity(info.dwVolumeSerialNumber, fileIndex, info.nNumberOfLinks, length, GetFinalPath(handle));
    }

    private static string NormalizeFinalPrefix(string finalPath) =>
        finalPath.EndsWith('\\') ? finalPath : finalPath + '\\';

    internal static unsafe string GetFinalPath(SafeFileHandle handle)
    {
        Span<char> stack = stackalloc char[512];
        fixed (char* ptr = stack)
        {
            var len = GetFinalPathNameByHandleW(handle, ptr, (uint)stack.Length, 0);
            if (len == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (len < stack.Length)
                return StripDevicePrefix(new string(stack[..(int)len]));
            var heap = new char[len];
            fixed (char* hptr = heap)
            {
                len = GetFinalPathNameByHandleW(handle, hptr, (uint)heap.Length, 0);
                if (len == 0 || len >= heap.Length)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return StripDevicePrefix(new string(heap, 0, (int)len));
            }
        }
    }

    private static string StripDevicePrefix(string finalPath) =>
        finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + finalPath[8..] :
        finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath[4..] : finalPath;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTimeNative { public uint Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint dwFileAttributes;
        public FileTimeNative ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh, nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh, nFileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, FileShare dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, char* lpszFilePath, uint cchFilePath, uint dwFlags);

    /// <summary>
    /// Holds <see cref="FileShare.Read"/> handles for EVERY external file read during DS builds,
    /// keyed by logical root key + canonical route and indexed by <c>(VolumeSerial, FileIndex)</c> to guarantee
    /// zero TOCTOU swap and strict input/output physical disjointness.
    /// </summary>
    internal sealed class DsInputLeasePool : IDisposable
    {
        internal sealed record LeasedEntry(
            string Key,
            string RootKey,
            string Route,
            string FullPath,
            FileStream Stream,
            PhysicalFileIdentity Identity);

        private readonly Dictionary<string, LeasedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(uint VolumeSerial, ulong FileIndex)> _identities = [];

        public void AcquireAll(string rootKey, string root, IEnumerable<(string Route, long Bytes)> files)
        {
            var resolvedRoot = PortableManifestPaths.Absolute(root);
            EnsureDirectoryNotReparse(resolvedRoot);
            var rootFinalPrefix = TryGetRootFinalPrefix(resolvedRoot);
            var verifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (route, expectedBytes) in files)
            {
                var leaseKey = $"{rootKey}|{route}";
                if (_entries.ContainsKey(leaseKey))
                    continue;

                var full = DsManifestStore.Child(resolvedRoot, route);
                var identity = VerifyPhysicalFileContainment(full, resolvedRoot, requireSingleLink: false, rootFinalPrefix, verifiedDirs);
                var handle = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (handle.Length != expectedBytes)
                    {
                        throw new InvalidDataException($"Pinned input size differs for {leaseKey}: expected {expectedBytes}, got {handle.Length}");
                    }

                    if (OperatingSystem.IsWindows())
                    {
                        var openId = QueryHandleInformation(handle.SafeFileHandle, full);
                        if (openId.VolumeSerialNumber != identity.VolumeSerialNumber || openId.FileIndex != identity.FileIndex)
                            throw new InvalidDataException($"Input identity changed during open: {leaseKey}");
                        identity = openId;
                    }

                    _entries[leaseKey] = new LeasedEntry(leaseKey, rootKey, route, full, handle, identity);
                    _identities.Add((identity.VolumeSerialNumber, identity.FileIndex));
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
        }

        public string GetPath(string rootKey, string route) => _entries[$"{rootKey}|{route}"].FullPath;

        public FileStream OpenVerifiedReadView(string rootKey, string route)
        {
            var leased = _entries[$"{rootKey}|{route}"];
            var view = new FileStream(leased.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                StreamingBuildHelpers.StreamBufferBytes, FileOptions.SequentialScan);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var id = QueryHandleInformation(view.SafeFileHandle, leased.FullPath);
                    if (id.VolumeSerialNumber != leased.Identity.VolumeSerialNumber ||
                        id.FileIndex != leased.Identity.FileIndex)
                    {
                        throw new InvalidDataException($"Input file identity swapped after lease: {leased.FullPath}");
                    }
                }
                return view;
            }
            catch
            {
                view.Dispose();
                throw;
            }
        }

        public bool ContainsPhysicalIdentity(PhysicalFileIdentity outputIdentity) =>
            OperatingSystem.IsWindows() && _identities.Contains((outputIdentity.VolumeSerialNumber, outputIdentity.FileIndex));

        public bool HasPinnedLength(string rootKey, string route, long expectedBytes) =>
            _entries.TryGetValue($"{rootKey}|{route}", out var entry) && entry.Identity.Length == expectedBytes;

        public void Dispose()
        {
            foreach (var item in _entries.Values)
                item.Stream.Dispose();
            _entries.Clear();
            _identities.Clear();
        }
    }
}
