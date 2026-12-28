using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Diagnostics;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.Motion;
using AsarNexus.Launcher.SingleInstance;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.Launcher.VirtualLan;
using Avalonia;
using Avalonia.Media;

namespace AsarNexus.Launcher;

internal static partial class Program
{
    [STAThread]
    [SupportedOSPlatform("windows")]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--self-check-aot"])
                return SelfCheckAot();

            if (args is ["--register-uri"])
            {
                SingletonUriRouter.RegisterProtocol(Environment.ProcessPath!, replaceExisting: true);
                return 0;
            }

            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User!.Value;
            var invite = SingletonUriRouter.Preflight(args, DateTimeOffset.UtcNow);
            var names = PipeNames.ForUi(sid);
            var router = new SingletonUriRouter(names);
            using var mutex = new Mutex(initiallyOwned: false, names.MutexName);
            if (!SingletonUriRouter.TryAcquire(mutex))
                return router.ForwardAsync(invite).GetAwaiter().GetResult() ? 0 : 4;

            var launcherLog = new RollingDiagnosticLog(RollingDiagnosticLog.DefaultRoot, RollingDiagnosticLog.LauncherFile);
            var workerLog = new RollingDiagnosticLog(RollingDiagnosticLog.DefaultRoot, RollingDiagnosticLog.WorkerFile);
            try
            {
                SingletonUriRouter.RegisterProtocol(Environment.ProcessPath!, replaceExisting: false);
                var probePath = ResolveProbePath();
                using var settingsStore = new SettingsStore();
                settingsStore.Load();

                var supervisor = new BackendSupervisor(sid, probePath);
                var workerClient = new ConversionWorkerClient(
                    agentPipeName: null,
                    probePath: probePath) { DiagnosticLog = workerLog };
                var virtualLan = new VirtualLanService(
                    diagnosticSink: line => launcherLog.WriteConsoleLine("vlan", line));

                var app = new App(supervisor, settingsStore, workerClient, router, invite, launcherLog.WriteError, virtualLan);
                try { return Configure(AppBuilder.Configure(() => app)).StartWithClassicDesktopLifetime([]); }
                finally
                {
                    app.StopRoutingAsync().GetAwaiter().GetResult();
                    virtualLan.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    if (!app.WorkerExitDetached)
                        workerClient.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    supervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception ex) when (ex is not CoopInviteWireException)
            {
                var text = ex.ToString();
                Console.Error.WriteLine(text);
                launcherLog.WriteConsoleLine("stderr", text);
                return 1;
            }
            finally
            {
                try { Task.WhenAll(launcherLog.DisposeAsync().AsTask(), workerLog.DisposeAsync().AsTask()).GetAwaiter().GetResult(); }
                finally { mutex.ReleaseMutex(); }
            }
        }
        catch (CoopInviteWireException) { return 2; }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => Configure(AppBuilder.Configure<App>());

    [SupportedOSPlatform("windows")]
    private static int SelfCheckAot()
    {
        var releaseVersion = PreviewBuildInfo.ReleaseVersion;
        if (string.IsNullOrWhiteSpace(releaseVersion) || releaseVersion == "Unknown" ||
            string.IsNullOrWhiteSpace(PreviewBuildInfo.BuildId) ||
            !PreviewBuildInfo.TryParseBuildUtc(PreviewBuildInfo.BuildId, out _) ||
            PreviewBuildInfo.DisplayVersion != $"{releaseVersion} · {PreviewBuildInfo.BuildId}")
            throw new InvalidDataException("Invalid release build stamp.");

        var network = new CoopNetworkOptions("127.0.0.1", 1343, "frp.example.com:13431", "frp.example.com:13432");
        var now = DateTimeOffset.UtcNow;
        var uri = CoopInviteWire.CreateInviteUri(network, Guid.NewGuid(), 1, new string('a', 32),
            new byte[32], now.AddMinutes(1), now);
        if (SingletonUriRouter.Preflight(["--invite", uri], now) != uri)
            throw new InvalidDataException("NativeAOT invite preflight failed.");

        var vlanCode = VirtualLanJoinCode.Encode(
            "asar-aotcheck01",
            "0123456789abcdef0123456789abcdef",
            VirtualLanDefaults.HostVirtualIp,
            1343,
            1343,
            VirtualLanDefaults.DefaultGuestTunnelTcpPort,
            VirtualLanDefaults.DefaultGuestTunnelTcpPort,
            ["tcp://relay.example.com:11010"],
            uri,
            now);
        var parsedVlan = VirtualLanJoinCode.Parse(vlanCode, now);
        if (parsedVlan.CoopInviteUri != uri || parsedVlan.LocalTcpPort != VirtualLanDefaults.DefaultGuestTunnelTcpPort)
            throw new InvalidDataException("NativeAOT VirtualLanJoinCode roundtrip failed.");

        var request = new ControlRequest("aot", ControlCommands.ValidateRoomOptions, RoomOptions: new(network));
        var json = ControlJsonContext.Default.ControlRequest;
        var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, json);
        if (DuplexFrameHeader.Parse(frame.AsSpan(0, DuplexFrameHeader.Size)).Kind != ControlFrameKind.Request ||
            DuplexControlProtocol.Decode(frame.AsSpan(DuplexFrameHeader.Size), json) != request)
            throw new InvalidDataException("NativeAOT control JSON roundtrip failed.");

        // Worker 8B duplex framing roundtrip check
        var workerReq = new WorkerJobRequest(
            "aot-worker",
            WorkerCommands.VerifyCache,
            VerifyCache: new WorkerVerifyCacheRequest(WorkerVerifyKind.PcCampaign, @"C:\aot-cache", Full: true));
        var workerFrame = DuplexControlProtocol.Encode(ControlFrameKind.Request, workerReq, WorkerJsonContext.Default.WorkerJobRequest);
        if (DuplexControlProtocol.Decode(workerFrame.AsSpan(DuplexFrameHeader.Size), WorkerJsonContext.Default.WorkerJobRequest) != workerReq)
            throw new InvalidDataException("NativeAOT worker JSON roundtrip failed.");

        // LauncherSettings source-gen JSON roundtrip check
        var draftSettings = LauncherSettings.CreateDefault() with
        {
            ThemeMode = ThemeModePreference.Dark,
            Language = "en-US",
            WindowBounds = new WindowBoundsDraft(100, 100, 780, 570, false),
            LaunchDisplayDraft = new LaunchDisplayDraft(PerfOverlayMode: ForgePerfOverlayMode.FpsOnly),
            CoopNetworkDraft = new CoopNetworkDraft(
                AdvertisedTcpEndpoint: "frp.example.com:13431",
                AdvertisedUdpEndpoint: "frp.example.com:13432",
                UdpMatchesTcp: false,
                ListenAddress: "127.0.0.1",
                ListenPort: 1343,
                HostMode: CoopHostMode.DedicatedUnattended,
                PlayerDisplayName: "Spartan-117"),
        };
        var settingsBytes = JsonSerializer.SerializeToUtf8Bytes(draftSettings, LauncherSettingsJsonContext.Default.LauncherSettings);
        var settingsBack = JsonSerializer.Deserialize(settingsBytes, LauncherSettingsJsonContext.Default.LauncherSettings);
        if (settingsBack is null || settingsBack.Sanitize() != draftSettings.Sanitize())
            throw new InvalidDataException("NativeAOT LauncherSettings JSON roundtrip failed.");

        // ErrorMapper raw code preservation check
        var mappedCache = ErrorMapper.Map(new ControlError("CACHE_NOT_READY", "Cache missing."));
        var mappedEndpoint = ErrorMapper.Map(new ControlError("ENDPOINT_RESOLVED_FAKE_OR_INVALID_IP", "Fake IP.", "198.18.0.1"));
        if (mappedCache.RawCode != "CACHE_NOT_READY" || mappedCache.SuggestedActionKind != ErrorSuggestedActionKind.OpenResources ||
            mappedEndpoint.RawCode != "ENDPOINT_RESOLVED_FAKE_OR_INVALID_IP" || mappedEndpoint.SuggestedActionKind != ErrorSuggestedActionKind.ReviewNetworkSettings)
            throw new InvalidDataException("NativeAOT ErrorMapper check failed.");

        var light = AppThemeService.BuildPalette(AppThemeService.DefaultSeed, isDark: false);
        var dark = AppThemeService.BuildPalette(AppThemeService.DefaultSeed, isDark: true);
        if (AppThemeService.CanonicalM3RoleNames.Count != 34 ||
            light.Count < 46 || dark.Count < 46 ||
            light["Surface"] == dark["Surface"])
            throw new InvalidDataException("NativeAOT M3 34-role HCT palette check failed.");

        var stdSpec = M3MotionTokens.StandardSpatialFast;
        if (M3SpringEasing.Evaluate(0.0, stdSpec) != 0.0 ||
            M3SpringEasing.Evaluate(1.0, stdSpec) != 1.0 ||
            M3SpringEasing.Evaluate(0.5, M3MotionTokens.EffectsFast) > 1.0 ||
            !M3MotionTokens.Resolve(M3MotionRole.SpatialDefault, osReducedMotion: true).IsInstant)
            throw new InvalidDataException("NativeAOT M3 spring physics check failed.");

        if (Strings.ZhCn.Count != Strings.EnUs.Count ||
            !Strings.ZhCn.Keys.All(Strings.EnUs.ContainsKey) ||
            string.IsNullOrWhiteSpace(Strings.ZhCn["Coop.Title"]) ||
            string.IsNullOrWhiteSpace(Strings.EnUs["Coop.Title"]))
            throw new InvalidDataException("NativeAOT bilingual localization parity check failed.");

        // Headless ShellViewModel 5-page wiring, navigation, overlays, and close-policy smoke check
        using var shell = new ShellViewModel();
        shell.RegisterAllPages();
        if (shell.SelectedSection != NavSection.About || shell.PageContent is not AboutViewModel { IsVersionRecorded: true } ||
            shell.GetPageViewModel(NavSection.Launch) is not LaunchViewModel ||
            shell.GetPageViewModel(NavSection.Coop) is not CoopViewModel ||
            shell.GetPageViewModel(NavSection.Resources) is not ResourcesViewModel ||
            shell.GetPageViewModel(NavSection.Diagnostics) is not DiagnosticsViewModel ||
            shell.GetPageViewModel(NavSection.About) is not AboutViewModel)
            throw new InvalidDataException("NativeAOT ShellViewModel 5-page registration check failed.");

        shell.Navigate(NavSection.Launch);
        shell.Navigate(NavSection.Resources);
        if (shell.SelectedSection != NavSection.Resources || shell.PageContent is not ResourcesViewModel ||
            !shell.IsTransitionForward || shell.PreviousSectionIndex != 0)
            throw new InvalidDataException("NativeAOT ShellViewModel forward navigation check failed.");
        shell.Navigate(NavSection.Launch);
        if (shell.SelectedSection != NavSection.Launch || shell.PageContent is not LaunchViewModel ||
            shell.IsTransitionForward || shell.PreviousSectionIndex != (int)NavSection.Resources)
            throw new InvalidDataException("NativeAOT ShellViewModel backward navigation check failed.");
        if (shell.EvaluateImmediateClose() != CloseAction.ExitDetached)
            throw new InvalidDataException("NativeAOT ShellViewModel idle close policy check failed.");

        shell.FunctionArea.ReportWorkerProgress(new ConversionProgressFrame("aot-job", "extract", 1, 2, 50, 100, 0.5, "m01.module", "Extracting"));
        if (!shell.FunctionArea.IsBusy || shell.FunctionArea.ProgressText != "50%")
            throw new InvalidDataException("NativeAOT FunctionAreaViewModel progress check failed.");
        shell.FunctionArea.ResetActivity();

        var dialogTask = shell.DialogHost.ShowCloseConfirmationAsync();
        if (!shell.DialogHost.IsOpen || shell.DialogHost.ActiveKind != DialogKind.CloseThreeWay)
            throw new InvalidDataException("NativeAOT DialogHostViewModel 3-way close check failed.");
        shell.DialogHost.ChooseSecondary();
        if (dialogTask.GetAwaiter().GetResult() != CloseChoice.Detach)
            throw new InvalidDataException("NativeAOT DialogHostViewModel close choice check failed.");

        var actionInvoked = false;
        shell.Snackbar.Show("AOT check", SnackbarSeverity.Info, "Act", () => actionInvoked = true, TimeSpan.Zero);
        if (!shell.Snackbar.IsVisible || !shell.Snackbar.HasAction)
            throw new InvalidDataException("NativeAOT SnackbarViewModel show check failed.");
        shell.Snackbar.InvokeAction();
        if (!actionInvoked || shell.Snackbar.IsVisible)
            throw new InvalidDataException("NativeAOT SnackbarViewModel action check failed.");

        return 0;
    }

    private static string ResolveProbePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string[] directCandidates =
        [
            Path.Combine(directory.FullName, "bin", "NexusProbe.exe"),
            Path.Combine(directory.FullName, "NexusProbe.exe"),
        ];
        foreach (var candidate in directCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        if (directory.Name.Equals("launcher", StringComparison.OrdinalIgnoreCase) &&
            directory.Parent is { Name: "aot" } staging)
        {
            return Path.Combine(staging.FullName, "probe", "NexusProbe.exe");
        }

        return directCandidates[0];
    }

    private static readonly UnicodeRange CjkUnicodeRange = UnicodeRange.Parse(
        "U+2E80-2EFF, U+3000-303F, U+31C0-31EF, U+3200-32FF, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FE30-FE4F, U+FF00-FFEF, U+20000-2A6DF");

    internal static FontManagerOptions CreateFontManagerOptions() => new()
    {
        DefaultFamilyName = "Segoe UI Variable Text",
        FontFallbacks =
        [
            new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI"), UnicodeRange = CjkUnicodeRange },
            new FontFallback { FontFamily = new FontFamily("Microsoft YaHei"), UnicodeRange = CjkUnicodeRange },
        ],
    };

    private static AppBuilder Configure(AppBuilder builder) => builder
        .UsePlatformDetect()
#if DEBUG
        .WithDeveloperTools()
#endif
        .With(CreateFontManagerOptions())
        .LogToTrace();
}
