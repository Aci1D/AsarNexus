using System.Diagnostics;
using AsarNexus.Contracts.Control;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.Launcher.VirtualLan;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AsarNexus.Launcher;

/// <summary>
/// Frameless Material 3 shell window.
/// Owns window chrome, persisted bounds restoration (with multi-monitor reachability check),
/// platform picker/clipboard adapters, and close/key/activation forwarding to <see cref="ShellViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private const double DefaultWidth = 1080;
    private const double DefaultHeight = 720;

    private readonly ISettingsStore? settingsStore;
    private WindowBoundsDraft? lastNormalBounds;
    private long? lastEnvironmentRefresh;

    public MainWindow()
        : this(supervisor: null, settingsStore: null, workerClient: null, themeService: null)
    {
    }

    internal MainWindow(
        IBackendSupervisor? supervisor,
        ISettingsStore? settingsStore,
        IConversionWorkerClient? workerClient,
        AppThemeService? themeService,
        Action<ControlError>? writeDiagnosticError = null,
        IVirtualLanService? virtualLan = null)
    {
        this.settingsStore = settingsStore;
        FolderPicker = new WindowFolderPickerService(this);
        ClipboardService = new WindowClipboardService(this);

        IAppThemeState themeState = (IAppThemeState?)themeService ?? new InMemoryAppThemeState();

        ViewModel = new ShellViewModel(
            supervisor: supervisor,
            settingsStore: settingsStore,
            workerClient: workerClient,
            themeState: themeState,
            localization: Loc.Instance,
            clipboard: ClipboardService,
            dispatchToUi: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            },
            dispatchBackgroundToUi: action =>
            {
                Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
            },
            writeDiagnosticError: writeDiagnosticError,
            virtualLan: virtualLan);

        ViewModel.RegisterAllPages(FolderPicker);

        InitializeComponent();
        DataContext = ViewModel;

        ApplyInitialWindowBounds();
        PositionChanged += (_, _) => CaptureNormalBounds();
        Resized += (_, _) => CaptureNormalBounds();
        Activated += RefreshEnvironmentOnActivation;
        Closed += (_, _) =>
        {
            Activated -= RefreshEnvironmentOnActivation;
            ViewModel.Dispose();
        };
    }

    public ShellViewModel ViewModel { get; }

    public IFolderPickerService FolderPicker { get; }

    public IClipboardService ClipboardService { get; }

    private void RefreshEnvironmentOnActivation(object? sender, EventArgs args)
    {
        if (!IsVisible || WindowState == WindowState.Minimized ||
            lastEnvironmentRefresh is { } last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromSeconds(1.5))
            return;

        lastEnvironmentRefresh = Stopwatch.GetTimestamp();
        _ = ViewModel.RefreshEnvironmentSilentlyAsync(launchIfMissing: false);
    }

    internal void RestoreFromActivation(string? inviteUri)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (!IsVisible)
            Show();
        Activate();

        if (!string.IsNullOrWhiteSpace(inviteUri))
            _ = ViewModel.HandleIncomingInviteAsync(inviteUri);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && ViewModel.DialogHost.IsOpen)
        {
            ViewModel.DialogHost.TryDismissByEscapeCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
            return;

        if (ViewModel.IsCloseApproved)
        {
            PersistWindowBounds();
            return;
        }

        e.Cancel = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (await ViewModel.HandleWindowCloseRequestAsync().ConfigureAwait(true))
                {
                    PersistWindowBounds();
                    Close();
                }
            }
            catch
            {
                if (ViewModel.IsCloseApproved)
                {
                    PersistWindowBounds();
                    Close();
                }
            }
        });
    }

    private void ApplyInitialWindowBounds()
    {
        var saved = settingsStore?.Current.WindowBounds;
        if (saved is { IsValid: true } && IsBoundsReachableOnCurrentScreens(saved))
        {
            lastNormalBounds = saved with { IsMaximized = false };
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)Math.Round(saved.Left), (int)Math.Round(saved.Top));
            Width = saved.Width;
            Height = saved.Height;
            if (saved.IsMaximized)
                WindowState = WindowState.Maximized;
            return;
        }

        if (Screens?.Primary is { } primary && primary.Scaling > 0)
        {
            var workWidth = primary.WorkingArea.Width / primary.Scaling;
            var workHeight = primary.WorkingArea.Height / primary.Scaling;
            Width = Math.Max(MinWidth, Math.Min(DefaultWidth, workWidth - 48));
            Height = Math.Max(MinHeight, Math.Min(DefaultHeight, workHeight - 48));
        }
        else
        {
            Width = DefaultWidth;
            Height = DefaultHeight;
        }
    }

    private bool IsBoundsReachableOnCurrentScreens(WindowBoundsDraft bounds)
    {
        var allScreens = Screens?.All;
        if (allScreens is null || allScreens.Count == 0)
            return false;

        foreach (var screen in allScreens)
        {
            var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var caption = new PixelRect(
                (int)Math.Round(bounds.Left),
                (int)Math.Round(bounds.Top),
                (int)Math.Round(bounds.Width * scale),
                (int)Math.Round(44 * scale));
            var intersection = caption.Intersect(screen.WorkingArea);
            if (intersection.Width >= (int)Math.Round(120 * scale) && intersection.Height > 0)
                return true;
        }

        return false;
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != WindowState.Normal)
            return;
        if (!double.IsFinite(Width) || !double.IsFinite(Height) || Width < MinWidth || Height < MinHeight)
            return;

        lastNormalBounds = new WindowBoundsDraft(
            Left: Position.X,
            Top: Position.Y,
            Width: Math.Round(Width),
            Height: Math.Round(Height),
            IsMaximized: false);
    }

    private void PersistWindowBounds()
    {
        if (settingsStore is null)
            return;

        CaptureNormalBounds();
        if (lastNormalBounds is not { IsValid: true } bounds)
            return;

        var toSave = bounds with { IsMaximized = WindowState == WindowState.Maximized };
        try
        {
            settingsStore.Update(s => s with { WindowBounds = toSave });
            settingsStore.SaveImmediate(settingsStore.Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender))
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private sealed class WindowFolderPickerService(Window owner) : IFolderPickerService
    {
        public async Task<string?> PickFolderAsync(string title, string? suggestedStartLocation = null, CancellationToken ct = default)
        {
            var startFolder = !string.IsNullOrWhiteSpace(suggestedStartLocation) && Directory.Exists(suggestedStartLocation)
                ? await owner.StorageProvider.TryGetFolderFromPathAsync(suggestedStartLocation).ConfigureAwait(true)
                : null;

            var results = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
            }).ConfigureAwait(true);

            return results.Count > 0 ? results[0].TryGetLocalPath() : null;
        }
    }

    private sealed class WindowClipboardService(Window owner) : IClipboardService
    {
        public async Task SetTextAsync(string text, CancellationToken ct = default)
        {
            if (owner.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }

        public async Task<string?> GetTextAsync(CancellationToken ct = default) =>
            owner.Clipboard is { } clipboard
                ? await clipboard.TryGetTextAsync().ConfigureAwait(true)
                : null;
    }
}
