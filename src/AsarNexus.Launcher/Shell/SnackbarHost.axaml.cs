using System.ComponentModel;
using AsarNexus.Launcher.Motion;
using AsarNexus.Launcher.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AsarNexus.Launcher.Shell;

public partial class SnackbarHost : UserControl
{
    private const double SlideOffsetY = 24.0;
    private SnackbarViewModel? observedVm;
    private CancellationTokenSource? motionCts;

    public SnackbarHost()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => DetachVm();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachVm();
        if (DataContext is SnackbarViewModel vm)
        {
            observedVm = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            if (vm.IsVisible)
                _ = PlayVisibilityAsync(visible: true);
            else
                PART_SnackbarSurface.IsVisible = false;
        }
    }

    private void DetachVm()
    {
        CancelMotion();
        if (observedVm is not null)
        {
            observedVm.PropertyChanged -= OnViewModelPropertyChanged;
            observedVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SnackbarViewModel.IsVisible) && observedVm is not null)
            _ = PlayVisibilityAsync(observedVm.IsVisible);
    }

    private async Task PlayVisibilityAsync(bool visible)
    {
        CancelMotion();
        var cts = new CancellationTokenSource();
        motionCts = cts;

        var spec = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsSlow);
        if (spec.IsInstant)
        {
            PART_SnackbarSurface.RenderTransform = null;
            PART_SnackbarSurface.Opacity = 1.0;
            PART_SnackbarSurface.IsVisible = visible;
            return;
        }

        try
        {
            if (visible)
            {
                PART_SnackbarSurface.IsVisible = true;
                PART_SnackbarSurface.Opacity = 0.0;
                PART_SnackbarSurface.RenderTransform = new TranslateTransform(0.0, SlideOffsetY);

                var slideIn = M3DialogMotion.CreateSpringAnimation(
                    spec,
                    (Visual.OpacityProperty, 0.0, 1.0),
                    (TranslateTransform.YProperty, SlideOffsetY, 0.0));
                await slideIn.RunAsync(PART_SnackbarSurface, cts.Token).ConfigureAwait(true);
                PART_SnackbarSurface.Opacity = 1.0;
                PART_SnackbarSurface.RenderTransform = null;
            }
            else if (PART_SnackbarSurface.IsVisible)
            {
                var exitSpec = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsFast);
                PART_SnackbarSurface.RenderTransform = new TranslateTransform(0.0, 0.0);

                var slideOut = M3DialogMotion.CreateSpringAnimation(
                    exitSpec,
                    (Visual.OpacityProperty, 1.0, 0.0),
                    (TranslateTransform.YProperty, 0.0, SlideOffsetY * 0.75));
                await slideOut.RunAsync(PART_SnackbarSurface, cts.Token).ConfigureAwait(true);
                if (!cts.IsCancellationRequested && observedVm is not { IsVisible: true })
                {
                    PART_SnackbarSurface.IsVisible = false;
                    PART_SnackbarSurface.Opacity = 1.0;
                    PART_SnackbarSurface.RenderTransform = null;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CancelMotion()
    {
        var cts = motionCts;
        motionCts = null;
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }
}
