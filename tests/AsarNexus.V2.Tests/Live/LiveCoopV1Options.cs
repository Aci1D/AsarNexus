using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.V2.Tests.Live;

internal enum LiveCoopV1Mode
{
    Preflight = 0,
    Interactive = 1,
}

internal sealed record LiveCoopV1Options(
    LiveCoopV1Mode Mode,
    string CacheRoot,
    string DsManifestPath,
    string? NativeDirectory,
    string OutputRoot,
    int PreflightSeconds,
    string DisplayName,
    int TcpPort,
    string? AdvertisedTcpEndpoint,
    string? AdvertisedUdpEndpoint,
    int TaskTimeoutSeconds)
{
    internal static bool TryParse(string[] args, out LiveCoopV1Options? options, out string? error)
    {
        options = null;
        error = null;

        var mode = LiveCoopV1Mode.Preflight;
        var cacheRoot = Environment.GetEnvironmentVariable("ASARNEXUS_LIVE_CACHE_ROOT");
        string? dsManifest = Environment.GetEnvironmentVariable("ASARNEXUS_LIVE_DS_MANIFEST");
        string? nativeDir = null;
        var outputRoot = ResolveDefaultOutputRoot();
        var preflightSeconds = 12;
        var displayName = "V1Leader";
        var tcpPort = 0;
        string? advTcp = null;
        string? advUdp = null;
        int? explicitTimeoutSeconds = null;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help")
            {
                error = Usage();
                return false;
            }

            if (i + 1 >= args.Length)
            {
                error = $"Missing value for '{arg}'.\n{Usage()}";
                return false;
            }

            var value = args[++i];
            switch (arg)
            {
                case "--mode":
                    if (string.Equals(value, "preflight", StringComparison.OrdinalIgnoreCase))
                        mode = LiveCoopV1Mode.Preflight;
                    else if (string.Equals(value, "interactive", StringComparison.OrdinalIgnoreCase))
                        mode = LiveCoopV1Mode.Interactive;
                    else
                    {
                        error = $"Invalid --mode '{value}'. Expected 'preflight' or 'interactive'.";
                        return false;
                    }
                    break;

                case "--cache-root":
                    cacheRoot = Path.GetFullPath(value);
                    break;

                case "--ds-manifest":
                    dsManifest = Path.GetFullPath(value);
                    break;

                case "--native-dir":
                    nativeDir = Path.GetFullPath(value);
                    break;

                case "--output-root":
                    outputRoot = Path.GetFullPath(value);
                    break;

                case "--preflight-seconds":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out preflightSeconds) ||
                        preflightSeconds is < 5 or > 180)
                    {
                        error = $"Invalid --preflight-seconds '{value}'. Expected integer 5..180.";
                        return false;
                    }
                    break;

                case "--display-name":
                    if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > 64)
                    {
                        error = "Invalid --display-name (must be 1..64 non-whitespace chars).";
                        return false;
                    }
                    displayName = value.Trim();
                    break;

                case "--tcp-port":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out tcpPort) ||
                        tcpPort is < 0 or > 65535)
                    {
                        error = $"Invalid --tcp-port '{value}'. Expected 0..65535.";
                        return false;
                    }
                    break;

                case "--advertised-tcp":
                    advTcp = value.Trim();
                    break;

                case "--advertised-udp":
                    advUdp = value.Trim();
                    break;

                case "--timeout":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedTimeout) ||
                        parsedTimeout is < 30 or > 1800)
                    {
                        error = $"Invalid --timeout '{value}'. Expected integer 30..1800 seconds.";
                        return false;
                    }
                    explicitTimeoutSeconds = parsedTimeout;
                    break;

                default:
                    error = $"Unknown option '{arg}'.\n{Usage()}";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            error = $"Missing --cache-root (or ASARNEXUS_LIVE_CACHE_ROOT).\n{Usage()}";
            return false;
        }

        cacheRoot = Path.GetFullPath(cacheRoot);
        dsManifest = string.IsNullOrWhiteSpace(dsManifest)
            ? Path.Combine(cacheRoot, "ds-overlay", "ds-overlay-manifest.json")
            : Path.GetFullPath(dsManifest);

        var taskTimeoutSeconds = explicitTimeoutSeconds ?? (mode == LiveCoopV1Mode.Preflight ? 180 : 0);

        options = new LiveCoopV1Options(
            mode, cacheRoot, dsManifest, nativeDir, outputRoot, preflightSeconds,
            displayName, tcpPort, advTcp, advUdp, taskTimeoutSeconds);
        return true;
    }

    internal static string Usage() =>
        "Usage: AsarNexus.V2.Tests --live-coop-v1 --cache-root <dir> [--mode preflight|interactive] " +
        "[--ds-manifest <path>] [--native-dir <dir>] " +
        "[--output-root <dir>] [--preflight-seconds <5..180>] [--timeout <30..1800>] [--display-name <name>] " +
        "[--tcp-port <port>] [--advertised-tcp <host:port>] [--advertised-udp <host:port>]";

    private static string ResolveDefaultOutputRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AsarNexus.slnx")))
            {
                return Path.Combine(dir.FullName, "artifacts", "live-v1");
            }
        }

        return Path.GetFullPath(Path.Combine("artifacts", "live-v1"));
    }
}

[SupportedOSPlatform("windows")]
internal static class LiveProcessGuard
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminate = 0x0001;
    private const uint Synchronize = 0x00100000;
    private const uint WmClose = 0x0010;

    internal readonly record struct StopOutcome(bool WasRunning, bool ForcedKill, bool StillAlive, string Detail);

    internal static (int ForgeCount, int DsCount, string Description) CheckResidualProcesses()
    {
        var forge = Process.GetProcessesByName("Halo5Forge");
        var ds = Process.GetProcessesByName("halo5server");
        try
        {
            var items = new List<string>();
            foreach (var p in forge) items.Add($"Halo5Forge(PID={p.Id})");
            foreach (var p in ds) items.Add($"halo5server(PID={p.Id})");
            return (forge.Length, ds.Length, items.Count == 0 ? "none" : string.Join(", ", items));
        }
        finally
        {
            foreach (var p in forge) p.Dispose();
            foreach (var p in ds) p.Dispose();
        }
    }

    internal static async Task<StopOutcome> GracefulStopOwnedForgeAsync(
        int pid,
        long expectedCreationFileTime,
        TimeSpan gracefulTimeout)
    {
        if (pid <= 0 || expectedCreationFileTime <= 0)
        {
            return new(false, false, false, "no-owned-forge");
        }

        using var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize | ProcessTerminate, false, pid);
        if (handle.IsInvalid)
        {
            return new(false, false, false, $"already-exited (OpenProcess err={Marshal.GetLastPInvokeError()})");
        }

        if (WaitForSingleObject(handle, 0) == 0)
        {
            return new(false, false, false, "already-exited");
        }

        if (!GetProcessTimes(handle, out var actualCreation, out _, out _, out _) ||
            actualCreation != expectedCreationFileTime)
        {
            return new(false, false, false, "pid-reused-skip");
        }

        var (posted, diag) = PostWmCloseToProcessWindows(pid);
        var deadline = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(deadline) < gracefulTimeout)
        {
            if (WaitForSingleObject(handle, 100) == 0)
            {
                return new(true, ForcedKill: false, StillAlive: false,
                    $"graceful-wm-close (windows={posted}, {diag}, elapsed={Stopwatch.GetElapsedTime(deadline).TotalSeconds:F1}s)");
            }
        }

        // 30s timeout exceeded: force-terminate and truthfully flag ForcedKill=true.
        var killed = TerminateProcess(handle, 1);
        var waitDead = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(waitDead) < TimeSpan.FromSeconds(10))
        {
            if (WaitForSingleObject(handle, 100) == 0)
            {
                return new(true, ForcedKill: true, StillAlive: false,
                    $"FORCED_TERMINATE after {gracefulTimeout.TotalSeconds:F0}s WM_CLOSE timeout (windows={posted}, {diag}, term={killed})");
            }
        }

        return new(true, ForcedKill: true, StillAlive: true,
            $"STILL_ALIVE after forced TerminateProcess (err={Marshal.GetLastPInvokeError()})");
    }

    private static (int Posted, string Diag) PostWmCloseToProcessWindows(int targetPid)
    {
        var targets = new HashSet<nint>();
        var frameMatches = 0;
        var topCoreMatches = 0;
        var win32Matches = 0;

        // 1. UWP hosted ApplicationFrameWindow -> child Windows.UI.Core.CoreWindow (FindWindowExW sees UWP windows that EnumWindows skips).
        nint frame = 0;
        while ((frame = FindWindowExW(0, frame, "ApplicationFrameWindow", null)) != 0)
        {
            nint core = 0;
            while ((core = FindWindowExW(frame, core, "Windows.UI.Core.CoreWindow", null)) != 0)
            {
                if (GetWindowThreadProcessId(core, out var owner) != 0 && owner == (uint)targetPid)
                {
                    targets.Add(frame);
                    frameMatches++;
                    break;
                }
            }
        }

        // 2. Top-level detached Windows.UI.Core.CoreWindow (when UWP window is minimized/detached).
        nint standaloneCore = 0;
        while ((standaloneCore = FindWindowExW(0, standaloneCore, "Windows.UI.Core.CoreWindow", null)) != 0)
        {
            if (GetWindowThreadProcessId(standaloneCore, out var owner) != 0 && owner == (uint)targetPid)
            {
                targets.Add(standaloneCore);
                topCoreMatches++;
            }
        }

        // 3. Classic Win32 top-level windows owned directly by targetPid.
        EnumWindows((hwnd, lParam) =>
        {
            if (GetWindowThreadProcessId(hwnd, out var windowPid) != 0 && windowPid == (uint)targetPid)
            {
                targets.Add(hwnd);
                win32Matches++;
            }
            return true;
        }, 0);

        var count = 0;
        var lastErr = 0;
        foreach (var hwnd in targets)
        {
            if (PostMessageW(hwnd, WmClose, 0, 0))
            {
                count++;
            }
            else
            {
                lastErr = Marshal.GetLastPInvokeError();
            }
        }
        return (count, $"frame={frameMatches},core={topCoreMatches},win32={win32Matches},lastErr={lastErr}");
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        SafeProcessHandle process,
        out long creation,
        out long exit,
        out long kernel,
        out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
