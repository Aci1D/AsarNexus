using System.Globalization;
using System.Windows.Input;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Compiled-binding quick-fill local unicast IPv4 chip item for Co-op draft configuration.</summary>
public sealed record LocalIpQuickFillItem(string IpAddress, string EndpointPreview, ICommand FillCommand);

/// <summary>
/// Read-only projection of a single Co-op room seat (<c>Seat 0..3</c>).
/// Displays a stage status, a health label only when attention is needed, and expandable connection details.
/// </summary>
public sealed partial class CoopSeatItemViewModel : ObservableObject
{
    private readonly Func<CoopSeatItemViewModel, Task> onKickAsync;

    public CoopSeatItemViewModel(int slot, Func<CoopSeatItemViewModel, Task> onKickAsync, Loc? localization = null)
    {
        if (slot is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Seat slot must be in 0..3.");

        Slot = slot;
        this.onKickAsync = onKickAsync;
        var loc = localization ?? Loc.Instance;

        KickCommand = new AsyncRelayCommand(() => this.onKickAsync(this), () => CanKick);
        ToggleDetailsCommand = new RelayCommand(() => IsDetailsExpanded = !IsDetailsExpanded);

        DisplayName = loc["Coop.Seat.Empty"];
        HealthStatusText = string.Empty;
        ProgressStatusText = string.Empty;
        TcpDetailText = string.Empty;
        UdpDetailText = string.Empty;
        XuidDetailText = string.Empty;
        Lifecycle = CoopSeatLifecycle.Empty;
    }

    public int Slot { get; }
    public bool ShowTopDivider => Slot > 0;
    public IAsyncRelayCommand KickCommand { get; }
    public IRelayCommand ToggleDetailsCommand { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowExpandedDetails))]
    public partial bool IsOccupied { get; private set; }

    [ObservableProperty] public partial bool IsLeader { get; private set; }

    [ObservableProperty]
    public partial string DisplayName { get; private set; }

    [ObservableProperty] public partial ulong? VerifiedXuid { get; private set; }
    [ObservableProperty] public partial CoopSeatLifecycle Lifecycle { get; private set; }
    [ObservableProperty] public partial bool TcpConnected { get; private set; }
    [ObservableProperty] public partial int? TcpRttMs { get; private set; }
    [ObservableProperty] public partial bool UdpVerified { get; private set; }
    [ObservableProperty] public partial int? UdpRttMs { get; private set; }
    [ObservableProperty] public partial bool LocalBundleReady { get; private set; }
    [ObservableProperty] public partial bool ForgeProcessBound { get; private set; }
    [ObservableProperty] public partial bool NativeLobbyReady { get; private set; }
    [ObservableProperty] public partial bool InActiveMatch { get; private set; }

    [ObservableProperty] public partial string HealthStatusText { get; private set; }
    [ObservableProperty] public partial bool IsHealthOk { get; private set; }
    [ObservableProperty] public partial bool IsHealthWarning { get; private set; }
    [ObservableProperty] public partial bool IsHealthFault { get; private set; }
    [ObservableProperty] public partial string ProgressStatusText { get; private set; }
    [ObservableProperty] public partial string TcpDetailText { get; private set; }
    [ObservableProperty] public partial string UdpDetailText { get; private set; }
    [ObservableProperty] public partial string XuidDetailText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExpandedDetails))]
    public partial bool IsDetailsExpanded { get; set; }

    [ObservableProperty] public partial bool ShowKickButton { get; private set; }
    [ObservableProperty] public partial bool CanKick { get; private set; }

    public bool IsEmpty => !IsOccupied;
    public bool ShowExpandedDetails => IsOccupied && IsDetailsExpanded;

    partial void OnCanKickChanged(bool value) => KickCommand.NotifyCanExecuteChanged();

    public void Apply(
        CoopSeatView? view,
        CoopRoomPhase roomPhase,
        bool isHostOwner,
        bool isCleanupInProgress,
        bool isBusy,
        Loc loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        if (view is null || view.Lifecycle == CoopSeatLifecycle.Empty)
        {
            IsOccupied = false;
            IsLeader = false;
            DisplayName = loc["Coop.Seat.Empty"];
            VerifiedXuid = null;
            Lifecycle = CoopSeatLifecycle.Empty;
            TcpConnected = false;
            TcpRttMs = null;
            UdpVerified = false;
            UdpRttMs = null;
            LocalBundleReady = false;
            ForgeProcessBound = false;
            NativeLobbyReady = false;
            InActiveMatch = false;
            HealthStatusText = string.Empty;
            IsHealthOk = false;
            IsHealthWarning = false;
            IsHealthFault = false;
            ProgressStatusText = string.Empty;
            TcpDetailText = string.Empty;
            UdpDetailText = string.Empty;
            XuidDetailText = string.Empty;
            IsDetailsExpanded = false;
            ShowKickButton = false;
            CanKick = false;
            return;
        }

        IsOccupied = true;
        IsLeader = view.IsLeader;
        DisplayName = string.IsNullOrWhiteSpace(view.DisplayName)
            ? string.Create(CultureInfo.InvariantCulture, $"Spartan-{Slot + 1}")
            : view.DisplayName;
        VerifiedXuid = view.VerifiedXuid;
        Lifecycle = view.Lifecycle;
        TcpConnected = view.TcpConnected;
        TcpRttMs = view.TcpRttMs;
        UdpVerified = view.UdpVerified;
        UdpRttMs = view.UdpRttMs;
        LocalBundleReady = view.LocalBundleReady;
        ForgeProcessBound = view.ForgeProcessBound;
        NativeLobbyReady = view.NativeLobbyReady;
        InActiveMatch = view.InActiveMatch;

        // Health: neutral when OK; attention (Tertiary) or fault (Error, control link lost) otherwise.
        IsHealthFault = !view.TcpConnected;
        if (!view.TcpConnected)
        {
            HealthStatusText = loc["Coop.Seat.TcpDisconnected"];
            IsHealthOk = false;
            IsHealthWarning = true;
        }
        else if (!view.UdpVerified)
        {
            HealthStatusText = loc["Coop.Seat.UdpFailedShort"];
            IsHealthOk = false;
            IsHealthWarning = true;
        }
        else if (!view.LocalBundleReady)
        {
            HealthStatusText = loc["Coop.Seat.AssetsMissing"];
            IsHealthOk = false;
            IsHealthWarning = true;
        }
        else
        {
            HealthStatusText = loc["Coop.Seat.HealthOk"];
            IsHealthOk = true;
            IsHealthWarning = false;
        }

        // 1 stage / presence status
        ProgressStatusText = FormatLifecycle(view, loc);

        // Expandable connection details (exact D11 TCP & UDP RTT; an unmeasured RTT shows "—", never 0 ms)
        TcpDetailText = view.TcpConnected
            ? FormatRtt(view.TcpRttMs, loc)
            : loc["Coop.Seat.Detail.Disconnected"];
        var isLocalOrigin = view.Origin is PeerOriginKind.LocalControlStaged or PeerOriginKind.VerifiedLocalProcess;
        UdpDetailText = view.UdpVerified
            ? isHostOwner && isLocalOrigin && !view.UdpRttMs.HasValue
                ? loc["Coop.Seat.Detail.LocalReady"]
                : FormatRtt(view.UdpRttMs, loc)
            : loc["Coop.Seat.Detail.Unreachable"];
        XuidDetailText = view.VerifiedXuid is > 0
            ? view.VerifiedXuid.Value.ToString(CultureInfo.InvariantCulture)
            : "-";

        ShowKickButton = isHostOwner && !view.IsLeader;
        CanKick = ShowKickButton && !isCleanupInProgress && !isBusy;
    }

    private static string FormatRtt(int? rttMs, Loc loc) =>
        rttMs is { } ms ? loc.Format("Coop.Seat.Detail.Rtt", ms) : "—";

    private static string FormatLifecycle(CoopSeatView view, Loc loc) => view.Lifecycle switch
    {
        CoopSeatLifecycle.DisconnectedGrace => loc["Coop.Seat.Lifecycle.DisconnectedGrace"],
        CoopSeatLifecycle.LaunchingForge => loc["Coop.Seat.Lifecycle.LaunchingForge"],
        CoopSeatLifecycle.IdentityBound => loc["Coop.Seat.Lifecycle.IdentityBound"],
        CoopSeatLifecycle.InCoreLobby => loc["Coop.Seat.Lifecycle.InCoreLobby"],
        CoopSeatLifecycle.ArmingHandoff => loc["Coop.Seat.Lifecycle.ArmingHandoff"],
        CoopSeatLifecycle.InMatch => loc["Coop.Seat.Lifecycle.InMatch"],
        _ => loc["Coop.Seat.Lifecycle.Waiting"],
    };
}
