using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;

namespace AsarNexus.Launcher.Motion;

/// <summary>Render-thread Avalonia 12 <see cref="CompositionVisual"/> implicit layout and NavigationRail pill behaviors.</summary>
public static class M3CompositionBehaviors
{
    public static readonly AttachedProperty<bool> EnableImplicitLayoutProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("EnableImplicitLayout", typeof(M3CompositionBehaviors));

    static M3CompositionBehaviors() =>
        EnableImplicitLayoutProperty.Changed.AddClassHandler<Visual>(OnEnableImplicitLayoutChanged);

    public static bool GetEnableImplicitLayout(Visual visual) => visual.GetValue(EnableImplicitLayoutProperty);
    public static void SetEnableImplicitLayout(Visual visual, bool value) => visual.SetValue(EnableImplicitLayoutProperty, value);

    internal static CornerRadius InterpolateCornerRadius(CornerRadius from, CornerRadius to, double t) => new(
        Math.Max(0.0, from.TopLeft + (to.TopLeft - from.TopLeft) * t),
        Math.Max(0.0, from.TopRight + (to.TopRight - from.TopRight) * t),
        Math.Max(0.0, from.BottomRight + (to.BottomRight - from.BottomRight) * t),
        Math.Max(0.0, from.BottomLeft + (to.BottomLeft - from.BottomLeft) * t));

    private static void OnEnableImplicitLayoutChanged(Visual visual, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.NewValue is true)
        {
            visual.AttachedToVisualTree -= OnImplicitAttached;
            visual.DetachedFromVisualTree -= OnImplicitDetached;
            visual.AttachedToVisualTree += OnImplicitAttached;
            visual.DetachedFromVisualTree += OnImplicitDetached;
            if (visual.IsAttachedToVisualTree()) AttachImplicitTarget(visual);
        }
        else
        {
            visual.AttachedToVisualTree -= OnImplicitAttached;
            visual.DetachedFromVisualTree -= OnImplicitDetached;
            DetachImplicitTarget(visual);
        }
    }

    private static void OnImplicitAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Visual visual) AttachImplicitTarget(visual);
    }

    private static void OnImplicitDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Visual visual) DetachImplicitTarget(visual);
    }

    private static void AttachImplicitTarget(Visual visual)
    {
        ApplyImplicitAnimations(visual);
        if (visual is Panel panel && visual is not VirtualizingStackPanel)
        {
            panel.Children.CollectionChanged -= OnPanelChildrenChanged;
            panel.Children.CollectionChanged += OnPanelChildrenChanged;
            foreach (var child in panel.Children) AttachImplicitChild(child);
        }
    }

    private static void DetachImplicitTarget(Visual visual)
    {
        ClearImplicitAnimations(visual);
        if (visual is Panel panel && visual is not VirtualizingStackPanel)
        {
            panel.Children.CollectionChanged -= OnPanelChildrenChanged;
            foreach (var child in panel.Children) DetachImplicitChild(child);
        }
    }

    private static void OnPanelChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is Visual child) DetachImplicitChild(child);
            }
        }
        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems)
            {
                if (item is Visual child) AttachImplicitChild(child);
            }
        }
    }

    private static void AttachImplicitChild(Visual child)
    {
        child.AttachedToVisualTree -= OnImplicitChildAttached;
        child.AttachedToVisualTree += OnImplicitChildAttached;
        if (child.IsAttachedToVisualTree()) ApplyImplicitAnimations(child);
    }

    private static void DetachImplicitChild(Visual child)
    {
        child.AttachedToVisualTree -= OnImplicitChildAttached;
        if (!GetEnableImplicitLayout(child)) ClearImplicitAnimations(child);
    }

    private static void OnImplicitChildAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Visual child) ApplyImplicitAnimations(child);
    }

    private static void ClearImplicitAnimations(Visual visual)
    {
        if (ElementComposition.GetElementVisual(visual) is { } compVisual)
            compVisual.ImplicitAnimations = null;
    }

    internal static void ApplyImplicitAnimations(Visual visual)
    {
        if (ElementComposition.GetElementVisual(visual) is not { } compVisual) return;
        var spatialSpec = M3MotionTokens.ResolveCurrent(M3MotionRole.SpatialDefault);
        var effectsSpec = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsDefault);
        if (spatialSpec.IsInstant) { compVisual.ImplicitAnimations = null; return; }

        var compositor = compVisual.Compositor;
        var collection = compositor.CreateImplicitAnimationCollection();

        var offsetAnim = compositor.CreateVector3DKeyFrameAnimation();
        offsetAnim.Target = nameof(CompositionVisual.Offset);
        offsetAnim.Duration = spatialSpec.SettlingDuration;
        offsetAnim.InsertExpressionKeyFrame(1.0f, "this.FinalValue", new M3SpringEasing(spatialSpec));
        collection[nameof(CompositionVisual.Offset)] = offsetAnim;

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.Target = nameof(CompositionVisual.Opacity);
        opacityAnim.Duration = effectsSpec.SettlingDuration;
        opacityAnim.InsertExpressionKeyFrame(1.0f, "this.FinalValue", new M3SpringEasing(effectsSpec));
        collection[nameof(CompositionVisual.Opacity)] = opacityAnim;

        compVisual.ImplicitAnimations = collection;
    }
}

public static class NavigationRailIndicatorBehavior
{
    private static readonly ConditionalWeakTable<Visual, IndicatorTrackState> States = new();

    public static readonly AttachedProperty<bool> IsIndicatorProperty = AvaloniaProperty.RegisterAttached<Visual, bool>("IsIndicator", typeof(NavigationRailIndicatorBehavior));
    public static readonly AttachedProperty<int> SelectedIndexProperty = AvaloniaProperty.RegisterAttached<Visual, int>("SelectedIndex", typeof(NavigationRailIndicatorBehavior), 0);
    public static readonly AttachedProperty<double> ItemStrideProperty = AvaloniaProperty.RegisterAttached<Visual, double>("ItemStride", typeof(NavigationRailIndicatorBehavior), 50.0);

    static NavigationRailIndicatorBehavior()
    {
        SelectedIndexProperty.Changed.AddClassHandler<Visual>(OnIndicatorGeometryChanged);
        ItemStrideProperty.Changed.AddClassHandler<Visual>(OnIndicatorGeometryChanged);
        IsIndicatorProperty.Changed.AddClassHandler<Visual>((v, args) =>
        {
            if (args.NewValue is true)
            {
                v.AttachedToVisualTree += OnIndicatorAttached;
                if (v.IsAttachedToVisualTree()) SyncIndicator(v, animate: false);
            }
            else v.AttachedToVisualTree -= OnIndicatorAttached;
        });
    }

    public static bool GetIsIndicator(Visual visual) => visual.GetValue(IsIndicatorProperty);
    public static void SetIsIndicator(Visual visual, bool value) => visual.SetValue(IsIndicatorProperty, value);
    public static int GetSelectedIndex(Visual visual) => visual.GetValue(SelectedIndexProperty);
    public static void SetSelectedIndex(Visual visual, int value) => visual.SetValue(SelectedIndexProperty, value);
    public static double GetItemStride(Visual visual) => visual.GetValue(ItemStrideProperty);
    public static void SetItemStride(Visual visual, double value) => visual.SetValue(ItemStrideProperty, value);

    public static void MoveIndicatorTo(Visual indicator, double targetY, bool animate = true)
    {
        var state = States.GetOrCreateValue(indicator);
        var previousY = state.HasPosition ? state.CurrentY : targetY;
        state.CurrentY = targetY;
        state.HasPosition = true;

        if (ElementComposition.GetElementVisual(indicator) is not { } compVisual) return;
        var spec = M3MotionTokens.ResolveCurrent(M3MotionRole.SpatialFast);
        if (!animate || spec.IsInstant || Math.Abs(targetY - previousY) < 0.5)
        {
            compVisual.Translation = new Vector3D(0.0, targetY, 0.0);
            return;
        }

        var glideAnim = compVisual.Compositor.CreateVector3DKeyFrameAnimation();
        glideAnim.Duration = spec.SettlingDuration;
        glideAnim.InsertKeyFrame(0.0f, new Vector3D(0.0, previousY, 0.0));
        glideAnim.InsertKeyFrame(1.0f, new Vector3D(0.0, targetY, 0.0), new M3SpringEasing(spec));
        compVisual.StartAnimation(nameof(CompositionVisual.Translation), glideAnim);
    }

    private static void OnIndicatorAttached(object? sender, VisualTreeAttachmentEventArgs e) { if (sender is Visual v) SyncIndicator(v, animate: false); }
    private static void OnIndicatorGeometryChanged(Visual v, AvaloniaPropertyChangedEventArgs _) { if (GetIsIndicator(v)) SyncIndicator(v, animate: true); }
    private static void SyncIndicator(Visual v, bool animate) => MoveIndicatorTo(v, Math.Max(0, GetSelectedIndex(v)) * Math.Max(0.0, GetItemStride(v)), animate);

    private sealed class IndicatorTrackState { public bool HasPosition; public double CurrentY; }
}
