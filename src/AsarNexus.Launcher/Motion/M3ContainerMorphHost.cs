using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;

namespace AsarNexus.Launcher.Motion;

/// <summary>
/// Material 3 Container Transform host (<see cref="M3MotionRole.SpatialSlow"/>):
/// morphs via <see cref="TopLevel.RequestAnimationFrame"/> keeping <c>PART_Collapsed</c> and <c>PART_Expanded</c> mounted.
/// </summary>
public class M3ContainerMorphHost : TemplatedControl
{
    public static readonly StyledProperty<bool> IsExpandedProperty = AvaloniaProperty.Register<M3ContainerMorphHost, bool>(nameof(IsExpanded));
    public static readonly StyledProperty<object?> CollapsedContentProperty = AvaloniaProperty.Register<M3ContainerMorphHost, object?>(nameof(CollapsedContent));
    public static readonly StyledProperty<object?> ExpandedContentProperty = AvaloniaProperty.Register<M3ContainerMorphHost, object?>(nameof(ExpandedContent));
    public static readonly StyledProperty<double> CollapsedWidthProperty = AvaloniaProperty.Register<M3ContainerMorphHost, double>(nameof(CollapsedWidth), 48.0);
    public static readonly StyledProperty<double> CollapsedHeightProperty = AvaloniaProperty.Register<M3ContainerMorphHost, double>(nameof(CollapsedHeight), 48.0);
    public static readonly StyledProperty<double> ExpandedWidthProperty = AvaloniaProperty.Register<M3ContainerMorphHost, double>(nameof(ExpandedWidth), 308.0);
    public static readonly StyledProperty<double> ExpandedHeightProperty = AvaloniaProperty.Register<M3ContainerMorphHost, double>(nameof(ExpandedHeight), 156.0);
    public static readonly StyledProperty<CornerRadius> CollapsedCornerRadiusProperty = AvaloniaProperty.Register<M3ContainerMorphHost, CornerRadius>(nameof(CollapsedCornerRadius), new CornerRadius(24));
    public static readonly StyledProperty<CornerRadius> ExpandedCornerRadiusProperty = AvaloniaProperty.Register<M3ContainerMorphHost, CornerRadius>(nameof(ExpandedCornerRadius), new CornerRadius(20));

    private Border? surfaceBorder;
    private ContentPresenter? collapsedPresenter;
    private ContentPresenter? expandedPresenter;
    private int morphGeneration;

    public bool IsExpanded { get => GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    public object? CollapsedContent { get => GetValue(CollapsedContentProperty); set => SetValue(CollapsedContentProperty, value); }
    public object? ExpandedContent { get => GetValue(ExpandedContentProperty); set => SetValue(ExpandedContentProperty, value); }
    public double CollapsedWidth { get => GetValue(CollapsedWidthProperty); set => SetValue(CollapsedWidthProperty, value); }
    public double CollapsedHeight { get => GetValue(CollapsedHeightProperty); set => SetValue(CollapsedHeightProperty, value); }
    public double ExpandedWidth { get => GetValue(ExpandedWidthProperty); set => SetValue(ExpandedWidthProperty, value); }
    public double ExpandedHeight { get => GetValue(ExpandedHeightProperty); set => SetValue(ExpandedHeightProperty, value); }
    public CornerRadius CollapsedCornerRadius { get => GetValue(CollapsedCornerRadiusProperty); set => SetValue(CollapsedCornerRadiusProperty, value); }
    public CornerRadius ExpandedCornerRadius { get => GetValue(ExpandedCornerRadiusProperty); set => SetValue(ExpandedCornerRadiusProperty, value); }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        surfaceBorder = e.NameScope.Find<Border>("PART_Surface");
        collapsedPresenter = e.NameScope.Find<ContentPresenter>("PART_Collapsed");
        expandedPresenter = e.NameScope.Find<ContentPresenter>("PART_Expanded");
        SnapToState(IsExpanded);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExpandedProperty)
            AnimateToState(IsExpanded);
        else if (change.Property == CollapsedWidthProperty || change.Property == CollapsedHeightProperty ||
                 change.Property == ExpandedWidthProperty || change.Property == ExpandedHeightProperty ||
                 change.Property == CollapsedCornerRadiusProperty || change.Property == ExpandedCornerRadiusProperty)
            SnapToState(IsExpanded);
    }

    private void AnimateToState(bool expanding)
    {
        var token = ++morphGeneration;
        var spatial = M3MotionTokens.ResolveCurrent(M3MotionRole.SpatialSlow);
        var effects = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsDefault);
        if (spatial.IsInstant || surfaceBorder is null || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            SnapToState(expanding);
            return;
        }

        collapsedPresenter?.SetCurrentValue(IsVisibleProperty, true);
        expandedPresenter?.SetCurrentValue(IsVisibleProperty, true);
        var startTicks = Stopwatch.GetTimestamp();
        var durationSeconds = spatial.SettlingDuration.TotalSeconds;

        void Step(TimeSpan _)
        {
            if (token != morphGeneration || VisualRoot is null) return;
            var p = Math.Clamp(Stopwatch.GetElapsedTime(startTicks).TotalSeconds / durationSeconds, 0.0, 1.0);
            var s = M3SpringEasing.Evaluate(p, spatial);
            var t = expanding ? s : 1.0 - s;

            var width = Math.Max(0.0, CollapsedWidth + (ExpandedWidth - CollapsedWidth) * t);
            var height = Math.Max(0.0, CollapsedHeight + (ExpandedHeight - CollapsedHeight) * t);
            var radius = M3CompositionBehaviors.InterpolateCornerRadius(CollapsedCornerRadius, ExpandedCornerRadius, t);
            var outAlpha = 1.0 - M3SpringEasing.Evaluate(Math.Clamp(p / 0.35, 0.0, 1.0), effects);
            var inAlpha = M3SpringEasing.Evaluate(Math.Clamp((p - 0.30) / 0.70, 0.0, 1.0), effects);

            ApplyFrame(width, height, radius,
                Math.Clamp(expanding ? outAlpha : inAlpha, 0.0, 1.0),
                Math.Clamp(expanding ? inAlpha : outAlpha, 0.0, 1.0),
                p >= 1.0 ? expanding : null);

            if (p < 1.0) topLevel.RequestAnimationFrame(Step);
        }

        topLevel.RequestAnimationFrame(Step);
    }

    private void SnapToState(bool expanded)
    {
        morphGeneration++;
        ApplyFrame(
            expanded ? ExpandedWidth : CollapsedWidth,
            expanded ? ExpandedHeight : CollapsedHeight,
            expanded ? ExpandedCornerRadius : CollapsedCornerRadius,
            expanded ? 0.0 : 1.0,
            expanded ? 1.0 : 0.0,
            expanded);
    }

    private void ApplyFrame(double width, double height, CornerRadius radius, double collapsedOpacity, double expandedOpacity, bool? finalExpanded)
    {
        if (surfaceBorder is not null)
        {
            surfaceBorder.Width = width;
            surfaceBorder.Height = height;
            surfaceBorder.CornerRadius = radius;
        }
        if (collapsedPresenter is not null)
        {
            collapsedPresenter.Opacity = collapsedOpacity;
            collapsedPresenter.IsHitTestVisible = finalExpanded is false;
            collapsedPresenter.IsVisible = finalExpanded is not true && collapsedOpacity > 0.001;
        }
        if (expandedPresenter is not null)
        {
            expandedPresenter.Opacity = expandedOpacity;
            expandedPresenter.IsHitTestVisible = finalExpanded is true;
            expandedPresenter.IsVisible = finalExpanded is not false && expandedOpacity > 0.001;
        }
    }
}
