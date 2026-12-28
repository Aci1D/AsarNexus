using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AsarNexus.Probe.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Transport;

internal enum LoopbackExemptionOutcome
{
    AlreadyExempt,
    Added,
    Failed,
}

internal readonly record struct LoopbackExemptionResult(
    LoopbackExemptionOutcome Outcome,
    int ExitCode,
    string Detail)
{
    internal bool IsReady => Outcome is LoopbackExemptionOutcome.AlreadyExempt or LoopbackExemptionOutcome.Added;
}

[SupportedOSPlatform("windows")]
internal static partial class AppContainerSecurity
{
    internal static bool ContainsPackageExemption(string? output, string packageFamily)
    {
        if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(packageFamily))
            return false;
        var target = packageFamily.AsSpan().Trim();
        var text = output.AsSpan();
        var start = 0;
        while (start <= text.Length - target.Length)
        {
            var index = text[start..].IndexOf(target, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var matchStart = start + index;
            var matchEnd = matchStart + target.Length;
            var leftOk = matchStart == 0 || !IsPackageTokenChar(text[matchStart - 1]);
            var rightOk = matchEnd == text.Length || !IsPackageTokenChar(text[matchEnd]);
            if (leftOk && rightOk) return true;
            start = matchStart + 1;
        }
        return false;
    }

    internal static LoopbackExemptionResult EnsurePackageLoopbackExempt(
        string packageFamily,
        Func<IReadOnlyList<string>, (int ExitCode, string Output)>? runTool = null)
    {
        if (string.IsNullOrWhiteSpace(packageFamily))
            return new(LoopbackExemptionOutcome.Failed, -1, "package-family-empty");

        var executor = runTool ?? RunCheckNetIsolation;
        var show = executor(["LoopbackExempt", "-s"]);
        if (show.ExitCode == 0 && ContainsPackageExemption(show.Output, packageFamily))
            return new(LoopbackExemptionOutcome.AlreadyExempt, 0, "already-exempt");

        var normalized = packageFamily.Trim().ToLowerInvariant();
        var add = executor(["LoopbackExempt", "-a", $"-n={normalized}"]);
        if (add.ExitCode == 0)
            return new(LoopbackExemptionOutcome.Added, 0, add.Output);

        var detail = string.IsNullOrWhiteSpace(add.Output)
            ? $"exit={add.ExitCode}"
            : $"exit={add.ExitCode} {add.Output.Trim()}";
        return new(LoopbackExemptionOutcome.Failed, add.ExitCode, detail);
    }

    internal static LoopbackExemptionResult EnsureForgeLoopbackExempt(
        Func<IReadOnlyList<string>, (int ExitCode, string Output)>? runTool = null) =>
        EnsurePackageLoopbackExempt(WindowsPackages.ForgeFamily, runTool);

    private static bool IsPackageTokenChar(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.' or '-';

    private static (int ExitCode, string Output) RunCheckNetIsolation(IReadOnlyList<string> args)
    {
        try
        {
            var exe = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
                "CheckNetIsolation.exe");
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start);
            if (process is null)
                return (-1, "process-start-returned-null");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "checknetisolation-timeout");
            }

            var drained = Task.WaitAll([stdoutTask, stderrTask], 1000);
            var stdout = drained && stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            var stderr = drained && stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            var combined = $"{stdout}\n{stderr}".Trim();
            return (process.ExitCode, combined);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return (-1, ex.Message);
        }
    }

    internal static SecurityIdentifier DeriveForgeSid() =>
        DerivePackageSid(WindowsPackages.ForgeFamily, "FORGE_APP_CONTAINER_SID", "Forge");

    internal static SecurityIdentifier DeriveLocalDsSid() =>
        DerivePackageSid(WindowsPackages.DsFamily, "LOCALDS_APP_CONTAINER_SID", "LocalDS");

    private static SecurityIdentifier DerivePackageSid(string packageFamily, string errorCode, string label)
    {
        var result = DeriveAppContainerSidFromAppContainerName(packageFamily, out var pointer);
        if (result != 0 || pointer == 0)
            throw new ForgeOperationException(errorCode, $"Unable to derive the {label} SID (0x{result:x8}).");
        try { return new SecurityIdentifier(pointer); }
        finally { FreeSid(pointer); }
    }

    internal static NamedPipeServerStream CreateLocalDsPipe(string pipeName, int maxInstances, bool uwpAcl) =>
        CreateLocalDsPipe(pipeName, maxInstances, uwpAcl, PipeDirection.InOut);

    internal static NamedPipeServerStream CreateLocalDsPipe(string pipeName, int maxInstances, bool uwpAcl, PipeDirection direction)
    {
        if (!uwpAcl)
        {
            return new NamedPipeServerStream(
                pipeName,
                direction,
                maxInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User
            ?? throw new ForgeOperationException("LOCALDS_USER_SID", "Unable to determine the current Windows user SID.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(DeriveLocalDsSid(), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            pipeName,
            direction,
            maxInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);
    }

    internal static void EnsureCacheDirectoriesReadable(
        string root,
        SecurityIdentifier forgeSid,
        IEnumerable<string>? requiredRelativePaths = null)
    {
        using var cache = new VerifiedCacheRoot(root);
        string[] areas = ["campaign", "base", "runtime/inputs"];
        var areaFinalPaths = new Dictionary<string, string>(areas.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var relative in areas)
        {
            string areaFinalPath;
            bool covered;
            try
            {
                using var readOnly = cache.OpenCacheDirectory(relative, changeAcl: false);
                areaFinalPath = Path.TrimEndingDirectorySeparator(FinalName(readOnly));
                covered = IsInheritedAccessCovered(readOnly, relative, forgeSid, FileSystemRights.Read, out _);
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                throw CacheAccessDenied(relative, ex);
            }

            if (!covered)
            {
                try
                {
                    using var writable = cache.OpenCacheDirectory(relative, changeAcl: true);
                    EnsureInheritedAccess(writable, relative, forgeSid, FileSystemRights.Read);
                }
                catch (Exception ex) when (IsAccessDenied(ex))
                {
                    throw CacheAccessDenied(relative, ex);
                }
            }

            areaFinalPaths[relative] = areaFinalPath;
        }

        if (requiredRelativePaths is null)
        {
            foreach (var relative in areas)
                EnsureCacheDescendantsReadable(areaFinalPaths[relative], forgeSid, FileSystemRights.Read);
            return;
        }

        EnsureRequiredCachePathsReadable(root, areaFinalPaths, requiredRelativePaths, forgeSid, FileSystemRights.Read);
    }

    private static void EnsureRequiredCachePathsReadable(
        string root,
        Dictionary<string, string> areaFinalPaths,
        IEnumerable<string> requiredRelativePaths,
        SecurityIdentifier sid,
        FileSystemRights rights)
    {
        var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawRelative in requiredRelativePaths)
        {
            if (string.IsNullOrWhiteSpace(rawRelative))
                continue;
            _ = CampaignBundleIndex.Child(root, rawRelative);

            var clean = rawRelative.Replace('\\', '/').Trim('/');
            string? area = null;
            string? subRel = null;
            foreach (var candidate in areaFinalPaths.Keys)
            {
                var candidatePrefix = candidate + '/';
                if (clean.StartsWith(candidatePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    area = candidate;
                    subRel = clean[candidatePrefix.Length..];
                    break;
                }
            }

            if (area is null || string.IsNullOrEmpty(subRel))
                continue;

            var areaFinalRoot = areaFinalPaths[area];
            var areaPrefix = areaFinalRoot + '\\';

            var slash = subRel.IndexOf('/');
            while (slash > 0)
            {
                var parentSubRel = subRel[..slash];
                var fullDir = Path.Combine(areaFinalRoot, parentSubRel.Replace('/', '\\'));
                if (checkedDirs.Add(fullDir))
                    _ = EnsureEntryReadable(fullDir, areaPrefix, isDirectory: true, sid, rights);
                slash = subRel.IndexOf('/', slash + 1);
            }

            var fullFile = Path.Combine(areaFinalRoot, subRel.Replace('/', '\\'));
            if (checkedFiles.Add(fullFile))
                _ = EnsureEntryReadable(fullFile, areaPrefix, isDirectory: false, sid, rights);
        }
    }

    private static void EnsureCacheDescendantsReadable(string areaFinalPath, SecurityIdentifier sid, FileSystemRights rights)
    {
        var areaRoot = Path.TrimEndingDirectorySeparator(areaFinalPath);
        var areaPrefix = areaRoot + '\\';
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<string>();
        pending.Push(areaRoot);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(current, "*", options))
            {
                if (EnsureEntryReadable(sub, areaPrefix, isDirectory: true, sid, rights)) pending.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(current, "*", options))
            {
                _ = EnsureEntryReadable(file, areaPrefix, isDirectory: false, sid, rights);
            }
        }
    }

    // Overlay publication can move files with their original DACL. Repair only manifest
    // paths (including their parents), not every entry under a user-selected directory.
    internal static void EnsureOverlayResourcesReadable(string root, IEnumerable<string> routes, SecurityIdentifier sid, CancellationToken ct)
    {
        var canonical = DsSourceDiscovery.GetCanonicalRootPrefix(root)!;
        // FinalName returns Win32 extended paths, while DsSourceDiscovery strips that prefix.
        var prefix = canonical.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + canonical[2..] : @"\\?\" + canonical;
        var finalRoot = Path.TrimEndingDirectorySeparator(prefix);
        var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalRoot };
        EnsureRequired(finalRoot, isDirectory: true);
        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = CampaignBundleIndex.Child(root, route);
            var relative = Path.GetRelativePath(root, fullPath);
            var path = Path.Combine(finalRoot, relative);
            var parent = finalRoot;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
            {
                parent = Path.Combine(parent, part);
                if (checkedDirs.Add(parent))
                    EnsureRequired(parent, isDirectory: true);
            }
            EnsureRequired(path, isDirectory: false);
        }

        void EnsureRequired(string path, bool isDirectory)
        {
            ct.ThrowIfCancellationRequested();
            if (!EnsureEntryReadable(path, prefix, isDirectory, sid,
                    isDirectory ? FileSystemRights.ReadAndExecute : FileSystemRights.Read, scopedOverlay: true))
                throw new ForgeOperationException("DS_REPARSE_POINT_DETECTED", $"Required LocalDS resource is missing or unsafe: '{path}'.");
        }
    }

    private static bool EnsureEntryReadable(string path, string areaPrefix, bool isDirectory, SecurityIdentifier sid, FileSystemRights rights, bool scopedOverlay = false)
    {
        bool needsRepair;
        try
        {
            using var readOnly = OpenEntryNoFollow(path, areaPrefix, isDirectory, changeAcl: false, scopedOverlay);
            if (readOnly is null) return false;
            needsRepair = !IsAccessCovered(readOnly, path, sid, rights, requireInherit: isDirectory, isDirectory ? new DirectorySecurity() : new FileSecurity());
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            throw scopedOverlay ? new ForgeOperationException("DS_LAUNCH_FAILED", $"Cannot inspect LocalDS resource ACL '{path}' ({ex.Message}).", ex) : CacheAccessDenied(path, ex);
        }

        if (needsRepair)
        {
            try
            {
                using var writable = OpenEntryNoFollow(path, areaPrefix, isDirectory, changeAcl: true, scopedOverlay);
                if (writable is null) return false;
                if (scopedOverlay && !isDirectory)
                    DsSourceDiscovery.RequireSingleLink(writable, path);
                if (isDirectory) EnsureInheritedAccess(writable, path, sid, rights);
                else EnsureFileAccess(writable, path, sid, rights);
                if (scopedOverlay && !IsAccessCovered(writable, path, sid, rights, requireInherit: isDirectory,
                        isDirectory ? new DirectorySecurity() : new FileSecurity()))
                    throw new ForgeOperationException("DS_LAUNCH_FAILED", $"LocalDS resource ACL grant did not persist: '{path}'.");
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                throw scopedOverlay ? new ForgeOperationException("DS_LAUNCH_FAILED", $"Cannot grant LocalDS resource read access on '{path}' ({ex.Message}).", ex) : CacheAccessDenied(path, ex);
            }
        }
        return true;
    }

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException || ex is Win32Exception { NativeErrorCode: 5 };

    private static ForgeOperationException CacheAccessDenied(string path, Exception ex) =>
        new("CACHE_GAME_ACCESS_DENIED",
            $"Cannot grant Halo 5 Forge read permission on '{path}' ({ex.Message}). Grant read access to the cache folder or run once as administrator.");

    private static SafeFileHandle? OpenEntryNoFollow(string path, string areaPrefix, bool isDirectory, bool changeAcl, bool scopedOverlay = false)
    {
        const uint readAttributes = 0x80, readControlMask = 0x20000, readControlAndWriteDac = 0x60000;
        const uint shareAll = 1 | 2 | 4, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        // SetSecurityInfo does not propagate inherited ACEs when opened with MAXIMUM_ALLOWED.
        // Overlay directories are repaired one at a time so unlisted children are untouched.
        const uint maximumAllowed = 0x02000000;
        var access = readAttributes | (changeAcl ? readControlAndWriteDac : readControlMask);
        if (scopedOverlay && isDirectory && changeAcl) access |= maximumAllowed;
        var handle = CreateFileW(path, access,
            scopedOverlay ? shareAll & ~4u : shareAll, 0, openExisting, openReparsePoint | (isDirectory ? backupSemantics : 0), 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError(); handle.Dispose();
            return error is 2 or 3 ? null : throw new Win32Exception(error);
        }
        try
        {
            var attributes = File.GetAttributes(handle);
            var finalPath = FinalName(handle);
            var validPath = scopedOverlay
                ? finalPath.Equals(path, StringComparison.OrdinalIgnoreCase)
                : finalPath.StartsWith(areaPrefix, StringComparison.OrdinalIgnoreCase);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                (scopedOverlay && ((attributes & FileAttributes.Directory) != 0) != isDirectory) ||
                !validPath) { handle.Dispose(); return null; }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void EnsureStagingExecutable(string directory, SecurityIdentifier forgeSid) =>
        EnsureInheritedAccessByPath(directory, forgeSid, FileSystemRights.ReadAndExecute);

    internal static void EnsureDirectoryWritable(string directory, SecurityIdentifier forgeSid) =>
        EnsureInheritedAccessByPath(directory, forgeSid, FileSystemRights.Modify);

    private static void EnsureInheritedAccessByPath(string directory, SecurityIdentifier sid, FileSystemRights rights)
    {
        using (var readOnly = OpenDirectory(directory, changeAcl: false, readControl: true))
        {
            if (IsInheritedAccessCovered(readOnly, directory, sid, rights, out _))
            {
                return;
            }
        }

        using var writable = OpenDirectory(directory, changeAcl: true);
        EnsureInheritedAccess(writable, directory, sid, rights);
    }

    private static void EnsureInheritedAccess(SafeFileHandle handle, string path, SecurityIdentifier forgeSid, FileSystemRights rights)
    {
        if (IsInheritedAccessCovered(handle, path, forgeSid, rights, out var security))
        {
            return;
        }

        rights |= FileSystemRights.Synchronize;
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(forgeSid, rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        var updated = security.GetSecurityDescriptorBinaryForm();
        ApplyDacl(handle, updated);
    }

    private static void EnsureFileAccess(SafeFileHandle handle, string path, SecurityIdentifier sid, FileSystemRights rights)
    {
        var security = new FileSecurity();
        if (IsAccessCovered(handle, path, sid, rights, requireInherit: false, security))
        {
            return;
        }

        rights |= FileSystemRights.Synchronize;
        security.AddAccessRule(new(sid, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        ApplyDacl(handle, security.GetSecurityDescriptorBinaryForm());
    }

    private static bool IsInheritedAccessCovered(
        SafeFileHandle handle,
        string path,
        SecurityIdentifier sid,
        FileSystemRights rights,
        out DirectorySecurity security)
    {
        security = new DirectorySecurity();
        return IsAccessCovered(handle, path, sid, rights, requireInherit: true, security);
    }

    private static bool IsAccessCovered(
        SafeFileHandle handle,
        string path,
        SecurityIdentifier sid,
        FileSystemRights rights,
        bool requireInherit,
        FileSystemSecurity security)
    {
        rights |= FileSystemRights.Synchronize;
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        const uint fileObject = 1, daclInformation = 4;
        var status = GetSecurityInfo(handle, fileObject, daclInformation, 0, 0, 0, 0, out var descriptor);
        if (status != 0) throw new Win32Exception((int)status);
        try
        {
            var binary = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, binary, 0, binary.Length);
            security.SetSecurityDescriptorBinaryForm(binary, AccessControlSections.Access);
        }
        finally { _ = LocalFree(descriptor); }
        var covered = false;
        foreach (FileSystemAccessRule entry in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (!sid.Equals(entry.IdentityReference)) continue;
            if (entry.AccessControlType == AccessControlType.Deny &&
                (entry.FileSystemRights & rights) != 0)
                throw new ForgeOperationException("CACHE_GAME_ACCESS_DENIED", $"AppContainer has a deny rule on {path}.");
            var inheritanceOk = !requireInherit ||
                (entry.PropagationFlags == PropagationFlags.None && (entry.InheritanceFlags & inherit) == inherit);
            covered |= entry.AccessControlType == AccessControlType.Allow && inheritanceOk &&
                (entry.FileSystemRights & rights) == rights;
        }
        return covered;
    }

    private static unsafe void ApplyDacl(SafeFileHandle handle, byte[] updated)
    {
        fixed (byte* descriptor = updated)
        {
            if (!GetSecurityDescriptorDacl((nint)descriptor, out var present, out var dacl, out _) || !present)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            const uint fileObject = 1, daclInformation = 4;
            var status = SetSecurityInfo(handle, fileObject, daclInformation, 0, 0, dacl, 0);
            if (status != 0) throw new Win32Exception((int)status);
        }
    }

    internal sealed class VerifiedCacheRoot : IDisposable
    {
        private readonly SafeFileHandle rootHandle;
        private readonly string root;
        private readonly string prefix;

        internal VerifiedCacheRoot(string path)
        {
            root = Path.GetFullPath(path);
            rootHandle = OpenDirectory(root, changeAcl: false);
            try
            {
                prefix = Path.TrimEndingDirectorySeparator(FinalName(rootHandle)) + '\\';
            }
            catch
            {
                rootHandle.Dispose();
                throw;
            }
        }

        internal SafeFileHandle OpenCacheDirectory(string relative, bool changeAcl = false)
        {
            ObjectDisposedException.ThrowIf(rootHandle.IsClosed, this);
            var directory = OpenDirectory(CampaignBundleIndex.Child(root, relative), changeAcl: changeAcl, readControl: !changeAcl);
            try
            {
                var expected = prefix + relative.Replace('/', '\\');
                if (!FinalName(directory).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new ForgeOperationException("CAMPAIGN_FILE_OUTSIDE_CACHE", $"Access directory resolves outside its cache location: {relative}.");
                return directory;
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }

        internal void PublishPreparedFile(string relative, byte[] bytes)
        {
            ObjectDisposedException.ThrowIf(rootHandle.IsClosed, this);
            _ = CampaignBundleIndex.Child(root, relative);
            var segments = relative.Split('/', '\\');
            var directory = prefix;
            var ancestors = new List<SafeFileHandle>(segments.Length - 1);
            try
            {
                foreach (var segment in segments.AsSpan(0, segments.Length - 1))
                {
                    directory = Path.Combine(directory, segment);
                    Directory.CreateDirectory(directory);
                    var handle = OpenDirectory(directory, changeAcl: false, pinOrdinaryDirectory: true);
                    ancestors.Add(handle);
                    if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0 ||
                        !FinalName(handle).Equals(directory, StringComparison.OrdinalIgnoreCase))
                        throw new ForgeOperationException("CAMPAIGN_FILE_OUTSIDE_CACHE", $"Prepared file directory resolves outside its cache location: {relative}.");
                }
                CampaignBundleIndex.WriteAtomically(Path.Combine(directory, segments[^1]), bytes);
            }
            finally
            {
                for (var i = ancestors.Count - 1; i >= 0; --i) ancestors[i].Dispose();
            }
        }

        internal SafeFileHandle OpenVerifiedCacheAssetHandle(string relative, long expectedBytes)
        {
            ObjectDisposedException.ThrowIf(rootHandle.IsClosed, this);
            var handle = File.OpenHandle(CampaignBundleIndex.Child(root, relative), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var actual = FinalName(handle);
                if (!actual.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !IsAssetArea(actual.AsSpan(prefix.Length)))
                    throw new ForgeOperationException("CAMPAIGN_FILE_OUTSIDE_CACHE", $"Asset resolves outside the published cache: {relative}.");
                if (expectedBytes <= 0 || RandomAccess.GetLength(handle) != expectedBytes)
                    throw new ForgeOperationException("CACHE_SIZE_CHANGED", $"Asset length changed: {relative}.");
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static bool IsAssetArea(ReadOnlySpan<char> relative) =>
            relative.StartsWith(@"campaign\", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(@"base\", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(@"runtime\inputs\", StringComparison.OrdinalIgnoreCase);

        public void Dispose() => rootHandle.Dispose();
    }

    private static SafeFileHandle OpenDirectory(string path, bool changeAcl, bool pinOrdinaryDirectory = false, bool readControl = false)
    {
        const uint readAttributes = 0x80, readControlMask = 0x20000, readControlAndWriteDac = 0x60000;
        const uint shareRead = 1, shareWrite = 2, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var access = readAttributes | (changeAcl ? readControlAndWriteDac : readControl ? readControlMask : 0);
        var handle = CreateFileW(path, access,
            pinOrdinaryDirectory ? shareRead : shareRead | shareWrite, 0,
            openExisting, backupSemantics | (pinOrdinaryDirectory ? openReparsePoint : 0), 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    private static unsafe string FinalName(SafeFileHandle handle)
    {
        Span<char> initial = stackalloc char[512];
        fixed (char* buffer = initial)
        {
            var result = GetFinalPathNameByHandleW(handle, buffer, (uint)initial.Length, 0);
            if (result == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (result < initial.Length) return new string(initial[..(int)result]);
            if (result > 32768) throw new IOException("The canonical asset path is too long.");
            var full = new char[result];
            fixed (char* expanded = full)
            {
                result = GetFinalPathNameByHandleW(handle, expanded, (uint)full.Length, 0);
                if (result == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (result >= full.Length) throw new IOException("The canonical asset path changed while reading it.");
                return new string(full, 0, (int)result);
            }
        }
    }

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [LibraryImport("advapi32.dll")]
    private static partial nint FreeSid(nint sid);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint securityAttributes,
        uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* buffer, uint chars, uint flags);
    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
        nint owner, nint group, nint dacl, nint sacl, out nint descriptor);
    [LibraryImport("advapi32.dll")]
    private static partial uint SetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
        nint owner, nint group, nint dacl, nint sacl);
    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityDescriptorLength(nint descriptor);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorDacl(nint descriptor, [MarshalAs(UnmanagedType.Bool)] out bool present,
        out nint dacl, [MarshalAs(UnmanagedType.Bool)] out bool defaulted);
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint allocation);
}
