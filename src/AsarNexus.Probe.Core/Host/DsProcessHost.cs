using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Host;

internal readonly record struct DsProcessStopResult(bool ForcedKill, int? ExitCode);

internal readonly record struct DsLaunchPlan(
    DsLaunchTransport Transport,
    string? OverlayRoot,
    string? X1Root);

internal readonly record struct DsNativeMembershipPeer(int Index, uint State);

internal readonly record struct DsNativeMembershipPlayer(
    int Index,
    string IdentifierHex,
    int PeerIndex,
    int InputIndex,
    uint Sequence,
    ulong Xuid);

internal sealed record DsNativeMembershipSnapshot(
    int Pid,
    ulong CreationFileTime,
    ulong ModuleBase,
    uint Revision,
    IReadOnlyList<DsNativeMembershipPeer> Peers,
    IReadOnlyList<DsNativeMembershipPlayer> Players,
    uint NextSequence);

/// <summary>Minimal lifecycle handle for one owned LocalDS process (Win32 Standalone, UWP Overlay, or test seam).</summary>
internal interface IDsProcessSession : IAsyncDisposable
{
    int Pid { get; }
    ulong CreationFileTime { get; }
    bool UwpAcl { get; }
    string RunDirectory { get; }
    bool HasExited { get; }
    Task ExitTask { get; }
    Task<DsProcessStopResult> StopAsync(TimeSpan gracefulTimeout, TimeSpan forceKillTimeout, CancellationToken cancellationToken);
}

/// <summary>
/// Dual-mode LocalDS process host (Standalone Win32 suspended create + JobObject + remote LoadLibraryW,
/// and Overlay UWP AppContainer directory-inherited ACL + InjectorHost <c>--activate-localds</c>).
/// Native Win32 interop and read-only <c>0x6A84A20</c> membership inspection live in <c>DsProcessHost.Native.cs</c>.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class DsProcessHost : IDsProcessSession
{
    internal const string DsProbeFileName = "AsarNexus.DsProbe.dll";
    internal const string DsProbeEarlyInitExport = "AsarLocalDsInitializeEarly";
    internal const string InjectorHostFileName = "AsarNexus.InjectorHost.exe";
    internal const ulong NativeMembershipRva = 0x6A84A20ul;
    internal const int NativeMembershipBytes = 20308;
    internal static uint ExpectedLocalDsTimeDateStamp => NativeBinaryFingerprints.LocalDsExe.TimeDateStamp;
    internal static uint ExpectedLocalDsSizeOfImage => NativeBinaryFingerprints.LocalDsExe.SizeOfImage;

    private static readonly string[] WritableRunDirectories = ["mutable", "temp", "localappdata", "appdata", "autosave"];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SafeProcessHandle processHandle;
    private SafeJobHandle? jobHandle;
    private nint threadHandle;
    private readonly bool ownsOriginalHandle;
    private long creationFileTime;
    private int resumeAttempted;
    private int wasResumed;
    private readonly string? overlayStartupDir;
    private readonly string? overlayInjectorHost;
    private int overlayDebuggingNeedsRelease;
    private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RegisteredWaitHandle? exitRegistration;
    private readonly ProcessWaitHandle? exitWaitHandle;
    private readonly Func<bool>? hasExitedOverride;
    private readonly Func<bool>? verifyCreationOverride;
    private readonly Action? postCloseOverride;
    private readonly Action? terminateOverride;
    private readonly Func<int?>? getExitCodeOverride;
    private readonly Func<bool>? resumeOverride;
    private readonly Func<string, Task>? releaseLocalDsDebuggingOverride;

    private readonly object stopSync = new();
    private Task<DsProcessStopResult>? inFlightStop;
    private DsProcessStopResult? confirmedStopResult;
    private bool everForceKilled;
    private int disposed;

    internal sealed record Win32LaunchOps(
        Func<string, string, char[], DsProcessHost>? CreateSuspendedProcess = null,
        Func<DsProcessHost, ulong>? QueryCreationTime = null,
        Action<DsProcessHost>? AttachJob = null,
        Action<DsProcessHost>? DisableEcoQos = null,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, JsonElement Result)>>? RunEarlyInitAsync = null);

    internal sealed record UwpHandoffOps(
        Func<string, IReadOnlyList<string>, Func<JsonElement, CancellationToken, Task<bool>>, CancellationToken, Task<WindowsPackages.InjectorHandoffRunResult>>? RunActivationWithHandoffAsync = null,
        Func<int, ulong, string, string, string, string, DsProcessHost>? OpenAndVerifyProcess = null,
        Func<string, Task>? ReleaseLocalDsDebuggingAsync = null);

    private DsProcessHost(
        int pid,
        ulong creationFileTime,
        bool uwpAcl,
        string runDirectory,
        SafeProcessHandle processHandle,
        SafeJobHandle? jobHandle,
        string? overlayStartupDir,
        string? overlayInjectorHost,
        bool overlayDebuggingNeedsRelease,
        bool registerKernelWait = true,
        bool ownsOriginalHandle = false,
        nint threadHandle = 0,
        bool initiallyResumed = true,
        Func<bool>? hasExitedOverride = null,
        Func<bool>? verifyCreationOverride = null,
        Action? postCloseOverride = null,
        Action? terminateOverride = null,
        Func<int?>? getExitCodeOverride = null,
        Func<bool>? resumeOverride = null,
        Func<string, Task>? releaseLocalDsDebuggingOverride = null)
    {
        Pid = pid;
        this.creationFileTime = unchecked((long)creationFileTime);
        UwpAcl = uwpAcl;
        RunDirectory = runDirectory;
        this.processHandle = processHandle;
        this.jobHandle = jobHandle;
        this.threadHandle = threadHandle;
        this.ownsOriginalHandle = ownsOriginalHandle;
        this.resumeAttempted = initiallyResumed ? 1 : 0;
        this.wasResumed = initiallyResumed ? 1 : 0;
        this.overlayStartupDir = overlayStartupDir;
        this.overlayInjectorHost = overlayInjectorHost;
        this.overlayDebuggingNeedsRelease = overlayDebuggingNeedsRelease ? 1 : 0;
        this.hasExitedOverride = hasExitedOverride;
        this.verifyCreationOverride = verifyCreationOverride;
        this.postCloseOverride = postCloseOverride;
        this.terminateOverride = terminateOverride;
        this.getExitCodeOverride = getExitCodeOverride;
        this.resumeOverride = resumeOverride;
        this.releaseLocalDsDebuggingOverride = releaseLocalDsDebuggingOverride;

        if (registerKernelWait)
        {
            exitWaitHandle = new ProcessWaitHandle(processHandle.DangerousGetHandle());
            exitRegistration = ThreadPool.RegisterWaitForSingleObject(
                exitWaitHandle,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                exitTcs,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }
    }

    internal static DsProcessHost CreateForTest(
        int pid,
        ulong creationFileTime,
        Func<bool> hasExited,
        Action onGracefulClose,
        Action onForceTerminate,
        Func<int?> getExitCode,
        out Action signalExited,
        Func<bool>? verifyCreation = null,
        bool ownsOriginalHandle = false,
        bool initiallyResumed = true,
        Func<bool>? onResume = null,
        bool uwpAcl = false,
        string? overlayStartupDir = null,
        string? overlayInjectorHost = null,
        bool overlayDebuggingNeedsRelease = false,
        Func<string, Task>? releaseLocalDsDebugging = null)
    {
        var host = new DsProcessHost(
            pid,
            creationFileTime,
            uwpAcl: uwpAcl,
            runDirectory: string.Empty,
            processHandle: new SafeProcessHandle(IntPtr.Zero, ownsHandle: false),
            jobHandle: null,
            overlayStartupDir: overlayStartupDir,
            overlayInjectorHost: overlayInjectorHost,
            overlayDebuggingNeedsRelease: overlayDebuggingNeedsRelease,
            registerKernelWait: false,
            ownsOriginalHandle: ownsOriginalHandle,
            threadHandle: 0,
            initiallyResumed: initiallyResumed,
            hasExitedOverride: hasExited,
            verifyCreationOverride: verifyCreation ?? (static () => true),
            postCloseOverride: onGracefulClose,
            terminateOverride: onForceTerminate,
            getExitCodeOverride: getExitCode,
            resumeOverride: onResume,
            releaseLocalDsDebuggingOverride: releaseLocalDsDebugging);
        signalExited = () => host.exitTcs.TrySetResult();
        return host;
    }

    public int Pid { get; }
    public ulong CreationFileTime => unchecked((ulong)Volatile.Read(ref creationFileTime));
    public bool UwpAcl { get; }
    internal bool ExternalWin32LowIntegrity { get; private set; }
    public string RunDirectory { get; }
    public Task ExitTask => exitTcs.Task;
    internal bool WasResumed => Volatile.Read(ref wasResumed) != 0;
    internal bool OverlayDebuggingNeedsRelease => Volatile.Read(ref overlayDebuggingNeedsRelease) != 0;

    internal void SetCreationFileTime(ulong value) => Volatile.Write(ref creationFileTime, unchecked((long)value));
    internal void ClearOverlayDebuggingNeedsRelease() => Volatile.Write(ref overlayDebuggingNeedsRelease, 0);
    private void AttachJob(SafeJobHandle job) => Interlocked.Exchange(ref jobHandle, job)?.Dispose();

    internal void ResumeOnce()
    {
        if (Interlocked.CompareExchange(ref resumeAttempted, 1, 0) != 0)
        {
            return;
        }

        if (resumeOverride is not null)
        {
            if (!resumeOverride())
            {
                throw new Win32Exception("ResumeThread failed for LocalDS primary thread.");
            }

            Volatile.Write(ref wasResumed, 1);
            return;
        }

        var hThread = Interlocked.Exchange(ref threadHandle, 0);
        if (hThread == 0)
        {
            throw new InvalidOperationException("LocalDS primary thread handle is unavailable for resume.");
        }

        try
        {
            if (ResumeThread(hThread) == uint.MaxValue)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread failed for LocalDS primary thread.");
            }

            Volatile.Write(ref wasResumed, 1);
        }
        finally
        {
            _ = CloseHandle(hThread);
        }
    }

    public bool HasExited
    {
        get
        {
            if (hasExitedOverride is not null)
            {
                return exitTcs.Task.IsCompleted || hasExitedOverride();
            }

            if (exitTcs.Task.IsCompleted || processHandle.IsClosed || processHandle.IsInvalid)
            {
                return true;
            }

            return WaitForSingleObject(processHandle, 0) == WaitObject0;
        }
    }

    internal static (string DsProbeDllPath, string? InjectorHostPath) ResolveNativeBinaries(
        string? explicitNativeDirectory = null,
        bool requireInjectorHost = true)
    {
        var probeCandidates = new List<string>();
        var injectorCandidates = new List<string>();

        void AddBase(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            var full = Path.GetFullPath(dir);
            probeCandidates.Add(Path.Combine(full, DsProbeFileName));
            probeCandidates.Add(Path.Combine(full, "native", DsProbeFileName));
            probeCandidates.Add(Path.Combine(full, "bin", "Release", DsProbeFileName));
            injectorCandidates.Add(Path.Combine(full, InjectorHostFileName));
            injectorCandidates.Add(Path.Combine(full, "native", InjectorHostFileName));
            injectorCandidates.Add(Path.Combine(full, "injector", "Release", InjectorHostFileName));
        }

        AddBase(explicitNativeDirectory ?? string.Empty);
        AddBase(Environment.GetEnvironmentVariable("ASARNEXUS_V2_NATIVE_DIRECTORY") ?? string.Empty);
        AddBase(AppContext.BaseDirectory);

        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "AsarNexus.slnx")))
            {
                AddBase(Path.Combine(current.FullName, "artifacts", "native"));
                break;
            }
        }

        var probePath = probeCandidates.FirstOrDefault(File.Exists)
            ?? throw new ForgeOperationException("DS_PROBE_MISSING", $"Could not locate native {DsProbeFileName}.");
        using (var probeStream = File.OpenRead(probePath))
        {
            ProbeStager.VerifyPe(probeStream, isDll: true, DsProbeEarlyInitExport);
        }

        var injectorPath = injectorCandidates.FirstOrDefault(File.Exists);
        if (requireInjectorHost && injectorPath is null)
        {
            throw new ForgeOperationException("DS_INJECTOR_MISSING", $"Could not locate native {InjectorHostFileName} for LocalDS early initialization.");
        }

        if (injectorPath is not null)
        {
            using var injectorStream = File.OpenRead(injectorPath);
            ProbeStager.VerifyPe(injectorStream, isDll: false);
        }

        return (probePath, injectorPath);
    }

    internal static Dictionary<string, string> BuildProbeEnvironment(
        CampaignLevel targetLevel,
        string runDirectory,
        DsMatchIntent intent = DsMatchIntent.CoopMatch,
        int realRosterCount = 1,
        string? anyUnicastOverride = null,
        string? allowSoloOverride = null)
    {
        if (intent == DsMatchIntent.CoopMatch && realRosterCount < 1)
        {
            throw new ForgeOperationException("DS_LAUNCH_ROSTER_INVALID", "CoopMatch requires at least 1 real player in StartupRoster.");
        }

        var anyUnicast = ResolveDefaultEnabledFlag(anyUnicastOverride);
        // 4P-P1-1: DS character-select wait gate (0x12BCF40) is only 500ms; enable solo hero bypass only
        // for explicit HeadlessNativeBoot (0-roster smoke) or true 1P CoopMatch (StartupRoster.Count == 1).
        var allowSolo = intent == DsMatchIntent.HeadlessNativeBoot || realRosterCount == 1
            ? ResolveDefaultEnabledFlag(allowSoloOverride)
            : "0";

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ASARNEXUS_DS_LOCAL_BOOTSTRAP"] = "1",
            ["ASARNEXUS_DS_MATCH_INPUT"] = intent == DsMatchIntent.CoopMatch ? "1" : "0",
            ["ASARNEXUS_DS_CRYPTO"] = "1",
            ["ASARNEXUS_DS_START"] = "1",
            ["ASARNEXUS_DS_SCENARIO"] = targetLevel.Scenario,
            ["ASARNEXUS_DS_MAP_ID"] = targetLevel.MapId.ToString(CultureInfo.InvariantCulture),
            ["ASARNEXUS_DS_PROTOCOL"] = "1",
            ["ASARNEXUS_DS_PROTOCOL_ANY_UNICAST"] = anyUnicast,
            ["ASARNEXUS_DS_REPORT"] = "1",
            ["ASARNEXUS_DS_PLATFORM"] = "1",
            ["ASARNEXUS_DS_TMS"] = "1",
            ["ASARNEXUS_DS_CHARSEL_ALLOW_SOLO"] = allowSolo,
            ["ASARNEXUS_DSL_MODE"] = "answer",
            ["ASARNEXUS_DSL_TRACE"] = Path.Combine(runDirectory, "dsprobe.log"),
        };

        static string ResolveDefaultEnabledFlag(string? value) =>
            string.Equals(value?.Trim(), "0", StringComparison.Ordinal) ? "0" : "1";
    }

    internal static DsLaunchPlan ResolveLaunchPlan(
        DsRuntimeKind kind, string dataRoot, string? x1Root, DsLaunchTransport transport)
    {
        if (transport == DsLaunchTransport.Win32Standalone)
            return new DsLaunchPlan(transport, null, null);

        var anyRoot = kind == DsRuntimeKind.Standalone ? dataRoot : x1Root;
        if (string.IsNullOrWhiteSpace(anyRoot))
            throw new ForgeOperationException("DS_RUNTIME_X1_MISSING", "Overlay runtime requires a valid X1 source root.");

        return new DsLaunchPlan(transport, dataRoot, anyRoot);
    }

    internal static void PreparePayloadAccess(DsRuntimeLease lease, CancellationToken ct)
    {
        if (lease.PlannedTransport != DsLaunchTransport.UwpVfs) return;
        EnsureNoExistingLocalDsRunning();
        ct.ThrowIfCancellationRequested();
        AppContainerSecurity.EnsureOverlayResourcesReadable(lease.PayloadRoot, lease.PayloadRoutes,
            AppContainerSecurity.DeriveLocalDsSid(), ct);
    }

    internal static async Task<DsProcessHost> LaunchAsync(
        DsRuntimeLease lease,
        CampaignLevel targetLevel,
        DsMatchIntent intent,
        int realRosterCount,
        string runDirectory,
        string? nativeDirectory,
        Action<IDsProcessSession> onProcessCreated,
        Action<int, ulong, bool> onPipesBindReady,
        CancellationToken cancellationToken)
    {
        EnsureNoExistingLocalDsRunning();
        cancellationToken.ThrowIfCancellationRequested();
        var fullRunDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory));
        var plan = ResolveLaunchPlan(lease.Kind, lease.PayloadRoot, lease.X1Root, lease.PlannedTransport);
        var (probeDllPath, injectorPath) = ResolveNativeBinaries(nativeDirectory, requireInjectorHost: true);

        return plan.Transport is DsLaunchTransport.Win32OverlayVfs or DsLaunchTransport.Win32Standalone
            ? await StartWin32DirectAsync(
                lease, plan, targetLevel, intent, realRosterCount, fullRunDir,
                probeDllPath, injectorPath!, onProcessCreated, onPipesBindReady, cancellationToken).ConfigureAwait(false)
            : await StartUwpAsync(
                WindowsPackages.InspectLocalDs(), plan, lease, targetLevel, intent, realRosterCount,
                fullRunDir, probeDllPath, injectorPath!, onProcessCreated, onPipesBindReady, cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildLaunchConfigText(
        string? overlayRoot,
        string? x1Root,
        string mutableRoot,
        string packageRoot,
        string logFile,
        IReadOnlyDictionary<string, string>? envVars)
    {
        var sb = new StringBuilder(512);
        sb.Append("schema_version=2\n");
        if (!string.IsNullOrEmpty(overlayRoot))
        {
            sb.Append("overlay_root=").Append(overlayRoot).Append('\n');
        }

        if (!string.IsNullOrEmpty(x1Root))
        {
            sb.Append("x1_root=").Append(x1Root).Append('\n');
        }

        sb.Append("mutable_root=").Append(mutableRoot).Append('\n');
        sb.Append("package_root=").Append(packageRoot).Append('\n');
        sb.Append("log_file=").Append(logFile).Append('\n');
        if (envVars is not null)
        {
            foreach (var (key, value) in envVars.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                sb.Append("env.").Append(key).Append('=').Append(value).Append('\n');
            }
        }

        return sb.ToString();
    }

    public async Task<DsProcessStopResult> StopAsync(
        TimeSpan gracefulTimeout,
        TimeSpan forceKillTimeout,
        CancellationToken cancellationToken)
    {
        Task<DsProcessStopResult> attempt;
        lock (stopSync)
        {
            if (confirmedStopResult is { } cached)
            {
                return cached;
            }

            if (inFlightStop is null || inFlightStop.IsCompleted)
            {
                inFlightStop = ExecuteBoundedStopAttemptAsync(gracefulTimeout, forceKillTimeout);
            }

            attempt = inFlightStop;
        }

        return await attempt.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<DsProcessStopResult> ExecuteBoundedStopAttemptAsync(
        TimeSpan gracefulTimeout,
        TimeSpan forceKillTimeout)
    {
        if (!HasExited)
        {
            bool matchesIdentity;
            if (verifyCreationOverride is not null)
            {
                matchesIdentity = verifyCreationOverride();
            }
            else if (ownsOriginalHandle)
            {
                matchesIdentity = !processHandle.IsClosed && !processHandle.IsInvalid;
            }
            else
            {
                var expectedCreation = CreationFileTime;
                matchesIdentity = expectedCreation != 0 &&
                                  !processHandle.IsClosed && !processHandle.IsInvalid &&
                                  GetProcessTimes(processHandle, out var currentCreation, out _, out _, out _) &&
                                  unchecked((ulong)currentCreation) == expectedCreation;
            }

            if (!matchesIdentity)
            {
                if (!HasExited)
                {
                    throw new ForgeOperationException(
                        "DS_STOP_TIMEOUT",
                        $"Unable to verify identity of owned LocalDS PID {Pid} while process is still running.");
                }
            }
            else
            {
                if (Volatile.Read(ref wasResumed) != 0)
                {
                    if (postCloseOverride is not null)
                    {
                        postCloseOverride();
                    }
                    else
                    {
                        PostCloseToOwnedWindow(Pid);
                    }

                    _ = await WaitForExitBoundedAsync(gracefulTimeout, CancellationToken.None).ConfigureAwait(false);
                }

                if (!HasExited)
                {
                    lock (stopSync)
                    {
                        everForceKilled = true;
                    }

                    if (terminateOverride is not null)
                    {
                        terminateOverride();
                    }
                    else
                    {
                        _ = TerminateProcess(processHandle, 1);
                    }

                    var exitedAfterKill = await WaitForExitBoundedAsync(forceKillTimeout, CancellationToken.None).ConfigureAwait(false);
                    if (!exitedAfterKill && !HasExited)
                    {
                        throw new ForgeOperationException(
                            "DS_STOP_TIMEOUT",
                            $"Owned LocalDS PID {Pid} did not exit within {forceKillTimeout.TotalSeconds:F0}s after forced termination.");
                    }
                }
            }
        }

        if (!HasExited)
        {
            throw new ForgeOperationException(
                "DS_STOP_TIMEOUT",
                $"Owned LocalDS PID {Pid} has not confirmed exit.");
        }

        bool forcedKill;
        lock (stopSync)
        {
            if (confirmedStopResult is { } alreadyConfirmed)
            {
                return alreadyConfirmed;
            }

            forcedKill = everForceKilled;
        }

        if (UwpAcl && overlayInjectorHost is not null &&
            (Interlocked.Exchange(ref overlayDebuggingNeedsRelease, 0) != 0 || forcedKill))
        {
            var release = releaseLocalDsDebuggingOverride ?? TryReleaseLocalDsDebuggingAsync;
            await release(overlayInjectorHost).ConfigureAwait(false);
        }

        if (overlayStartupDir is not null)
        {
            TryDeleteDirectory(overlayStartupDir);
        }

        var result = new DsProcessStopResult(forcedKill, TryGetExitCode());
        lock (stopSync)
        {
            confirmedStopResult ??= result;
            return confirmedStopResult.Value;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (UwpAcl && overlayInjectorHost is not null &&
            Interlocked.Exchange(ref overlayDebuggingNeedsRelease, 0) != 0)
        {
            var release = releaseLocalDsDebuggingOverride ?? TryReleaseLocalDsDebuggingAsync;
            await release(overlayInjectorHost).ConfigureAwait(false);
        }

        if (exitRegistration is { } reg)
        {
            using var unregistered = new ManualResetEvent(false);
            if (reg.Unregister(unregistered))
            {
                unregistered.WaitOne(TimeSpan.FromSeconds(5));
            }
        }

        exitWaitHandle?.Dispose();
        var remainingThread = Interlocked.Exchange(ref threadHandle, 0);
        if (remainingThread != 0)
        {
            _ = CloseHandle(remainingThread);
        }

        Interlocked.Exchange(ref jobHandle, null)?.Dispose();
        processHandle.Dispose();
        if (overlayStartupDir is not null)
        {
            TryDeleteDirectory(overlayStartupDir);
        }
    }

    private static void EnsureNoExistingLocalDsRunning()
    {
        var active = Process.GetProcessesByName("halo5server");
        try
        {
            if (active.Length > 0)
            {
                throw new ForgeOperationException(
                    "DS_ALREADY_RUNNING",
                    $"Another LocalDS process (PID {active[0].Id}) is already running.");
            }
        }
        finally
        {
            foreach (var proc in active)
            {
                proc.Dispose();
            }
        }
    }

    private static unsafe DsProcessHost CreateSuspendedLocalDsProcess(
        string exePath,
        string programDir,
        string runDir,
        char[] envBlock)
    {
        var cmdLineChars = ($"\"{exePath}\" -server -lan\0").ToCharArray();
        var si = new StartupInfoW { cb = sizeof(StartupInfoW) };
        ProcessInformation pi;

        fixed (char* cmdPtr = cmdLineChars)
        fixed (char* envPtr = envBlock)
        {
            const uint flags = CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment;
            if (!CreateProcessW(exePath, cmdPtr, 0, 0, false, flags, (nint)envPtr, programDir, ref si, out pi))
            {
                throw new ForgeOperationException(
                    "DS_LAUNCH_FAILED",
                    $"CreateProcessW failed for '{exePath}' (win32={Marshal.GetLastPInvokeError()}).");
            }
        }

        var processHandle = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
        return new DsProcessHost(
            pid: checked((int)pi.dwProcessId),
            creationFileTime: 0,
            uwpAcl: false,
            runDirectory: runDir,
            processHandle: processHandle,
            jobHandle: null,
            overlayStartupDir: null,
            overlayInjectorHost: null,
            overlayDebuggingNeedsRelease: false,
            registerKernelWait: true,
            ownsOriginalHandle: true,
            threadHandle: pi.hThread,
            initiallyResumed: false);
    }

    internal static async Task<DsProcessHost> StartWin32DirectAsync(
        DsRuntimeLease lease,
        DsLaunchPlan plan,
        CampaignLevel targetLevel,
        DsMatchIntent intent,
        int realRosterCount,
        string runDir,
        string probeDllPath,
        string injectorHostPath,
        Action<IDsProcessSession> onProcessCreated,
        Action<int, ulong, bool> onPipesBindReady,
        CancellationToken cancellationToken,
        Win32LaunchOps? ops = null)
    {
        var programDir = lease.ProgramSource.ResolvedRoot!;
        VerifyRunDirectory(lease, programDir, runDir);

        var exePath = lease.ProgramSource.ExecutablePath!;
        var exeSha = lease.ProgramSource.ExecutableSha256;
        var mutableDir = PrepareRunSubdirectories(runDir);
        var stagedProbe = Path.Combine(runDir, DsProbeFileName);
        if (ops?.CreateSuspendedProcess is null || File.Exists(probeDllPath))
        {
            File.Copy(probeDllPath, stagedProbe, overwrite: true);
        }

        var probeEnv = BuildProbeEnvironment(targetLevel, runDir, intent, realRosterCount);
        var vfsCfgPath = Path.Combine(runDir, "dsprobe-launch.cfg");
        var cfgText = BuildLaunchConfigText(plan.OverlayRoot, plan.X1Root, mutableDir, programDir, Path.Combine(runDir, "dsprobe.log"), probeEnv);
        File.WriteAllText(vfsCfgPath, cfgText, Utf8NoBom);

        var envBlock = BuildSanitizedUnicodeEnvironmentBlock(runDir);
        cancellationToken.ThrowIfCancellationRequested();

        // Register owned process handle immediately after CreateProcessW succeeds so every subsequent
        // failure or cancellation goes through the single MatchRunner/DsProcessHost stop & exit confirmation path.
        var host = ops?.CreateSuspendedProcess is not null
            ? ops.CreateSuspendedProcess(exePath, programDir, envBlock)
            : CreateSuspendedLocalDsProcess(exePath, programDir, runDir, envBlock);
        onProcessCreated(host);

        ulong creation;
        if (ops?.QueryCreationTime is not null)
        {
            creation = ops.QueryCreationTime(host);
            if (creation == 0)
            {
                throw new ForgeOperationException("DS_LAUNCH_IDENTITY_FAILED", $"Failed to query creation FileTime for LocalDS PID {host.Pid}.");
            }
        }
        else
        {
            if (!GetProcessTimes(host.processHandle, out var creationRaw, out _, out _, out _) || creationRaw <= 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"GetProcessTimes failed for LocalDS PID {host.Pid}.");
            }

            creation = unchecked((ulong)creationRaw);
        }

        host.SetCreationFileTime(creation);

        if (ops?.AttachJob is not null)
        {
            ops.AttachJob(host);
        }
        else
        {
            host.AttachJob(AttachKillOnCloseJob(host.processHandle));
        }

        if (ops?.DisableEcoQos is not null)
        {
            ops.DisableEcoQos(host);
        }
        else
        {
            DisableEcoQos(host.processHandle);
        }

        if (plan.Transport == DsLaunchTransport.Win32OverlayVfs && ops?.CreateSuspendedProcess is null &&
            DsExternalWin32Integrity.IsLow(host.processHandle))
        {
            DsExternalWin32Integrity.PrepareWritablePaths(runDir, WritableRunDirectories, Path.Combine(runDir, "dsprobe.log"));
            host.ExternalWin32LowIntegrity = true;
        }

        // Bind the named pipes before initializing DsProbe and resuming the primary thread.
        onPipesBindReady(host.Pid, creation, false);

        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        initCts.CancelAfter(TimeSpan.FromSeconds(25));
        string[] initArgs =
        [
            "--init-localds-win32",
            host.Pid.ToString(CultureInfo.InvariantCulture),
            creation.ToString(CultureInfo.InvariantCulture),
            stagedProbe,
            vfsCfgPath,
            exePath,
        ];
        var (exitCode, reply) = ops?.RunEarlyInitAsync is not null
            ? await ops.RunEarlyInitAsync(injectorHostPath, initArgs, initCts.Token).ConfigureAwait(false)
            : await WindowsPackages.RunInjectorAsync(injectorHostPath, initArgs, initCts.Token).ConfigureAwait(false);

        var initOk = reply.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
        var earlyInitResult = reply.TryGetProperty("earlyInitResult", out var resProp) && resProp.TryGetUInt32(out var resVal)
            ? resVal
            : uint.MaxValue;
        var attachPath = reply.TryGetProperty("attachPath", out var apProp) ? (apProp.GetString() ?? "win32-suspended-early-init") : "win32-suspended-early-init";

        WriteLaunchPlanDiagnostics(
            runDir, plan, lease, targetLevel, intent, realRosterCount, exePath, exeSha,
            programDir, host.Pid, creation, attachPath, earlyInitResult);

        if (exitCode != 0 || !initOk || earlyInitResult != 0)
        {
            throw new ForgeOperationException(
                "DS_EARLY_INIT_FAILED",
                $"InjectorHost --init-localds-win32 failed (exit={exitCode}, earlyInitResult={earlyInitResult}): {reply.GetRawText()}");
        }

        // Single commit point: re-check cancellation after early-init before releasing primary thread at most once.
        cancellationToken.ThrowIfCancellationRequested();
        host.ResumeOnce();
        return host;
    }

    internal static async Task<DsProcessHost> StartUwpAsync(
        GamePackageStatus package,
        DsLaunchPlan plan,
        DsRuntimeLease lease,
        CampaignLevel targetLevel,
        DsMatchIntent intent,
        int realRosterCount,
        string runDir,
        string probeDllPath,
        string injectorHostPath,
        Action<IDsProcessSession> onProcessCreated,
        Action<int, ulong, bool> onPipesBindReady,
        CancellationToken cancellationToken,
        UwpHandoffOps? ops = null)
    {
        var overlayRoot = plan.OverlayRoot!;
        var x1Root = plan.X1Root!;
        if (package is not { Availability: PackageAvailability.Ready, InstallDirectory: not null, LocalState: not null, FullName: not null })
        {
            throw new ForgeOperationException(
                "LOCALDS_PACKAGE_UNAVAILABLE",
                package.Error ?? "Halo 5 LocalDS UWP package is unavailable.");
        }

        if (!string.IsNullOrWhiteSpace(lease.ProgramSource.PackageFullName) &&
            !string.Equals(package.FullName, lease.ProgramSource.PackageFullName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForgeOperationException(
                "LOCALDS_PACKAGE_MISMATCH",
                $"Installed LocalDS package '{package.FullName}' does not match verified selection '{lease.ProgramSource.PackageFullName}'.");
        }

        VerifyRunDirectory(lease, package.InstallDirectory, runDir);
        var mutableDir = PrepareRunSubdirectories(runDir);
        var sessionHex = Guid.NewGuid().ToString("N");
        var startupDir = ops?.RunActivationWithHandoffAsync is not null
            ? Path.Combine(runDir, "uwp-startup", sessionHex)
            : WindowsPackages.GetLocalDsStartupDirectory(sessionHex);
        Directory.CreateDirectory(startupDir);

        var localDsSid = AppContainerSecurity.DeriveLocalDsSid();
        var releaseDebugging = ops?.ReleaseLocalDsDebuggingAsync ?? TryReleaseLocalDsDebuggingAsync;
        DsProcessHost? handedOffHost = null;
        var debuggingConfirmedRestored = false;

        try
        {
            // Payload ACLs were prepared under the lease, before the acceptance snapshot.
            // The remaining grants affect only per-run directories.
            AppContainerSecurity.EnsureDirectoryWritable(runDir, localDsSid);
            AppContainerSecurity.EnsureStagingExecutable(startupDir, localDsSid);

            var stagedProbe = Path.Combine(startupDir, DsProbeFileName);
            if (ops?.RunActivationWithHandoffAsync is null || File.Exists(probeDllPath))
            {
                File.Copy(probeDllPath, stagedProbe, overwrite: true);
            }

            var probeEnv = BuildProbeEnvironment(targetLevel, runDir, intent, realRosterCount);
            var launchCfg = BuildLaunchConfigText(
                overlayRoot: overlayRoot,
                x1Root: x1Root,
                mutableRoot: mutableDir,
                packageRoot: package.InstallDirectory,
                logFile: Path.Combine(runDir, "dsprobe.log"),
                envVars: probeEnv);

            var stagedVfsCfg = Path.Combine(startupDir, "dsprobe-launch.cfg");
            File.WriteAllText(stagedVfsCfg, launchCfg, Utf8NoBom);
            File.WriteAllText(Path.Combine(runDir, "dsprobe-launch.cfg"), launchCfg, Utf8NoBom);
            File.WriteAllText(
                Path.Combine(startupDir, "ds-session.cfg"),
                $"probe_dll={stagedProbe}\nvfs_cfg={stagedVfsCfg}\npackage_full_name={package.FullName}\ninstall_root={package.InstallDirectory}\n",
                Utf8NoBom);

            using var activateCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            activateCts.CancelAfter(TimeSpan.FromSeconds(25));
            string[] activateArgs = ["--activate-localds", WindowsPackages.DsAumid, sessionHex, "-server -lan", "--handoff-ack"];

            async Task<bool> OnHandoffAsync(JsonElement handoff, CancellationToken handoffCt)
            {
                handoffCt.ThrowIfCancellationRequested();

                if (!handoff.TryGetProperty("processId", out var pidProp) || !pidProp.TryGetInt32(out var pid) || pid <= 0 ||
                    !handoff.TryGetProperty("creation", out var creProp) || !creProp.TryGetUInt64(out var creation) || creation == 0)
                {
                    throw new ForgeOperationException(
                        "LOCALDS_IDENTITY_MISMATCH",
                        $"InjectorHost handoff reported invalid identity: {handoff.GetRawText()}");
                }

                var attachPath = handoff.TryGetProperty("attachPath", out var apProp)
                    ? (apProp.GetString() ?? "post-activate-attach")
                    : "post-activate-attach";

                DsProcessHost? candidate = null;
                try
                {
                    if (ops?.OpenAndVerifyProcess is not null)
                    {
                        candidate = ops.OpenAndVerifyProcess(pid, creation, package.FullName, runDir, startupDir, injectorHostPath);
                    }
                    else
                    {
                        var handle = OpenProcess(
                            ProcessQueryInformation | Synchronize | ProcessTerminate | ProcessSetInformation | ProcessVmRead,
                            inherit: false,
                            pid);
                        if (handle.IsInvalid)
                        {
                            var err = Marshal.GetLastPInvokeError();
                            handle.Dispose();
                            throw new ForgeOperationException(
                                "LOCALDS_OPEN_FAILED",
                                $"OpenProcess({pid}) failed during UWP LocalDS handoff (win32={err}).");
                        }

                        if (!GetProcessTimes(handle, out var actualCreation, out _, out _, out _) ||
                            unchecked((ulong)actualCreation) != creation ||
                            !VerifyProcessPackageFullName(handle, package.FullName))
                        {
                            // Fail closed: dispose unverified/mismatched handle WITHOUT ever terminating it.
                            handle.Dispose();
                            throw new ForgeOperationException(
                                "LOCALDS_IDENTITY_MISMATCH",
                                "Target process identity or package full name did not match UWP LocalDS handoff.");
                        }

                        DisableEcoQos(handle);
                        candidate = new DsProcessHost(
                            pid,
                            creation,
                            uwpAcl: true,
                            runDirectory: runDir,
                            processHandle: handle,
                            jobHandle: null,
                            overlayStartupDir: startupDir,
                            overlayInjectorHost: injectorHostPath,
                            overlayDebuggingNeedsRelease: true,
                            registerKernelWait: true,
                            ownsOriginalHandle: false,
                            threadHandle: 0,
                            initiallyResumed: true,
                            releaseLocalDsDebuggingOverride: releaseDebugging);
                    }

                    var exePath = Path.Combine(package.InstallDirectory, "halo5server.exe");
                    WriteLaunchPlanDiagnostics(
                        runDir, plan, lease, targetLevel, intent, realRosterCount, exePath,
                        lease.ProgramSource.ExecutableSha256 ?? DsProfileDigests.OfficialDsExeSha256,
                        package.InstallDirectory, pid, creation, attachPath, earlyInitResult: 0, package.FullName);

                    handoffCt.ThrowIfCancellationRequested();

                    // Bind all 3 UWP-ACL pipes BEFORE transferring ownership and ACKing helper resume.
                    onPipesBindReady(pid, creation, true);

                    handoffCt.ThrowIfCancellationRequested();

                    // Single ownership transfer point: register owned host with MatchRunner before sending ACK.
                    onProcessCreated(candidate);
                    handedOffHost = candidate;
                    candidate = null;
                    return true;
                }
                finally
                {
                    if (candidate is not null)
                    {
                        // Handoff rejected before ACK: helper retains termination & debug-release responsibility.
                        candidate.ClearOverlayDebuggingNeedsRelease();
                        await candidate.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            var runResult = ops?.RunActivationWithHandoffAsync is not null
                ? await ops.RunActivationWithHandoffAsync(injectorHostPath, activateArgs, OnHandoffAsync, activateCts.Token).ConfigureAwait(false)
                : await WindowsPackages.RunInjectorWithHandoffAsync(injectorHostPath, activateArgs, OnHandoffAsync, activateCts.Token).ConfigureAwait(false);

            var reply = runResult.FinalResult;
            debuggingConfirmedRestored = reply.TryGetProperty("debuggingRestored", out var restoredProp) &&
                                         restoredProp.ValueKind == JsonValueKind.True;
            var resumeOk = !reply.TryGetProperty("resumeHresult", out var resumeProp) ||
                           (resumeProp.TryGetUInt32(out var resumeHr) && resumeHr == 0);

            if (handedOffHost is not null)
            {
                if (debuggingConfirmedRestored)
                {
                    handedOffHost.ClearOverlayDebuggingNeedsRelease();
                }

                if (runResult.ExitCode != 0 || !debuggingConfirmedRestored || !resumeOk)
                {
                    throw new ForgeOperationException(
                        "LOCALDS_ACTIVATE_FAILED",
                        $"InjectorHost --activate-localds failed after handoff (exit={runResult.ExitCode}): {reply.GetRawText()}");
                }

                return handedOffHost;
            }

            throw new ForgeOperationException(
                "LOCALDS_ACTIVATE_FAILED",
                $"InjectorHost --activate-localds failed before ownership transfer (exit={runResult.ExitCode}): {reply.GetRawText()}");
        }
        catch
        {
            if (handedOffHost is null)
            {
                TryDeleteDirectory(startupDir);
                if (!debuggingConfirmedRestored)
                {
                    await releaseDebugging(injectorHostPath).ConfigureAwait(false);
                }
            }

            throw;
        }
    }

    internal static char[] BuildSanitizedUnicodeEnvironmentBlock(string runDir, IReadOnlyDictionary<string, string>? overrides = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value && !string.IsNullOrEmpty(key))
            {
                if (key.StartsWith("ASARNEXUS_DS_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("ASARNEXUS_DSL_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                merged[key] = value;
            }
        }

        merged["TEMP"] = Path.Combine(runDir, "temp");
        merged["TMP"] = Path.Combine(runDir, "temp");
        merged["LOCALAPPDATA"] = Path.Combine(runDir, "localappdata");
        merged["APPDATA"] = Path.Combine(runDir, "appdata");
        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                merged[key] = value;
            }
        }

        var sb = new StringBuilder(2048);
        foreach (var (key, value) in merged.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(key).Append('=').Append(value).Append('\0');
        }

        sb.Append('\0');
        return sb.ToString().ToCharArray();
    }

    private static string PrepareRunSubdirectories(string runDir)
    {
        Directory.CreateDirectory(runDir);
        foreach (var sub in WritableRunDirectories)
        {
            Directory.CreateDirectory(Path.Combine(runDir, sub));
        }

        return Path.Combine(runDir, "mutable");
    }

    private static void WriteLaunchPlanDiagnostics(
        string runDir,
        DsLaunchPlan plan,
        DsRuntimeLease lease,
        CampaignLevel targetLevel,
        DsMatchIntent intent,
        int realRosterCount,
        string exePath,
        string? exeSha,
        string programRoot,
        int pid,
        ulong creation,
        string attachPath,
        uint earlyInitResult,
        string? packageFullName = null)
    {
        try
        {
            var path = Path.Combine(runDir, "launch-plan.json");
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
            w.WriteStartObject();
            w.WriteString("transport", plan.Transport.ToString());
            w.WriteString("runtimeKind", lease.Kind.ToString());
            w.WriteString("programSource", lease.ProgramSource.SourceKind.ToString());
            w.WriteString("programRoot", programRoot);
            w.WriteString("executablePath", exePath);
            w.WriteString("executableSha256", exeSha);
            w.WriteString("artifactRoot", lease.ArtifactRoot);
            w.WriteString("payloadRoot", lease.PayloadRoot);
            w.WriteString("manifestSha256", lease.ManifestSha256);
            w.WriteString("overlayRoot", plan.OverlayRoot);
            w.WriteString("x1Root", plan.X1Root);
            w.WriteString("storePackageFullName", packageFullName);
            w.WriteString("scenario", targetLevel.Scenario);
            w.WriteString("intent", intent.ToString());
            w.WriteNumber("realRosterCount", realRosterCount);
            w.WriteNumber("pid", pid);
            w.WriteNumber("creation", creation);
            w.WriteString("attachPath", attachPath);
            w.WriteNumber("earlyInitResult", earlyInitResult);
            w.WriteEndObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Optional diagnostics must not veto native initialization.
        }
    }

    internal static void VerifyRunDirectory(DsRuntimeLease lease, string? programDir, string runDir)
    {
        if ((!string.IsNullOrWhiteSpace(programDir) && DsSourceDiscovery.PathsOverlap(programDir, runDir)) ||
            DsSourceDiscovery.PathsOverlap(lease.PayloadRoot, runDir) ||
            (!string.IsNullOrWhiteSpace(lease.X1Root) && DsSourceDiscovery.PathsOverlap(lease.X1Root, runDir)))
        {
            throw new ForgeOperationException(
                "DS_RUNTIME_OUTPUT_OVERLAP",
                $"Run directory '{runDir}' must not overlap LocalDS program, payload, or X1 directories.");
        }
    }

    private async Task<bool> WaitForExitBoundedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (HasExited)
        {
            return true;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await ExitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HasExited;
        }
    }

    private int? TryGetExitCode() =>
        getExitCodeOverride is not null
            ? getExitCodeOverride()
            : !processHandle.IsInvalid && !processHandle.IsClosed && GetExitCodeProcess(processHandle, out var code) && code != 259u
                ? unchecked((int)code)
                : null;

    private static async Task TryReleaseLocalDsDebuggingAsync(string injectorHostPath)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await WindowsPackages.RunInjectorAsync(injectorHostPath, ["--release-localds-debugging"], cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
