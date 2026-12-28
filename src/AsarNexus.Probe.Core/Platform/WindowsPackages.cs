using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Platform;

internal sealed class ForgeOperationException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    internal string Code { get; } = code;
}

[SupportedOSPlatform("windows")]
internal static partial class WindowsPackages
{
    internal const string ForgeFamily = "Microsoft.Halo5Forge_8wekyb3d8bbwe";
    internal const string ForgeFullName = "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe";
    internal const string ForgeAumid = ForgeFamily + "!Ausar";
    internal const string DsFamily = "Microsoft.Halo5LocalDS_8wekyb3d8bbwe";
    internal const string DsFullName = "Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe";
    internal const string DsAumid = DsFamily + "!halo5server";
    private const int InsufficientBuffer = 122;

    internal sealed record ForgeProcess(int Pid, long CreationFileTime, string PackageFullName,
        bool WasAlreadyRunning, SafeProcessHandle Handle) : IDisposable
    {
        private int exited;

        internal bool HasExited
        {
            get
            {
                if (Volatile.Read(ref exited) != 0) return true;
                var added = false;
                try { Handle.DangerousAddRef(ref added); }
                catch (ObjectDisposedException)
                {
                    Volatile.Write(ref exited, 1);
                    return true;
                }
                try
                {
                    if (WaitForSingleObject(Handle, 0) == 0)
                    {
                        Volatile.Write(ref exited, 1);
                        return true;
                    }
                    return false;
                }
                finally { if (added) Handle.DangerousRelease(); }
            }
        }

        internal async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            var added = false;
            Handle.DangerousAddRef(ref added);
            try
            {
                using var waitHandle = new ProcessWaitHandle(Handle.DangerousGetHandle());
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var wait = ThreadPool.RegisterWaitForSingleObject(waitHandle, static (state, _) =>
                    ((TaskCompletionSource)state!).TrySetResult(), completion, Timeout.Infinite, executeOnlyOnce: true);
                try { await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
                finally
                {
                    using var unregistered = new ManualResetEvent(false);
                    if (wait.Unregister(unregistered))
                        unregistered.WaitOne(TimeSpan.FromSeconds(5));
                }
                Volatile.Write(ref exited, 1);
            }
            finally { if (added) Handle.DangerousRelease(); }
        }

        internal SafeProcessHandle OpenMemoryHandle()
        {
            const uint query = 0x1000, read = 0x10, write = 0x20, operation = 0x08;
            var handle = OpenProcess(query | read | write | operation, false, Pid);
            if (!handle.IsInvalid && GetProcessTimes(handle, out var creation, out _, out _, out _) &&
                creation == CreationFileTime && !HasExited)
                return handle;
            handle.Dispose();
            throw new ForgeOperationException("FORGE_PROCESS_IDENTITY", "The Forge process changed before opening its display state.");
        }

        internal SafeProcessHandle OpenReadMemoryHandle()
        {
            const uint queryLimitedInformation = 0x1000, vmRead = 0x10;
            var handle = OpenProcess(queryLimitedInformation | vmRead, false, Pid);
            if (!handle.IsInvalid && GetProcessTimes(handle, out var creation, out _, out _, out _) &&
                creation == CreationFileTime && !HasExited)
                return handle;
            handle.Dispose();
            throw new ForgeOperationException("FORGE_PROCESS_IDENTITY", "The Forge process changed before opening read-only memory access.");
        }

        internal void VerifyReadIdentity(SafeProcessHandle readHandle)
        {
            if (HasExited || !GetProcessTimes(readHandle, out var creation, out _, out _, out _) ||
                creation != CreationFileTime)
                throw new ForgeOperationException("FORGE_PROCESS_IDENTITY", "The Forge process identity changed during memory read.");
        }

        public void Dispose()
        {
            Volatile.Write(ref exited, 1);
            Handle.Dispose();
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(nint handle) => SafeWaitHandle = new(handle, ownsHandle: false);
    }

    internal static GamePackageStatus InspectForge() => Inspect(ForgeFamily, ForgeFullName, ForgeAumid, false);
    internal static GamePackageStatus InspectLocalDs() => Inspect(DsFamily, DsFullName, DsAumid, true);

    internal static string ResolveLocalDsLocalState() => ResolveDirectory(Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "Packages", DsFamily, "LocalState"));

    internal static string GetLocalDsStartupDirectory(string sessionHex)
    {
        if (sessionHex is not { Length: 32 } ||
            !sessionHex.All(static ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
        {
            throw new ArgumentException("LocalDS startup session must be 32 lowercase hex characters.", nameof(sessionHex));
        }

        return Path.Combine(ResolveLocalDsLocalState(), "AsarNexus", "startup", sessionHex);
    }

    internal static void VerifyForgeImage(GamePackageStatus package)
    {
        if (package.InstallDirectory is null)
            throw new ForgeOperationException("FORGE_IMAGE_UNAVAILABLE", "The registered Forge install directory is unavailable.");
        var executablePath = Path.Combine(package.InstallDirectory, "Halo5Forge.exe");
        var info = new FileInfo(executablePath);
        if (!info.Exists || info.Length <= 0 || (info.Attributes & FileAttributes.Directory) != 0)
            throw new ForgeOperationException("FORGE_IMAGE_UNAVAILABLE", "The registered Forge executable is missing or invalid.");
        FileStream executable;
        try
        {
            executable = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (UnauthorizedAccessException error) when (ShouldDeferEncryptedImageVerification(info.Attributes, error))
        {
            // Store-encrypted UWP executables deny external reads even when Windows can activate the app;
            // native ForgeProbe verifies exact PE headers inside the activated AppContainer process.
            return;
        }
        using (executable)
        using (var pe = new PEReader(executable))
        {
            var headers = pe.PEHeaders;
            if (headers.IsDll || headers.CoffHeader.Machine != Machine.Amd64 ||
                headers.CoffHeader.TimeDateStamp != unchecked((int)NativeBinaryFingerprints.ForgeExe.TimeDateStamp) ||
                headers.PEHeader is not { Magic: PEMagic.PE32Plus } peHeader ||
                peHeader.SizeOfImage != unchecked((int)NativeBinaryFingerprints.ForgeExe.SizeOfImage) ||
                peHeader.AddressOfEntryPoint != unchecked((int)NativeBinaryFingerprints.ForgeEntryPoint))
                throw new ForgeOperationException("FORGE_IMAGE_PROFILE_MISMATCH", "The Forge executable does not match the supported x64 image.");
        }
    }

    internal static bool ShouldDeferEncryptedImageVerification(FileAttributes attributes, Exception error) =>
        error is UnauthorizedAccessException && attributes.HasFlag(FileAttributes.Encrypted);

    private static unsafe GamePackageStatus Inspect(string family, string supported, string aumid, bool localDs)
    {
        try
        {
            uint count = 0, chars = 0;
            var status = GetPackagesByPackageFamily(family, ref count, null, ref chars, null);
            if (status == 0 && count == 0)
                return new(PackageAvailability.Missing, family);
            if (status != InsufficientBuffer || count is 0 or > 1024 || chars is 0 or > 131072)
                throw new Win32Exception(status);
            var names = new nint[count];
            var nameBuffer = new char[chars];
            string? first = null;
            string? selected = null;
            fixed (nint* entries = names)
            fixed (char* buffer = nameBuffer)
            {
                status = GetPackagesByPackageFamily(family, ref count, entries, ref chars, buffer);
                if (status != 0)
                    throw new Win32Exception(status);
                for (var i = 0; i < count; i++)
                {
                    var name = Marshal.PtrToStringUni(entries[i]);
                    first ??= name;
                    if (string.Equals(name, supported, StringComparison.OrdinalIgnoreCase))
                        selected = name;
                }
            }
            if (selected is null)
                return new(PackageAvailability.Unsupported, family, first, Error: "The supported x64 build is not registered.");

            chars = 0;
            status = GetPackagePathByFullName(selected, ref chars, null);
            if (status != InsufficientBuffer || chars is 0 or > 32768)
                throw new Win32Exception(status);
            var location = new char[chars];
            fixed (char* buffer = location)
                status = GetPackagePathByFullName(selected, ref chars, buffer);
            if (status != 0)
                throw new Win32Exception(status);
            var nul = Array.IndexOf(location, '\0');
            if (nul <= 0) throw new IOException("Package directory is empty.");
            var root = ResolveDirectory(new string(location, 0, nul));
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException(root);
            if (localDs && !DeclaresLocalDs(FileBytes(Path.Combine(root, "AppxManifest.xml"), 256 * 1024)))
                throw new InvalidDataException("LocalDS AppxManifest.xml lacks Application Id halo5server.");
            var localState = ResolveDirectory(Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "Packages", family, "LocalState"));
            return new(PackageAvailability.Ready, family, selected, root, localState, aumid);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            return new(PackageAvailability.Inaccessible, family, Error: error.Message);
        }
    }

    internal static bool DeclaresLocalDs(ReadOnlySpan<byte> manifest)
    {
        // The package manifest declares executable apps in Application tags.
        ReadOnlySpan<byte> tagName = "<Application"u8;
        while (manifest.IndexOf(tagName) is var offset && offset >= 0)
        {
            manifest = manifest[(offset + tagName.Length)..];
            if (manifest.IsEmpty) break;
            if (manifest[0] is not ((byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')) continue;
            var end = manifest.IndexOf((byte)'>');
            if (end < 0) break;
            var tag = manifest[..end];
            var id = tag.IndexOf("Id=\"halo5server\""u8);
            if (id > 0 && tag[id - 1] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
                return true;
            manifest = manifest[(end + 1)..];
        }
        return false;
    }

    private static string ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (Directory.Exists(directory.FullName))
        {
            try { path = directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName; }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException) { path = directory.FullName; }
        }
        return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] :
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    internal static async Task<ForgeProcess> FindOrActivateForgeAsync(string injector, GamePackageStatus package,
        int resolutionHeight, CancellationToken cancellationToken)
    {
        if (package is not { Availability: PackageAvailability.Ready, LocalState: not null })
            throw new ForgeOperationException("FORGE_PACKAGE_UNAVAILABLE", package.Error ?? "Halo 5 Forge is unavailable.");
        if (FindRunning(wasAlreadyRunning: true) is { } running)
            return running;

        cancellationToken.ThrowIfCancellationRequested();
        WriteStartupResolution(Path.Combine(package.LocalState, "graphics_settings"), resolutionHeight);
        var started = DateTime.UtcNow.ToFileTimeUtc();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var (exit, response) = await RunInjectorAsync(injector, ["--activate-forge-app", ForgeAumid], budget.Token)
                .ConfigureAwait(false);
            var expectedPid = 0;
            if (response.TryGetProperty("hresult", out var result) && result.TryGetUInt32(out var hresult) &&
                hresult == 0x80070005u)
            {
                var shell = new ProcessStartInfo(Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false };
                shell.ArgumentList.Add(@"shell:AppsFolder\" + ForgeAumid);
                using var launch = Process.Start(shell);
            }
            else if (exit != 0 || !response.TryGetProperty("processId", out var pid) ||
                     !pid.TryGetInt32(out expectedPid) || expectedPid <= 0)
                throw new ForgeOperationException("FORGE_ACTIVATION_FAILED", $"InjectorHost reported {response.GetRawText()}.");

            while (true)
            {
                budget.Token.ThrowIfCancellationRequested();
                var candidate = FindRunning(wasAlreadyRunning: false);
                if (candidate is not null &&
                    IsActivatedCandidate(candidate.Pid, candidate.CreationFileTime, expectedPid, started))
                    return candidate;
                candidate?.Dispose();
                await Task.Delay(100, budget.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ForgeOperationException("FORGE_ACTIVATION_TIMEOUT", "The new Forge process was not observed within 40 seconds.");
        }
    }

    internal static bool IsActivatedCandidate(int candidatePid, long candidateCreationFileTime,
        int expectedPid, long startedFileTime) =>
        expectedPid > 0
            ? candidatePid == expectedPid
            : candidateCreationFileTime >= startedFileTime - TimeSpan.FromSeconds(2).Ticks;

    internal static ForgeProcess? FindRunning(bool wasAlreadyRunning)
    {
        var candidates = Process.GetProcessesByName("halo5forge");
        try
        {
            if (candidates.Length > 1)
                throw new ForgeOperationException("FORGE_PROCESS_AMBIGUOUS", "Multiple Forge processes are running.");
            if (candidates.Length == 0)
                return null;
            return OpenForge(candidates[0].Id, wasAlreadyRunning);
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    internal static (ForgeRuntimeState State, int Pid, long Creation) ProbeRunningForge()
    {
        var candidates = Process.GetProcessesByName("halo5forge");
        try
        {
            if (candidates.Length > 1) return (ForgeRuntimeState.AmbiguousMultiple, 0, 0);
            if (candidates.Length == 0) return default;
            using var process = OpenForge(candidates[0].Id, wasAlreadyRunning: true, readOnly: true);
            return process is { HasExited: false }
                ? (ForgeRuntimeState.RunningExternal, process.Pid, process.CreationFileTime)
                : default;
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    internal static bool IsForgeProcessAlive(int pid, long creation)
    {
        const uint queryLimitedInformation = 0x1000, synchronize = 0x100000;
        if (pid <= 0 || creation <= 0) return false;
        using var handle = OpenProcess(queryLimitedInformation | synchronize, false, pid);
        // A denied recheck cannot clear an already verified process identity.
        if (handle.IsInvalid) return Marshal.GetLastPInvokeError() != 87;
        if (WaitForSingleObject(handle, 0) == 0) return false;
        return !GetProcessTimes(handle, out var actual, out _, out _, out _) || actual == creation;
    }

    private static unsafe ForgeProcess? OpenForge(int pid, bool wasAlreadyRunning, bool readOnly = false)
    {
        const uint queryLimitedInformation = 0x1000, duplicateHandle = 0x40, synchronize = 0x100000;
        var handle = OpenProcess(queryLimitedInformation | synchronize | (readOnly ? 0u : duplicateHandle), false, pid);
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 87) return null;
                throw new Win32Exception(error);
            }
            if (WaitForSingleObject(handle, 0) == 0) return null;
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            uint size = 256;
            char* name = stackalloc char[(int)size];
            var status = GetPackageFullName(handle, ref size, name);
            if (status != 0 || size is <= 1 or > 256 ||
                !new ReadOnlySpan<char>(name, (int)size - 1).Equals(ForgeFullName, StringComparison.OrdinalIgnoreCase))
                throw new ForgeOperationException("FORGE_PROCESS_IDENTITY", "The running process does not belong to the supported Forge package.");
            var process = new ForgeProcess(pid, creation, ForgeFullName, wasAlreadyRunning, handle);
            handle = null;
            return process;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    internal static async Task<(int ExitCode, JsonElement Result)> RunInjectorAsync(string executable,
        IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start InjectorHost.");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        string output;
        string errors;
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            output = await stdout.ConfigureAwait(false);
            errors = await stderr.ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
            throw;
        }
        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return (process.ExitCode, document.RootElement.Clone());
        }
        catch (JsonException error)
        {
            throw new ForgeOperationException("FORGE_INJECTOR_OUTPUT", $"InjectorHost returned exit {process.ExitCode}: {errors.Trim()}", error);
        }
        throw new ForgeOperationException("FORGE_INJECTOR_OUTPUT", "InjectorHost did not report a JSON object.");
    }

    internal readonly record struct InjectorHandoffRunResult(
        int ExitCode,
        JsonElement FinalResult,
        bool HandoffReceived,
        bool HandoffAccepted);

    internal static async Task<InjectorHandoffRunResult> RunInjectorWithHandoffAsync(
        string executable,
        IReadOnlyList<string> arguments,
        Func<JsonElement, CancellationToken, Task<bool>> onHandoffAsync,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? postDecisionExitTimeout = null)
    {
        var drainTimeout = postDecisionExitTimeout ?? TimeSpan.FromSeconds(8);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;

        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start InjectorHost.");
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var handoffReceived = false;
        var handoffAccepted = false;
        Exception? handoffError = null;
        string? finalLine = null;

        static bool TryParseJsonObject(string? line, out JsonElement element)
        {
            element = default;
            if (string.IsNullOrWhiteSpace(line)) return false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    element = doc.RootElement.Clone();
                    return true;
                }
            }
            catch (JsonException) { }
            return false;
        }

        async Task TryWriteDecisionAndCloseStdinAsync(string command)
        {
            try
            {
                await process.StandardInput.WriteLineAsync(command).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                try { process.StandardInput.Close(); } catch { }
            }
        }

        async Task WaitHelperExitBoundedAsync()
        {
            using var exitCts = new CancellationTokenSource(drainTimeout);
            try
            {
                await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        try
        {
            string? firstLine;
            try
            {
                firstLine = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await TryWriteDecisionAndCloseStdinAsync("ABORT").ConfigureAwait(false);
                await WaitHelperExitBoundedAsync().ConfigureAwait(false);
                throw;
            }

            if (TryParseJsonObject(firstLine, out var firstObj) &&
                firstObj.TryGetProperty("kind", out var kindProp) &&
                string.Equals(kindProp.GetString(), "localds.handoff", StringComparison.Ordinal))
            {
                handoffReceived = true;
                try
                {
                    handoffAccepted = await onHandoffAsync(firstObj, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    handoffAccepted = false;
                    handoffError = ex;
                }

                await TryWriteDecisionAndCloseStdinAsync(handoffAccepted ? "ACK" : "ABORT").ConfigureAwait(false);

                using var postCts = new CancellationTokenSource(drainTimeout);
                try
                {
                    while (true)
                    {
                        var next = await process.StandardOutput.ReadLineAsync(postCts.Token).ConfigureAwait(false);
                        if (next is null) break;
                        if (!string.IsNullOrWhiteSpace(next)) finalLine = next;
                    }
                }
                catch (OperationCanceledException) { }

                await WaitHelperExitBoundedAsync().ConfigureAwait(false);
            }
            else
            {
                finalLine = firstLine;
                try { process.StandardInput.Close(); } catch { }
                using var drainCts = new CancellationTokenSource(drainTimeout);
                try
                {
                    while (true)
                    {
                        var next = await process.StandardOutput.ReadLineAsync(drainCts.Token).ConfigureAwait(false);
                        if (next is null) break;
                        if (!string.IsNullOrWhiteSpace(next)) finalLine = next;
                    }
                }
                catch (OperationCanceledException) { }
                await WaitHelperExitBoundedAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            if (!process.HasExited)
            {
                await TryWriteDecisionAndCloseStdinAsync("ABORT").ConfigureAwait(false);
                await WaitHelperExitBoundedAsync().ConfigureAwait(false);
            }
            throw;
        }

        if (!handoffAccepted && handoffError is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(handoffError).Throw();
        }

        if (TryParseJsonObject(finalLine, out var finalObj))
        {
            return new InjectorHandoffRunResult(process.ExitCode, finalObj, handoffReceived, handoffAccepted);
        }

        var errors = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : string.Empty;
        throw new ForgeOperationException(
            "FORGE_INJECTOR_OUTPUT",
            $"InjectorHost returned exit {process.ExitCode} without a final JSON object: {errors}");
    }

    internal static void WriteStartupResolution(string path, int height)
    {
        if (height == 0 || !File.Exists(path)) return;
        if (!ForgeDisplayOptions.PresetResolutionHeights.Contains(height))
            throw new ArgumentOutOfRangeException(nameof(height));
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Span<byte> original = stackalloc byte[208];
        if (file.Length != original.Length)
            throw new ForgeOperationException("FORGE_GRAPHICS_FORMAT", "The Forge graphics settings length is unsupported.");
        file.ReadExactly(original);
        if (BinaryPrimitives.ReadUInt32LittleEndian(original[24..]) != 8)
            throw new ForgeOperationException("FORGE_GRAPHICS_FORMAT", "The Forge graphics settings version is unsupported.");
        Span<byte> updated = stackalloc byte[208];
        original.CopyTo(updated);
        BinaryPrimitives.WriteInt32LittleEndian(updated[188..], height * 16 / 9);
        BinaryPrimitives.WriteInt32LittleEndian(updated[192..], height);
        if (original.SequenceEqual(updated)) return;
        try
        {
            file.Position = 0;
            file.Write(updated);
            file.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            file.Position = 0;
            file.Write(original);
            file.Flush(flushToDisk: true);
            throw;
        }
    }

    internal static ForgeCrashSummaryDto? ReadLatestCrashSummary(string? localState, ulong? imageBase = null)
    {
        if (localState is null) return null;
        var path = Path.Combine(localState, "crash_report", "crash_info.txt");
        try
        {
            var text = Encoding.UTF8.GetString(FileBytes(path, 4 * 1024 * 1024));
            string? section = null, kind = null, address = null, map = null, scenario = null, looming = null;
            foreach (var line in text.AsSpan().EnumerateLines())
            {
                if (line.IsEmpty) continue;
                if (!char.IsWhiteSpace(line[0]))
                {
                    section = line.SequenceEqual("halt:") ? "halt" : line.SequenceEqual("status:") ? "status" : null;
                    continue;
                }
                var row = line.Trim();
                var colon = row.IndexOf(':');
                if (colon < 0) continue;
                var value = row[(colon + 1)..].Trim();
                if (section == "halt" && kind is null)
                {
                    kind = row[..colon].TrimStart('#').Trim().ToString();
                    var separator = value.IndexOf(' ');
                    var numeric = (separator >= 0 ? value[..separator] : value).ToString().Replace("\u0060", "");
                    if (numeric.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) numeric = numeric[2..];
                    if (ulong.TryParse(numeric, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var absolute))
                        address = imageBase is { } basis && absolute >= basis && absolute - basis < 0x0751A000
                            ? $"halo5forge.exe+0x{absolute - basis:x}" : $"0x{absolute:x}";
                }
                else if (section == "status")
                {
                    var key = row[..colon].Trim();
                    if (key.SequenceEqual("map")) map = value.ToString();
                    else if (key.SequenceEqual("looming_scenario")) looming = value.ToString();
                    else if (key.SequenceEqual("scenario")) scenario = value.ToString();
                }
            }
            return new(File.GetLastWriteTimeUtc(path), kind, address, map, looming ?? scenario);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[] FileBytes(string path, int limit)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length is <= 0 || file.Length > limit) throw new InvalidDataException("Invalid file size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetPackagesByPackageFamily(string family, ref uint count, nint* names,
        ref uint chars, char* buffer);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetPackagePathByFullName(string package, ref uint chars, char* buffer);
    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetPackageFullName(SafeProcessHandle process, ref uint chars, char* buffer);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);
    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
