using AsarNexus.Contracts.Control;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.SingleInstance;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.Launcher.VirtualLan;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace AsarNexus.Launcher;

public partial class App : Application
{
    private readonly IBackendSupervisor? supervisor;
    private readonly ISettingsStore? settingsStore;
    private readonly IConversionWorkerClient? workerClient;
    private readonly SingletonUriRouter? router;
    private readonly string? startupInvite;
    private readonly Action<ControlError>? writeDiagnosticError;
    private readonly IVirtualLanService? virtualLan;
    private readonly CancellationTokenSource routing = new();
    private Task? listener;
    private ShellViewModel? shell;

    internal bool WorkerExitDetached => shell?.WorkerExitDetached == true;

    public App() { }

    internal App(
        IBackendSupervisor supervisor,
        ISettingsStore settingsStore,
        IConversionWorkerClient workerClient,
        SingletonUriRouter router,
        string? startupInvite,
        Action<ControlError> writeDiagnosticError,
        IVirtualLanService? virtualLan = null)
    {
        this.supervisor = supervisor;
        this.settingsStore = settingsStore;
        this.workerClient = workerClient;
        this.router = router;
        this.startupInvite = startupInvite;
        this.writeDiagnosticError = writeDiagnosticError;
        this.virtualLan = virtualLan;
    }

    public AppThemeService ThemeService { get; } = new();

    public static AppThemeService? CurrentTheme => (Current as App)?.ThemeService;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ThemeService.Attach(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(supervisor, settingsStore, workerClient, ThemeService, writeDiagnosticError, virtualLan);
            desktop.MainWindow = window;
            shell = window.ViewModel;

            if (supervisor is not null && router is { } activation)
            {
                listener = StartBackendAndRoutingAsync(window, activation, routing.Token);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartBackendAndRoutingAsync(
        MainWindow window,
        SingletonUriRouter activation,
        CancellationToken ct)
    {
        Task? listenTask = null;
        try
        {
            await window.ViewModel.RunColdStartupSequenceAsync(
                onReadyForStartupInvite: () =>
                {
                    listenTask = activation.ListenAsync(
                        startupInvite,
                        inviteUri => Dispatcher.UIThread.Post(() => window.RestoreFromActivation(inviteUri)),
                        ct);
                },
                ct).ConfigureAwait(false);

            if (listenTask is not null)
                await listenTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task StopRoutingAsync()
    {
        ThemeService.Dispose();
        await routing.CancelAsync().ConfigureAwait(false);
        if (listener is not null)
            await listener.ConfigureAwait(false);
        routing.Dispose();
    }
}
