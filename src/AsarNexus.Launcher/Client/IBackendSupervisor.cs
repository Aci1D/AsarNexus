using System.Diagnostics;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Theming;
using Avalonia.Media;

namespace AsarNexus.Launcher.Client;

/// <summary>Result outcome of a modal dialog interaction.</summary>
public enum DialogOutcome
{
    Cancelled = 0,
    Primary = 1,
    Secondary = 2,
}

/// <summary>Structured outcome returned by <see cref="IDialogService.ShowCustomAsync"/>.</summary>
public sealed record DialogResult(DialogOutcome Outcome);

/// <summary>Extensible modal dialog specification rendered inside the single-window overlay host.</summary>
public sealed record DialogRequest(
    string Title,
    string? Message = null,
    object? ContentViewModel = null,
    string? PrimaryLabel = null,
    string? SecondaryLabel = null,
    string? CancelLabel = null,
    bool IsPrimaryDestructive = false,
    bool AllowEscapeDismiss = true,
    bool AllowScrimDismiss = false,
    Func<Task<bool>>? OnPrimaryAsync = null);

/// <summary>
/// Headless-testable facade over the dual-daemon (<see cref="DaemonRole.Agent"/> / <see cref="DaemonRole.Host"/>)
/// 8-byte duplex pipe supervisor.
/// </summary>
public interface IBackendSupervisor : IAsyncDisposable
{
    WorkspaceSnapshot Snapshot { get; }

    event Action? Changed;

    event Action<ControlPush>? PushReceived;

    Task AttachExistingAsync(CancellationToken ct = default);

    Task<ControlReply> RequestAsync(
        DaemonRole role,
        ControlRequest request,
        bool launchIfMissing = true,
        CancellationToken ct = default);

    Task<ControlReply> CancelAsync(
        DaemonRole role,
        string targetRequestId,
        CancellationToken ct = default);

    Task<ControlError?> StopServicesAsync(CancellationToken ct = default);

    void RouteInvite(string inviteUri);

    void ClearPendingInvite();
}

/// <summary>Headless-testable local draft settings persistence service.</summary>
public interface ISettingsStore : IDisposable
{
    LauncherSettings Current { get; }

    event Action<LauncherSettings>? Changed;

    LauncherSettings Load();

    void Update(Func<LauncherSettings, LauncherSettings> updater);

    void SaveImmediate(LauncherSettings settings);

    Task FlushAsync(CancellationToken ct = default);
}

/// <summary>Headless-testable abstraction for native folder pickers.</summary>
public interface IFolderPickerService
{
    Task<string?> PickFolderAsync(string title, string? suggestedStartLocation = null, CancellationToken ct = default);
}

/// <summary>Headless-testable clipboard abstraction.</summary>
public interface IClipboardService
{
    Task SetTextAsync(string text, CancellationToken ct = default);

    Task<string?> GetTextAsync(CancellationToken ct = default);
}

/// <summary>Headless-testable single-window modal dialog coordinator.</summary>
public interface IDialogService
{
    Task<bool> ShowConfirmAsync(
        string title,
        string message,
        string confirmLabel,
        string? cancelLabel = null,
        bool isDestructive = false,
        CancellationToken ct = default);

    Task<CloseChoice> ShowCloseConfirmationAsync(
        CancellationToken ct = default,
        string? title = null,
        string? message = null,
        string? stopLabel = null,
        string? detachLabel = null,
        string? cancelLabel = null,
        bool includeDetach = true);

    Task<bool> ShowInviteConflictAsync(
        string incomingEndpoint,
        string? currentSummary = null,
        CancellationToken ct = default);

    Task<DialogResult> ShowCustomAsync(DialogRequest request, CancellationToken ct = default);

    void ShowStoppingOverlay(string title, string message);

    void DismissOverlay();
}

/// <summary>
/// Headless-testable client for the short-lived <c>AsarNexus.ConversionWorker.exe</c>
/// 8-byte duplex <c>--job-pipe</c> worker process.
/// </summary>
public interface IConversionWorkerClient : IAsyncDisposable
{
    bool IsRunning { get; }

    string? ActiveJobId { get; }

    event Action<ConversionProgressFrame>? ProgressReceived;

    event Action<bool>? RunningChanged;

    Task<WorkerJobReply> RunJobAsync(
        WorkerJobRequest request,
        Action<ConversionProgressFrame>? onProgress = null,
        CancellationToken ct = default);

    Task<bool> CancelActiveJobAsync(string? reason = null, CancellationToken ct = default);

    Task<bool> StopActiveWorkerAsync(string? reason, CancellationToken ct);
}

/// <summary>Headless-testable theme state controller bridged to <see cref="AppThemeService"/>.</summary>
public interface IAppThemeState
{
    ThemeModePreference ThemePreference { get; set; }
    bool FollowSystemAccent { get; set; }
    Color SeedColor { get; set; }
    bool IsDarkTheme { get; }
    event EventHandler? ThemeChanged;
    void CycleThemePreference();
}

/// <summary>
/// Pure in-memory <see cref="IAppThemeState"/> for headless unit tests and design-time previews.
/// </summary>
public sealed class InMemoryAppThemeState : IAppThemeState
{
    private ThemeModePreference themePreference = ThemeModePreference.Dark;
    private bool followSystemAccent = true;
    private Color seedColor = AppThemeService.DefaultSeed;

    public ThemeModePreference ThemePreference
    {
        get => themePreference;
        set
        {
            value = value == ThemeModePreference.Light ? ThemeModePreference.Light : ThemeModePreference.Dark;
            if (themePreference == value)
                return;
            themePreference = value;
            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool FollowSystemAccent
    {
        get => followSystemAccent;
        set
        {
            if (followSystemAccent == value)
                return;
            followSystemAccent = value;
            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public Color SeedColor
    {
        get => seedColor;
        set
        {
            if (seedColor == value)
                return;
            seedColor = value;
            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsDarkTheme => themePreference == ThemeModePreference.Dark;

    public event EventHandler? ThemeChanged;

    public void CycleThemePreference() => ThemePreference = IsDarkTheme ? ThemeModePreference.Light : ThemeModePreference.Dark;
}

/// <summary>Typed Agent/Host command convenience wrappers over <see cref="IBackendSupervisor.RequestAsync"/>.</summary>
public static class BackendSupervisorExtensions
{
    private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static Task<ControlReply> QueryStatusAsync(
        this IBackendSupervisor supervisor,
        DaemonRole role,
        bool launchIfMissing = true,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(role, new ControlRequest(NewId("status"), ControlCommands.QueryStatus), launchIfMissing, ct);

    public static Task<ControlReply> QueryEnvironmentAsync(
        this IBackendSupervisor supervisor,
        ForgeEnvironmentRequest? request = null,
        bool launchIfMissing = true,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("env"), ControlCommands.QueryEnvironment, Environment: request ?? new ForgeEnvironmentRequest()),
            launchIfMissing,
            ct);

    public static Task<ControlReply> LaunchCampaignAsync(
        this IBackendSupervisor supervisor,
        ForgeLaunchRequest launchRequest,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("launch"), ControlCommands.LaunchCampaign, LaunchCampaign: launchRequest),
            launchIfMissing: true,
            ct);

    public static Task<ControlReply> ApplyLiveOptionsAsync(
        this IBackendSupervisor supervisor,
        ForgeLiveOptions liveOptions,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("live"), ControlCommands.ApplyLiveOptions, LiveOptions: liveOptions),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> ValidateRoomOptionsAsync(
        this IBackendSupervisor supervisor,
        CoopRoomOptions roomOptions,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("validate-room"), ControlCommands.ValidateRoomOptions, RoomOptions: roomOptions),
            launchIfMissing: true,
            ct);

    public static Task<ControlReply> StartHostAsync(
        this IBackendSupervisor supervisor,
        CoopRoomOptions roomOptions,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("start-host"), ControlCommands.StartHost, RoomOptions: roomOptions),
            launchIfMissing: true,
            ct);

    public static Task<ControlReply> StopHostAsync(
        this IBackendSupervisor supervisor,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("stop-host"), ControlCommands.StopHost),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> RotateInviteAsync(
        this IBackendSupervisor supervisor,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("rotate-invite"), ControlCommands.RotateInvite),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> KickMemberAsync(
        this IBackendSupervisor supervisor,
        int? targetSlot = null,
        string? targetXuid = null,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("kick"), ControlCommands.KickMember, TargetSlot: targetSlot, TargetXuid: targetXuid),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> JoinCoopRoomAsync(
        this IBackendSupervisor supervisor,
        CoopJoinRequest joinRequest,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("join-room"), ControlCommands.JoinCoopRoom, CoopJoin: joinRequest),
            launchIfMissing: true,
            ct);

    public static Task<ControlReply> JoinLeaderSquadAsync(
        this IBackendSupervisor supervisor,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("join-squad"), ControlCommands.JoinLeaderSquad),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> RetestCoopUdpAsync(
        this IBackendSupervisor supervisor,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("retest-udp"), ControlCommands.RetestCoopUdp),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> LeaveCoopRoomAsync(
        this IBackendSupervisor supervisor,
        bool forceLeaveActiveGame = false,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Agent,
            new ControlRequest(NewId("leave-room"), ControlCommands.LeaveCoopRoom, ForceLeaveActiveGame: forceLeaveActiveGame),
            launchIfMissing: false,
            ct);

    public static Task<ControlReply> RunDsBootAcceptanceAsync(
        this IBackendSupervisor supervisor,
        DsBootAcceptanceRequest request,
        CancellationToken ct = default) =>
        supervisor.RequestAsync(
            DaemonRole.Host,
            new ControlRequest(NewId("ds-boot-accept"), ControlCommands.RunDsBootAcceptance, DsBootAcceptance: request),
            launchIfMissing: true,
            ct);
}

/// <summary>Typed worker job convenience wrappers over <see cref="IConversionWorkerClient.RunJobAsync"/>.</summary>
public static class ConversionWorkerClientExtensions
{
    private static string NewJobId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static Task<WorkerJobReply> ConvertPcAsync(
        this IConversionWorkerClient client,
        WorkerConvertPcRequest request,
        Action<ConversionProgressFrame>? onProgress = null,
        CancellationToken ct = default) =>
        client.RunJobAsync(
            new WorkerJobRequest(NewJobId("convert-pc"), WorkerCommands.ConvertPc, ConvertPc: request),
            onProgress,
            ct);

    public static Task<WorkerJobReply> BuildDsAsync(
        this IConversionWorkerClient client,
        DsRuntimeKind kind,
        WorkerBuildDsRequest request,
        Action<ConversionProgressFrame>? progress = null,
        CancellationToken ct = default) =>
        client.RunJobAsync(new WorkerJobRequest(
            JobId: NewJobId("build-ds"),
            Command: kind == DsRuntimeKind.Standalone ? WorkerCommands.BuildDsStandalone : WorkerCommands.BuildDsOverlay,
            BuildDs: request), progress, ct);

    public static Task<WorkerJobReply> VerifyCacheAsync(
        this IConversionWorkerClient client,
        WorkerVerifyCacheRequest request,
        Action<ConversionProgressFrame>? onProgress = null,
        CancellationToken ct = default) =>
        client.RunJobAsync(
            new WorkerJobRequest(NewJobId("verify-cache"), WorkerCommands.VerifyCache, VerifyCache: request),
            onProgress,
            ct);

    public static Task<WorkerJobReply> RunWgsSavesAsync(
        this IConversionWorkerClient client,
        WgsSaveRequest request,
        Action<ConversionProgressFrame>? onProgress = null,
        CancellationToken ct = default) =>
        client.RunJobAsync(
            new WorkerJobRequest(NewJobId("wgs-saves"), WorkerCommands.WgsSaves, WgsSave: request),
            onProgress,
            ct);
}

internal static class DesktopShellLauncher
{
    public static void OpenHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    public static string? ResolveOrCreateFolder(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return null;

        var full = Path.GetFullPath(directoryPath);
        try
        {
            Directory.CreateDirectory(full);
            return full;
        }
        catch (Exception)
        {
            var current = full;
            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(current))
                    return current;
                current = Path.GetDirectoryName(current);
            }
            return null;
        }
    }

    public static void OpenFolder(string? directoryPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var resolved = ResolveOrCreateFolder(directoryPath);
        if (string.IsNullOrWhiteSpace(resolved))
            return;

        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{resolved}\"") { UseShellExecute = true }); }
        catch (Exception) { }
    }
}
