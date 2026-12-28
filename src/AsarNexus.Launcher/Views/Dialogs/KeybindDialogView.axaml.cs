using AsarNexus.Launcher.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AsarNexus.Launcher.Views.Dialogs;

/// <summary>
/// Campaign keybinding modal view.
/// Contains ZERO business logic — strictly forwards top-level tunnel key events to
/// <see cref="KeybindDialogViewModel.CaptureKey"/> while key capture is active.
/// </summary>
public partial class KeybindDialogView : UserControl
{
    private TopLevel? attachedTopLevel;

    public KeybindDialogView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attachedTopLevel = TopLevel.GetTopLevel(this);
        attachedTopLevel?.AddHandler(KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attachedTopLevel?.RemoveHandler(KeyDownEvent, OnTopLevelKeyDown);
        attachedTopLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is KeybindDialogViewModel vm && vm.CaptureKey(e.Key, e.KeyModifiers))
            e.Handled = true;
    }
}
