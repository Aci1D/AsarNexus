using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AsarNexus.Launcher.Motion;

/// <summary>Short, interruptible wheel-only scrolling for non-virtualized pages.</summary>
public sealed class SmoothScrollViewer : ScrollViewer
{
    private const double WheelStep = 72;
    private const double TimeConstantMs = 42;
    private const double SettleDistance = 0.25;
    private double targetY;
    private int frameGeneration;
    private bool scrolling, applyingOffset;

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public SmoothScrollViewer()
    {
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => StopScroll(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => StopScroll(), RoutingStrategies.Tunnel);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        // Preserve native nested scrolling, input controls, modifier keys and high-resolution gestures.
        for (var source = e.Source as Visual; source is not null && source != this; source = source.GetVisualParent())
        {
            if (source is ScrollViewer or ScrollBar or ComboBox or Slider or TextBox or NumericUpDown)
            {
                StopScroll();
                return;
            }
        }

        if (e.Pointer.Type != PointerType.Mouse || e.KeyModifiers != KeyModifiers.None || e.Delta.X != 0)
        {
            StopScroll();
            return;
        }

        e.Handled = TryAnimateWheel(e.Delta.Y, M3MotionTokens.QuerySystemReducedMotion());
    }

    internal bool TryAnimateWheel(double delta, bool reducedMotion)
    {
        if (reducedMotion || !double.IsFinite(delta) || delta == 0 || Math.Abs(delta - Math.Round(delta)) > 0.000001)
        {
            StopScroll();
            return false;
        }

        if (TopLevel.GetTopLevel(this) is not { } topLevel || !IsEffectivelyVisible)
        {
            StopScroll();
            return false;
        }

        var current = Offset.Y;
        var pending = scrolling ? targetY : current;
        // Reverse immediately rather than finish a previously queued movement.
        if (Math.Sign(pending - current) == Math.Sign(delta))
            pending = current;
        var next = Math.Clamp(pending - delta * WheelStep, 0, Math.Max(0, Extent.Height - Viewport.Height));
        if (Math.Abs(next - current) < 0.01)
        {
            StopScroll();
            return false;
        }

        targetY = next;
        if (!scrolling)
            StartScroll(topLevel);
        return true;
    }

    private void StartScroll(TopLevel topLevel)
    {
        scrolling = true;
        var generation = ++frameGeneration;
        var requestedAt = Stopwatch.GetTimestamp();
        TimeSpan? previousFrame = null;

        void Frame(TimeSpan time)
        {
            if (!scrolling || generation != frameGeneration) return;
            if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) != topLevel)
            {
                StopScroll();
                return;
            }

            // Only the first frame needs an event-time baseline. Subsequent steps use Avalonia's animation clock.
            var elapsedMs = previousFrame is { } previous
                ? (time - previous).TotalMilliseconds
                : Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds;
            previousFrame = time;
            AdvanceScroll(elapsedMs);
            if (scrolling && generation == frameGeneration)
                topLevel.RequestAnimationFrame(Frame);
        }

        topLevel.RequestAnimationFrame(Frame);
    }

    private void StopScroll() => scrolling = false;

    internal void AdvanceScroll(double elapsedMs)
    {
        if (!scrolling) return;
        if (!IsEffectivelyVisible)
        {
            StopScroll();
            return;
        }

        // Retarget without restarting the easing curve. Decay depends on elapsed time, not frame count.
        var maxY = Math.Max(0, Extent.Height - Viewport.Height);
        var end = Math.Clamp(targetY, 0, maxY);
        var remaining = (Offset.Y - end) * Math.Exp(-Math.Max(0, elapsedMs) / TimeConstantMs);
        var y = Math.Abs(remaining) <= SettleDistance ? end : Math.Clamp(end + remaining, 0, maxY);
        if (y != Offset.Y)
        {
            applyingOffset = true;
            try { SetCurrentValue(OffsetProperty, new Vector(Offset.X, y)); }
            finally { applyingOffset = false; }
        }
        if (y == end) StopScroll();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Scrollbar drags, keyboard navigation and programmatic offset changes take precedence.
        if (change.Property == OffsetProperty && !applyingOffset)
            StopScroll();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopScroll();
        base.OnDetachedFromVisualTree(e);
    }
}
