using AsarNexus.Launcher.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AsarNexus.Launcher.Views;

public partial class DiagnosticsView : UserControl
{
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public DiagnosticsView()
    {
        InitializeComponent();
        refreshTimer.Tick += (_, _) =>
        {
            if (DataContext is DiagnosticsViewModel diagnostics)
                _ = diagnostics.RefreshLogsAsync();
        };
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        refreshTimer.Start();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        refreshTimer.Stop();
        base.OnUnloaded(e);
    }
}
