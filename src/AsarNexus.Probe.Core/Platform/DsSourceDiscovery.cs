using System.ComponentModel;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Platform;

internal static partial class DsSourceDiscovery
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    internal static bool PathsOverlap(string a, string b)
    {
        var normA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
        var normB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase) ||
            normA.StartsWith(Path.EndsInDirectorySeparator(normB) ? normB : normB + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            normB.StartsWith(Path.EndsInDirectorySeparator(normA) ? normA : normA + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static DsProgramSourceDiscovery ResolveOverlayProgramSource(
        DsServerSelection selection,
        GamePackageStatus? storeStatus = null, List<FileStream>? pinned = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.OverlayProgramSource == OverlayProgramSource.StorePackage)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Halo 5 LocalDS Store package inspection requires Windows.");
            var pkg = storeStatus ?? WindowsPackages.InspectLocalDs();
            if (pkg is not { Availability: PackageAvailability.Ready, InstallDirectory: not null, FullName: not null })
            {
                return new DsProgramSourceDiscovery(
                    Found: false,
                    SourceKind: OverlayProgramSource.StorePackage,
                    ErrorCode: "LOCALDS_PACKAGE_UNAVAILABLE",
                    ErrorMessage: pkg.Error ?? "Halo 5 LocalDS Store package is unavailable.");
            }

            var exePath = Path.Combine(pkg.InstallDirectory, "halo5server.exe");
            return new DsProgramSourceDiscovery(
                Found: true,
                SourceKind: OverlayProgramSource.StorePackage,
                ResolvedRoot: pkg.InstallDirectory,
                ExecutablePath: exePath,
                PackageFullName: pkg.FullName);
        }

        return ResolveUnpackedSource(selection.OverlayUnpackedProgramRoot, pinned);
    }

    internal static DsProgramSourceDiscovery ResolveUnpackedSource(string? requestedPath, List<FileStream>? pinned = null)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: requestedPath,
                ErrorCode: "DS_PROGRAM_SOURCE_MISSING",
                ErrorMessage: "An unpacked LocalDS directory containing halo5server.exe is required.");
        }

        var trimmed = requestedPath.Trim();
        if (trimmed.Contains('\0') || trimmed.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: requestedPath,
                ErrorCode: "LOCAL_PATH_REQUIRED",
                ErrorMessage: "LocalDS unpacked directory must be a local drive path.");
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: requestedPath,
                ErrorCode: "DS_PROGRAM_SOURCE_INVALID",
                ErrorMessage: $"Unpacked LocalDS source path must be fully qualified: '{requestedPath}'.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        if (!Directory.Exists(root))
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: requestedPath,
                ErrorCode: "DS_PROGRAM_SOURCE_MISSING",
                ErrorMessage: $"Unpacked LocalDS directory does not exist: '{root}'.");
        }

        // Bounded candidate enumeration: self, DUMP/, TempState/DUMP/, and single-level known package dirs.
        var rawCandidates = new List<string>();
        CheckCandidate(root);
        CheckCandidate(Path.Combine(root, "DUMP"));
        CheckCandidate(Path.Combine(root, "TempState", "DUMP"));

        var enumOpts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
        foreach (var childDir in new DirectoryInfo(root).EnumerateDirectories("*", enumOpts))
        {
            var name = childDir.Name;
            if (name.StartsWith("Microsoft.Halo5LocalDS", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("LocalDS", StringComparison.OrdinalIgnoreCase))
            {
                CheckCandidate(childDir.FullName);
                CheckCandidate(Path.Combine(childDir.FullName, "DUMP"));
                CheckCandidate(Path.Combine(childDir.FullName, "TempState", "DUMP"));
            }
        }

        void CheckCandidate(string dir)
        {
            var exe = Path.Combine(dir, "halo5server.exe");
            if (File.Exists(exe))
                rawCandidates.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)));
        }

        if (rawCandidates.Count == 0)
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ErrorCode: "DS_PROGRAM_SOURCE_MISSING",
                ErrorMessage: $"No halo5server.exe found under '{root}', 'DUMP/', 'TempState/DUMP/', or direct LocalDS package folders.");
        }

        // Deduplicate by physical EXE file identity (volume serial + file index) so aliases don't falsely look ambiguous.
        var distinctByIdentity = new Dictionary<(uint Vol, ulong Idx), (string Dir, string Exe, string? AccessError)>();
        foreach (var candidateDir in rawCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var exePath = Path.Combine(candidateDir, "halo5server.exe");
            try
            {
                var id = TryQueryPhysicalIdentity(exePath);
                distinctByIdentity.TryAdd((id.VolumeSerial, id.FileIndex), (candidateDir, exePath, null));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Keep inaccessible candidate visible using fallback key so EFS / access errors aren't silently skipped.
                distinctByIdentity[(0u, (ulong)candidateDir.GetHashCode(StringComparison.OrdinalIgnoreCase))] =
                    (candidateDir, exePath, ex.Message);
            }
        }

        if (distinctByIdentity.Count > 1)
        {
            var dirs = distinctByIdentity.Values.Select(static v => v.Dir).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase).ToArray();
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                Candidates: dirs,
                ErrorCode: "DS_PROGRAM_SOURCE_AMBIGUOUS",
                ErrorMessage: $"Multiple distinct halo5server.exe locations discovered under '{root}': {string.Join("; ", dirs)}. Select one explicitly.");
        }

        var chosen = distinctByIdentity.Values.Single();
        if (chosen.AccessError is not null)
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ResolvedRoot: chosen.Dir,
                ExecutablePath: chosen.Exe,
                ErrorCode: "ACCESS_DENIED",
                ErrorMessage: $"Cannot access '{chosen.Exe}': {chosen.AccessError}");
        }

        try
        {
            EnsureDirectoryAndExeSafe(chosen.Dir, chosen.Exe);
            var stream = new FileStream(chosen.Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var transient = pinned is null ? stream : null;
            pinned?.Add(stream);
            var sha = VerifyLocalDsExecutablePeAndHash(stream);
            return new DsProgramSourceDiscovery(
                Found: true,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ResolvedRoot: chosen.Dir,
                ExecutablePath: chosen.Exe,
                ExecutableSha256: sha);
        }
        catch (ForgeOperationException ex)
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ResolvedRoot: chosen.Dir,
                ExecutablePath: chosen.Exe,
                ErrorCode: ex.Code,
                ErrorMessage: ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ResolvedRoot: chosen.Dir,
                ExecutablePath: chosen.Exe,
                ErrorCode: "ACCESS_DENIED",
                ErrorMessage: $"Access denied reading '{chosen.Exe}': {ex.Message}");
        }
        catch (IOException ex)
        {
            return new DsProgramSourceDiscovery(
                Found: false,
                SourceKind: OverlayProgramSource.UnpackedDirectory,
                RequestedPath: root,
                ResolvedRoot: chosen.Dir,
                ExecutablePath: chosen.Exe,
                ErrorCode: "IO_ERROR",
                ErrorMessage: ex.Message);
        }
    }

    internal static string VerifyLocalDsExecutablePeAndHash(FileStream stream)
    {
        var exePath = stream.Name;
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.IsDll ||
                headers.CoffHeader.Machine != Machine.Amd64 ||
                headers.CoffHeader.TimeDateStamp != unchecked((int)NativeBinaryFingerprints.LocalDsExe.TimeDateStamp) ||
                headers.PEHeader is not { Magic: PEMagic.PE32Plus } peHeader ||
                peHeader.SizeOfImage != unchecked((int)NativeBinaryFingerprints.LocalDsExe.SizeOfImage))
            {
                throw new ForgeOperationException(
                    "LOCALDS_IMAGE_PROFILE_MISMATCH",
                    $"halo5server.exe at '{exePath}' does not match pinned AMD64 fingerprint.");
            }
        }
        catch (BadImageFormatException ex)
        {
            throw new ForgeOperationException(
                "LOCALDS_IMAGE_PROFILE_MISMATCH",
                $"halo5server.exe at '{exePath}' is not a valid PE image: {ex.Message}",
                ex);
        }

        stream.Position = 0;
        var sha256 = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(sha256, DsProfileDigests.OfficialDsExeSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForgeOperationException(
                "LOCALDS_IMAGE_HASH_MISMATCH",
                $"halo5server.exe at '{exePath}' SHA-256 ({sha256}) differs from approved profile ({DsProfileDigests.OfficialDsExeSha256}).");
        }

        return sha256;
    }

    internal static bool HasReparsePointOrEscape(string path, string? containingRoot)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var full = Path.GetFullPath(path);
        var isDir = Directory.Exists(full);
        using var handle = OpenNoFollowAttributes(full, isDir);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if ((info.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            return true;

        if (!string.IsNullOrWhiteSpace(containingRoot))
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(containingRoot));
            using var rootHandle = OpenNoFollowAttributes(rootFull, isDirectory: true);
            if (!GetFileInformationByHandle(rootHandle, out var rootInfo) ||
                (rootInfo.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
                return true;

            var rootFinal = NormalizePrefix(GetFinalPath(rootHandle));
            var itemFinal = GetFinalPath(handle);
            if (!itemFinal.Equals(rootFinal.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                !itemFinal.StartsWith(rootFinal, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureDirectoryAndExeSafe(string dir, string exePath)
    {
        if (HasReparsePointOrEscape(dir, null) || HasReparsePointOrEscape(exePath, dir))
        {
            throw new ForgeOperationException(
                "DS_REPARSE_POINT_DETECTED",
                $"Reparse point or containment violation at '{dir}'.");
        }
    }

    internal static string ResolveX1ContentRoot(string rawPath)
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

    internal static bool HasX1DeployAny(string root)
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
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Reparse point is not allowed in the X1 content path: '{entry.FullName}'.");
    }

    internal static string? GetCanonicalRootPrefix(string directoryPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        using var rootHandle = OpenNoFollowRead(rootFull, isDirectory: true);
        if (!GetFileInformationByHandle(rootHandle, out var rootInfo) ||
            (rootInfo.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
        {
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Reparse point is not allowed on root: '{directoryPath}'.");
        }
        return NormalizePrefix(GetFinalPath(rootHandle));
    }

    internal static (uint VolumeSerial, ulong FileIndex, uint NumberOfLinks, long Length, string FinalPath) VerifyFileInRoot(
        string filePath,
        string containerRoot,
        string? rootFinalPrefix,
        HashSet<string>? verifiedDirs = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists)
                throw new ForgeOperationException("CACHE_PAYLOAD_MISSING", $"Missing file: '{filePath}'.");
            return (0u, 0UL, 1u, fi.Length, filePath);
        }

        var fullFile = Path.GetFullPath(filePath);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(containerRoot));
        var prefix = rootFinalPrefix ?? GetCanonicalRootPrefix(fullRoot)!;

        if (verifiedDirs is not null)
        {
            var relDir = Path.GetRelativePath(fullRoot, Path.GetDirectoryName(fullFile)!);
            if (relDir != ".")
            {
                var segments = relDir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                var cursor = fullRoot;
                for (var i = 0; i < segments.Length; i++)
                {
                    cursor = Path.Combine(cursor, segments[i]);
                    if (verifiedDirs.Contains(cursor))
                        continue;
                    using var dirHandle = OpenNoFollowRead(cursor, isDirectory: true);
                    if (!GetFileInformationByHandle(dirHandle, out var dirInfo) ||
                        (dirInfo.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
                    {
                        throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Reparse point directory forbidden: '{cursor}'.");
                    }
                    var dirFinal = NormalizePrefix(GetFinalPath(dirHandle));
                    if (!dirFinal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Directory escaped container root: '{cursor}'.");
                    }
                    verifiedDirs.Add(cursor);
                }
            }
        }

        using var handle = OpenNoFollowRead(fullFile, isDirectory: false);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if ((info.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Reparse point is not allowed: '{filePath}'.");

        var finalPath = GetFinalPath(handle);
        if (!finalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"File path escaped container '{containerRoot}': '{filePath}'.");

        var idx = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        var len = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        return (info.dwVolumeSerialNumber, idx, info.nNumberOfLinks, len, finalPath);
    }

    internal static void RequireSingleLink(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (info.nNumberOfLinks != 1)
            throw new ForgeOperationException("DS_PHYSICAL_INDEPENDENCE_FAILED", $"Cannot grant access on shared file '{path}'.");
    }

    internal static (uint VolumeSerial, ulong FileIndex, uint NumberOfLinks, long Length, string FinalPath) TryQueryPhysicalIdentity(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            var fi = new FileInfo(filePath);
            return (0u, 0UL, 1u, fi.Length, Path.GetFullPath(filePath));
        }
        var isDir = Directory.Exists(filePath);
        using var handle = OpenNoFollowRead(filePath, isDir);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if ((info.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Reparse point is not allowed: '{filePath}'.");
        var idx = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        var len = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        return (info.dwVolumeSerialNumber, idx, info.nNumberOfLinks, len, GetFinalPath(handle));
    }

    private static string Win32Path(string path) =>
        path.Length >= 260 && !path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\" + path.Replace('/', '\\') : path;

    private static SafeFileHandle OpenNoFollowAttributes(string path, bool isDirectory)
    {
        var flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0u);
        var handle = CreateFileW(Win32Path(path), FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (err == 5)
                throw new UnauthorizedAccessException($"Win32 error 5 accessing '{path}'.", new Win32Exception(err));
            if (err is 2 or 3)
                throw new FileNotFoundException($"Path not found: '{path}'.", path);
            throw new IOException($"CreateFileW failed for '{path}' (Win32={err}).", new Win32Exception(err));
        }
        return handle;
    }

    private static SafeFileHandle OpenNoFollowRead(string path, bool isDirectory)
    {
        var flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0u);
        var handle = CreateFileW(Win32Path(path), GenericRead, FileShare.Read, 0, OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (err == 5)
                throw new UnauthorizedAccessException($"Win32 error 5 accessing '{path}'.", new Win32Exception(err));
            if (err is 2 or 3)
                throw new FileNotFoundException($"Path not found: '{path}'.", path);
            throw new IOException($"CreateFileW failed for '{path}' (Win32={err}).", new Win32Exception(err));
        }
        return handle;
    }

    private static string NormalizePrefix(string path) => path.EndsWith('\\') ? path : path + '\\';

    private static unsafe string GetFinalPath(SafeFileHandle handle)
    {
        Span<char> stack = stackalloc char[512];
        fixed (char* ptr = stack)
        {
            var len = GetFinalPathNameByHandleW(handle, ptr, (uint)stack.Length, 0);
            if (len == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (len < stack.Length) return StripPrefix(new string(stack[..(int)len]));
            var heap = new char[len];
            fixed (char* hp = heap)
            {
                len = GetFinalPathNameByHandleW(handle, hp, (uint)heap.Length, 0);
                if (len == 0 || len >= heap.Length) throw new Win32Exception(Marshal.GetLastPInvokeError());
                return StripPrefix(new string(heap, 0, (int)len));
            }
        }
    }

    private static string StripPrefix(string p) =>
        p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + p[8..] :
        p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p;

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
}
