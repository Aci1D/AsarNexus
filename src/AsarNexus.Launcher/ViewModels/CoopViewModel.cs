using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.VirtualLan;
using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>
/// Co-op Campaign ViewModel implementing unified manual dual-endpoint hosting
/// and the decoupled Open Room / Game Lobby / In-Match workbench.
/// ZERO second mission/difficulty/skull selector UI; strict draft vs active projection isolation.
/// </summary>
public sealed partial class CoopViewModel : ObservableObject, IDisposable
{
    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore settingsStore;
    private readonly IDialogService dialogService;
    private readonly IClipboardService? clipboard;
    private readonly FunctionAreaViewModel functionArea;
    private readonly SnackbarViewModel snackbar;
    private readonly Action<NavSection> navigate;
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<IReadOnlyList<string>> localIpProvider;
    private readonly IConversionWorkerClient? workerClient;
    private readonly Action<ControlError>? presentError;

    private string? activeJoinedDisplayName;
    private bool isConfirmPending;
    private bool suppressDraftPersist;
    private bool disposed;

    public CoopViewModel(
        IBackendSupervisor? supervisor,
        ISettingsStore settingsStore,
        IDialogService dialogService,
        IClipboardService? clipboard,
        FunctionAreaViewModel functionArea,
        SnackbarViewModel snackbar,
        Action<NavSection> navigate,
        ServerRuntimeViewModel server,
        Loc? localization = null,
        Action<Action>? dispatchToUi = null,
        Func<DateTimeOffset>? clock = null,
        Func<IReadOnlyList<string>>? localIpProvider = null,
        IConversionWorkerClient? workerClient = null,
        Action<ControlError>? presentError = null,
        IVirtualLanService? virtualLan = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(functionArea);
        ArgumentNullException.ThrowIfNull(snackbar);
        ArgumentNullException.ThrowIfNull(navigate);
        ArgumentNullException.ThrowIfNull(server);

        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.dialogService = dialogService;
        this.clipboard = clipboard;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.navigate = navigate;
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.localIpProvider = localIpProvider ?? EnumerateLocalUnicastIpv4Addresses;
        this.workerClient = workerClient;
        this.presentError = presentError;
        this.virtualLan = virtualLan;
        Server = server;

        suppressDraftPersist = true;
        PlayerDisplayName = string.Empty;
        AdvertisedTcpEndpoint = string.Empty;
        AdvertisedUdpEndpoint = string.Empty;
        ListenAddress = "0.0.0.0";
        ListenPortText = "1343";
        JoinInviteUri = string.Empty;
        CurrentStageBannerText = this.localization["Coop.Stage.OpenLobby"];
        ActiveAdvertisedTcpEndpoint = string.Empty;
        ActiveAdvertisedUdpEndpoint = string.Empty;

        Seats =
        [
            new CoopSeatItemViewModel(0, KickSeatAsync, this.localization),
            new CoopSeatItemViewModel(1, KickSeatAsync, this.localization),
            new CoopSeatItemViewModel(2, KickSeatAsync, this.localization),
            new CoopSeatItemViewModel(3, KickSeatAsync, this.localization),
        ];

        LocalAdapterItems = [];
        LoadDraftFromSettings(this.settingsStore.Current.CoopNetworkDraft);
        InitializeVirtualLan();
        RefreshLocalAdapters();

        var initial = this.supervisor?.Snapshot
            ?? new WorkspaceSnapshot(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);
        ApplyWorkspace(initial);

        if (!string.IsNullOrWhiteSpace(initial.PendingIncomingInviteUri))
            ApplyIncomingInvite(initial.PendingIncomingInviteUri);

        this.localization.LanguageChanged += OnLanguageChanged;
        Server.PropertyChanged += OnServerPropertyChanged;
        if (this.workerClient is not null)
            this.workerClient.RunningChanged += OnWorkerRunningChanged;
    }

    public IReadOnlyList<CoopSeatItemViewModel> Seats { get; }

    /// <summary>Shared server selection owned by the Resources page; read-only here.</summary>
    public ServerRuntimeViewModel Server { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocalAdapters))]
    public partial IReadOnlyList<LocalIpQuickFillItem> LocalAdapterItems { get; private set; }

    // ---- Draft state (NEVER overwritten by HostSnapshot / AgentSnapshot pushes) ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalHostMode))]
    [NotifyPropertyChangedFor(nameof(IsDedicatedMode))]
    public partial CoopHostMode HostMode { get; set; }

    [ObservableProperty] public partial string PlayerDisplayName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    public partial string AdvertisedTcpEndpoint { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    public partial string AdvertisedUdpEndpoint { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    public partial bool UdpMatchesTcp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseLoopbackListenOnly))]
    [NotifyPropertyChangedFor(nameof(ListenSummary))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    public partial string ListenAddress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListenPort))]
    [NotifyPropertyChangedFor(nameof(ListenSummary))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    public partial string ListenPortText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNetworkValidationError))]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    public partial string? NetworkValidationError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJoinInviteText))]
    [NotifyCanExecuteChangedFor(nameof(JoinStagingCommand))]
    public partial string JoinInviteUri { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(JoinStagingCommand))]
    public partial bool HasInvitePreview { get; private set; }

    [ObservableProperty] public partial string? InvitePreviewEndpoint { get; private set; }
    [ObservableProperty] public partial string? InvitePreviewFingerprintPrefix { get; private set; }
    [ObservableProperty] public partial string? InvitePreviewFingerprintFull { get; private set; }
    [ObservableProperty] public partial string? InvitePreviewSummary { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInvitePreviewError))]
    public partial string? InvitePreviewError { get; private set; }

    // ---- Read-only active backend projections ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInActiveRoom))]
    [NotifyPropertyChangedFor(nameof(ShowUnjoinedSetup))]
    [NotifyPropertyChangedFor(nameof(ShowHostInviteBar))]
    [NotifyPropertyChangedFor(nameof(CurrentRoomPhase))]
    [NotifyPropertyChangedFor(nameof(LeaderLobbyReady))]
    [NotifyPropertyChangedFor(nameof(LeaderLobbyBlockReason))]
    [NotifyPropertyChangedFor(nameof(IsStageOpenLobby))]
    [NotifyPropertyChangedFor(nameof(IsStageLeaderLobbyReady))]
    [NotifyPropertyChangedFor(nameof(IsStageInMatch))]
    [NotifyPropertyChangedFor(nameof(Stage1Completed))]
    [NotifyPropertyChangedFor(nameof(Stage2Completed))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadButton))]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinStagingCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetestNetworkCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateInviteCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyInviteCommand))]
    [NotifyCanExecuteChangedFor(nameof(LeaveRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseRoomCommand))]
    public partial CoopRoomView? ActiveRoom { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuestOnly))]
    [NotifyPropertyChangedFor(nameof(ShowHostInviteBar))]
    [NotifyCanExecuteChangedFor(nameof(RotateInviteCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(LeaveRoomCommand))]
    public partial bool IsHostOwner { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuestOnly))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadButton))]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(RetestNetworkCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    [NotifyCanExecuteChangedFor(nameof(LeaveRoomCommand))]
    public partial bool IsLocalAgentJoined { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyPropertyChangedFor(nameof(JoinSquadActionLabel))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    public partial bool IsLocalLeader { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    public partial bool LocalSeatBundleReady { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    public partial bool LocalSeatUdpVerified { get; private set; }

    [ObservableProperty]
    public partial bool LocalSeatForgeProcessBound { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadButton))]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    public partial CoopSeatLifecycle LocalSeatLifecycle { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(JoinSquadDisabledReason))]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinStagingCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetestNetworkCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateInviteCommand))]
    [NotifyCanExecuteChangedFor(nameof(LeaveRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseRoomCommand))]
    public partial bool IsCleanupInProgress { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinLeaderSquad))]
    [NotifyPropertyChangedFor(nameof(ShowJoinSquadBlockedHint))]
    [NotifyPropertyChangedFor(nameof(CreateRoomDisabledReason))]
    [NotifyCanExecuteChangedFor(nameof(CreateRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinStagingCommand))]
    [NotifyCanExecuteChangedFor(nameof(JoinLeaderSquadCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetestNetworkCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateInviteCommand))]
    [NotifyCanExecuteChangedFor(nameof(LeaveRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseRoomCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveInviteUri))]
    [NotifyCanExecuteChangedFor(nameof(CopyInviteCommand))]
    public partial string? ActiveInviteUri { get; private set; }

    [ObservableProperty] public partial string ActiveAdvertisedTcpEndpoint { get; private set; }
    [ObservableProperty] public partial string ActiveAdvertisedUdpEndpoint { get; private set; }
    [ObservableProperty] public partial string OccupancyText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string CurrentStageBannerText { get; private set; }
    [ObservableProperty] public partial string? ActiveCacheRoot { get; private set; }

    // ---- Computed view helpers ----

    public bool IsLocalHostMode => HostMode == CoopHostMode.LocalHostLeader;
    public bool IsDedicatedMode => HostMode == CoopHostMode.DedicatedUnattended;

    public bool UseLoopbackListenOnly
    {
        get => string.Equals(ListenAddress.Trim(), "127.0.0.1", StringComparison.Ordinal);
        set => ListenAddress = value ? "127.0.0.1" : "0.0.0.0";
    }

    public int ListenPort =>
        int.TryParse(ListenPortText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535
            ? p
            : 1343;

    public bool HasLocalAdapters => LocalAdapterItems.Count > 0;
    public bool HasNetworkValidationError => !string.IsNullOrWhiteSpace(NetworkValidationError);
    public bool HasJoinInviteText => !string.IsNullOrWhiteSpace(JoinInviteUri);
    public bool HasInvitePreviewError => !string.IsNullOrWhiteSpace(InvitePreviewError);

    public bool IsInActiveRoom => ActiveRoom is not null;
    public bool ShowUnjoinedSetup => ActiveRoom is null;
    public bool IsGuestOnly => IsLocalAgentJoined && !IsHostOwner;
    public bool ShowHostInviteBar => IsHostOwner && IsInActiveRoom;
    public bool HasActiveInviteUri => !string.IsNullOrWhiteSpace(ActiveInviteUri);

    public string ListenSummary => $"{ListenAddress.Trim()}:{ListenPortText.Trim()}";

    public CoopRoomPhase CurrentRoomPhase => ActiveRoom?.Phase ?? CoopRoomPhase.Stopped;
    public bool LeaderLobbyReady => ActiveRoom is { Phase: CoopRoomPhase.OpenLobby, LeaderLobbyReady: true };
    public string? LeaderLobbyBlockReason => ActiveRoom?.LeaderLobbyBlockReason;
    public bool IsStageOpenLobby => CurrentRoomPhase == CoopRoomPhase.OpenLobby && !LeaderLobbyReady;
    public bool IsStageLeaderLobbyReady => CurrentRoomPhase == CoopRoomPhase.OpenLobby && LeaderLobbyReady;
    public bool IsStageInMatch => CurrentRoomPhase is CoopRoomPhase.PreparingMatch or CoopRoomPhase.HandingOff or CoopRoomPhase.InGame;
    public bool Stage1Completed => LeaderLobbyReady || IsStageInMatch;
    public bool Stage2Completed => IsStageInMatch;

    public bool ShowJoinSquadButton =>
        IsLocalAgentJoined &&
        CurrentRoomPhase == CoopRoomPhase.OpenLobby &&
        LocalSeatLifecycle != CoopSeatLifecycle.InCoreLobby;

    public bool CanJoinLeaderSquad =>
        supervisor is not null &&
        workerClient is not { IsRunning: true } &&
        !IsCleanupInProgress &&
        !IsBusy &&
        ShowJoinSquadButton &&
        LocalSeatBundleReady &&
        LocalSeatUdpVerified;

    public bool ShowJoinSquadBlockedHint => ShowJoinSquadButton && !CanJoinLeaderSquad;

    public string JoinSquadActionLabel => localization[lastWorkspaceSnapshot?.Agent?.ForgeState == ForgeRuntimeState.Ready
        ? IsLocalLeader ? "Coop.Action.JoinForgeSquad" : "Coop.Action.JoinLeaderSquad"
        : "Coop.Action.LaunchAndJoinSquad"];

    public string? JoinSquadDisabledReason
    {
        get
        {
            if (CanJoinLeaderSquad) return null;
            if (IsCleanupInProgress) return localization["Coop.Stage.CleaningUp"];
            if (workerClient is { IsRunning: true }) return localization["Error.WorkerBusy.Title"];
            if (IsBusy) return localization["Capsule.Working"];
            if (!LocalSeatBundleReady) return localization["Coop.Join.WaitingAssets"];
            if (!LocalSeatUdpVerified) return localization["Coop.Join.WaitingUdp"];
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        localization.LanguageChanged -= OnLanguageChanged;
        Server.PropertyChanged -= OnServerPropertyChanged;
        DisposeVirtualLan();
        if (workerClient is not null)
            workerClient.RunningChanged -= OnWorkerRunningChanged;
    }

    partial void OnHostModeChanged(CoopHostMode value) => PersistNetworkDraft();
    partial void OnPlayerDisplayNameChanged(string value) => PersistNetworkDraft();

    partial void OnAdvertisedTcpEndpointChanged(string value)
    {
        if (UdpMatchesTcp && !string.Equals(AdvertisedUdpEndpoint, value, StringComparison.Ordinal))
        {
            var prev = suppressDraftPersist;
            suppressDraftPersist = true;
            try { AdvertisedUdpEndpoint = value; }
            finally { suppressDraftPersist = prev; }
        }
        NetworkValidationError = null;
        PersistNetworkDraft();
        SyncFunctionAreaIfActive();
    }

    partial void OnAdvertisedUdpEndpointChanged(string value)
    {
        NetworkValidationError = null;
        PersistNetworkDraft();
        SyncFunctionAreaIfActive();
    }

    partial void OnUdpMatchesTcpChanged(bool value)
    {
        if (value && !string.Equals(AdvertisedUdpEndpoint, AdvertisedTcpEndpoint, StringComparison.Ordinal))
        {
            var prev = suppressDraftPersist;
            suppressDraftPersist = true;
            try { AdvertisedUdpEndpoint = AdvertisedTcpEndpoint; }
            finally { suppressDraftPersist = prev; }
        }
        NetworkValidationError = null;
        PersistNetworkDraft();
        SyncFunctionAreaIfActive();
    }

    partial void OnListenAddressChanged(string value)
    {
        NetworkValidationError = null;
        PersistNetworkDraft();
        SyncFunctionAreaIfActive();
    }

    partial void OnListenPortTextChanged(string value)
    {
        if (suppressDraftPersist) return;
        NetworkValidationError = null;
        RefreshLocalAdapters();
        PersistNetworkDraft();
    }

    partial void OnJoinInviteUriChanged(string value)
    {
        if (suppressDraftPersist) return;
        UpdateInvitePreview(value);
        SyncFunctionAreaIfActive();
    }
}
