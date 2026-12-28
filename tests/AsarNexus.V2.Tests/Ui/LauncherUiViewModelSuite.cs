using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Diagnostics;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.Motion;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.V2.Tests.Networking;
using Avalonia.Controls;
using Material.Icons;
using OverlayProgramSource = AsarNexus.Contracts.Coop.OverlayProgramSource;

namespace AsarNexus.V2.Tests.Ui;

public static class LauncherUiViewModelSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Ui", "DraftIsolation_WorkspaceUpdatesNeverOverwriteCoopOrLaunchDrafts",
            DraftIsolation_WorkspaceUpdatesNeverOverwriteCoopOrLaunchDrafts);
        registry.Add("Ui", "CoopDualEndpointSync_ExplicitSubmitAndStagingStateMachine",
            CoopDualEndpointSync_ExplicitSubmitAndStagingStateMachine);
        registry.Add("Ui", "ClosePolicyThreeWay_AndSingleInstanceIncomingInviteConflict",
            ClosePolicyThreeWay_AndSingleInstanceIncomingInviteConflict);
        registry.Add("Ui", "DialogCloseKeepsContentUntilCurrentVisualCloseCompletes",
            DialogCloseKeepsContentUntilCurrentVisualCloseCompletes);
        registry.Add("Ui", "Diagnostics_OriginalOutputSurvivesRotationAndRefresh",
            Diagnostics_OriginalOutputSurvivesRotationAndRefresh);
        if (OperatingSystem.IsWindows())
            registry.Add("Ui", "Diagnostics_WorkerStderrTailDrainsPastLongLine", Diagnostics_WorkerStderrTailDrainsPastLongLine);
        registry.Add("Ui", "SurgicalFixes_MotionDialogWorkerCancelAndCoopSeatResolution",
            SurgicalFixes_MotionDialogWorkerCancelAndCoopSeatResolution);
        registry.Add("Ui", "ContractCopySemantics_EnvironmentErrorMapperAndPerfOverlay",
            ContractCopySemantics_EnvironmentErrorMapperAndPerfOverlay);
        registry.Add("Ui", "Bug1_ColdStartupOrder_PathReprobe_UnreadyRootsAndDsErrorCodes",
            Bug1_ColdStartupOrder_PathReprobe_UnreadyRootsAndDsErrorCodes);
        registry.Add("Ui", "ConverterActivationVerifiesItsOwnResources", ConverterActivationVerifiesItsOwnResources);
        registry.Add("Ui", "UnconfirmedWorkerExitKeepsLauncherOpen", UnconfirmedWorkerExitKeepsLauncherOpen);
        registry.Add("Ui", "P0Concurrency_WgsCloseGuard_StalePush_KeybindFailClosed_KickSnapshot_AndWorkerRunning",
            P0Concurrency_WgsCloseGuard_StalePush_KeybindFailClosed_KickSnapshot_AndWorkerRunning);
        registry.Add("Ui", "LiveIssuesFiveFixRegressions",
            LiveIssuesFiveFixRegressions);
        registry.Add("Ui", "StandaloneOptionalLocalDs_AndHostLateJoinCloseRoomWiring",
            StandaloneOptionalLocalDs_AndHostLateJoinCloseRoomWiring);
        registry.Add("Ui", "UiPolishFourItems_HostInviteBarAndShellInstallStatus",
            UiPolishFourItems_HostInviteBarAndShellInstallStatus);
        registry.Add("Ui", "LocalDsRuntimeRepair_SettingsMigrationServerIsolationAndDedicatedMode",
            LocalDsRuntimeRepair_SettingsMigrationServerIsolationAndDedicatedMode);
        registry.Add("Ui", "R02U1_GeneratedRuntimeCannotMaskValidationFailureOrApplyCancelledReplacement",
            R02U1_GeneratedRuntimeCannotMaskValidationFailureOrApplyCancelledReplacement);
        registry.Add("Ui", "PcReplacementConsentAndRetry", PcReplacementConsentAndRetry);
        registry.Add("Ui", "PreviewBuild_VersionIdentity", PreviewBuild_VersionIdentity);
        registry.Add("Ui", "FirstOpenShowsAboutOncePerBuild", FirstOpenShowsAboutOncePerBuild);
        registry.Add("Ui", "ForgeRuntimeSeparatesOfflineAndLiveOptions", ForgeRuntimeSeparatesOfflineAndLiveOptions);
        registry.Add("Ui", "CoopSeatDetails_UnmeasuredRttNeverZero_AndHealthSeverity", CoopSeatDetails_UnmeasuredRttNeverZero_AndHealthSeverity);
        registry.Add("Ui", "ResourcesServer_SharedOwnerX1FollowRoomLockAndBootGate", ResourcesServer_SharedOwnerX1FollowRoomLockAndBootGate);
    }

    private static async Task DialogCloseKeepsContentUntilCurrentVisualCloseCompletes()
    {
        var host = new DialogHostViewModel();
        var closingGeneration = 0;
        host.VisualCloseRequested += generation => closingGeneration = generation;
        var body = new object();
        var first = host.ShowCustomAsync(new DialogRequest("First", PrimaryLabel: "Apply", ContentViewModel: body));

        host.ChooseCancel();
        TestAssert.True(!host.IsOpen && closingGeneration != 0, "Closing must notify the attached visual host");
        TestAssert.Equal(DialogOutcome.Cancelled, (await first.WaitAsync(TimeSpan.FromSeconds(1))).Outcome,
            "The business result must be available before visual acknowledgement");
        TestAssert.True(host.ActiveKind == DialogKind.Custom && ReferenceEquals(host.ContentViewModel, body) &&
                        host.PrimaryLabel == "Apply", "Closing visuals must retain the original dialog body and actions");

        var oldGeneration = closingGeneration;
        host.DismissOverlay();
        TestAssert.Equal(oldGeneration, closingGeneration, "Another dismissal must preserve the current exit animation");
        var replacement = new object();
        var second = host.ShowCustomAsync(new DialogRequest("Second", ContentViewModel: replacement));
        host.CompleteVisualClose(oldGeneration);
        TestAssert.True(host.IsOpen && ReferenceEquals(host.ContentViewModel, replacement),
            "A superseded close must preserve the replacement dialog");
        host.ChooseCancel();
        host.CompleteVisualClose(closingGeneration);
        TestAssert.True(host.ActiveKind == DialogKind.None && host.ContentViewModel is null,
            "The current visual acknowledgement must release the dialog body");
        await second;

        var unhosted = new DialogHostViewModel();
        var result = unhosted.ShowCustomAsync(new DialogRequest("Unhosted", ContentViewModel: body));
        unhosted.ChooseCancel();
        TestAssert.True(unhosted.ActiveKind == DialogKind.None && unhosted.ContentViewModel is null,
            "A dialog without an attached visual host must clear synchronously");
        await result;
    }

    [SupportedOSPlatform("windows")]
    private static async Task Diagnostics_WorkerStderrTailDrainsPastLongLine()
    {
        const int maxTail = 32 * 1024;
        const string finalLine = "WORKER_FATAL: terminal failure detail";
        var longLine = new string('x', maxTail - 1);
        var input = string.Join(Environment.NewLine, "first line", longLine, finalLine);
        await using var worker = new ConversionWorkerClient();
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(input)));

        var tail = await worker.DrainOutputAsync(reader, "stderr", "tail-boundary", retainErrorTail: true);

        TestAssert.Equal(maxTail, tail.Length, "The bounded stderr tail must include line endings within its limit");
        TestAssert.True(tail.EndsWith(Environment.NewLine + finalLine + Environment.NewLine, StringComparison.Ordinal),
            "The line after the long stderr entry must still be drained and retain its boundary");
    }

    private static Task CoopSeatDetails_UnmeasuredRttNeverZero_AndHealthSeverity()
    {
        var loc = new Loc { Language = AppLanguage.ZhCn };
        var seat = new CoopSeatItemViewModel(1, _ => Task.CompletedTask, loc);

        // Connected but RTT not yet measured: must show "—", never a fabricated 0 ms.
        seat.Apply(new CoopSeatView(1, false, "Kelly-087", null, PeerOriginKind.AuthenticatedRemotePeer, CoopSeatLifecycle.Staged,
            TcpConnected: true, TcpRttMs: null, UdpVerified: true, UdpRttMs: null, LocalBundleReady: true),
            CoopRoomPhase.OpenLobby, isHostOwner: true, isCleanupInProgress: false, isBusy: false, loc);
        TestAssert.Equal("—", seat.TcpDetailText, "Unmeasured TCP RTT must render as an em dash");
        TestAssert.Equal("—", seat.UdpDetailText, "Unmeasured remote UDP RTT must render as an em dash");
        TestAssert.True(!seat.IsHealthWarning && !seat.IsHealthFault, "Healthy seat must not show a health label");
        TestAssert.Equal("-", seat.XuidDetailText, "Unverified XUID is shown as a dash");

        // Measured RTT and verified XUID are shown as separate values without middle-dot joins.
        seat.Apply(new CoopSeatView(1, false, "Kelly-087", 2533274899998888UL, PeerOriginKind.AuthenticatedRemotePeer, CoopSeatLifecycle.Staged,
            TcpConnected: true, TcpRttMs: 28, UdpVerified: false, UdpRttMs: null, LocalBundleReady: true),
            CoopRoomPhase.OpenLobby, isHostOwner: true, isCleanupInProgress: false, isBusy: false, loc);
        TestAssert.Equal("28 ms", seat.TcpDetailText, "Measured TCP RTT must be shown");
        TestAssert.Equal(loc["Coop.Seat.Detail.Unreachable"], seat.UdpDetailText, "Unverified UDP shows unreachable");
        TestAssert.Equal("2533274899998888", seat.XuidDetailText, "Verified XUID is shown verbatim");
        TestAssert.True(seat.IsHealthWarning && !seat.IsHealthFault, "UDP failure is an attention state, not a fault");

        // Lost control connection is the only seat fault.
        seat.Apply(new CoopSeatView(1, false, "Kelly-087", null, PeerOriginKind.AuthenticatedRemotePeer, CoopSeatLifecycle.DisconnectedGrace,
            TcpConnected: false, TcpRttMs: 28, UdpVerified: false, UdpRttMs: null, LocalBundleReady: true),
            CoopRoomPhase.OpenLobby, isHostOwner: true, isCleanupInProgress: false, isBusy: false, loc);
        TestAssert.Equal(loc["Coop.Seat.Detail.Disconnected"], seat.TcpDetailText, "Disconnected TCP never shows a stale RTT");
        TestAssert.True(seat.IsHealthWarning && seat.IsHealthFault, "Lost control connection is a fault");
        return Task.CompletedTask;
    }

    private static async Task ForgeRuntimeSeparatesOfflineAndLiveOptions()
    {
        var loc = new Loc { Language = AppLanguage.ZhCn };
        var supervisor = new FakeBackendSupervisor();
        var settings = new InMemorySettingsStore();
        var controlsReads = 0;
        var worker = new FakeWorkerClient { Handler = (request, _, _) =>
        {
            TestAssert.Equal(WgsSaveAction.ControlsRead, request.WgsSave?.Action, "Only read controls after Forge exits.");
            controlsReads++;
            return Task.FromResult(new WorkerJobReply(request.JobId, Ok: true, WgsSave: new(
                WgsSaveAction.ControlsRead, [], [], [], @"C:\backups", [], SelectedLocationId: "forge",
                ControlsState: new("revision", "x", "c"))));
        }};
        using var shell = new ShellViewModel(supervisor, settings, workerClient: worker, localization: loc);
        shell.RegisterAllPages();
        var launch = (LaunchViewModel)shell.GetPageViewModel(NavSection.Launch)!;
        var converter = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;
        converter.X1SourcePath = @"C:\x1";
        converter.PcCacheOutputPath = @"C:\cache";
        var environment = new ForgeEnvironmentStatus(new(PackageAvailability.Ready, "Forge"),
            new(PackageAvailability.Missing, "LocalDS"), new(true, @"C:\cache"), new(false, null, null), null);
        ulong revision = 10;
        foreach (var state in new[] { ForgeRuntimeState.RunningExternal, ForgeRuntimeState.AttachingOrBootstrapping,
                     ForgeRuntimeState.BridgeRetained, ForgeRuntimeState.AmbiguousMultiple, ForgeRuntimeState.Ready })
        {
            var ready = state == ForgeRuntimeState.Ready;
            var before = supervisor.Requests.Count(r => r.Request.Command == ControlCommands.ApplyLiveOptions);
            supervisor.Publish(new(ChannelLinkState.Connected, MakeAgent(++revision, "Detached") with
                {
                    ForgeState = state,
                    AttachedForgePid = state == ForgeRuntimeState.AmbiguousMultiple ? 0 : 4242,
                    ActivePartyGuid = ready ? Guid.NewGuid() : null,
                    Environment = environment,
                }, ChannelLinkState.Detached, null, false, null, null));
            TestAssert.True(launch.HasAnyForgeProcess && launch.CanApplyLiveOptions == ready, $"Dual gate for {state}.");
            TestAssert.Equal(state == ForgeRuntimeState.AttachingOrBootstrapping ? CloseAction.Ask : CloseAction.ExitDetached,
                ClosePolicyEvaluator.Evaluate(supervisor.Snapshot), $"Close policy for {state}.");
            if (state is ForgeRuntimeState.Ready or ForgeRuntimeState.AttachingOrBootstrapping or ForgeRuntimeState.BridgeRetained)
                TestAssert.True(!converter.StartConvertPcCommand.CanExecute(null), $"Attached Forge blocks conversion for {state}.");
            if (state == ForgeRuntimeState.AmbiguousMultiple)
                TestAssert.Equal(loc["Launch.Disabled.MultipleForge"], launch.StartCampaignDisabledReason, "Ambiguity has a specific reason.");

            launch.SelectedPerfOverlayIndex = (launch.SelectedPerfOverlayIndex + 1) % launch.PerfOverlayOptions.Count;
            var spartan = launch.OpenSpartanDialogAsync();
            TestAssert.True(shell.DialogHost.ContentViewModel is SpartanDialogViewModel dialog && dialog.CanApplyLiveOptions == ready,
                $"Spartan dialog projects readiness for {state}.");
            await shell.DialogHost.ChoosePrimaryAsync();
            await spartan;

            var keybind = launch.OpenKeybindDialogAsync();
            TestAssert.True(shell.DialogHost.ContentViewModel is KeybindDialogViewModel keys && !keys.CanEdit &&
                keys.SpartanScanDisplay == string.Empty && !keys.HasError && !shell.DialogHost.CanChoosePrimary,
                $"Keybind editing is locked for {state}.");
            shell.DialogHost.ChooseCancel();
            await keybind;

            var openWgs = launch.OpenWgsSavesDialogAsync();
            TestAssert.True(shell.DialogHost.ContentViewModel is WgsSavesDialogViewModel wgs && !wgs.CanRefresh && !wgs.CanMutateSaves,
                $"WGS read and write are locked for {state}.");
            shell.DialogHost.ChooseCancel();
            await openWgs;
            TestAssert.Equal(before + (ready ? 2 : 0),
                supervisor.Requests.Count(r => r.Request.Command == ControlCommands.ApplyLiveOptions), $"Live calls for {state}.");
        }
        TestAssert.Equal(0, controlsReads, "Running Forge must not trigger controls I/O.");

        var lockedDialog = launch.OpenKeybindDialogAsync();
        var keybindVm = (KeybindDialogViewModel)shell.DialogHost.ContentViewModel!;
        supervisor.Publish(new(ChannelLinkState.Connected, MakeAgent(++revision, "Detached") with
        {
            ForgeState = ForgeRuntimeState.NotRunning,
            AttachedForgePid = 0,
            Environment = environment,
        }, ChannelLinkState.Detached, null, false, null, null));
        TestAssert.True(controlsReads == 1 && keybindVm.CanEdit && keybindVm.SpartanScanDisplay == "C" &&
            !keybindVm.HasError && shell.DialogHost.CanChoosePrimary,
            "Exiting Forge refreshes the open dialog and restores editing.");
        shell.DialogHost.ChooseCancel();
        await lockedDialog;

        var pendingReply = new TaskCompletionSource<WorkerJobReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Handler = (_, _, _) => pendingReply.Task;
        var racingDialog = new KeybindDialogViewModel(worker, @"C:\backups", loc);
        var reading = racingDialog.ReadAsync();
        racingDialog.IsForgeRunning = true;
        pendingReply.SetResult(new WorkerJobReply("read", false,
            Error: new ControlError("SAVE_BUSY", "WGS control configuration has a sync in progress.")));
        await reading;
        TestAssert.True(!racingDialog.CanEdit && !racingDialog.HasError && !racingDialog.IsBusy,
            "An in-flight read failing after Forge starts must not show an error.");
    }

    private static void PreviewBuild_VersionIdentity()
    {
        const string releaseVersion = "1.1-release";
        const string stamp = "20261129T130000Z";
        var builtAt = new DateTimeOffset(2026, 11, 29, 13, 0, 0, TimeSpan.Zero);
        TestAssert.True(AsarNexus.Launcher.PreviewBuildInfo.TryParseBuildUtc(stamp, out var parsed) && parsed == builtAt,
            "Build ID must parse as UTC.");
        TestAssert.Equal(releaseVersion, AsarNexus.Launcher.PreviewBuildInfo.ReleaseVersion,
            "The release version used for aggregate reporting must exclude the build stamp.");
        TestAssert.Equal($"{releaseVersion} · {stamp}", AsarNexus.Launcher.PreviewBuildInfo.FormatVersion(releaseVersion, stamp),
            "Diagnostic display retains the build ID.");
        TestAssert.True(!string.IsNullOrWhiteSpace(AsarNexus.Launcher.PreviewBuildInfo.BuildId) &&
            AsarNexus.Launcher.PreviewBuildInfo.TryParseBuildUtc(AsarNexus.Launcher.PreviewBuildInfo.BuildId!, out _),
            "Compiled Launcher assembly must embed an automatic UTC build ID.");
        var displayVersion = $"{releaseVersion} · {AsarNexus.Launcher.PreviewBuildInfo.BuildId}";
        TestAssert.Equal(displayVersion,
            AsarNexus.Launcher.PreviewBuildInfo.DisplayVersion,
            "Compiled DisplayVersion must include the release version and its build ID.");
        var about = new AboutViewModel(localization: new Loc { Language = AppLanguage.EnUs });
        TestAssert.Equal("Revived 1.1 Release", about.VersionLine,
            "The About page shows the friendly release name without the build stamp.");
        TestAssert.Equal(displayVersion, about.AppVersion,
            "The display change must preserve the underlying build identity.");
    }

    private static async Task FirstOpenShowsAboutOncePerBuild()
    {
        var loc = new Loc { Language = AppLanguage.EnUs };
        using var settings = new InMemorySettingsStore();
        string build;
        using (var first = new ShellViewModel(settingsStore: settings, localization: loc))
        {
            first.RegisterAllPages();
            TestAssert.True(first.SelectedSection == NavSection.About &&
                first.PageContent is AboutViewModel { IsVersionRecorded: true },
                "First opening selects About and records the build.");
            build = ((AboutViewModel)first.PageContent!).AppVersion;
            TestAssert.Equal(build, settings.Current.LastSeenAboutVersion,
                "Use the existing About version marker.");
            first.Navigate(NavSection.Launch);
            TestAssert.True(first.PageContent is LaunchViewModel, "About does not block normal navigation.");
        }

        using (var next = new ShellViewModel(settingsStore: settings, localization: loc))
        {
            next.RegisterAllPages();
            TestAssert.True(next.SelectedSection == NavSection.Launch && next.PageContent is LaunchViewModel,
                "Reopening the same build selects Launch.");
        }

        settings.Update(s => s with { LastSeenAboutVersion = "previous-build" });
        using var updated = new ShellViewModel(new FakeBackendSupervisor(), settings, localization: loc);
        updated.RegisterAllPages();
        TestAssert.True(updated.SelectedSection == NavSection.About && settings.Current.LastSeenAboutVersion == build,
            "A new build selects About once.");
        await updated.HandleIncomingInviteAsync(NetworkingSuite.Invite(DateTimeOffset.UtcNow));
        TestAssert.True(updated.SelectedSection == NavSection.Coop && updated.PageContent is CoopViewModel,
            "An incoming invite takes precedence over the initial About page.");
    }

    private static void DraftIsolation_WorkspaceUpdatesNeverOverwriteCoopOrLaunchDrafts()
    {
        var supervisor = new FakeBackendSupervisor();
        using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
        {
            LastSeenAboutVersion = AsarNexus.Launcher.PreviewBuildInfo.DisplayVersion,
        });
        using var shell = new ShellViewModel(supervisor, settings, localization: new Loc { Language = AppLanguage.EnUs });
        shell.RegisterAllPages();

        var launchVm = shell.GetPageViewModel(NavSection.Launch) as LaunchViewModel
            ?? throw new InvalidOperationException("LaunchViewModel was not registered.");
        var coopVm = shell.GetPageViewModel(NavSection.Coop) as CoopViewModel
            ?? throw new InvalidOperationException("CoopViewModel was not registered.");

        TestAssert.True(ReferenceEquals(shell.PageContent, launchVm), "Initial shell PageContent must be LaunchViewModel");
        TestAssert.True(ReferenceEquals(shell.FunctionArea.PrimaryActionCommand, launchVm.StartCampaignCommand),
            "Initial Launch registration must configure FunctionArea primary action");

        launchVm.HighFrameRate = true;
        launchVm.SelectedFrameRateIndex = 3; // 144 FPS
        launchVm.SelectedScreenModeIndex = 2; // Borderless
        launchVm.SelectedPerfOverlayIndex = 2; // FullTelemetry
        launchVm.FieldOfView = 104.0;

        coopVm.UdpMatchesTcp = false;
        coopVm.AdvertisedTcpEndpoint = "frp.alpha.example:13431";
        coopVm.AdvertisedUdpEndpoint = "frp.alpha.example:23432";
        coopVm.ListenAddress = "127.0.0.1";
        coopVm.ListenPortText = "1345";
        coopVm.PlayerDisplayName = "Chief-117";

        var roomId = Guid.NewGuid();
        var activeRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: false, blockReason: "LEADER_NOT_IN_LOBBY",
            [MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true)]);

        for (ulong rev = 1; rev <= 25; rev++)
        {
            var (phase, leaderReady) = (rev % 4) switch
            {
                0 => (CoopRoomPhase.OpenLobby, false),
                1 => (CoopRoomPhase.OpenLobby, true),
                2 => (CoopRoomPhase.PreparingMatch, false),
                _ => (CoopRoomPhase.InGame, false),
            };
            var remoteRoom = activeRoom with
            {
                RoomRevision = (long)rev,
                Phase = phase,
                LeaderLobbyReady = leaderReady,
                AdvertisedTcpEndpoint = "other.host.invalid:9999",
                AdvertisedUdpEndpoint = "other.host.invalid:9998",
            };
            var readyEnv = new ForgeEnvironmentStatus(
                new GamePackageStatus(PackageAvailability.Ready, "Forge"),
                new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
                new CampaignBundleStatus(true, @"C:\cache"),
                new DsRuntimeQuickStatus(true, @"C:\ds", DsRuntimeKind.Overlay),
                null);
            var snapshot = new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(rev, phase == CoopRoomPhase.InGame ? "InGame" : "SoloReady", remoteRoom) with { Environment = readyEnv },
                ChannelLinkState.Connected, MakeHost(rev, "RoomOpen", remoteRoom),
                HasInFlightCommand: rev % 3 == 0, PendingIncomingInviteUri: null, BannerError: null);

            supervisor.Publish(snapshot);
            shell.ApplyWorkspace(snapshot);
            var allowed = phase == CoopRoomPhase.OpenLobby;
            TestAssert.True(launchVm.CanStartCampaign == allowed &&
                (allowed || launchVm.StartCampaignDisabledReason is not null),
                "Solo launch is available in the open lobby and explains match conflicts.");
        }

        TestAssert.True(launchVm.HighFrameRate, "Launch HighFrameRate draft must survive workspace pushes");
        TestAssert.Equal(144, launchVm.TargetFps, "Launch TargetFps draft must survive workspace pushes");
        TestAssert.Equal(ForgeScreenMode.Borderless, launchVm.ScreenMode, "Launch ScreenMode draft must survive workspace pushes");
        TestAssert.Equal(ForgePerfOverlayMode.FullTelemetry, launchVm.PerfOverlayMode, "Launch PerfOverlayMode draft must survive workspace pushes");
        TestAssert.Equal(104.0, launchVm.FieldOfView, "Launch FOV draft must survive workspace pushes");

        TestAssert.True(!coopVm.UdpMatchesTcp, "Coop UdpMatchesTcp draft must survive workspace pushes");
        TestAssert.Equal("frp.alpha.example:13431", coopVm.AdvertisedTcpEndpoint, "Coop TCP draft must remain untouched");
        TestAssert.Equal("frp.alpha.example:23432", coopVm.AdvertisedUdpEndpoint, "Coop UDP draft must remain untouched");
        TestAssert.Equal("127.0.0.1", coopVm.ListenAddress, "Coop ListenAddress draft must remain untouched");
        TestAssert.Equal("1345", coopVm.ListenPortText, "Coop ListenPort draft must remain untouched");
        TestAssert.Equal("Chief-117", coopVm.PlayerDisplayName, "Coop PlayerDisplayName draft must remain untouched");
        TestAssert.Equal("other.host.invalid:9999", coopVm.ActiveAdvertisedTcpEndpoint, "Active projection must track backend snapshot");
    }

    private static async Task CoopDualEndpointSync_ExplicitSubmitAndStagingStateMachine()
    {
        var supervisor = new FakeBackendSupervisor();
        using var settings = new InMemorySettingsStore();
        var loc = new Loc { Language = AppLanguage.EnUs };
        using var shell = new ShellViewModel(supervisor, settings, localization: loc);
        using var server = new ServerRuntimeViewModel(supervisor, settings, shell.FunctionArea, shell.Snackbar, loc);
        var coop = new CoopViewModel(
            supervisor, settings, shell.DialogService, new InMemoryClipboard(),
            shell.FunctionArea, shell.Snackbar, shell.Navigate, server, loc,
            localIpProvider: static () => ["192.168.10.25"]);
        shell.RegisterPageViewModel(NavSection.Coop, coop);
        shell.Navigate(NavSection.Coop);

        // 1. UdpMatchesTcp explicit mirroring vs independent UDP port
        coop.UdpMatchesTcp = true;
        coop.AdvertisedTcpEndpoint = "192.168.10.25:1343";
        TestAssert.Equal("192.168.10.25:1343", coop.AdvertisedUdpEndpoint, "UdpMatchesTcp=true must mirror TCP to UDP");

        coop.UdpMatchesTcp = false;
        coop.AdvertisedUdpEndpoint = "frp.example.com:23432";
        coop.AdvertisedTcpEndpoint = "frp.example.com:13431";
        TestAssert.Equal("frp.example.com:23432", coop.AdvertisedUdpEndpoint, "Unchecking UdpMatchesTcp must allow independent UDP endpoint");

        // Submit StartHost in DedicatedUnattended mode -> both explicit non-empty endpoints sent
        coop.HostMode = CoopHostMode.DedicatedUnattended;
        await coop.CreateRoomCommand.ExecuteAsync(null);
        var startHostCall = supervisor.Requests.Single(r => r.Request.Command == ControlCommands.StartHost);
        TestAssert.Equal(DaemonRole.Host, startHostCall.Role, "StartHost must target DaemonRole.Host");
        TestAssert.Equal("frp.example.com:13431", startHostCall.Request.RoomOptions?.Network.AdvertisedTcpEndpoint, "Explicit TCP endpoint submitted");
        TestAssert.Equal("frp.example.com:23432", startHostCall.Request.RoomOptions?.Network.AdvertisedUdpEndpoint, "Explicit UDP endpoint submitted");

        // 2. Decoupled OpenLobby -> LeaderLobbyReady -> InMatch stepper & independent JoinLeaderSquad
        var roomId = Guid.NewGuid();
        var leaderOk = MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true);
        var guestOk = MakeSeat(1, leader: false, tcp: true, udp: true, bundle: true, name: "BlueTwo", xuid: 2533274800001111ul);

        void PublishHostRoom(CoopRoomPhase phase, CoopSeatView[] seats, bool leaderLobbyReady = false, bool cleanup = false)
        {
            var room = BuildRoom(roomId, phase, leaderLobbyReady, leaderLobbyReady ? null : "LEADER_NOT_IN_LOBBY", seats);
            supervisor.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(10, "OpenLobby", room, cleanup, localSeatSlot: 0),
                ChannelLinkState.Connected, MakeHost(10, "RoomOpen", room, cleanup),
                HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        }

        // Leader can enter game lobby even while guest has not passed UDP/assets!
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, guestOk with { UdpVerified = false, LocalBundleReady = false }], leaderLobbyReady: false);
        TestAssert.True(coop.IsStageOpenLobby && !coop.Stage1Completed, "OpenLobby before leader ready is Stage 1");
        TestAssert.True(coop.JoinLeaderSquadCommand.CanExecute(null), "Leader can enter game lobby independently of guest status");

        // Cleanup disables JoinLeaderSquad, RotateInvite, CloseRoom
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, guestOk], leaderLobbyReady: false, cleanup: true);
        TestAssert.True(!coop.JoinLeaderSquadCommand.CanExecute(null), "JoinLeaderSquad disabled during CleanupInProgress");
        TestAssert.True(!coop.RotateInviteCommand.CanExecute(null), "RotateInvite disabled during CleanupInProgress");
        TestAssert.True(!coop.CloseRoomCommand.CanExecute(null), "CloseRoom disabled during CleanupInProgress");

        // Leader clicks JoinLeaderSquad -> dispatches JoinLeaderSquad to Agent; RetestNetwork dispatches RetestCoopUdp!
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, guestOk], leaderLobbyReady: false, cleanup: false);
        await coop.JoinLeaderSquadCommand.ExecuteAsync(null);
        TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.JoinLeaderSquad),
            "JoinLeaderSquadCommand must dispatch JoinLeaderSquad to DaemonRole.Agent");

        var terminal = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.RequestHandler = (_, _, _, _) => terminal.Task;
        var joining = coop.JoinLeaderSquadCommand.ExecuteAsync(null);
        var joinRequest = supervisor.Requests.Last().Request;
        TestAssert.True(joinRequest.WaitForJoinCompletion && coop.IsBusy, "The launcher waits for the reliable Join terminal reply.");
        var pendingAgent = supervisor.Snapshot.Agent! with { OperationActive = true, LastStage = "Bootstrapping" };
        supervisor.Publish(supervisor.Snapshot with { Agent = pendingAgent, HasInFlightCommand = true });
        supervisor.EmitPush(new ControlPush("OperationProgress", pendingAgent.InstanceId, pendingAgent.Revision,
            ProgressStage: "Bootstrapping", ProgressFraction: 0.35, Agent: pendingAgent, OperationRequestId: joinRequest.RequestId));
        TestAssert.True(shell.FunctionArea.IsBusy && shell.FunctionArea.ShowCancelButton &&
            shell.FunctionArea.ProgressFraction == 0.35 && !joining.IsCompleted,
            "An accepted Join displays real progress and allows cancellation.");
        shell.FunctionArea.RequestCancel();
        TestAssert.Equal(joinRequest.RequestId, supervisor.LastCancelledRequest, "Cancel addresses the actual accepted request.");
        var cancellingAgent = pendingAgent with { CleanupInProgress = true };
        supervisor.Publish(supervisor.Snapshot with { Agent = cancellingAgent });
        supervisor.EmitPush(new ControlPush("CancellationAccepted", pendingAgent.InstanceId, pendingAgent.Revision,
            Agent: cancellingAgent, OperationRequestId: joinRequest.RequestId));
        TestAssert.True(shell.FunctionArea.IsBusy && !shell.FunctionArea.ShowCancelButton &&
            !coop.JoinLeaderSquadCommand.CanExecute(null) && !joining.IsCompleted,
            "CancelAccepted keeps the command busy until real cleanup finishes.");
        terminal.SetResult(new ControlReply(joinRequest.RequestId, false, CommandOutcomeKind.Failed,
            Error: new ControlError("OPERATION_CANCELLED", "The operation was cancelled.")));
        await joining;
        TestAssert.True(!shell.FunctionArea.IsBusy && shell.FunctionArea.ProgressFraction == 0 &&
            shell.FunctionArea.CurrentStageTitle == loc["Error.Cancelled.Title"], "Cancellation never projects 100% completion.");
        supervisor.RequestHandler = null;
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, guestOk], leaderLobbyReady: false, cleanup: false);
        await coop.RetestNetworkCommand.ExecuteAsync(null);
        TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.RetestCoopUdp),
            "RetestNetworkCommand must dispatch RetestCoopUdp to DaemonRole.Agent");

        // Stepper transitions: LeaderLobbyReady -> Stage 2; InGame -> Stage 3
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk with { Lifecycle = CoopSeatLifecycle.InCoreLobby, NativeLobbyReady = true }, guestOk], leaderLobbyReady: true);
        TestAssert.True(coop.IsStageLeaderLobbyReady && coop.Stage1Completed && !coop.Stage2Completed, "LeaderLobbyReady stepper state");
        PublishHostRoom(CoopRoomPhase.InGame, [leaderOk with { Lifecycle = CoopSeatLifecycle.InMatch, InActiveMatch = true }, guestOk], leaderLobbyReady: false);
        TestAssert.True(coop.IsStageInMatch && coop.Stage1Completed && coop.Stage2Completed, "InMatch stepper state");

        // A staged guest can enter while the leader is away.
        var guestWaitingRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: false, blockReason: "LEADER_NOT_IN_LOBBY", [leaderOk, guestOk]);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(15, "OpenLobby", guestWaitingRoom, localSeatSlot: 1),
            ChannelLinkState.Detached, null, false, null, null));
        TestAssert.True(coop.JoinLeaderSquadCommand.CanExecute(null), "Guest JoinLeaderSquad enabled while leader is away");
        TestAssert.True(coop.JoinSquadDisabledReason is null, "Guest has no blocked hint for leader absence");

        var guestReadyRoom = guestWaitingRoom with { LeaderLobbyReady = true, LeaderLobbyBlockReason = null };
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(16, "OpenLobby", guestReadyRoom, localSeatSlot: 1),
            ChannelLinkState.Detached, null, false, null, null));
        TestAssert.True(coop.JoinLeaderSquadCommand.CanExecute(null), "Guest JoinLeaderSquad stays available when leader is ready");

        // 3. RotateInvite & D16 KickMember (VerifiedXuid != null vs null confirmation)
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, guestOk]);
        await coop.RotateInviteCommand.ExecuteAsync(null);
        TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Host && r.Request.Command == ControlCommands.RotateInvite),
            "RotateInvite must send RotateInvite to DaemonRole.Host");

        TestAssert.True(coop.Seats[1].CanKick, "Host must be able to kick non-leader occupied seat 1");
        var verifiedKickTask = coop.Seats[1].KickCommand.ExecuteAsync(null);
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.Confirm,
            "D16 KickMember must confirm before kicking");
        TestAssert.True(shell.DialogHost.Message?.Contains("rejoin", StringComparison.OrdinalIgnoreCase) == true,
            "D16 verified kick confirmation must describe room ban");
        await shell.DialogHost.ChoosePrimaryAsync();
        await verifiedKickTask;

        var kickCall = supervisor.Requests.Single(r => r.Request.Command == ControlCommands.KickMember);
        TestAssert.Equal(DaemonRole.Host, kickCall.Role, "KickMember must target DaemonRole.Host");
        TestAssert.Equal(1, kickCall.Request.TargetSlot, "KickMember must target slot 1");

        // Unverified seat kick advises refreshing invite link
        var unverifiedGuest = guestOk with { VerifiedXuid = null, DisplayName = "UnverifiedGuest" };
        PublishHostRoom(CoopRoomPhase.OpenLobby, [leaderOk, unverifiedGuest]);
        var unverifiedKickTask = coop.Seats[1].KickCommand.ExecuteAsync(null);
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.Message?.Contains("invite link", StringComparison.OrdinalIgnoreCase) == true,
            "D16 unverified kick confirmation must advise refreshing invite link");
        shell.DialogHost.ChooseCancel();
        await unverifiedKickTask;
        TestAssert.Equal(1, supervisor.Requests.Count(r => r.Request.Command == ControlCommands.KickMember),
            "Cancelling kick confirmation must not send KickMember");

        // 4. Guest LeaveRoom (no prompt in OpenLobby; confirms in InGame)
        var guestRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, false, null, [leaderOk, guestOk]);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(20, "OpenLobby", guestRoom, localSeatSlot: 1),
            ChannelLinkState.Detached, null, false, null, null));
        TestAssert.True(coop.IsGuestOnly && coop.LeaveRoomCommand.CanExecute(null), "Guest must be able to execute LeaveRoom");
        await coop.LeaveRoomCommand.ExecuteAsync(null);
        TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.LeaveCoopRoom),
            "Guest LeaveRoom must send LeaveCoopRoom to DaemonRole.Agent");

        var inMatchRoom = guestRoom with { Phase = CoopRoomPhase.InGame };
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(21, "InGame", inMatchRoom, localSeatSlot: 1),
            ChannelLinkState.Detached, null, false, null, null));
        var leaveTask = coop.LeaveRoomCommand.ExecuteAsync(null);
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.Confirm,
            "Guest LeaveRoom during InGame must request confirmation");
        await shell.DialogHost.ChoosePrimaryAsync();
        await leaveTask;
        TestAssert.Equal(2, supervisor.Requests.Count(r => r.Request.Command == ControlCommands.LeaveCoopRoom),
            "Confirmed InGame LeaveRoom must submit forced LeaveCoopRoom");

        foreach (var inMatch in new[] { false, true })
        {
            var room = BuildRoom(roomId, inMatch ? CoopRoomPhase.InGame : CoopRoomPhase.OpenLobby, true, null, [leaderOk]);
            supervisor.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(22, "Attached", room, localSeatSlot: 0),
                ChannelLinkState.Connected, MakeHost(22, "RoomOpen", room), false, null, null));
            supervisor.Requests.Clear();
            supervisor.FailCommand = inMatch ? ControlCommands.LeaveCoopRoom : null;
            var closeTask = coop.CloseRoomCommand.ExecuteAsync(null);
            if (inMatch)
                await shell.DialogHost.ChoosePrimaryAsync();
            await closeTask;
            TestAssert.True(supervisor.Requests is [{ Role: DaemonRole.Agent, Request.Command: ControlCommands.LeaveCoopRoom },
                { Role: DaemonRole.Host, Request.Command: ControlCommands.StopHost }],
                "Closing a local room leaves Agent before stopping Host even when Agent leave fails");
            TestAssert.Equal<bool?>(inMatch, supervisor.Requests[0].Request.ForceLeaveActiveGame,
                "Only an active match requires forced leave");
        }
    }

    private static async Task ClosePolicyThreeWay_AndSingleInstanceIncomingInviteConflict()
    {
        // 1. Idle exit approves immediately without opening 3-way dialog
        using (var idleShell = new ShellViewModel(new FakeBackendSupervisor(), new InMemorySettingsStore(),
            localization: new Loc { Language = AppLanguage.EnUs }))
        {
            var canClose = await idleShell.HandleWindowCloseRequestAsync();
            TestAssert.True(canClose && idleShell.IsCloseApproved, "Idle window close must succeed directly");
            TestAssert.True(!idleShell.DialogHost.IsOpen, "Idle close must not open close confirmation dialog");
        }

        // 2. Active host/game opens 3-way dialog (Cancel / Detach / StopAndExit) with G1 truthful copy
        var activeRoom = BuildRoom(Guid.NewGuid(), CoopRoomPhase.OpenLobby, false, null,
            [MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true)]);
        var activeSnap = new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(1, "InGame", activeRoom),
            ChannelLinkState.Connected, MakeHost(1, "RoomOpen", activeRoom), false, null, null);

        var activeSupervisor = new FakeBackendSupervisor();
        activeSupervisor.Publish(activeSnap);
        using var shell = new ShellViewModel(activeSupervisor, new InMemorySettingsStore(),
            localization: new Loc { Language = AppLanguage.EnUs });
        shell.RegisterAllPages();

        var cancelTask = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.CloseThreeWay,
            "Active close must open CloseThreeWay dialog");
        TestAssert.True(shell.DialogHost.Message?.Contains("reopening AsarNexus", StringComparison.OrdinalIgnoreCase) == true,
            "G1 close modal must tell user reopening AsarNexus reconnects");
        shell.DialogHost.ChooseCancel();
        TestAssert.True(!await cancelTask && !shell.IsCloseApproved, "Choosing Cancel must keep window open");

        var stopTask = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.CloseThreeWay,
            "Second active close must reopen CloseThreeWay dialog");
        await shell.DialogHost.ChoosePrimaryAsync();
        TestAssert.True(await stopTask, "Choosing StopAndExit must approve close after StopServicesAsync");
        TestAssert.Equal(1, activeSupervisor.StopServicesCount, "StopAndExit must invoke StopServicesAsync once");

        var detachSupervisor = new FakeBackendSupervisor();
        detachSupervisor.Publish(activeSnap);
        using (var detachShell = new ShellViewModel(detachSupervisor, new InMemorySettingsStore(),
            localization: new Loc { Language = AppLanguage.EnUs }))
        {
            var detachTask = detachShell.HandleWindowCloseRequestAsync();
            TestAssert.True(detachShell.DialogHost.IsOpen && detachShell.DialogHost.ActiveKind == DialogKind.CloseThreeWay,
                "Active close must present CloseThreeWay");
            detachShell.DialogHost.ChooseSecondary();
            TestAssert.True(await detachTask, "Choosing Detach must approve close");
            TestAssert.Equal(0, detachSupervisor.StopServicesCount, "Detach must NOT call StopServicesAsync");
        }

        // 3. Single-instance incoming asarnexus://join/... conflict modal while already in a room
        var conflictSupervisor = new FakeBackendSupervisor();
        conflictSupervisor.Publish(activeSnap);
        using var conflictShell = new ShellViewModel(conflictSupervisor, new InMemorySettingsStore(),
            localization: new Loc { Language = AppLanguage.EnUs });
        conflictShell.RegisterAllPages();
        var coopVm = (CoopViewModel)conflictShell.GetPageViewModel(NavSection.Coop)!;

        var incomingUri = NetworkingSuite.Invite(DateTimeOffset.UtcNow);
        var acceptedUris = new List<string>();
        conflictShell.IncomingInviteAccepted += acceptedUris.Add;

        var declineTask = conflictShell.HandleIncomingInviteAsync(incomingUri);
        TestAssert.True(conflictShell.DialogHost.IsOpen && conflictShell.DialogHost.ActiveKind == DialogKind.InviteConflict,
            "Incoming invite for another room must open InviteConflict dialog");
        conflictShell.DialogHost.ChooseCancel();
        await declineTask;
        TestAssert.Equal(0, acceptedUris.Count, "Declining invite conflict must not fire IncomingInviteAccepted");
        TestAssert.Equal(1, conflictSupervisor.ClearPendingInviteCount, "Declining invite conflict must clear pending invite");

        var confirmTask = conflictShell.HandleIncomingInviteAsync(incomingUri);
        TestAssert.True(conflictShell.DialogHost.IsOpen && conflictShell.DialogHost.ActiveKind == DialogKind.InviteConflict,
            "Second incoming invite must open InviteConflict dialog");
        await conflictShell.DialogHost.ChoosePrimaryAsync();
        await confirmTask;
        TestAssert.Equal(NavSection.Coop, conflictShell.SelectedSection, "Accepted invite must navigate to Co-op");
        TestAssert.Equal(1, acceptedUris.Count, "Accepted invite must fire IncomingInviteAccepted");
        TestAssert.Equal(incomingUri, coopVm.JoinInviteUri, "Accepted invite must populate CoopViewModel.JoinInviteUri");
        TestAssert.Equal(incomingUri, conflictSupervisor.LastRoutedInvite, "Accepted invite must route through supervisor");
    }

    private static async Task Diagnostics_OriginalOutputSurvivesRotationAndRefresh()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-diag-{Guid.NewGuid():N}");
        var diagDir = Path.Combine(tempRoot, "diagnostics");
        const string raw = "{\"utc\":\"2000-01-01T00:00:00Z\",\"event\":\"host.mailbox\",\"seq\":42}";
        const string workerLine = "  转换输出  ";
        const string errorLine = "  at Converter.Program()  ";
        try
        {
            var supervisor = new FakeBackendSupervisor();
            using var settings = new InMemorySettingsStore();
            var clipboard = new InMemoryClipboard();
            var loc = new Loc { Language = AppLanguage.EnUs };
            string? openedFolder = null;

            using var shell = new ShellViewModel(supervisor, settings, clipboard: clipboard, localization: loc);
            var diagVm = new DiagnosticsViewModel(
                supervisor: supervisor,
                settingsStore: settings,
                clipboard: clipboard,
                functionArea: shell.FunctionArea,
                snackbar: shell.Snackbar,
                localization: loc,
                diagnosticsRoot: diagDir,
                openFolder: path => openedFolder = DesktopShellLauncher.ResolveOrCreateFolder(path));
            shell.RegisterPageViewModel(NavSection.Diagnostics, diagVm);

            TestAssert.True(!Directory.Exists(diagDir), "DiagnosticsViewModel ctor must perform zero disk creation/scanning");
            TestAssert.True(!diagVm.IsActive, "Diagnostics must start inactive on Launch section");
            diagVm.OpenDiagnosticsFolderCommand.Execute(null);
            TestAssert.Equal(Path.GetFullPath(diagDir), openedFolder, "OpenFolder must open the diagnostic directory");
            var host = Path.Combine(diagDir, RollingDiagnosticLog.ProbeFile(DaemonRole.Host));
            await File.WriteAllTextAsync(host, raw + "\r\n");

            var longLine = "首" + new string('x', (int)RollingDiagnosticLog.RotationBytes) + "尾";
            await using (var log = new RollingDiagnosticLog(diagDir, RollingDiagnosticLog.LauncherFile))
            {
                log.WriteConsoleLine("stdout", workerLine);
                log.WriteConsoleLine("stdout", string.Empty);
                log.WriteConsoleLine("stdout", longLine);
                log.WriteError(new("DIAG_FAILURE", "Primary error", "underlying detail"));
            }
            TestAssert.True(File.Exists(Path.Combine(diagDir, RollingDiagnosticLog.LauncherFile + ".previous")),
                "Long records must be retained whole and rotate the file");

            await using (var log = new RollingDiagnosticLog(diagDir, RollingDiagnosticLog.WorkerFile))
            {
                await using var worker = new ConversionWorkerClient { DiagnosticLog = log };
                using var stdout = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(workerLine + "\n")));
                using var stderr = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes($"exception\r\n\r\n{errorLine}")));
                await worker.DrainOutputAsync(stdout, "stdout", "test-job", retainErrorTail: false);
                var tail = await worker.DrainOutputAsync(stderr, "stderr", "test-job", retainErrorTail: true);
                TestAssert.True(tail.Contains(errorLine, StringComparison.Ordinal), "Worker startup failure still gets stderr detail");
            }

            TestAssert.Equal(0, diagVm.FilteredLogs.Count, "Inactive diagnostics must not load files");
            shell.Navigate(NavSection.Diagnostics);
            await diagVm.RefreshCommand.ExecuteAsync(null);
            TestAssert.True(diagVm.IsActive, "Navigating to Diagnostics must activate DiagnosticsViewModel");
            TestAssert.Equal(raw, diagVm.FilteredLogs.Single(line => line.Source == DiagnosticLogSource.RoomHost).Text,
                "Existing service JSONL must be displayed verbatim");
            TestAssert.True(diagVm.FilteredLogs.Any(line => line.Text == longLine), "Long console lines must survive whole");
            TestAssert.True(diagVm.FilteredLogs.Any(line => line.Text.Contains("underlying detail", StringComparison.Ordinal)),
                "Structured error detail must be visible");
            TestAssert.True(ReferenceEquals(shell.FunctionArea.PrimaryActionCommand, diagVm.OpenDiagnosticsFolderCommand),
                "Diagnostics PrimaryAction must be OpenDiagnosticsFolderCommand");
            TestAssert.True(ReferenceEquals(shell.FunctionArea.SecondarySlot0.Command, diagVm.RefreshCommand),
                "Diagnostics SecondaryAction must be RefreshCommand");

            diagVm.SearchQuery = "转换输出";
            TestAssert.Equal(2, diagVm.FilteredLogs.Count, "Search must match the raw launcher and worker console text");
            diagVm.ToggleLauncherFilter();
            TestAssert.Equal(workerLine, diagVm.FilteredLogs.Single().Text, "Worker source filter must preserve whitespace");
            diagVm.SearchQuery = string.Empty;
            diagVm.ToggleErrorsOnly();
            TestAssert.Equal(3, diagVm.FilteredLogs.Count, "ErrorsOnly must preserve all stderr lines, including empty ones");
            diagVm.SelectedLogEntry = diagVm.FilteredLogs[^1];
            await diagVm.CopySelectedLogCommand.ExecuteAsync(null);
            TestAssert.Equal(errorLine, clipboard.Text, "Copy selected must reproduce the original line exactly");
            diagVm.SelectedLogEntry = null;
            await diagVm.CopySelectedLogCommand.ExecuteAsync(null);
            TestAssert.True(clipboard.Text?.Contains("Worker [stderr] exception", StringComparison.Ordinal) == true,
                "Batch copy must retain the source and full text");

            await diagVm.QueryAgentCommand.ExecuteAsync(null);
            TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.QueryStatus),
                "QueryAgentCommand must query Agent status");

            diagVm.SelectAllSources();
            diagVm.ClearLogs();
            await diagVm.RefreshAsync();
            TestAssert.Equal(0, diagVm.FilteredLogs.Count, "Refresh must not reintroduce locally cleared rows");
            TestAssert.Equal(raw + "\r\n", await File.ReadAllTextAsync(host), "Clear must leave original files intact");

            File.Move(host, host + ".previous");
            var timestamp = DateTimeOffset.UtcNow.AddSeconds(1);
            using (var increment = new StreamWriter(host))
                for (var i = 1; i <= 1050; i++)
                    await increment.WriteLineAsync($$"""{"utc":"{{timestamp.AddMilliseconds(i):O}}","seq":{{i}}}""");
            await File.AppendAllTextAsync(host, "unfinished");
            await diagVm.RefreshLogsAsync();
            TestAssert.Equal(1000, diagVm.FilteredLogs.Count, "Refresh must retain the last 1,000 complete lines");
            TestAssert.True(diagVm.FilteredLogs[0].Text.EndsWith("\"seq\":51}", StringComparison.Ordinal),
                "The incomplete line must not displace a complete record");
            await diagVm.RefreshAsync();
            TestAssert.Equal(1000, diagVm.FilteredLogs.Count, "Forced refresh must not duplicate rotated rows");

            shell.Navigate(NavSection.Launch);
            TestAssert.True(!diagVm.IsActive, "Navigating away from Diagnostics must deactivate live filtering");
            using var restarted = new DiagnosticsViewModel(diagnosticsRoot: diagDir);
            restarted.SetActive(true);
            await restarted.RefreshAsync();
            TestAssert.Equal(diagVm.FilteredLogs[^1], restarted.FilteredLogs[^1], "New launcher session must read persisted output");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task SurgicalFixes_MotionDialogWorkerCancelAndCoopSeatResolution()
    {
        // 1. Standard Material 3 motion (zeta >= 0.9, no bouncy overshoot).
        TestAssert.True(M3MotionTokens.Resolve(M3MotionRole.SpatialDefault).DampingRatio >= 0.9,
            "Standard spatial spring must have damping ratio >= 0.9");

        // 2. M3DialogMotion cancel-reopen guard: cancelled AnimateCloseAsync must NOT hide re-opened dialog/scrim.
        var prevOverride = M3MotionTokens.SystemReducedMotionOverride;
        M3MotionTokens.SystemReducedMotionOverride = false;
        try
        {
            var surface = new Border { IsVisible = true };
            var scrim = new Border { IsVisible = true };
            await M3DialogMotion.AnimateCloseAsync(surface, scrim, new CancellationToken(canceled: true));
            TestAssert.True(surface.IsVisible && scrim.IsVisible, "Cancelled AnimateCloseAsync must not hide re-opened surface/scrim");
        }
        finally { M3MotionTokens.SystemReducedMotionOverride = prevOverride; }

        // 3. DialogHostViewModel modalGeneration guard: superseded validator cannot auto-primary Modal B.
        var dialogHost = new DialogHostViewModel(new Loc { Language = AppLanguage.EnUs });
        var validatorRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modalA = dialogHost.ShowCustomAsync(new DialogRequest(
            Title: "Modal A", PrimaryLabel: "Apply", CancelLabel: "Cancel",
            OnPrimaryAsync: () => validatorRelease.Task));
        var chooseATask = dialogHost.ChoosePrimaryAsync();
        TestAssert.True(dialogHost.IsSubmitting, "Modal A must be submitting");

        var modalB = dialogHost.ShowCloseConfirmationAsync();
        TestAssert.True(dialogHost.IsOpen && dialogHost.ActiveKind == DialogKind.CloseThreeWay, "Modal B superseded Modal A");
        validatorRelease.TrySetResult(true);
        await chooseATask;
        TestAssert.Equal(DialogOutcome.Cancelled, (await modalA).Outcome, "Modal A was cancelled when superseded");
        TestAssert.True(dialogHost.IsOpen && dialogHost.ActiveKind == DialogKind.CloseThreeWay && !modalB.IsCompleted,
            "Modal A validator completion must NOT auto-primary Modal B");
        dialogHost.ChooseCancel();
        TestAssert.Equal(CloseChoice.Cancel, await modalB, "Modal B resolves only on explicit user choice");

        // 4. ConversionWorkerClient early cancel before connect returns OPERATION_CANCELLED cleanly.
        var dummyWorkerPath = Path.Combine(Environment.SystemDirectory, "timeout.exe");
        if (OperatingSystem.IsWindows() && File.Exists(dummyWorkerPath))
        {
            await using var worker = new ConversionWorkerClient(workerExecutablePath: dummyWorkerPath);
            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            var cancelReply = await worker.RunWgsSavesAsync(new WgsSaveRequest(WgsSaveAction.List, Path.GetTempPath()), ct: preCancelled.Token);
            TestAssert.True(!cancelReply.Ok && cancelReply.Cancelled && cancelReply.Error?.Code == "OPERATION_CANCELLED",
                $"Early worker cancel must return OPERATION_CANCELLED (got {cancelReply.Error?.Code})");
        }

        // 5. CoopViewModel LocalSeatSlot resolution with duplicate "Spartan" names + KickSeatAsync targetXuid + CreateRoom rollback.
        var supervisor = new FakeBackendSupervisor();
        using var settings = new InMemorySettingsStore();
        var loc = new Loc { Language = AppLanguage.EnUs };
        var fakeWorker = new FakeWorkerClient { IsRunning = false };
        using var shell = new ShellViewModel(supervisor, settings, workerClient: fakeWorker, localization: loc);
        shell.RegisterAllPages();
        var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;
        var launchVm = (LaunchViewModel)shell.GetPageViewModel(NavSection.Launch)!;

        var roomId = Guid.NewGuid();
        var seat0 = MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true, name: "Spartan", xuid: null);
        var seat1 = MakeSeat(1, leader: false, tcp: true, udp: true, bundle: true, name: "Blue", xuid: 2533274800001111ul);
        var seat2 = MakeSeat(2, leader: false, tcp: true, udp: false, bundle: true, name: "Spartan", xuid: null);
        var room = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: false, blockReason: "WAIT", [seat0, seat1, seat2]);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(20, "OpenLobby", room, localSeatSlot: 2),
            ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

        TestAssert.True(!coopVm.IsLocalLeader, "Duplicate-name Guest on Seat 2 must NOT resolve as Leader Seat 0");
        TestAssert.True(!coopVm.LocalSeatUdpVerified, "Guest on Seat 2 must read Seat 2 UdpVerified=false");

        // Host KickSeatAsync passes targetXuid alongside targetSlot after confirming D16 dialog.
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(21, "OpenLobby", room, localSeatSlot: 0),
            ChannelLinkState.Connected, MakeHost(21, "RoomOpen", room),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        var kickTask = coopVm.Seats[1].KickCommand.ExecuteAsync(null);
        await shell.DialogHost.ChoosePrimaryAsync();
        await kickTask;
        var kickReq = supervisor.Requests.Last(r => r.Request.Command == ControlCommands.KickMember).Request;
        TestAssert.Equal(1, kickReq.TargetSlot, "KickMember must pass targetSlot=1");
        TestAssert.Equal("2533274800001111", kickReq.TargetXuid, "KickMember must pass verified targetXuid");

        // CreateRoomAsync rolls back Host via StopHostAsync when local JoinCoopRoom fails.
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(22, "Detached"),
            ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        supervisor.FailCommand = ControlCommands.JoinCoopRoom;
        coopVm.HostMode = CoopHostMode.LocalHostLeader;
        coopVm.AdvertisedTcpEndpoint = "127.0.0.1:1343";
        await coopVm.CreateRoomCommand.ExecuteAsync(null);
        TestAssert.True(supervisor.Requests.Any(r => r.Role == DaemonRole.Host && r.Request.Command == ControlCommands.StopHost),
            "Failed local Seat 0 join during CreateRoomAsync must stop orphaned Host");
        supervisor.FailCommand = null;

        // Running workerClient gates close confirmation (cancelable, no Detach button) & CanStartCampaign.
        fakeWorker.IsRunning = true;
        TestAssert.True(!launchVm.CanStartCampaign, "CanStartCampaign must be false while worker is running");
        TestAssert.Equal(CloseAction.Ask, shell.EvaluateImmediateClose(), "Close policy must ask when worker is running");
        var closeTask = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.CloseThreeWay,
            "Active worker close must present close confirmation dialog");
        TestAssert.True(!shell.DialogHost.HasSecondaryButton,
            "G1 conversion worker close must NOT offer KeepBackground detach");
        shell.DialogHost.ChooseCancel();
        TestAssert.True(!await closeTask, "Cancelling active worker close must keep window open");
    }

    private static async Task ContractCopySemantics_EnvironmentErrorMapperAndPerfOverlay()
    {
        var zh = new Loc { Language = AppLanguage.ZhCn };

        // 1. A2–A4 strict 4-state environment evaluator
        static WorkspaceSnapshot EnvSnap(PackageAvailability forge, bool pcReady, bool dsReady) =>
            new(ChannelLinkState.Connected,
                new AgentSnapshot("a", 1, 1, 100, "SoloReady", false, 0, 0, 0, null, null, null, DateTimeOffset.UtcNow,
                    Environment: new ForgeEnvironmentStatus(
                        new GamePackageStatus(forge, "Forge"),
                        new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                        new CampaignBundleStatus(pcReady, pcReady ? @"C:\cache" : null),
                        new DsRuntimeQuickStatus(dsReady, dsReady ? @"C:\ds" : null, dsReady ? DsRuntimeKind.Overlay : null),
                        null)),
                ChannelLinkState.Detached, null, false, null, null);

        var envReady = ShellEnvironmentEvaluator.Evaluate(EnvSnap(PackageAvailability.Ready, pcReady: true, dsReady: false), zh);
        TestAssert.Equal(EnvironmentChipKind.ForgeReady, envReady.Kind, "Forge+Campaign ready -> ForgeReady");
        TestAssert.Equal("可以进入游戏", envReady.Label, "A2 label mismatch");

        var envInstalled = ShellEnvironmentEvaluator.Evaluate(EnvSnap(PackageAvailability.Ready, pcReady: false, dsReady: false), zh);
        TestAssert.Equal(EnvironmentChipKind.ForgeInstalled, envInstalled.Kind, "Forge only -> ForgeInstalled");
        TestAssert.Equal("已安装 Forge", envInstalled.Label, "A2 Forge-only label mismatch");

        var envHost = ShellEnvironmentEvaluator.Evaluate(EnvSnap(PackageAvailability.Missing, pcReady: false, dsReady: true), zh);
        TestAssert.Equal(EnvironmentChipKind.UnattendedHostReady, envHost.Kind, "DS only -> UnattendedHostReady");
        TestAssert.Equal("可独立托管合作服务器", envHost.Label, "A3 label mismatch");

        var envMissing = ShellEnvironmentEvaluator.Evaluate(EnvSnap(PackageAvailability.Missing, pcReady: false, dsReady: false), zh);
        TestAssert.Equal(EnvironmentChipKind.NeedsSetup, envMissing.Kind, "Missing Forge & DS -> NeedsSetup");
        TestAssert.Equal("未检测到 Forge", envMissing.Label, "A4 missing Forge label mismatch");

        // Title-only messages and confirmed cancellation are not padded with invented guidance.
        foreach (var language in new[] { AppLanguage.ZhCn, AppLanguage.EnUs })
        {
            var loc = new Loc { Language = language };
            using var capsule = new FunctionAreaViewModel(loc);
            using var notice = new SnackbarViewModel(loc);
            foreach (var code in new[] { "OPERATION_CANCELLED", "cancelled" })
            {
                var cancelled = ErrorMapper.Map(code, "cancelled", "raw cancellation detail", loc);
                TestAssert.Equal(string.Empty, cancelled.Summary, "Cancellation requires no additional advice");
                TestAssert.Equal(cancelled.Title, cancelled.FormatMessage(loc), "Title-only message has no trailing colon");
                TestAssert.Equal(code, cancelled.RawCode, "Cancellation code is retained for diagnostics");
                TestAssert.Equal("raw cancellation detail", cancelled.Detail, "Raw cancellation detail is retained");
                capsule.ReportError(cancelled);
                TestAssert.True(!capsule.HasError && !capsule.HasErrorCode && !capsule.HasStageDetail &&
                    capsule.CurrentStageTitle == cancelled.Title, "Confirmed cancellation is a neutral capsule state");
                notice.ShowError(cancelled);
                TestAssert.True(notice.Severity == SnackbarSeverity.Info && !notice.HasRawCode &&
                    notice.Message == cancelled.Title, "Confirmed cancellation is a neutral title-only notification");
                notice.ClearAll();
            }

            var full = ErrorMapper.Map("ROOM_FULL", "room full", localization: loc);
            capsule.ReportError(full);
            notice.ShowError(full);
            TestAssert.True(capsule.HasError && capsule.HasErrorCode && !capsule.HasStageDetail &&
                notice.IsError && notice.RawCode == full.RawCode && notice.Message == full.Title,
                "A real title-only error keeps its code without redundant guidance");
            notice.ClearAll();
            var space = ErrorMapper.Map("CACHE_NEEDS_SPACE", "disk full", localization: loc);
            TestAssert.True(!string.IsNullOrWhiteSpace(space.Summary) &&
                space.FormatMessage(loc) == loc.Format("Format.Reason", space.Title, space.Summary),
                "Actionable advice is still displayed");
        }

        // 2. H1–H16 ErrorMapper precision splits
        var h1Missing = ErrorMapper.Map("CACHE_NOT_READY", "missing", localization: zh);
        var h1Corrupt = ErrorMapper.Map("CACHE_IO_CORRUPT", "corrupt", localization: zh);
        TestAssert.True(h1Missing.Title != h1Corrupt.Title, "H1 must distinguish CACHE_NOT_READY vs cache corrupt");

        var h2InUse = ErrorMapper.Map("DS_RUNTIME_IN_USE", "busy", localization: zh);
        TestAssert.Equal(ErrorSuggestedActionKind.ViewCoopRoom, h2InUse.SuggestedActionKind, "H2 must use safe ViewCoopRoom action");

        var h3Source = ErrorMapper.Map("LOCALDS_SOURCE_NOT_FOUND", "missing unpacked", localization: zh);
        var h3Invalid = ErrorMapper.Map("DS_RUNTIME_MANIFEST_INVALID", "bad manifest", localization: zh);
        TestAssert.Equal("服务器资源无效或不完整", h3Invalid.Title, "Manifest diagnostics retain the standard title.");
        TestAssert.Equal("bad manifest", h3Invalid.Detail, "Manifest diagnostics retain the specific failure detail.");
        var h3Ambiguous = ErrorMapper.Map("DS_RUNTIME_AMBIGUOUS_MANIFEST", "mixed manifests", localization: zh);
        var h3KindMismatch = ErrorMapper.Map("DS_ARTIFACT_KIND_MISMATCH", "wrong kind", localization: zh);
        var h3Reparse = ErrorMapper.Map("DS_REPARSE_POINT_DETECTED", "junction", localization: zh);
        TestAssert.True(h3Source.Title != h3Invalid.Title, "H3 must distinguish source/launch vs runtime asset invalid");
        TestAssert.Equal(h3Invalid.Title, h3Ambiguous.Title, "DS_RUNTIME_AMBIGUOUS_MANIFEST must map to DsRuntimeInvalid");
        TestAssert.Equal(h3Invalid.Title, h3KindMismatch.Title, "DS_ARTIFACT_KIND_MISMATCH must map to DsRuntimeInvalid");
        TestAssert.Equal(zh["Error.ReparsePoint.Title"], h3Reparse.Title, "Reparse points must not be reported as corrupt assets");
        const string x1Detail = @"X1 access failed (CreateFileW, Win32 5) E:\映像\Mount\deploy\any\levels\campaign\mission.module";
        var x1 = ErrorMapper.Map("DS_BOOT_TIMEOUT", x1Detail, localization: zh);
        TestAssert.Equal(x1Detail, x1.Summary, "The LocalDS failure card shows the complete path and native error");

        var h4Listen = ErrorMapper.Map("LISTEN_PORT_INVALID", "bad port", localization: zh);
        var h4TcpBusy = ErrorMapper.Map("HOST_TCP_PORT_IN_USE", "tcp 1343 busy", localization: zh);
        var h4UdpBusy = ErrorMapper.Map("UDP_1343_PORT_IN_USE", "udp 1343 busy", localization: zh);
        var h4Udp = ErrorMapper.Map("UDP_UNREACHABLE", "udp fail", localization: zh);
        var h4Connect = ErrorMapper.Map("HOST_UNREACHABLE", "connect fail", localization: zh);
        var h4Format = ErrorMapper.Map("ENDPOINT_FORMAT_INVALID", "bad host", localization: zh);
        TestAssert.Equal(h4Listen.Title, h4TcpBusy.Title, "HOST_TCP_PORT_IN_USE must map to ListenInvalid");
        TestAssert.Equal(h4Listen.Title, h4UdpBusy.Title, "UDP_1343_PORT_IN_USE must map to ListenInvalid");
        TestAssert.Equal(4, new[] { h4Listen.Title, h4Udp.Title, h4Connect.Title, h4Format.Title }.Distinct().Count(),
            "H4 must distinguish listen / UDP / connect / format errors");

        var h6Match = ErrorMapper.Map("MATCH_IN_PROGRESS", "in match", localization: zh);
        var h6Leader = ErrorMapper.Map("LEADER_LOBBY_NOT_READY", "waiting leader", localization: zh);
        var h6Frontend = ErrorMapper.Map("FRONTEND_NOT_READY_FOR_COOP", "not on menu", localization: zh);
        TestAssert.Equal(3, new[] { h6Match.Title, h6Leader.Title, h6Frontend.Title }.Distinct().Count(),
            "H6 must distinguish MATCH_IN_PROGRESS, LEADER_LOBBY_NOT_READY, and FRONTEND_NOT_READY_FOR_COOP");

        var h11Cleanup = ErrorMapper.Map("CLEANUP_TIMEOUT", "cleanup slow", localization: zh);
        var h11Generic = ErrorMapper.Map("RPC_TIMEOUT", "rpc slow", localization: zh);
        TestAssert.True(h11Cleanup.Title != h11Generic.Title, "H11 must distinguish cleanup timeout vs ordinary timeout");

        var h16 = ErrorMapper.Map("UNEXPECTED_INTERNAL_99", "System.NullReferenceException: raw stack details", localization: zh);
        TestAssert.True(!h16.Summary.Contains("NullReferenceException", StringComparison.Ordinal),
            "H16 primary UI summary must never leak raw exception text");
        TestAssert.Equal("UNEXPECTED_INTERNAL_99", h16.RawCode, "H16 must preserve RawCode for diagnostics");

        foreach (var (code, key) in new (string, string)[]
        {
            ("CACHE_NEEDS_SPACE", "Error.DiskSpace"),
            ("AUDIO_CACHE_SPACE", "Error.DiskSpace"),
            ("NATIVE_CACHE_SPACE", "Error.DiskSpace"),
            ("INSUFFICIENT_DISK_SPACE", "Error.DiskSpace"),
            ("CACHE_BUSY", "Error.CacheInUse"),
            ("CACHE_IN_USE", "Error.CacheInUse"),
            ("FORGE_CACHE_ALREADY_BOUND", "Error.CacheAlreadyBound"),
            ("CACHE_NOT_EMPTY", "Error.OutputNotEmpty"),
            ("DS_OUTPUT_NOT_MANAGED", "Error.OutputNotManaged"),
            ("CACHE_OVERLAPS_SOURCE", "Error.OutputOverlap"),
            ("CACHE_OVERLAPS_FORGE", "Error.OutputOverlap"),
            ("CACHE_INSIDE_PACKAGE", "Error.OutputOverlap"),
            ("DS_RUNTIME_OUTPUT_OVERLAP", "Error.OutputOverlap"),
            ("CACHE_REPARSE_POINT", "Error.ReparsePoint"),
            ("DS_REPARSE_POINT_DETECTED", "Error.ReparsePoint"),
            ("DS_PROGRAM_SOURCE_MISSING", "Error.DsSourceMissing"),
            ("DS_PROGRAM_SOURCE_INVALID", "Error.DsSourceMissing"),
            ("LOCALDS_PACKAGE_UNAVAILABLE", "Error.DsStoreUnavailable"),
            ("DS_LIVENESS_STALLED", "Error.DsMatchStalled"),
            ("DS_TRANSITION_TIMEOUT", "Error.DsMatchTransitionTimeout"),
            ("DS_MISSION_ADVANCE_TIMEOUT", "Error.DsMatchTransitionTimeout"),
            ("DS_PROGRESS_REGRESSED", "Error.DsMatchInterrupted"),
            ("DS_GSG_CHANGED", "Error.DsMatchInterrupted"),
            ("DS_REPORT_PIPE_FAULT", "Error.DsMatchInterrupted"),
            ("DS_STATE_PIPE_FAULT", "Error.DsMatchInterrupted"),
            ("DS_STATE_EVENT_INVALID", "Error.DsMatchInterrupted"),
            ("DS_SESSION_FAULT", "Error.DsMatchInterrupted"),
            ("DS_EXITED_UNEXPECTEDLY", "Error.DsMatchInterrupted"),
            ("VLAN_CODE_VERSION_UNSUPPORTED", "Error.VlanCodeVersion"),
            ("DS_PHYSICAL_INDEPENDENCE_FAILED", "Error.DsIndependence"),
            ("UDP_PROBE_TIMEOUT", "Error.UdpTimeout"),
            ("UDP_SERVER_RECEIPT_MISSING", "Error.UdpReceipt"),
            ("CLIENT_UDP_RELAY_PORT_IN_USE", "Error.UdpRelayPort"),
            ("TLS_FINGERPRINT_MISMATCH", "Error.TlsFingerprintMismatch"),
            ("TLS_FINGERPRINT_INVALID", "Error.TlsFingerprintInvalid"),
            ("TLS_HANDSHAKE_FAILED", "Error.TlsHandshake"),
            ("TLS_HANDSHAKE_TIMEOUT", "Error.TlsHandshake"),
            ("COOP_MATCH_ACTIVE", "Error.CoopMatchActive"),
            ("FORGE_IDENTITY_NOT_SIGNED_IN", "Error.XboxSignInRequired"),
            ("FORGE_LOOPBACK_EXEMPTION_REQUIRED", "Error.LoopbackRequired"),
            ("FORGE_APP_CONTAINER_SID", "Error.AppContainerSid"),
            ("ROOM_FULL", "Error.RoomFull"),
            ("COOP_KICKED", "Error.KickedFromRoom"),
            ("KICKED_BY_HOST", "Error.KickedFromRoom"),
            ("KICKED_BY_LEADER", "Error.KickedFromRoom"),
            ("MEMBER_KICKED_BLACKLISTED", "Error.MemberBlacklisted"),
            ("DS_PROBE_MISSING", "Error.DsComponentMissing"),
            ("DS_INJECTOR_MISSING", "Error.DsComponentMissing"),
            ("SAVE_GAME_RUNNING", "Error.ForgeRunning"),
            ("CACHE_UNKNOWN_FUTURE_CODE", "Error.Generic"),
        })
        {
            var mapped = ErrorMapper.Map(code, "raw message", "raw detail", zh);
            TestAssert.Equal(zh[key + ".Title"], mapped.Title, $"{code} must present its actual cause");
            TestAssert.Equal(code, mapped.RawCode, "Original code preserved");
            TestAssert.Equal("raw detail", mapped.Detail, "Original detail preserved");
            var en = new Loc { Language = AppLanguage.EnUs };
            var mappedEn = ErrorMapper.Map(code.ToLowerInvariant(), "raw message", "raw detail", en);
            TestAssert.Equal(en[key + ".Title"], mappedEn.Title, $"{code} must map in English too");
            TestAssert.Equal(code.ToLowerInvariant(), mappedEn.RawCode, "Raw code casing preserved");
        }

        // 3. LaunchViewModel wires MainMenu intent and PerfOverlay into ForgeLaunchRequest.
        var sup = new FakeBackendSupervisor();
        sup.Publish(EnvSnap(PackageAvailability.Ready, pcReady: true, dsReady: false));
        using var settings = new InMemorySettingsStore();
        using var shell = new ShellViewModel(sup, settings, localization: zh);
        shell.RegisterAllPages();
        shell.Navigate(NavSection.Launch);
        var launchVm = (LaunchViewModel)shell.GetPageViewModel(NavSection.Launch)!;

        TestAssert.Equal("开始游戏", shell.FunctionArea.PrimaryActionLabel, "A stopped Forge shows the start action.");
        TestAssert.Equal(ForgePerfOverlayMode.Off, launchVm.PerfOverlayMode, "PerfOverlay default must be Off");
        launchVm.SelectedPerfOverlayIndex = (int)ForgePerfOverlayMode.FpsOnly;
        var resolution = launchVm.ResolutionOptions.Single(option => option.Label == "3840 × 2160");
        launchVm.SelectedResolutionIndex = launchVm.ResolutionOptions.ToList().IndexOf(resolution);
        TestAssert.Equal(2160, settings.Current.LaunchDisplayDraft.ResolutionHeight, "Selecting 4K saves the draft height.");
        using var reloadedShell = new ShellViewModel(sup, settings, localization: zh);
        reloadedShell.RegisterAllPages();
        var reloadedLaunch = (LaunchViewModel)reloadedShell.GetPageViewModel(NavSection.Launch)!;
        TestAssert.Equal(2160, reloadedLaunch.ResolutionHeight, "A saved 4K draft is selected when the page opens.");
        await launchVm.StartCampaignCommand.ExecuteAsync(null);
        var launchCall = sup.Requests.Single(r => r.Request.Command == ControlCommands.LaunchCampaign);
        TestAssert.Equal(LaunchIntentMode.MainMenu, launchCall.Request.LaunchCampaign?.Intent,
            "LaunchViewModel must send LaunchIntentMode.MainMenu (skipping op 19 auto-solo jump)");
        TestAssert.Equal(ForgePerfOverlayMode.FpsOnly, launchCall.Request.LaunchCampaign?.PerfOverlay?.Mode,
            "LaunchCampaign must forward selected PerfOverlayMode");
        TestAssert.Equal(2160, launchCall.Request.LaunchCampaign?.Display?.ResolutionHeight,
            "LaunchCampaign forwards the selected 4K preset.");
    }

    private static async Task Bug1_ColdStartupOrder_PathReprobe_UnreadyRootsAndDsErrorCodes()
    {
        var loc = new Loc { Language = AppLanguage.EnUs };
        var initialSettings = LauncherSettings.CreateDefault() with
        {
            CoopServerSettingsDraft = new CoopServerSettingsDraft(
                RuntimeRoot: @"C:\custom-server"),
            ConverterPathsDraft = new ConverterPathsDraft(
                PcCacheOutputPath: @"C:\custom-pc",
                DsOutputPath: @"C:\custom-ds"),
        };
        using var settings = new InMemorySettingsStore(initialSettings);
        var supervisor = new FakeBackendSupervisor();
        var events = new List<string>();
        ForgeEnvironmentRequest? startupEnvReq = null;
        bool? startupLaunchIfMissing = null;
        var reprobeTcs = new TaskCompletionSource<ForgeEnvironmentRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

        supervisor.OnAttachExistingAsync = _ =>
        {
            events.Add("attach");
            return Task.CompletedTask;
        };
        supervisor.RequestHandler = (_, request, launchIfMissing, _) =>
        {
            if (request.Command == ControlCommands.QueryEnvironment)
            {
                if (startupEnvReq is null)
                {
                    events.Add("env");
                    startupEnvReq = request.Environment;
                    startupLaunchIfMissing = launchIfMissing;
                }
                else if (request.Environment is { CacheRoot: @"C:\updated-pc", DsRuntimeRoot: @"C:\updated-ds" } envReq)
                {
                    reprobeTcs.TrySetResult(envReq);
                }
            }
            return Task.FromResult(new ControlReply(request.RequestId, Ok: true));
        };

        using var shell = new ShellViewModel(supervisor, settings, localization: loc);
        shell.RegisterAllPages();
        var launchVm = (LaunchViewModel)shell.GetPageViewModel(NavSection.Launch)!;
        var converterVm = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;
        var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;

        // 1. Ordered cold startup: AttachExistingAsync -> startupInvite -> QueryEnvironmentAsync(launchIfMissing: true)
        await shell.RunColdStartupSequenceAsync(onReadyForStartupInvite: () => events.Add("invite"));
        TestAssert.Equal(3, events.Count, "Cold startup must execute attach, invite, and env probe in order");
        TestAssert.Equal("attach", events[0], "AttachExistingAsync must run first");
        TestAssert.Equal("invite", events[1], "Startup invite must run only after AttachExistingAsync completes");
        TestAssert.Equal("env", events[2], "QueryEnvironmentAsync must run after attach and invite handoff");
        TestAssert.True(startupLaunchIfMissing == true, "Cold startup QueryEnvironmentAsync must pass launchIfMissing: true");
        TestAssert.Equal(@"C:\custom-pc", startupEnvReq?.CacheRoot, "Cold startup probe must forward configured PC cache root");
        TestAssert.Equal(@"C:\custom-server", startupEnvReq?.DsRuntimeRoot, "Cold startup probe must forward independent Co-op Server runtime root");

        // 2. Converter path change triggers debounced QueryEnvironmentAsync re-probe
        converterVm.PcCacheOutputPath = @"C:\updated-pc";
        converterVm.DsOutputPath = @"C:\updated-ds";
        var reprobed = await reprobeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        TestAssert.Equal(@"C:\updated-pc", reprobed.CacheRoot, "Path change must re-probe updated PC cache root");
        TestAssert.Equal(@"C:\updated-ds", reprobed.DsRuntimeRoot, "Path change must re-probe updated DS runtime root");

        // 3. Unready backend roots must NEVER shadow user-updated paths in settingsStore
        var unreadyEnv = new ForgeEnvironmentStatus(
            new GamePackageStatus(PackageAvailability.Ready, "Forge"),
            new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
            new CampaignBundleStatus(false, @"C:\stale-unready-pc"),
            new DsRuntimeQuickStatus(false, @"C:\stale-unready-ds", null),
            null);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected,
            MakeAgent(5, "Detached") with { Environment = unreadyEnv },
            ChannelLinkState.Detached,
            null,
            HasInFlightCommand: false,
            PendingIncomingInviteUri: null,
            BannerError: null));

        TestAssert.True(launchVm.ActiveCacheRoot is null, "Unready campaign root must not populate LaunchViewModel.ActiveCacheRoot");
        TestAssert.Equal(@"C:\updated-pc", launchVm.ResolvedCacheRoot, "Unready backend root must not shadow user PC cache setting");
        TestAssert.True(coopVm.Server.ActiveDsRuntimeRoot is null, "Unready DS runtime root must not populate ServerRuntimeViewModel.ActiveDsRuntimeRoot");
        TestAssert.True(coopVm.ActiveCacheRoot is null, "Unready campaign root must not populate CoopViewModel.ActiveCacheRoot");

        // 4. Strict V2 DS runtime error codes map to DsRuntimeInvalid (OpenResources), never generic H16
        string[] v2DsCodes =
        [
            "DS_RUNTIME_NOT_CONFIGURED",
            "DS_RUNTIME_MANIFEST_MISSING",
            "DS_RUNTIME_X1_MISSING",
            "DS_RUNTIME_X1_FILE_MISSING",
            "DS_RUNTIME_X1_SIZE_CHANGED",
        ];
        foreach (var code in v2DsCodes)
        {
            var mapped = ErrorMapper.Map(code, "v2 validation failure", localization: loc);
            TestAssert.Equal(ErrorSuggestedActionKind.OpenResources, mapped.SuggestedActionKind,
                $"{code} must suggest OpenResources rather than falling through to H16");
            TestAssert.Equal(loc["Error.DsRuntimeInvalid.Title"], mapped.Title,
                $"{code} must map to Error.DsRuntimeInvalid.Title");
        }
    }

    private static async Task ConverterActivationVerifiesItsOwnResources()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-resource-readiness-");
        try
        {
            var pc = root.CreateSubdirectory("pc").FullName;
            var ds = root.CreateSubdirectory("overlay").FullName;
            var x1 = root.CreateSubdirectory("x1");
            var mount = x1.CreateSubdirectory("Mount").FullName;
            var deployedServer = root.CreateSubdirectory("deployed-server").FullName;
            File.WriteAllText(Path.Combine(pc, "playable.json"), "{}");
            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                ConverterPathsDraft = new(PcCacheOutputPath: pc, DsOutputPath: ds, X1SourcePath: x1.FullName),
                CoopServerSettingsDraft = new(RuntimeRoot: deployedServer),
            });
            var loc = new Loc { Language = AppLanguage.EnUs };
            var supervisor = new FakeBackendSupervisor();
            using var shell = new ShellViewModel(supervisor, settings, localization: loc);
            shell.RegisterAllPages();
            var converter = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;

            var sharedQuery = LauncherEnvironmentRequestBuilder.Build(settings.Current);
            var sharedEnvironment = new ForgeEnvironmentStatus(
                new GamePackageStatus(PackageAvailability.Ready, "Forge"),
                new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
                new CampaignBundleStatus(false, pc, Error: "CACHE_FORMAT_UNSUPPORTED"),
                new DsRuntimeQuickStatus(true, ds, DsRuntimeKind.Overlay, ResolvedX1Root: mount),
                null, DsQuery: sharedQuery.GetDsRuntimeQuery());
            supervisor.Publish(new WorkspaceSnapshot(ChannelLinkState.Connected,
                MakeAgent(5, "Detached") with { Environment = sharedEnvironment },
                ChannelLinkState.Detached, null, false, null, null));
            TestAssert.True(!converter.IsPcCacheReady &&
                converter.PcSnapshotSummary.Contains(loc["Error.CacheVersionUnsupported.Title"], StringComparison.Ordinal),
                "An incompatible existing cache shows the verification reason.");
            TestAssert.True(!converter.IsDsRuntimeReady,
                "A query for the co-op server's root does not verify the converter's build output.");
            TestAssert.Equal(loc["Converter.Status.Unavailable"], converter.PcAvailability,
                "An incompatible cache shows only unavailable in the status row.");

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            converter.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ResourcesViewModel.IsDsRuntimeReady) && converter.IsDsRuntimeReady)
                    ready.TrySetResult();
            };
            supervisor.RequestHandler = (_, request, _, _) =>
            {
                var paths = request.Environment!;
                TestAssert.Equal(pc, paths.CacheRoot, "Activation verifies the selected campaign root.");
                TestAssert.Equal(ds, paths.DsRuntimeRoot, "Activation verifies the selected Overlay output.");
                TestAssert.Equal(x1.FullName, paths.OverlayX1SourceRoot, "Activation uses the converter's X1 selection.");
                TestAssert.Equal<DsRuntimeKind?>(DsRuntimeKind.Overlay, paths.DsExpectedKind,
                    "Activation scopes verification to the selected runtime kind.");
                return Task.FromResult(new ControlReply(request.RequestId, Ok: true, Agent: MakeAgent(6, "Detached") with
                {
                    Environment = sharedEnvironment with
                    {
                        Campaign = new CampaignBundleStatus(true, pc, "snapshot"),
                        DsQuery = paths.GetDsRuntimeQuery(),
                    },
                }));
            };
            shell.Navigate(NavSection.Resources);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
            TestAssert.True(converter.IsPcCacheReady && converter.IsDsRuntimeReady,
                "A scoped reply makes both resources ready without waiting for a workspace push.");
            TestAssert.Equal(loc["Converter.Status.Available"], converter.PcAvailability, "Campaign availability label");

            supervisor.Publish(new WorkspaceSnapshot(ChannelLinkState.Connected, MakeAgent(7, "Detached") with
            {
                Environment = sharedEnvironment with
                {
                    Campaign = new CampaignBundleStatus(false, root.FullName, Error: "CACHE_INDEX_INVALID"),
                    LocalDsRuntime = new DsRuntimeQuickStatus(false, ds, DsRuntimeKind.Overlay),
                },
            }, ChannelLinkState.Detached, null, false, null, null));
            TestAssert.True(converter.IsPcCacheReady && converter.IsDsRuntimeReady,
                "A result for a different root or server selection cannot replace the converter's validation.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task UnconfirmedWorkerExitKeepsLauncherOpen()
    {
        var worker = new FakeWorkerClient { IsRunning = true, StopConfirmed = false };
        var supervisor = new FakeBackendSupervisor();
        using var shell = new ShellViewModel(supervisor, new InMemorySettingsStore(), workerClient: worker);
        var closing = shell.HandleWindowCloseRequestAsync();
        await shell.DialogHost.ChoosePrimaryAsync();
        TestAssert.True(!await closing && !shell.IsCloseApproved, "An unconfirmed worker exit must keep the window open");
        TestAssert.True(worker.IsRunning, "The worker still owns its running slot");
        TestAssert.Equal(0, supervisor.StopServicesCount, "Backend stop waits for worker exit");
        TestAssert.Equal(0, supervisor.Requests.Count, "Idle daemon shutdown also waits for worker exit");

        var detach = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.HasSecondaryButton, "Explicit detach is available after unconfirmed exit");
        shell.DialogHost.ChooseSecondary();
        TestAssert.True(await detach && shell.WorkerExitDetached, "Detach is approved as an explicit choice");

        var exitSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.StopCompletion = exitSignal.Task;
        using var retry = new ShellViewModel(supervisor, new InMemorySettingsStore(), workerClient: worker);
        var pending = retry.HandleWindowCloseRequestAsync();
        await retry.DialogHost.ChoosePrimaryAsync();
        TestAssert.True(!pending.IsCompleted, "Close waits for the worker exit signal");
        exitSignal.TrySetResult(true);
        TestAssert.True(await pending && retry.IsCloseApproved && !worker.IsRunning,
            "A late confirmed exit permits the close");
    }

    private static async Task P0Concurrency_WgsCloseGuard_StalePush_KeybindFailClosed_KickSnapshot_AndWorkerRunning()
    {
        var loc = new Loc { Language = AppLanguage.EnUs };
        var supervisor = new FakeBackendSupervisor();
        var fakeWorker = new FakeWorkerClient();
        using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
        {
            ConverterPathsDraft = new ConverterPathsDraft(PcCacheOutputPath: @"C:\pc-cache"),
        });

        // 1. WgsBackupItemViewModel construction with canMutate: true and existing backup must NOT throw NullReferenceException
        var sampleBackup = new BackupSummary("bk-01", "Campaign", "Before Mission", DateTimeOffset.UtcNow, 4, 2 * 1048576L);
        var backupRow = new WgsBackupItemViewModel(
            sampleBackup,
            canMutate: true,
            beginRestore: _ => { },
            confirmRestore: _ => Task.CompletedTask,
            beginDelete: _ => { },
            confirmDelete: _ => Task.CompletedTask,
            cancelConfirm: _ => { });
        TestAssert.True(backupRow.CanMutate && backupRow.BeginRestoreCommand.CanExecute(null) && backupRow.BeginDeleteCommand.CanExecute(null),
            "WgsBackupItemViewModel constructed with canMutate: true must initialize commands cleanly");

        // 2. DialogHostViewModel cancellation dispatches via injected UI dispatch (#6)
        var dispatchedCancellations = 0;
        var dispatchedDialogHost = new DialogHostViewModel(loc, dispatchToUi: action =>
        {
            dispatchedCancellations++;
            action();
        });
        using (var cancelModalCts = new CancellationTokenSource())
        {
            var modalTask = dispatchedDialogHost.ShowConfirmAsync("Title", "Msg", "OK", ct: cancelModalCts.Token);
            cancelModalCts.Cancel();
            TestAssert.True(!await modalTask && dispatchedCancellations == 1,
                "DialogHostViewModel ct cancellation must route through injected dispatch");
        }

        using var shell = new ShellViewModel(supervisor, settings, workerClient: fakeWorker, localization: loc);
        shell.RegisterAllPages();
        var launchVm = (LaunchViewModel)shell.GetPageViewModel(NavSection.Launch)!;
        var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;

        // 3. WGS close guard must NOT clobber DialogHost, and overlapping ExecuteWgsAsync must NOT clear IsRestoring (#9 & #16)
        var restoreGate = new TaskCompletionSource<WorkerJobReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listResult = new WgsSaveResult(
            WgsSaveAction.List,
            [new SaveLocation("loc-1", @"C:\wgs\loc-1", ["Chief"], HasCampaign: true, Files: 3, Bytes: 4096)],
            [sampleBackup],
            [],
            @"C:\backups",
            [],
            SelectedLocationId: "loc-1");
        fakeWorker.Handler = (req, _, _) => req.WgsSave?.Action switch
        {
            WgsSaveAction.List => Task.FromResult(new WorkerJobReply(req.JobId, Ok: true, WgsSave: listResult)),
            WgsSaveAction.Restore => restoreGate.Task,
            _ => Task.FromResult(new WorkerJobReply(req.JobId, Ok: true)),
        };

        var openWgsTask = launchVm.OpenWgsSavesDialogCommand.ExecuteAsync(null);
        var wgsVm = shell.DialogHost.ContentViewModel as WgsSavesDialogViewModel
            ?? throw new InvalidOperationException("WgsSavesDialogViewModel was not opened in DialogHost.");
        TestAssert.Equal(1, wgsVm.Backups.Count, "WGS modal must populate existing backups");
        TestAssert.True(wgsVm.Backups[0].BeginRestoreCommand.CanExecute(null), "Backup row restore must be enabled when Forge is not running");

        var restoreTask = wgsVm.Backups[0].ConfirmRestoreCommand.ExecuteAsync(null);
        TestAssert.True(wgsVm.IsRestoring && launchVm.IsWgsRestoreActive, "Restore must set IsRestoring=true");

        // Overlapping RefreshAsync while restoring must be rejected without clearing IsRestoring
        await wgsVm.RefreshAsync();
        TestAssert.True(wgsVm.IsRestoring, "Overlapping ExecuteWgsAsync must NOT clear IsRestoring mid-restore");

        // Window close while WGS restore is active shows warning Snackbar without clobbering DialogHost
        var canCloseDuringRestore = await shell.HandleWindowCloseRequestAsync();
        TestAssert.True(!canCloseDuringRestore, "Window close must be refused during WGS restore");
        TestAssert.True(shell.DialogHost.IsOpen && ReferenceEquals(shell.DialogHost.ContentViewModel, wgsVm),
            "WGS close guard must NOT clobber the active WgsSavesDialogViewModel inside DialogHost");
        TestAssert.True(shell.Snackbar.IsVisible && shell.Snackbar.IsWarning,
            "WGS close guard must surface a warning Snackbar");
        TestAssert.Equal(loc["Dialog.CloseWindow.WgsRestoreMessage"], wgsVm.StatusMessage,
            "WGS restore warning must also be visible inside the modal");

        // Incoming invite during WGS restore must NOT clobber DialogHost
        await shell.HandleIncomingInviteAsync(NetworkingSuite.Invite(DateTimeOffset.UtcNow));
        TestAssert.True(shell.DialogHost.IsOpen && ReferenceEquals(shell.DialogHost.ContentViewModel, wgsVm),
            "Incoming invite must NOT clobber DialogHost during WGS restore");

        restoreGate.TrySetResult(new WorkerJobReply("restore", Ok: true, WgsSave: listResult with
        {
            DiscoveryErrors = ["Scan warning"],
        }));
        await restoreTask;
        TestAssert.True(!wgsVm.IsRestoring && !launchVm.IsWgsRestoreActive, "IsRestoring must clear when restore finishes");
        TestAssert.Equal("Scan warning", wgsVm.StatusMessage, "A success notification must not hide discovery warnings");
        shell.DialogHost.ChooseCancel();
        await openWgsTask;

        // 4. Stale OperationProgress push must NOT re-wedge FunctionArea.IsBusy (#3) & async LastError surfaces once (#8-FE)
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(10, "Bootstrapping") with { OperationActive = true },
            ChannelLinkState.Detached, null, HasInFlightCommand: true, PendingIncomingInviteUri: null, BannerError: null));
        TestAssert.True(shell.FunctionArea.IsBusy, "In-flight workspace snapshot must mark FunctionArea busy");

        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(11, "SoloReady") with { OperationActive = false },
            ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        TestAssert.True(!shell.FunctionArea.IsBusy, "Completed snapshot must clear backend-owned FunctionArea busy state");

        supervisor.EmitPush(new ControlPush(
            "OperationProgress",
            "agent-test",
            10,
            Agent: MakeAgent(10, "Bootstrapping") with { OperationActive = true },
            ProgressStage: "Bootstrapping",
            ProgressFraction: 0.5));
        TestAssert.True(!shell.FunctionArea.IsBusy, "Stale OperationProgress push must NOT re-wedge FunctionArea.IsBusy");

        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected,
            MakeAgent(12, "Detached") with { LastError = new ControlError("FORGE_EXITED", "Forge exited during bootstrap.") },
            ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        TestAssert.True(shell.FunctionArea.HasError && shell.FunctionArea.ErrorCode == "FORGE_EXITED",
            "Newly observed Agent.LastError must surface in ShellViewModel");

        // 5. Keybindings use the readback and fail closed if the Worker is busy.
        fakeWorker.Handler = (req, _, _) => Task.FromResult(
            new WorkerJobReply(req.JobId, Ok: false, Error: new ControlError("WORKER_BUSY", "Another conversion job is running.")));
        var keybindVm = new KeybindDialogViewModel(fakeWorker, @"C:\backups", loc);
        await keybindVm.ReadAsync();
        TestAssert.True(!await keybindVm.ApplyAsync() && keybindVm.HasError && !keybindVm.CanEdit,
            "No editable draft is available when the initial read fails.");
        var initialControls = new ForgeControlState("original", "z", "n");
        fakeWorker.Handler = (req, _, _) => Task.FromResult(new WorkerJobReply(req.JobId, Ok: true, WgsSave: listResult with
        {
            ControlsState = initialControls,
        }));
        await keybindVm.ReadAsync();
        TestAssert.True(keybindVm.CanEdit && keybindVm.SquadCommandDisplay == "Z" && keybindVm.SpartanScanDisplay == "N",
            "The displayed keys come from the native profile.");
        keybindVm.RestoreDefaultsCommand.Execute(null);
        TestAssert.True(keybindVm.SquadCommandDisplay == "X" && keybindVm.SpartanScanDisplay == "C" && !keybindVm.Saved,
            "Restore stages both default keys without writing.");
        keybindVm.IsForgeRunning = true;
        TestAssert.True(!keybindVm.CanEdit && !await keybindVm.ApplyAsync(),
            "Running Forge makes the saved profile read-only.");
        keybindVm.IsForgeRunning = false;
        await keybindVm.ReadAsync();
        keybindVm.SquadCommandKey = "u";
        var readback = new ForgeControlState("updated", "u", "n");
        fakeWorker.Handler = (req, _, _) =>
        {
            TestAssert.Equal(new ForgeControlEdit("original", SquadCommandKey: "u"), req.WgsSave?.Controls,
                "The edit uses the native revision and touches only the changed target.");
            return Task.FromResult(new WorkerJobReply(req.JobId, Ok: true, WgsSave: listResult with
            {
                ControlsState = readback,
                ControlsWrite = new("profile", "blob", "", true, "sha", State: readback),
            }));
        };
        TestAssert.True(await keybindVm.ApplyAsync() && keybindVm.Saved && keybindVm.SquadCommandDisplay == "U",
            "Successful application projects the persisted readback.");

        var committedOverwrites = 0;
        var conflictReadback = new ForgeControlState("overwritten", "z", "e");
        fakeWorker.Handler = (req, _, _) =>
        {
            if (req.WgsSave?.Action == WgsSaveAction.ControlsRead)
                return Task.FromResult(new WorkerJobReply(req.JobId, true, WgsSave: listResult with { ControlsState = initialControls }));
            var edit = req.WgsSave?.Controls;
            TestAssert.True(edit is { Revision: "original", SpartanScanKey: "e" }, "Conflict confirmation keeps the original edit.");
            if (edit!.Overwrite) ++committedOverwrites;
            var write = edit.Overwrite
                ? new ForgeControlWriteSummary("profile", "blob", "", true, "sha", State: conflictReadback)
                : new ForgeControlWriteSummary("profile", "blob", "", false, "sha", State: initialControls,
                    Conflicts: [new("e", "melee_attack"), new("e", "interact")]);
            return Task.FromResult(new WorkerJobReply(req.JobId, true, WgsSave: listResult with
            {
                ControlsState = write.State,
                ControlsWrite = write,
            }));
        };

        async Task AwaitDialogAsync(DialogKind kind, Action transition)
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDialogChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(DialogHostViewModel.IsOpen) && shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == kind)
                    next.TrySetResult();
            }
            shell.DialogHost.PropertyChanged += OnDialogChanged;
            try
            {
                transition();
                await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { shell.DialogHost.PropertyChanged -= OnDialogChanged; }
        }

        var editing = launchVm.OpenKeybindDialogAsync();
        var editor = (KeybindDialogViewModel)shell.DialogHost.ContentViewModel!;
        editor.SpartanScanKey = "e";
        await AwaitDialogAsync(DialogKind.Confirm, () => _ = shell.DialogHost.ChoosePrimaryAsync());
        TestAssert.True(shell.DialogHost.Message!.Contains("Melee", StringComparison.Ordinal) &&
            shell.DialogHost.Message.Contains("Interact", StringComparison.Ordinal), "All occupants appear together.");
        await AwaitDialogAsync(DialogKind.Custom, shell.DialogHost.ChooseCancel);
        TestAssert.True(committedOverwrites == 0 && ReferenceEquals(editor, shell.DialogHost.ContentViewModel) &&
            editor.SpartanScanDisplay == "E", "Cancelling overwrite returns to the same draft without committing.");
        await AwaitDialogAsync(DialogKind.Confirm, () => _ = shell.DialogHost.ChoosePrimaryAsync());
        await shell.DialogHost.ChoosePrimaryAsync();
        await editing.WaitAsync(TimeSpan.FromSeconds(5));
        TestAssert.True(committedOverwrites == 1 && editor.Saved, "Explicit overwrite saves once and applies the readback.");

        // 6. ConversionWorkerClient.RunningChanged refreshes Launch & Co-op CanExecute (#19)
        var readyEnv = new ForgeEnvironmentStatus(
            new GamePackageStatus(PackageAvailability.Ready, "Forge"),
            new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
            new CampaignBundleStatus(true, @"C:\pc-cache"),
            new DsRuntimeQuickStatus(true, @"C:\ds-cache", DsRuntimeKind.Overlay),
            null);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(13, "Detached") with { Environment = readyEnv },
            ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

        coopVm.AdvertisedTcpEndpoint = "127.0.0.1:1343";
        coopVm.JoinInviteUri = NetworkingSuite.Invite(DateTimeOffset.UtcNow);
        TestAssert.True(launchVm.StartCampaignCommand.CanExecute(null), "StartCampaign should be enabled when worker is idle");
        TestAssert.True(coopVm.CreateRoomCommand.CanExecute(null), "CreateRoom should be enabled when worker is idle");
        TestAssert.True(coopVm.JoinStagingCommand.CanExecute(null), "JoinStaging should be enabled when worker is idle");

        var launchCanExecNotified = 0;
        var coopCreateNotified = 0;
        var coopJoinNotified = 0;
        launchVm.StartCampaignCommand.CanExecuteChanged += (_, _) => launchCanExecNotified++;
        coopVm.CreateRoomCommand.CanExecuteChanged += (_, _) => coopCreateNotified++;
        coopVm.JoinStagingCommand.CanExecuteChanged += (_, _) => coopJoinNotified++;

        fakeWorker.IsRunning = true;
        TestAssert.True(launchCanExecNotified > 0 && coopCreateNotified > 0 && coopJoinNotified > 0,
            "RunningChanged(true) must notify Launch and Co-op command CanExecuteChanged");
        TestAssert.True(!launchVm.StartCampaignCommand.CanExecute(null) &&
                        !coopVm.CreateRoomCommand.CanExecute(null) &&
                        !coopVm.JoinStagingCommand.CanExecute(null),
            "Launch and Co-op commands must disable while worker is running");

        fakeWorker.IsRunning = false;
        TestAssert.True(launchVm.StartCampaignCommand.CanExecute(null) &&
                        coopVm.CreateRoomCommand.CanExecute(null) &&
                        coopVm.JoinStagingCommand.CanExecute(null),
            "Launch and Co-op commands must re-enable when worker stops");

        // 7. KickSeatAsync snapshots target before confirm so seat replacement cannot kick the wrong player (#17)
        var roomId = Guid.NewGuid();
        var seat0 = MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true);
        var originalGuest = MakeSeat(1, leader: false, tcp: true, udp: true, bundle: true, name: "BlueTwo", xuid: 2533274800001111ul);
        var replacementGuest = MakeSeat(1, leader: false, tcp: true, udp: true, bundle: true, name: "RedThree", xuid: 2533274800002222ul);
        var originalRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: true, blockReason: null, [seat0, originalGuest]);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(14, "OpenLobby", originalRoom, localSeatSlot: 0),
            ChannelLinkState.Connected, MakeHost(14, "RoomOpen", originalRoom),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

        var kickCountBefore = supervisor.Requests.Count(r => r.Request.Command == ControlCommands.KickMember);
        var kickTask = coopVm.Seats[1].KickCommand.ExecuteAsync(null);
        TestAssert.True(shell.DialogHost.IsOpen, "Kick confirmation dialog must open");

        var replacedRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: true, blockReason: null, [seat0, replacementGuest]);
        supervisor.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(15, "OpenLobby", replacedRoom, localSeatSlot: 0),
            ChannelLinkState.Connected, MakeHost(15, "RoomOpen", replacedRoom),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

        await shell.DialogHost.ChoosePrimaryAsync();
        await kickTask;
        TestAssert.Equal(kickCountBefore, supervisor.Requests.Count(r => r.Request.Command == ControlCommands.KickMember),
            "KickSeatAsync must abort when seat occupant changed while confirmation dialog was open");
    }

    private static async Task LiveIssuesFiveFixRegressions()
    {
        var loc = new Loc { Language = AppLanguage.EnUs };

        // 1. Idle window close shuts down BOTH Host and Agent NexusProbe; conversion-only cancel-and-exit also stops idle daemons
        var idleSup = new FakeBackendSupervisor();
        idleSup.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(1, "SoloReady") with { AttachedForgePid = 4242 },
            ChannelLinkState.Connected, MakeHost(1, "LocalStandby"),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        using (var idleShell = new ShellViewModel(idleSup, new InMemorySettingsStore(), localization: loc))
        {
            idleSup.FailCommand = ControlCommands.Shutdown;
            TestAssert.True(!await idleShell.HandleWindowCloseRequestAsync() && !idleShell.IsCloseApproved,
                "Close remains retryable when idle shutdown does not complete.");
            idleSup.FailCommand = null;
            idleSup.Requests.Clear();
            var closed = await idleShell.HandleWindowCloseRequestAsync();
            TestAssert.True(closed && idleShell.IsCloseApproved, "Idle window close must approve immediately");
            TestAssert.True(idleSup.Requests.Any(r => r.Role == DaemonRole.Host && r.Request.Command == ControlCommands.Shutdown),
                "Idle window close must send Shutdown to idle Host");
            TestAssert.True(idleSup.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.Shutdown),
                "Idle window close must send Shutdown to idle Agent");
        }

        var convCloseSup = new FakeBackendSupervisor();
        convCloseSup.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(1, "Detached"),
            ChannelLinkState.Connected, MakeHost(1, "LocalStandby"),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
        var runningWorker = new FakeWorkerClient { IsRunning = true };
        using (var convShell = new ShellViewModel(convCloseSup, new InMemorySettingsStore(), workerClient: runningWorker, localization: loc))
        {
            var convCloseTask = convShell.HandleWindowCloseRequestAsync();
            TestAssert.True(convShell.DialogHost.IsOpen && !convShell.DialogHost.HasSecondaryButton,
                "Conversion-only close must prompt cancel-and-exit without KeepBackground");
            await convShell.DialogHost.ChoosePrimaryAsync();
            TestAssert.True(await convCloseTask, "Confirming conversion-only close must approve close");
            TestAssert.True(convCloseSup.Requests.Any(r => r.Role == DaemonRole.Host && r.Request.Command == ControlCommands.Shutdown),
                "Conversion-only close must shut down idle Host");
            TestAssert.True(convCloseSup.Requests.Any(r => r.Role == DaemonRole.Agent && r.Request.Command == ControlCommands.Shutdown),
                "Conversion-only close must shut down idle Agent");
        }

        // 2. ErrorMapper maps CACHE_OWNER_MISSING & CACHE_PATH_MISSING to CacheNotReady
        foreach (var missingCode in new[] { "CACHE_OWNER_MISSING", "CACHE_PATH_MISSING" })
        {
            var mapped = ErrorMapper.Map(missingCode, "not ready", localization: loc);
            TestAssert.Equal(loc["Error.CacheNotReady.Title"], mapped.Title, $"{missingCode} must map to CacheNotReady.Title");
            TestAssert.Equal(ErrorSuggestedActionKind.OpenResources, mapped.SuggestedActionKind, $"{missingCode} must suggest OpenResources");
        }

        // 3. DeepVerifyAsync skips unbuilt targets, stops on PC fail/cancel, detects on-disk DS manifest kind, and expands FunctionArea
        var tempRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-ui-5fix-{Guid.NewGuid():N}");
        var x1Dir = Path.Combine(tempRoot, "x1-source");
        var pcDir = Path.Combine(tempRoot, "pc-cache");
        var dsDir = Path.Combine(tempRoot, "ds-output");
        var dsInsidePc = Path.Combine(pcDir, "ds-overlay");
        Directory.CreateDirectory(x1Dir);
        Directory.CreateDirectory(pcDir);
        Directory.CreateDirectory(dsDir);
        Directory.CreateDirectory(dsInsidePc);

        try
        {
            var worker = new FakeWorkerClient();
            var verifyCalls = new List<WorkerVerifyCacheRequest>();
            var buildOverlayCalls = new List<WorkerBuildDsRequest>();
            worker.Handler = (req, _, _) =>
            {
                if (req.Command == WorkerCommands.VerifyCache && req.VerifyCache is { } v)
                    verifyCalls.Add(v);
                if (req.Command == WorkerCommands.BuildDsOverlay && req.BuildDs is { } b)
                    buildOverlayCalls.Add(b);
                return Task.FromResult(new WorkerJobReply(req.JobId, Ok: true));
            };

            var sup = new FakeBackendSupervisor();
            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                ConverterPathsDraft = new ConverterPathsDraft(
                    X1SourcePath: x1Dir,
                    PcCacheOutputPath: pcDir,
                    DsOutputPath: dsDir,
                    DsMode: DsRuntimeKind.Overlay),
            });
            using var shell = new ShellViewModel(sup, settings, workerClient: worker, localization: loc);
            shell.RegisterAllPages();
            var convVm = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;

            TestAssert.Equal(loc["Converter.Status.SourceExists"], convVm.SourceStatusDetail,
                "An existing empty source directory must not claim validated assets");
            TestAssert.Equal(loc["Converter.Status.Available"], convVm.SourceAvailability,
                "Source availability retains the directory check, not full asset validation.");

            // Unbuilt targets -> info snackbar, zero worker calls
            await convVm.DeepVerifyCommand.ExecuteAsync(null);
            TestAssert.Equal(0, verifyCalls.Count, "DeepVerifyAsync must not invoke worker when neither PC nor DS exists on disk");
            TestAssert.True(shell.Snackbar.IsVisible, "DeepVerifyAsync must surface info snackbar when nothing is built");

            // Create PC marker + standalone DS manifest (while UI DsMode is Overlay!)
            File.WriteAllText(Path.Combine(pcDir, "playable.json"), "{}");
            File.WriteAllText(Path.Combine(dsDir, "runtime-manifest.json"), "{}");

            // PC failure stops immediately -> DS verify MUST NOT run
            worker.Handler = (req, _, _) =>
            {
                if (req.VerifyCache is { } v)
                    verifyCalls.Add(v);
                return Task.FromResult(new WorkerJobReply(req.JobId, Ok: false, Cancelled: true,
                    Error: new ControlError("OPERATION_CANCELLED", "Cancelled")));
            };
            shell.FunctionArea.Collapse();
            await convVm.DeepVerifyCommand.ExecuteAsync(null);
            TestAssert.Equal(1, verifyCalls.Count, "DeepVerifyAsync must stop immediately after PC cancel/fail without cascading to DS");
            TestAssert.Equal(WorkerVerifyKind.PcCampaign, verifyCalls[0].Kind, "First verify call must be PcCampaign");
            TestAssert.True(shell.FunctionArea.IsExpanded, "Starting converter worker job must expand FunctionArea");

            // Both succeed -> DS verify uses actual on-disk runtime-manifest.json (DsStandalone) despite DsMode=Overlay
            verifyCalls.Clear();
            worker.Handler = (req, _, _) =>
            {
                if (req.VerifyCache is { } v)
                    verifyCalls.Add(v);
                if (req.BuildDs is { } b)
                    buildOverlayCalls.Add(b);
                return Task.FromResult(new WorkerJobReply(req.JobId, Ok: true));
            };
            await convVm.DeepVerifyCommand.ExecuteAsync(null);
            TestAssert.Equal(2, verifyCalls.Count, "DeepVerifyAsync must verify both PC and DS when both exist");
            TestAssert.Equal(WorkerVerifyKind.DsStandalone, verifyCalls[1].Kind,
                "DeepVerifyAsync must detect actual on-disk DS manifest kind instead of guessing from DsMode toggle");

            // 4. CoopViewModel responsive blank-endpoint click -> inline error + warning snackbar + loopback auto-fill
            while (shell.Snackbar.IsVisible)
                shell.Snackbar.Dismiss();
            var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;
            shell.Navigate(NavSection.Coop);
            coopVm.UseLoopbackListenOnly = false;
            coopVm.AdvertisedTcpEndpoint = "";
            TestAssert.True(coopVm.CreateRoomCommand.CanExecute(null),
                "CreateRoomCommand must remain clickable when idle so blank endpoint gives visible feedback");
            var startHostBeforeBlank = sup.Requests.Count(r => r.Request.Command == ControlCommands.StartHost);
            await coopVm.CreateRoomCommand.ExecuteAsync(null);
            TestAssert.Equal(startHostBeforeBlank, sup.Requests.Count(r => r.Request.Command == ControlCommands.StartHost),
                "Blank non-loopback endpoint must not dispatch StartHost");
            TestAssert.Equal(loc["Coop.Disabled.EndpointRequired"], coopVm.NetworkValidationError,
                "Clicking CreateRoom with blank endpoint must set inline NetworkValidationError");
            TestAssert.True(shell.Snackbar.IsVisible && shell.Snackbar.IsWarning &&
                            shell.Snackbar.Message == loc["Coop.Disabled.EndpointRequired"],
                "Clicking CreateRoom with blank endpoint must surface warning Snackbar");
            TestAssert.Equal(loc["Coop.Disabled.EndpointRequired"], shell.FunctionArea.PrimaryActionDisabledReason,
                "FunctionArea must project validation reason");

            // Loopback-only listen with blank endpoint auto-fills 127.0.0.1:<port> and creates room immediately
            coopVm.HostMode = CoopHostMode.LocalHostLeader;
            coopVm.UseLoopbackListenOnly = true;
            coopVm.AdvertisedTcpEndpoint = "";
            await coopVm.CreateRoomCommand.ExecuteAsync(null);
            TestAssert.Equal("127.0.0.1:1343", coopVm.AdvertisedTcpEndpoint,
                "Loopback-only CreateRoom with blank endpoint must auto-fill 127.0.0.1:1343");
            TestAssert.Equal(startHostBeforeBlank + 1, sup.Requests.Count(r => r.Request.Command == ControlCommands.StartHost),
                "Loopback auto-fill must immediately dispatch StartHost");

            worker.IsRunning = true;
            TestAssert.True(!coopVm.CreateRoomCommand.CanExecute(null), "Running worker must disable CreateRoomCommand");
            TestAssert.Equal(loc["Error.WorkerBusy.Title"], coopVm.CreateRoomDisabledReason,
                "Running conversion worker must surface WorkerBusy disabled reason");
            worker.IsRunning = false;

            coopVm.HostMode = CoopHostMode.LocalHostLeader;
            coopVm.ListenAddress = "192.168.1.50";
            coopVm.AdvertisedTcpEndpoint = "192.168.1.10:1343";
            var startHostBefore = sup.Requests.Count(r => r.Request.Command == ControlCommands.StartHost);
            await coopVm.CreateRoomCommand.ExecuteAsync(null);
            TestAssert.Equal(startHostBefore, sup.Requests.Count(r => r.Request.Command == ControlCommands.StartHost),
                "LocalHostLeader with non-loopback ListenAddress must abort before StartHost");
            TestAssert.Equal(loc["Coop.Validation.LocalLeaderLoopbackListen"], coopVm.NetworkValidationError,
                "LocalHostLeader loopback guard must set localized validation error");

            // 5. StartBuildDsAsync destructive confirm + safety pre-checks (refuse pcRoot & PC subtrees, allow pcRoot\ds-overlay)
            shell.Navigate(NavSection.Resources);
            convVm.DsMode = DsRuntimeKind.Overlay;

            // Refuse pcCacheRoot and PC-owned subtrees without prompting
            foreach (var badDsPath in new[] { pcDir, Path.Combine(pcDir, "campaign"), Path.Combine(pcDir, "runtime", "inputs") })
            {
                convVm.DsOutputPath = badDsPath;
                await convVm.StartBuildDsCommand.ExecuteAsync(null);
                TestAssert.True(!shell.DialogHost.IsOpen, $"Unsafe DS output '{badDsPath}' must be rejected before confirm prompt");
                TestAssert.Equal("DS_OUTPUT_NOT_MANAGED", shell.FunctionArea.ErrorCode,
                    $"Unsafe DS output '{badDsPath}' must surface DS_OUTPUT_NOT_MANAGED");
            }

            // Unknown files coexist with a fresh build. Only known artifact names require confirmation.
            var sentinel = Path.Combine(dsInsidePc, "user-note.txt");
            File.WriteAllText(sentinel, "keep");
            convVm.DsOutputPath = dsInsidePc;
            worker.Handler = (req, _, _) =>
            {
                if (req.BuildDs is { } build)
                    buildOverlayCalls.Add(build);
                return Task.FromResult(new WorkerJobReply(req.JobId, Ok: true));
            };
            await convVm.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.True(buildOverlayCalls is [{ AllowReplace: false }] && !shell.DialogHost.IsOpen &&
                File.ReadAllText(sentinel) == "keep", "A fresh build may share a directory with unknown files.");
            buildOverlayCalls.Clear();

            File.WriteAllText(Path.Combine(dsInsidePc, "ds-overlay-manifest.json"), "{}");
            var cancelBuildTask = convVm.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.Confirm,
                "Verified replacement opens confirmation dialog");
            shell.DialogHost.ChooseCancel();
            await cancelBuildTask;
            TestAssert.Equal(0, buildOverlayCalls.Count, "Cancelling rebuild confirmation must not start worker");

            // Confirm -> sends AllowReplace: true
            var confirmBuildTask = convVm.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.True(shell.DialogHost.IsOpen && shell.DialogHost.ActiveKind == DialogKind.Confirm,
                "Second attempt on non-empty DS output must reopen confirmation dialog");
            await shell.DialogHost.ChoosePrimaryAsync();
            await confirmBuildTask;
            TestAssert.Equal(1, buildOverlayCalls.Count, "Confirming rebuild must invoke BuildDsOverlayAsync");
            TestAssert.True(buildOverlayCalls[0].AllowReplace,
                "Confirmed DS rebuild must pass AllowReplace=true");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task StandaloneOptionalLocalDs_AndHostLateJoinCloseRoomWiring()
    {
        var loc = new Loc { Language = AppLanguage.EnUs };
        var tempRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-ui-localds-{Guid.NewGuid():N}");
        var x1Dir = Path.Combine(tempRoot, "x1");
        var dsDir = Path.Combine(tempRoot, "ds-standalone");
        Directory.CreateDirectory(x1Dir);
        Directory.CreateDirectory(dsDir);

        try
        {
            var standaloneCalls = new List<WorkerBuildDsRequest>();
            var worker = new FakeWorkerClient
            {
                Handler = (req, _, _) =>
                {
                    if (req.Command == WorkerCommands.BuildDsStandalone && req.BuildDs is { } standalone)
                        standaloneCalls.Add(standalone);
                    return Task.FromResult(new WorkerJobReply(req.JobId, Ok: true));
                },
            };
            var sup = new FakeBackendSupervisor();
            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                ConverterPathsDraft = new ConverterPathsDraft(
                    X1SourcePath: x1Dir,
                    DsOutputPath: dsDir,
                    DsMode: DsRuntimeKind.Standalone),
            });
            using var shell = new ShellViewModel(sup, settings, workerClient: worker, localization: loc);
            shell.RegisterAllPages();

            var convVm = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;
            var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;

            TestAssert.True(convVm.StartBuildDsCommand.CanExecute(null),
                "Standalone generation is available without an installed or unpacked LocalDS.");
            await convVm.StartBuildDsCommand.ExecuteAsync(null);
            var request = standaloneCalls.Single();
            TestAssert.Equal(x1Dir, request.X1Root, "Standalone sends the X1 source.");
            TestAssert.Equal(dsDir, request.OutputRoot, "Standalone sends the generation output.");
            TestAssert.True(request.DsRoot is null, "An unchecked Standalone does not copy server binaries.");
            TestAssert.Equal(OverlayProgramSource.StorePackage,
                LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current).OverlayProgramSource,
                "An empty dedicated server directory selects the Store package.");
            TestAssert.Equal(loc["Converter.Mode.StandaloneHint"], convVm.DsEstimatedSize, "Slim capacity hint.");

            var dedicatedRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "dedicated")).FullName;
            coopVm.Server.OverlayUnpackedProgramRoot = dedicatedRoot;
            var serverSelection = LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current);
            var environmentRequest = LauncherEnvironmentRequestBuilder.Build(settings.Current);
            TestAssert.Equal(OverlayProgramSource.UnpackedDirectory, serverSelection.OverlayProgramSource,
                "A configured directory selects external Win32.");
            TestAssert.Equal(serverSelection.OverlayProgramSource, environmentRequest.OverlayProgramSource,
                "Runtime checks use the same source as launching.");
            TestAssert.Equal(dedicatedRoot, environmentRequest.OverlayUnpackedProgramRoot, "Runtime checks use the configured directory.");
            coopVm.Server.SelectProgramSource(OverlayProgramSource.UnpackedDirectory);
            TestAssert.Equal(dedicatedRoot, coopVm.Server.RuntimeUnpackedProgramRoot,
                "The Win32 field defaults to the directory configured for generation.");
            var runtimeOverride = Directory.CreateDirectory(Path.Combine(tempRoot, "runtime-program")).FullName;
            coopVm.Server.RuntimeUnpackedProgramRoot = runtimeOverride;
            TestAssert.Equal(runtimeOverride, LauncherEnvironmentRequestBuilder.Build(settings.Current).OverlayUnpackedProgramRoot,
                "An explicit runtime override is submitted by the environment check.");
            TestAssert.Equal(runtimeOverride, LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current).OverlayUnpackedProgramRoot,
                "An explicit runtime override is submitted for boot and room creation.");
            coopVm.Server.SelectProgramSource(OverlayProgramSource.StorePackage);
            var storeSelection = LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current);
            TestAssert.Equal(OverlayProgramSource.StorePackage, storeSelection.OverlayProgramSource,
                "An explicit Store selection takes effect even with an unpacked directory saved.");
            TestAssert.True(storeSelection.OverlayUnpackedProgramRoot is null &&
                coopVm.Server.RuntimeUnpackedProgramRoot == runtimeOverride,
                "The Store request omits the unpacked path and preserves it in the settings.");
            convVm.IncludeDedicatedServer = true;
            await convVm.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.Equal(dedicatedRoot, standaloneCalls.Last().DsRoot,
                "Bundling continues to use the generation directory while the runtime is set to Store.");
            coopVm.Server.SelectProgramSource(OverlayProgramSource.UnpackedDirectory);
            coopVm.Server.ClearRuntimeUnpackedProgramRoot();
            TestAssert.Equal(dedicatedRoot, LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current).OverlayUnpackedProgramRoot,
                "Clearing the runtime override resumes using the generation directory.");
            TestAssert.Equal(loc["Converter.Mode.StandaloneBuiltInHint"], convVm.DsEstimatedSize, "Full capacity hint.");

            // 3. CoopViewModel ShowJoinSquadButton uses CloseRoomCommand for IsHostOwner and surfaces UDP disabled reason
            shell.Navigate(NavSection.Coop);
            var roomId = Guid.NewGuid();
            var hostStagedUnverified = MakeSeat(0, leader: true, tcp: true, udp: false, bundle: true);
            var guestInLobby = MakeSeat(1, leader: false, tcp: true, udp: true, bundle: true, name: "BlueTwo") with
            {
                Lifecycle = CoopSeatLifecycle.InCoreLobby,
            };
            var lobbyRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: false, blockReason: null, [hostStagedUnverified, guestInLobby]);

            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(10, "OpenLobby", lobbyRoom, localSeatSlot: 0),
                ChannelLinkState.Connected, MakeHost(10, "RoomOpen", lobbyRoom),
                HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

            TestAssert.True(coopVm.IsHostOwner && coopVm.ShowJoinSquadButton,
                "Host owner in OpenLobby/Staged must show JoinLeaderSquadButton");
            TestAssert.True(ReferenceEquals(shell.FunctionArea.PrimaryActionCommand, coopVm.JoinLeaderSquadCommand),
                "ShowJoinSquadButton primary command must be JoinLeaderSquadCommand");
            TestAssert.True(!coopVm.JoinLeaderSquadCommand.CanExecute(null),
                "JoinLeaderSquadCommand must be disabled when LocalSeatUdpVerified is false");
            TestAssert.Equal(loc["Coop.Join.WaitingUdp"], shell.FunctionArea.PrimaryActionDisabledReason,
                "ShowJoinSquadButton must surface Coop.Join.WaitingUdp when LocalSeatUdpVerified is false");
            TestAssert.True(ReferenceEquals(shell.FunctionArea.SecondarySlot1.Command, coopVm.CloseRoomCommand) &&
                            shell.FunctionArea.SecondarySlot1.IsDestructive,
                "Host owner in ShowJoinSquadButton must bind CloseRoomCommand (not LeaveRoomCommand)");

            // Verified UDP unlocks JoinLeaderSquadCommand and clears disabled reason
            var lobbyRoomVerified = lobbyRoom with { Seats = [hostStagedUnverified with { UdpVerified = true }, guestInLobby] };
            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(11, "OpenLobby", lobbyRoomVerified, localSeatSlot: 0),
                ChannelLinkState.Connected, MakeHost(11, "RoomOpen", lobbyRoomVerified),
                HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
            TestAssert.True(coopVm.JoinLeaderSquadCommand.CanExecute(null) && shell.FunctionArea.PrimaryActionDisabledReason is null,
                "Verified UDP must unlock JoinLeaderSquadCommand and clear disabled reason");

            // Non-host guest in ShowJoinSquadButton still binds LeaveRoomCommand
            var guestRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: true, blockReason: null,
                [hostStagedUnverified with { Lifecycle = CoopSeatLifecycle.InCoreLobby, UdpVerified = true },
                 guestInLobby with { Lifecycle = CoopSeatLifecycle.Staged, UdpVerified = true }]);
            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(12, "OpenLobby", guestRoom, localSeatSlot: 1),
                ChannelLinkState.Detached, null,
                HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));
            TestAssert.True(!coopVm.IsHostOwner && coopVm.ShowJoinSquadButton, "Guest staged during OpenLobby shows JoinSquadButton");
            TestAssert.True(ReferenceEquals(shell.FunctionArea.SecondarySlot1.Command, coopVm.LeaveRoomCommand),
                "Guest in ShowJoinSquadButton must still bind LeaveRoomCommand");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void UiPolishFourItems_HostInviteBarAndShellInstallStatus()
    {
        var sup = new FakeBackendSupervisor();
        using var settings = new InMemorySettingsStore();
        var loc = new Loc { Language = AppLanguage.ZhCn };
        var clipboard = new InMemoryClipboard();
        using var shell = new ShellViewModel(sup, settings, clipboard: clipboard, localization: loc);
        using var server = new ServerRuntimeViewModel(sup, settings, shell.FunctionArea, shell.Snackbar, loc);
        var coop = new CoopViewModel(
            sup, settings, shell.DialogService, clipboard, shell.FunctionArea, shell.Snackbar, shell.Navigate, server, loc);
        shell.RegisterPageViewModel(NavSection.Coop, coop);

        // 1. Bug #1: Room creation must notify ShowHostInviteBar=true when ActiveRoom transitions null -> active
        var observedShowInviteBarValues = new List<bool>();
        coop.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CoopViewModel.ShowHostInviteBar))
                observedShowInviteBarValues.Add(coop.ShowHostInviteBar);
        };

        TestAssert.True(!coop.ShowHostInviteBar, "ShowHostInviteBar must start false before creating room");

        var roomId = Guid.NewGuid();
        var leaderSeat = MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true);
        var openRoom = BuildRoom(roomId, CoopRoomPhase.OpenLobby, leaderLobbyReady: false, blockReason: null, [leaderSeat]);

        sup.Publish(new WorkspaceSnapshot(
            ChannelLinkState.Connected, MakeAgent(1, "OpenLobby", openRoom, localSeatSlot: 0),
            ChannelLinkState.Connected, MakeHost(1, "RoomOpen", openRoom),
            HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

        TestAssert.True(observedShowInviteBarValues.Contains(true),
            "ActiveRoom transition must raise PropertyChanged(ShowHostInviteBar) while ShowHostInviteBar evaluates true");
        TestAssert.True(coop.ShowHostInviteBar, "ShowHostInviteBar must be true immediately after creating room");
        TestAssert.Equal("asarnexus://join/preview", coop.ActiveInviteUri, "ActiveInviteUri must fall back to projectedRoom.ActiveInviteUri");
        TestAssert.True(coop.CopyInviteCommand.CanExecute(null), "CopyInviteCommand must be enabled in OpenLobby");
        TestAssert.True(coop.RotateInviteCommand.CanExecute(null), "RotateInviteCommand must be enabled in OpenLobby");

        // Invite bar stays visible and actionable across OpenLobby (ready) & PreparingMatch (and tracks rotated host URI)
        foreach (var (phase, ready, tag) in new[] { (CoopRoomPhase.OpenLobby, true, "Ready"), (CoopRoomPhase.PreparingMatch, false, "Prep") })
        {
            var phaseRoom = openRoom with { Phase = phase, LeaderLobbyReady = ready };
            var hostWithRotatedUri = MakeHost(2, "RoomOpen", phaseRoom) with { ActiveInviteUri = $"asarnexus://join/{tag}" };
            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected, MakeAgent(2, phase.ToString(), phaseRoom, localSeatSlot: 0),
                ChannelLinkState.Connected, hostWithRotatedUri,
                HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null));

            TestAssert.True(coop.ShowHostInviteBar, $"ShowHostInviteBar must remain true during {tag}");
            TestAssert.Equal($"asarnexus://join/{tag}", coop.ActiveInviteUri, $"ActiveInviteUri must track host URI during {tag}");
            TestAssert.True(coop.CopyInviteCommand.CanExecute(null), $"CopyInviteCommand must stay enabled during {tag}");
            TestAssert.True(coop.RotateInviteCommand.CanExecute(null), $"RotateInviteCommand must stay enabled during {tag}");
        }

        // 2. UI Optimization #1: Direct Forge + LocalDS install status properties on ShellViewModel
        TestAssert.True(shell.IsForgeStatusChecking && shell.IsLocalDsStatusChecking,
            "Null environment on connected/detached agent must report checking state");
        TestAssert.Equal(MaterialIconKind.ProgressClock, shell.ForgeInstallIcon, "Checking Forge icon must be ProgressClock");
        TestAssert.Equal(MaterialIconKind.ProgressClock, shell.LocalDsInstallIcon, "Checking LocalDS icon must be ProgressClock");
        TestAssert.Equal("检测中", shell.ForgeInstallStatusText, "ZhCn checking Forge text mismatch");
        TestAssert.Equal("检测中", shell.LocalDsInstallStatusText, "ZhCn checking LocalDS text mismatch");

        static WorkspaceSnapshot EnvPair(ulong rev, PackageAvailability forge, PackageAvailability localDs) =>
            new(ChannelLinkState.Connected,
                MakeAgent(rev, "SoloReady") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(forge, "Forge"),
                        new GamePackageStatus(localDs, "LocalDS"),
                        new CampaignBundleStatus(true, @"C:\cache"),
                        new DsRuntimeQuickStatus(false, null, null),
                        null),
                },
                ChannelLinkState.Detached, null, HasInFlightCommand: false, PendingIncomingInviteUri: null, BannerError: null);

        sup.Publish(EnvPair(10, PackageAvailability.Ready, PackageAvailability.Missing));
        TestAssert.True(shell.IsForgeInstalled && !shell.IsForgeStatusChecking && !shell.IsForgeMissing, "Forge Ready state");
        TestAssert.Equal(MaterialIconKind.CheckCircleOutline, shell.ForgeInstallIcon, "Ready Forge icon");
        TestAssert.Equal("已安装", shell.ForgeInstallStatusText, "ZhCn Ready Forge text");
        TestAssert.True(!shell.IsLocalDsInstalled && !shell.IsLocalDsStatusChecking && shell.IsLocalDsMissing, "LocalDS Missing state");
        TestAssert.Equal(MaterialIconKind.CloseCircleOutline, shell.LocalDsInstallIcon, "Missing LocalDS icon");
        TestAssert.Equal("未检测到", shell.LocalDsInstallStatusText, "ZhCn undetected LocalDS text");
        TestAssert.True(shell.EnvironmentStatusDetail.Contains(loc["Shell.Env.ItemLocalDsPackage"], StringComparison.Ordinal),
            "EnvironmentStatusDetail modal must include LocalDS package status line");

        sup.Publish(EnvPair(11, PackageAvailability.Missing, PackageAvailability.Ready));
        TestAssert.True(!shell.IsForgeInstalled && shell.IsForgeMissing, "Forge Missing state");
        TestAssert.Equal(MaterialIconKind.CloseCircleOutline, shell.ForgeInstallIcon, "Missing Forge icon");
        TestAssert.Equal("未检测到", shell.ForgeInstallStatusText, "ZhCn undetected Forge text");
        TestAssert.True(shell.EnvironmentStatusDetail.Contains($"{loc["Shell.Env.ItemForge"]}: {shell.ForgeInstallStatusText}", StringComparison.Ordinal),
            "Environment card and modal must agree");
        TestAssert.True(shell.IsLocalDsInstalled && !shell.IsLocalDsMissing, "LocalDS Ready state");
        TestAssert.Equal(MaterialIconKind.CheckCircleOutline, shell.LocalDsInstallIcon, "Ready LocalDS icon");
        TestAssert.Equal("已安装", shell.LocalDsInstallStatusText, "ZhCn Ready LocalDS text");

        var notifiedShellProps = new List<string?>();
        shell.PropertyChanged += (_, e) => notifiedShellProps.Add(e.PropertyName);
        loc.ToggleLanguage();
        TestAssert.Equal("Missing", shell.ForgeInstallStatusText, "EnUs Missing Forge text after language toggle");
        TestAssert.Equal("Installed", shell.LocalDsInstallStatusText, "EnUs Installed LocalDS text after language toggle");
        TestAssert.True(notifiedShellProps.Contains(nameof(ShellViewModel.ForgeInstallStatusText)) &&
                        notifiedShellProps.Contains(nameof(ShellViewModel.LocalDsInstallStatusText)),
            "LanguageChanged must refresh Forge and LocalDS install status texts");
    }

    private static AgentSnapshot MakeAgent(ulong rev, string phase, CoopRoomView? joinedRoom = null, bool cleanup = false, int? localSeatSlot = null) =>
        new("agent-test", 1, rev, 1000, phase, cleanup, 0, 0, 0, null, null, null, DateTimeOffset.UtcNow, JoinedRoom: joinedRoom, LocalSeatSlot: localSeatSlot);

    private static HostSnapshot MakeHost(ulong rev, string phase, CoopRoomView? room = null, bool cleanup = false) =>
        new("host-test", 1, rev, 1, 2000, phase, cleanup, null, null, room?.Seats.Count ?? 0, 0, null, DateTimeOffset.UtcNow, Room: room);

    private static CoopRoomView BuildRoom(Guid roomId, CoopRoomPhase phase, bool leaderLobbyReady, string? blockReason, CoopSeatView[] seats) =>
        new(roomId, 1, 1, phase, "frp.example.com:13431", "frp.example.com:23432", "asarnexus://join/preview",
            leaderLobbyReady, blockReason, seats, 1);

    private static async Task LocalDsRuntimeRepair_SettingsMigrationServerIsolationAndDedicatedMode()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asarnexus-ui-lds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var loc = new Loc { Language = AppLanguage.EnUs };

            // Converter build output and the server runtime selection remain independent.
            var v1Path = Path.Combine(tempDir, "settings-v1.json");
            File.WriteAllText(v1Path, """
                {
                  "schemaVersion": 1,
                  "converterPathsDraft": {
                    "pcCacheOutputPath": "C:\\legacy-pc",
                    "dsOutputPath": "C:\\legacy-ds"
                  }
                }
                """);
            using (var v1Store = new SettingsStore(v1Path, TimeSpan.FromMilliseconds(20)))
            {
                var loadedV1 = v1Store.Load();
                TestAssert.Equal(2, loadedV1.SchemaVersion, "Settings v1 upgrades schema version to 2 in memory.");
                TestAssert.Equal(string.Empty, loadedV1.CoopServerSettingsDraft.RuntimeRoot,
                    "Schema 1 -> 2 must NOT auto-copy DsOutputPath into CoopServerSettingsDraft.RuntimeRoot.");
                TestAssert.Equal(@"C:\legacy-ds", loadedV1.ConverterPathsDraft.DsOutputPath,
                    "Schema 1 -> 2 retains the Converter output selection.");
                TestAssert.True(v1Store.UnsupportedFutureSchemaVersion is null, "v1 is supported.");
            }

            // 2. Future schema > 2 stays read-only on disk and exposes defaults in memory.
            var v99Path = Path.Combine(tempDir, "settings-v99.json");
            const string futureJson = """{"schemaVersion":99,"language":"en-US","customFutureFlag":true}""";
            File.WriteAllText(v99Path, futureJson);
            using (var v99Store = new SettingsStore(v99Path, TimeSpan.FromMilliseconds(20)))
            {
                var loadedV99 = v99Store.Load();
                TestAssert.Equal(99, v99Store.UnsupportedFutureSchemaVersion, "Future schema version must be recorded.");
                TestAssert.Equal(2, loadedV99.SchemaVersion, "In-memory defaults remain schema 2.");
                v99Store.SaveImmediate(loadedV99 with { LastSeenAboutVersion = "9.9.9" });
                TestAssert.Equal(futureJson, File.ReadAllText(v99Path),
                    "Future schema file on disk must NEVER be overwritten.");
            }

            // 3. Server A vs Converter B isolation + UseBuiltDsForServer + stale query guard + Dedicated Host UX.
            var sup = new FakeBackendSupervisor();
            var firstServerQueryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstServerQuery = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var envCallIndex = 0;

            sup.RequestHandler = (role, req, _, _) =>
            {
                _ = role;
                if (req.Command == ControlCommands.QueryEnvironment)
                {
                    var call = Interlocked.Increment(ref envCallIndex);
                    if (req.Environment?.DsRuntimeRoot == @"C:\server-A" && call == 1)
                    {
                        firstServerQueryStarted.TrySetResult();
                        return releaseFirstServerQuery.Task;
                    }

                    return Task.FromResult(new ControlReply(
                        req.RequestId,
                        Ok: true,
                        Agent: MakeAgent(9, "Detached") with
                        {
                            Environment = new ForgeEnvironmentStatus(
                                new GamePackageStatus(PackageAvailability.Missing, "Forge"),
                                new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                                new CampaignBundleStatus(false, null),
                                new DsRuntimeQuickStatus(
                                    Ready: string.Equals(req.Environment?.DsRuntimeRoot, @"C:\server-A", StringComparison.OrdinalIgnoreCase),
                                    Root: req.Environment?.DsRuntimeRoot,
                                    Kind: DsRuntimeKind.Standalone),
                                null, DsQuery: req.Environment?.GetDsRuntimeQuery()),
                        }));
                }

                return Task.FromResult(new ControlReply(req.RequestId, Ok: true, LocalBootstrapSecret: "secret"));
            };

            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                CoopServerSettingsDraft = new CoopServerSettingsDraft(RuntimeRoot: @"C:\server-A"),
                ConverterPathsDraft = new ConverterPathsDraft(DsOutputPath: @"C:\converter-B"),
            });
            using var shell = new ShellViewModel(sup, settings, localization: loc);
            shell.RegisterAllPages();

            var coopVm = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;
            var convVm = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;

            // Dedicated Host hides local nickname & Join Room, and creates room without JoinCoopRoom
            coopVm.HostMode = CoopHostMode.DedicatedUnattended;
            TestAssert.True(!coopVm.IsLocalHostMode && coopVm.IsDedicatedMode, "Dedicated mode toggles IsLocalHostMode off.");
            coopVm.AdvertisedTcpEndpoint = "203.0.113.10:1343";
            await coopVm.CreateRoomCommand.ExecuteAsync(null);
            var startReq = sup.Requests.Last(r => r.Request.Command == ControlCommands.StartHost).Request;
            TestAssert.Equal(@"C:\server-A", startReq.RoomOptions?.DsRuntimeRoot,
                "CreateRoom must submit CoopServerSettingsDraft A even though Converter holds B.");
            TestAssert.True(startReq.RoomOptions?.LocalLeaderHosted == false, "Dedicated mode submits LocalLeaderHosted=false.");
            TestAssert.Equal(0, sup.Requests.Count(r => r.Request.Command == ControlCommands.JoinCoopRoom),
                "Dedicated Host creation must NOT invoke local JoinCoopRoom.");

            // Mismatched Converter env push for B must not clobber Server A readiness
            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected,
                MakeAgent(5, "Detached") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(PackageAvailability.Missing, "Forge"),
                        new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                        new CampaignBundleStatus(false, null),
                        new DsRuntimeQuickStatus(Ready: true, Root: @"C:\server-A", Kind: DsRuntimeKind.Standalone),
                        null, DsQuery: LauncherEnvironmentRequestBuilder.Build(settings.Current).GetDsRuntimeQuery()),
                },
                ChannelLinkState.Detached, null, false, null, null));
            TestAssert.True(coopVm.Server.IsDsRuntimeReady && coopVm.Server.ActiveDsRuntimeRoot == @"C:\server-A", "Server A projected ready.");

            sup.Publish(new WorkspaceSnapshot(
                ChannelLinkState.Connected,
                MakeAgent(6, "Detached") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(PackageAvailability.Missing, "Forge"),
                        new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                        new CampaignBundleStatus(false, null),
                        new DsRuntimeQuickStatus(Ready: false, Root: @"C:\converter-B", Kind: null),
                        null, DsQuery: LauncherEnvironmentRequestBuilder.Build(settings.Current,
                            dsRuntimeRootOverride: @"C:\converter-B").GetDsRuntimeQuery()),
                },
                ChannelLinkState.Detached, null, false, null, null));
            TestAssert.True(coopVm.Server.IsDsRuntimeReady && coopVm.Server.ActiveDsRuntimeRoot == @"C:\server-A",
                "Converter probe failure on B must NOT overwrite Coop Server A status.");

            // Out-of-order stale QueryEnvironment reply must NOT overwrite newer Server status
            var staleTask = coopVm.Server.RefreshServerEnvironmentCommand.ExecuteAsync(null);
            await firstServerQueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var oldQuery = LauncherEnvironmentRequestBuilder.Build(settings.Current).GetDsRuntimeQuery();
            var newSelectionReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coopVm.Server.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ServerRuntimeViewModel.IsDsRuntimeReady) && coopVm.Server.IsDsRuntimeReady)
                    newSelectionReady.TrySetResult();
            };
            coopVm.Server.OverlayUnpackedProgramRoot = @"C:\unpacked-v2";
            await newSelectionReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
            releaseFirstServerQuery.TrySetResult(new ControlReply(
                "stale",
                Ok: true,
                Agent: MakeAgent(10, "Detached") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(PackageAvailability.Missing, "Forge"),
                        new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                        new CampaignBundleStatus(false, null),
                        new DsRuntimeQuickStatus(Ready: false, Root: @"C:\server-A", ErrorCode: "DS_RUNTIME_MANIFEST_INVALID"),
                        null, DsQuery: oldQuery),
                }));
            await staleTask;
            TestAssert.True(coopVm.Server.IsDsRuntimeReady,
                "Stale out-of-order QueryEnvironment reply must NOT overwrite newer Server ready state.");

            // Explicit Converter "Use for this server" applies B -> ServerSettingsDraft
            convVm.DsOutputPath = @"C:\converter-B";
            sup.Publish(new WorkspaceSnapshot(ChannelLinkState.Connected,
                MakeAgent(11, "Detached") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(PackageAvailability.Missing, "Forge"),
                        new GamePackageStatus(PackageAvailability.Missing, "LocalDS"),
                        new CampaignBundleStatus(false, null),
                        new DsRuntimeQuickStatus(false, convVm.DsOutputPath, convVm.DsMode, ManifestSha256: "test-sha"),
                        null, DsQuery: LauncherEnvironmentRequestBuilder.Build(settings.Current,
                            dsRuntimeRootOverride: convVm.DsOutputPath, dsExpectedKind: convVm.DsMode).GetDsRuntimeQuery()),
                }, ChannelLinkState.Detached, null, false, null, null));
            convVm.UseBuiltDsForServerCommand.Execute(null);
            TestAssert.Equal(@"C:\converter-B", coopVm.Server.ServerRuntimeRoot,
                "UseBuiltDsForServer must explicitly transfer Converter DS output to CoopServerSettingsDraft.");
        }
        catch (NullReferenceException ex)
        {
            throw new InvalidOperationException($"NRE trace: {ex}", ex);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task PcReplacementConsentAndRetry()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-pc-replace-");
        try
        {
            var x1 = root.CreateSubdirectory("source").FullName;
            var output = root.CreateSubdirectory("cache").FullName;
            var loc = new Loc { Language = AppLanguage.EnUs };
            var dialog = new DialogHostViewModel(loc);
            var requests = new List<WorkerConvertPcRequest>();
            var worker = new FakeWorkerClient
            {
                Handler = (request, _, _) =>
                {
                    requests.Add(request.ConvertPc ?? throw new InvalidOperationException("Expected PC conversion"));
                    return Task.FromResult(new WorkerJobReply(request.JobId, Ok: false, Cancelled: true));
                },
            };
            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                ConverterPathsDraft = new ConverterPathsDraft(X1SourcePath: x1, PcCacheOutputPath: output),
            });
            using var resources = new ResourcesViewModel(worker, settingsStore: settings, localization: loc, dialogService: dialog);
            await resources.StartConvertPcAsync();
            TestAssert.True(requests.Count == 1 && !requests[0].AllowReplace && !dialog.IsOpen,
                "First conversion needs no confirmation.");

            File.WriteAllText(Path.Combine(output, "cache.json"), "{}");
            await resources.StartConvertPcAsync();
            TestAssert.True(requests.Count == 2 && !requests[1].AllowReplace && !dialog.IsOpen,
                "Unpublished partial work can retry without replacement.");

            var pointer = Path.Combine(output, "playable.json");
            File.WriteAllText(pointer, "old");
            var pending = resources.StartConvertPcAsync();
            TestAssert.True(dialog.IsOpen && dialog.IsPrimaryDestructive && requests.Count == 2,
                "Published resources require explicit confirmation.");
            dialog.ChooseCancel();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            TestAssert.True(requests.Count == 2 && File.ReadAllText(pointer) == "old" && !resources.IsJobRunning,
                "Declining replacement must not send a job or modify files.");

            pending = resources.StartConvertPcAsync();
            await dialog.ChoosePrimaryAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            TestAssert.True(requests.Count == 3 && requests[2].AllowReplace && !requests[2].KeepRebuildData,
                "Confirmed replacement sends the explicit full rebuild intent.");

            pending = resources.StartConvertPcAsync();
            resources.PcCacheOutputPath = root.CreateSubdirectory("other-cache").FullName;
            await dialog.ChoosePrimaryAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            TestAssert.True(requests.Count == 3 && !resources.IsJobRunning, "Changed path invalidates consent.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task R02U1_GeneratedRuntimeCannotMaskValidationFailureOrApplyCancelledReplacement()
    {
        var root = Directory.CreateTempSubdirectory("asarnexus-r02-u1-");
        try
        {
            var x1 = root.CreateSubdirectory("x1").FullName;
            var mount = Directory.CreateDirectory(Path.Combine(x1, "Mount")).FullName;
            var output = root.CreateSubdirectory("output").FullName;
            var manifest = Path.Combine(output, "ds-overlay-manifest.json");
            var loc = new Loc { Language = AppLanguage.EnUs };
            var dialog = new DialogHostViewModel(loc);
            var requests = new List<WorkerJobRequest>();
            var worker = new FakeWorkerClient
            {
                Handler = (request, _, _) =>
                {
                    requests.Add(request);
                    return Task.FromResult(request.Command switch
                    {
                        WorkerCommands.BuildDsOverlay => new WorkerJobReply(request.JobId, true, DsBuild:
                            new(DsRuntimeKind.Overlay, output, manifest, Path.Combine(output, "payload"), "test-sha", 1, 1, 10, 10, X1Root: mount)),
                        WorkerCommands.VerifyCache => new WorkerJobReply(request.JobId, false,
                            Error: new("DS_RUNTIME_MANIFEST_INVALID", "Validation rejected the generated manifest.")),
                        _ => throw new InvalidOperationException($"Unexpected Worker request: {request.Command}"),
                    });
                },
            };
            using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
            {
                ConverterPathsDraft = new ConverterPathsDraft(X1SourcePath: x1, DsOutputPath: output, DsMode: DsRuntimeKind.Overlay),
            });
            // Apply path-probe callbacks on the same thread as UI actions.
            var uiUpdates = new ConcurrentQueue<Action>();
            var functionArea = new FunctionAreaViewModel(loc);
            using var converter = new ResourcesViewModel(worker, settingsStore: settings, localization: loc,
                functionArea: functionArea, dispatchToUi: uiUpdates.Enqueue, dialogService: dialog);

            var beforeBuild = LauncherEnvironmentRequestBuilder.Build(settings.Current, dsRuntimeRootOverride: output,
                overlayX1SourceRootOverride: x1, dsExpectedKind: DsRuntimeKind.Overlay).GetDsRuntimeQuery();
            var oldReady = new ForgeEnvironmentStatus(new GamePackageStatus(PackageAvailability.Ready, "Forge"),
                new GamePackageStatus(PackageAvailability.Ready, "LocalDS"), new CampaignBundleStatus(false, null),
                new DsRuntimeQuickStatus(true, output, DsRuntimeKind.Overlay, ManifestSha256: "old-sha"), null, DsQuery: beforeBuild);
            var oldPush = new WorkspaceSnapshot(ChannelLinkState.Connected, MakeAgent(7, "Detached") with { Environment = oldReady },
                ChannelLinkState.Detached, null, false, null, null);
            converter.ApplyWorkspace(oldPush);
            TestAssert.True(converter.IsDsRuntimeReady, "The matching validation is initially visible.");

            await converter.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.True(!converter.IsDsRuntimeReady && converter.CanUseBuiltDsForServer,
                "A successful build retains the artifact identity and invalidates the old runtime readiness.");
            TestAssert.Equal(output, settings.Current.CoopServerSettingsDraft.RuntimeRoot,
                "A successful DS build automatically applies its output as the co-op runtime root.");
            TestAssert.Equal(x1, LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current).OverlayX1SourceRoot,
                "The submitted Overlay X1 root follows the Resources Halo 5 source instead of a separately stored copy.");
            await converter.DeepVerifyDsCommand.ExecuteAsync(null);
            TestAssert.True(!converter.IsDsRuntimeReady && functionArea.ErrorCode == "DS_RUNTIME_MANIFEST_INVALID",
                "A validator's failure is reported through the function area after a successful build.");
            converter.ApplyWorkspace(oldPush);
            TestAssert.True(!converter.IsDsRuntimeReady,
                "A delayed ready push for the same path cannot overwrite the failed validation of the replacement.");

            File.WriteAllText(manifest, "{}");
            var cancelledBuild = converter.StartBuildDsCommand.ExecuteAsync(null);
            TestAssert.True(dialog.IsOpen && dialog.IsPrimaryDestructive, "Replacement waits for explicit confirmation.");
            dialog.ChooseCancel();
            await cancelledBuild.WaitAsync(TimeSpan.FromSeconds(3));
            while (uiUpdates.TryDequeue(out var update))
                update();
            TestAssert.Equal(1, requests.Count(request => request.Command == WorkerCommands.BuildDsOverlay),
                "A declined confirmation cannot send a second build request.");
            TestAssert.True(!converter.IsJobRunning && !converter.IsDsRuntimeReady,
                "Declining replacement preserves the current validation state.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static CoopSeatView MakeSeat(int slot, bool leader, bool tcp, bool udp, bool bundle,
        string name = "Leader", ulong? xuid = null) =>
        new(slot, leader, name, xuid,
            leader ? PeerOriginKind.LocalControlStaged : PeerOriginKind.AuthenticatedRemotePeer,
            CoopSeatLifecycle.Staged, tcp, 8, udp, 12, bundle, false, false, false);

    private sealed class InMemoryClipboard : IClipboardService
    {
        public string? Text { get; private set; }
        public Task SetTextAsync(string text, CancellationToken ct = default) { Text = text; return Task.CompletedTask; }
        public Task<string?> GetTextAsync(CancellationToken ct = default) => Task.FromResult(Text);
    }

    private static async Task ResourcesServer_SharedOwnerX1FollowRoomLockAndBootGate()
    {
        var supervisor = new FakeBackendSupervisor();
        using var settings = new InMemorySettingsStore(LauncherSettings.CreateDefault() with
        {
            ConverterPathsDraft = new ConverterPathsDraft(X1SourcePath: @"C:\x1-a"),
            CoopServerSettingsDraft = new CoopServerSettingsDraft(RuntimeRoot: @"C:\server"),
        });
        var loc = new Loc { Language = AppLanguage.EnUs };
        var serverQueries = new List<ForgeEnvironmentRequest>();
        var bootGate = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.RequestHandler = (_, req, _, _) =>
        {
            if (req.Command == ControlCommands.RunDsBootAcceptance)
                return bootGate.Task;
            if (req.Environment is { DsExpectedKind: null } env)
            {
                lock (serverQueries) serverQueries.Add(env);
                return Task.FromResult(new ControlReply(req.RequestId, Ok: true, Agent: MakeAgent(3, "Detached") with
                {
                    Environment = new ForgeEnvironmentStatus(
                        new GamePackageStatus(PackageAvailability.Ready, "Forge"),
                        new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
                        new CampaignBundleStatus(false, null),
                        new DsRuntimeQuickStatus(true, @"C:\server", DsRuntimeKind.Overlay),
                        null, DsQuery: env.GetDsRuntimeQuery()),
                }));
            }
            return Task.FromResult(new ControlReply(req.RequestId, Ok: true));
        };
        using var shell = new ShellViewModel(supervisor, settings, localization: loc);
        shell.RegisterAllPages();
        var resources = (ResourcesViewModel)shell.GetPageViewModel(NavSection.Resources)!;
        var coop = (CoopViewModel)shell.GetPageViewModel(NavSection.Coop)!;
        var server = resources.Server!;
        TestAssert.True(ReferenceEquals(server, coop.Server), "Resources and Co-op share one server selection owner.");

        // 1. The Overlay X1 root follows the Resources Halo 5 source and re-probes the server selection.
        var reprobed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ServerRuntimeViewModel.IsDsRuntimeReady) && server.IsDsRuntimeReady)
                reprobed.TrySetResult();
        };
        resources.X1SourcePath = @"C:\x1-b";
        await reprobed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ForgeEnvironmentRequest lastQuery;
        lock (serverQueries) lastQuery = serverQueries[^1];
        TestAssert.Equal(@"C:\x1-b", lastQuery.OverlayX1SourceRoot, "Server re-probe carries the followed X1 root.");
        TestAssert.Equal(@"C:\x1-b", LauncherEnvironmentRequestBuilder.BuildServerSelection(settings.Current).OverlayX1SourceRoot,
            "CreateRoom/boot acceptance submit the followed X1 root.");

        supervisor.Publish(new WorkspaceSnapshot(ChannelLinkState.Connected, MakeAgent(4, "Detached") with
        {
            Environment = new ForgeEnvironmentStatus(
                new GamePackageStatus(PackageAvailability.Ready, "Forge"),
                new GamePackageStatus(PackageAvailability.Ready, "LocalDS"),
                new CampaignBundleStatus(false, null),
                new DsRuntimeQuickStatus(false, @"C:\server", ErrorCode: "DS_RUNTIME_X1_MISSING"),
                null, DsQuery: LauncherEnvironmentRequestBuilder.Build(settings.Current,
                    overlayX1SourceRootOverride: @"C:\x1-a").GetDsRuntimeQuery()),
        }, ChannelLinkState.Detached, null, false, null, null));
        TestAssert.True(server.IsDsRuntimeReady, "A result for the previous X1 root cannot overwrite the followed selection.");
        TestAssert.Equal("Available (Overlay)", server.ServerStatusDetail, "Server status uses the concise availability wording");
        TestAssert.Equal(server.ServerStatusDetail, server.RuntimeAvailability,
            "The runtime card shows the detected kind from the runtime directory.");
        TestAssert.Equal("Local server: ", loc["Coop.Server.LocalLabel"], "Local server summary prefix");
        loc.Language = AppLanguage.ZhCn;
        TestAssert.Equal("\u53ef\u7528\uff08Overlay\uff09", server.ServerStatusDetail, "Availability wording follows the UI language");
        TestAssert.Equal("\u672c\u5730\u670d\u52a1\u5668\uff1a", loc["Coop.Server.LocalLabel"], "Chinese local server summary prefix");
        loc.Language = AppLanguage.EnUs;

        // 2. An active room locks server editing and boot acceptance.
        var room = BuildRoom(Guid.NewGuid(), CoopRoomPhase.OpenLobby, false, null, [MakeSeat(0, leader: true, tcp: true, udp: true, bundle: true)]);
        supervisor.Publish(new WorkspaceSnapshot(ChannelLinkState.Detached, null,
            ChannelLinkState.Connected, MakeHost(5, "RoomOpen", room), false, null, null));
        TestAssert.True(server.IsRoomActive && !server.IsEditable && server.ShowRoomLockNote &&
            !server.RunDsBootAcceptanceCommand.CanExecute(null), "Active room locks the server selection.");
        supervisor.Publish(new WorkspaceSnapshot(ChannelLinkState.Detached, null,
            ChannelLinkState.Connected, MakeHost(6, "Stopped"), false, null, null));
        TestAssert.True(server.IsEditable && server.RunDsBootAcceptanceCommand.CanExecute(null), "Stopped room unlocks it.");

        // 3. A running boot acceptance blocks room creation on the Co-op page.
        var boot = server.RunDsBootAcceptanceCommand.ExecuteAsync(null);
        TestAssert.True(server.IsBootAcceptanceRunning && !server.IsEditable && !coop.CreateRoomCommand.CanExecute(null) &&
            coop.CreateRoomDisabledReason == loc["Capsule.Working"], "Boot acceptance blocks CreateRoom.");
        bootGate.TrySetResult(new ControlReply("boot", Ok: true));
        await boot.WaitAsync(TimeSpan.FromSeconds(3));
        TestAssert.True(!server.IsBootAcceptanceRunning && coop.CreateRoomCommand.CanExecute(null),
            "CreateRoom becomes available again after boot acceptance completes.");

        // 4. The Co-op server row routes to Resources.
        coop.OpenResourcesCommand.Execute(null);
        TestAssert.True(shell.SelectedSection == NavSection.Resources, "Co-op server row opens the Resources page.");
    }

    private sealed class FakeBackendSupervisor : IBackendSupervisor
    {
        private WorkspaceSnapshot snapshot = new(ChannelLinkState.Detached, null, ChannelLinkState.Detached, null, false, null, null);

        public List<(DaemonRole Role, ControlRequest Request)> Requests { get; } = [];
        public string? FailCommand { get; set; }
        public Func<CancellationToken, Task>? OnAttachExistingAsync { get; set; }
        public Func<DaemonRole, ControlRequest, bool, CancellationToken, Task<ControlReply>>? RequestHandler { get; set; }
        public int StopServicesCount { get; private set; }
        public int ClearPendingInviteCount { get; private set; }
        public string? LastRoutedInvite { get; private set; }
        public string? LastCancelledRequest { get; private set; }

        public WorkspaceSnapshot Snapshot => snapshot;
        public event Action? Changed;
        public event Action<ControlPush>? PushReceived;

        public void Publish(WorkspaceSnapshot next) { snapshot = next; Changed?.Invoke(); }
        public void EmitPush(ControlPush push) => PushReceived?.Invoke(push);
        public Task AttachExistingAsync(CancellationToken ct = default) =>
            OnAttachExistingAsync is not null ? OnAttachExistingAsync(ct) : Task.CompletedTask;

        public Task<ControlReply> RequestAsync(DaemonRole role, ControlRequest request, bool launchIfMissing = true, CancellationToken ct = default)
        {
            Requests.Add((role, request));
            if (RequestHandler is not null)
                return RequestHandler(role, request, launchIfMissing, ct);
            if (FailCommand is not null && string.Equals(request.Command, FailCommand, StringComparison.Ordinal))
                return Task.FromResult(new ControlReply(request.RequestId, Ok: false, Error: new ControlError("INJECTED_FAIL", "Injected failure")));
            if (request.Command == ControlCommands.Shutdown)
                return Task.FromResult(new ControlReply(request.RequestId, Ok: true, Outcome: CommandOutcomeKind.Applied,
                    Agent: role == DaemonRole.Agent ? MakeAgent(2, "Stopped") : null,
                    Host: role == DaemonRole.Host ? MakeHost(2, "Stopped") : null));
            return Task.FromResult(new ControlReply(request.RequestId, Ok: true, LocalBootstrapSecret: "test-bootstrap-secret"));
        }

        public Task<ControlReply> CancelAsync(DaemonRole role, string targetRequestId, CancellationToken ct = default)
        {
            LastCancelledRequest = targetRequestId;
            return Task.FromResult(new ControlReply(targetRequestId, Ok: true, Outcome: CommandOutcomeKind.CancelAccepted));
        }

        public Task<ControlError?> StopServicesAsync(CancellationToken ct = default)
        {
            StopServicesCount++;
            return Task.FromResult<ControlError?>(null);
        }

        public void RouteInvite(string inviteUri)
        {
            LastRoutedInvite = inviteUri;
            snapshot = snapshot with { PendingIncomingInviteUri = inviteUri };
            Changed?.Invoke();
        }

        public void ClearPendingInvite()
        {
            ClearPendingInviteCount++;
            snapshot = snapshot with { PendingIncomingInviteUri = null };
            Changed?.Invoke();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeWorkerClient : IConversionWorkerClient
    {
        private bool isRunning;

        public bool IsRunning
        {
            get => isRunning;
            set
            {
                if (isRunning == value) return;
                isRunning = value;
                RunningChanged?.Invoke(value);
            }
        }

        public string? ActiveJobId => IsRunning ? "fake-job" : null;
        public bool StopConfirmed { get; set; } = true;
        public Task<bool>? StopCompletion { get; set; }
        public Func<WorkerJobRequest, Action<ConversionProgressFrame>?, CancellationToken, Task<WorkerJobReply>>? Handler { get; set; }
        public event Action<ConversionProgressFrame>? ProgressReceived { add { } remove { } }
        public event Action<bool>? RunningChanged;

        public Task<WorkerJobReply> RunJobAsync(WorkerJobRequest request, Action<ConversionProgressFrame>? onProgress = null, CancellationToken ct = default) =>
            Handler is not null
                ? Handler(request, onProgress, ct)
                : Task.FromResult(new WorkerJobReply(request.JobId, Ok: true));

        public Task<bool> CancelActiveJobAsync(string? reason = null, CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.FromResult(true);
        }

        public async Task<bool> StopActiveWorkerAsync(string? reason, CancellationToken ct)
        {
            var exited = StopCompletion is { } pending ? await pending.WaitAsync(ct) : StopConfirmed;
            if (exited) IsRunning = false;
            return exited;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
