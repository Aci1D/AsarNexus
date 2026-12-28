using System.ComponentModel;
using AsarNexus.Launcher.Motion;
using AsarNexus.Launcher.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AsarNexus.Launcher.Shell;

public partial class DialogOverlayHost : UserControl
{
    private DialogHostViewModel? observedVm;
    private CancellationTokenSource? motionCts;

    public DialogOverlayHost()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree())
                ObserveDataContext();
        };
        AttachedToVisualTree += (_, _) => ObserveDataContext();
        DetachedFromVisualTree += (_, _) => DetachVm();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && DataContext is DialogHostViewModel { IsOpen: true } vm)
        {
            vm.TryDismissByEscapeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is DialogHostViewModel vm)
            vm.TryDismissByScrimCommand.Execute(null);
    }

    private void ObserveDataContext()
    {
        if (ReferenceEquals(DataContext, observedVm))
            return;

        DetachVm();
        if (DataContext is DialogHostViewModel vm)
        {
            observedVm = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.VisualCloseRequested += OnVisualCloseRequested;
            if (vm.IsOpen)
                _ = PlayVisibilityAsync(vm, open: true, vm.ModalGeneration);
        }
    }

    private void DetachVm()
    {
        CancelMotion();
        PART_Root.IsVisible = false;
        if (observedVm is { } vm)
        {
            observedVm = null;
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.VisualCloseRequested -= OnVisualCloseRequested;
            vm.CompleteVisualClose(vm.ModalGeneration);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DialogHostViewModel.IsOpen) && observedVm is { IsOpen: true } vm)
            _ = PlayVisibilityAsync(vm, open: true, vm.ModalGeneration);
    }

    private void OnVisualCloseRequested(int generation)
    {
        if (observedVm is { IsOpen: false } vm && vm.ModalGeneration == generation)
            _ = PlayVisibilityAsync(vm, open: false, generation);
    }

    private async Task PlayVisibilityAsync(DialogHostViewModel vm, bool open, int generation)
    {
        CancelMotion();
        var cts = new CancellationTokenSource();
        motionCts = cts;

        try
        {
            if (open)
            {
                PART_Root.IsVisible = true;
                PART_DialogSurface.IsHitTestVisible = true;
                PART_DialogSurface.Focus();
                await M3DialogMotion.AnimateOpenAsync(PART_DialogSurface, PART_Scrim, cts.Token).ConfigureAwait(true);
            }
            else
            {
                PART_DialogSurface.IsHitTestVisible = false;
                if (PART_Root.IsVisible)
                    await M3DialogMotion.AnimateCloseAsync(PART_DialogSurface, PART_Scrim, cts.Token).ConfigureAwait(true);
                if (!cts.IsCancellationRequested && ReferenceEquals(observedVm, vm) && vm.ModalGeneration == generation)
                {
                    PART_Root.IsVisible = false;
                    vm.CompleteVisualClose(generation);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(motionCts, cts))
            {
                motionCts = null;
                cts.Dispose();
            }
        }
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
