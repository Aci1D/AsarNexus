using Avalonia;
using Avalonia.Animation;
using Avalonia.Media;
using Avalonia.Styling;

namespace AsarNexus.Launcher.Motion;

/// <summary>Material 3 Standard Y-axis Shared Axis page transition (<see cref="IPageTransition"/>).</summary>
public sealed class M3SharedAxisTransition : IPageTransition
{
    public double SlideDistance { get; set; } = 16.0;
    public M3MotionRole SpatialRole { get; set; } = M3MotionRole.SpatialDefault;

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;

        var spatial = M3MotionTokens.ResolveCurrent(SpatialRole);
        var fadeOut = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsFast);
        var fadeIn = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsDefault);
        if (spatial.IsInstant)
        {
            ApplyFinalState(from, to);
            return;
        }

        var direction = forward ? 1.0 : -1.0;
        var tasks = new List<Task>(4);
        if (from is not null)
        {
            from.RenderTransformOrigin = RelativePoint.Center;
            from.RenderTransform = new TranslateTransform(0.0, 0.0);
            tasks.Add(M3DialogMotion.CreateSpringAnimation(
                fadeOut,
                (Visual.OpacityProperty, 1.0, 0.0),
                (TranslateTransform.YProperty, 0.0, -direction * SlideDistance * 0.6)).RunAsync(from, cancellationToken));
        }

        if (to is not null)
        {
            to.RenderTransformOrigin = RelativePoint.Center;
            to.RenderTransform = new TranslateTransform(0.0, direction * SlideDistance);
            to.IsVisible = true;
            to.Opacity = 0.0;
            var delay = TimeSpan.FromMilliseconds(Math.Min(45.0, fadeIn.SettlingDuration.TotalMilliseconds * 0.2));
            tasks.Add(M3DialogMotion.CreateSpringAnimation(fadeIn, delay, (Visual.OpacityProperty, 0.0, 1.0)).RunAsync(to, cancellationToken));
            tasks.Add(M3DialogMotion.CreateSpringAnimation(spatial, (TranslateTransform.YProperty, direction * SlideDistance, 0.0)).RunAsync(to, cancellationToken));
        }

        try { await Task.WhenAll(tasks).ConfigureAwait(true); }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                ApplyFinalState(from, to);
        }
    }

    private static void ApplyFinalState(Visual? from, Visual? to)
    {
        if (from is not null) { from.IsVisible = false; from.Opacity = 1.0; from.RenderTransform = null; }
        if (to is not null) { to.IsVisible = true; to.Opacity = 1.0; to.RenderTransform = null; }
    }
}

/// <summary>Material 3 Dialog modal entrance/exit helper and shared two-keyframe spring factory.</summary>
public static class M3DialogMotion
{
    public const double EntranceStartScale = 0.92;
    public const double ExitEndScale = 0.94;

    internal static Animation CreateSpringAnimation(
        M3SpringSpec spec,
        params ReadOnlySpan<(AvaloniaProperty Property, object Start, object End)> tracks) =>
        CreateSpringAnimation(spec, TimeSpan.Zero, tracks);

    internal static Animation CreateSpringAnimation(
        M3SpringSpec spec,
        TimeSpan delay,
        params ReadOnlySpan<(AvaloniaProperty Property, object Start, object End)> tracks)
    {
        var startFrame = new KeyFrame { Cue = new Cue(0.0) };
        var endFrame = new KeyFrame { Cue = new Cue(1.0) };
        foreach (var (property, start, end) in tracks)
        {
            startFrame.Setters.Add(new Setter(property, start));
            endFrame.Setters.Add(new Setter(property, end));
        }

        return new Animation
        {
            Duration = spec.SettlingDuration,
            Delay = delay,
            FillMode = FillMode.Forward,
            Easing = new M3SpringEasing(spec),
            Children = { startFrame, endFrame },
        };
    }

    public static async Task AnimateOpenAsync(Visual dialogSurface, Visual? scrim = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        var spatial = M3MotionTokens.ResolveCurrent(M3MotionRole.SpatialDefault);
        var effects = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsDefault);

        dialogSurface.IsVisible = true;
        if (scrim is not null) scrim.IsVisible = true;
        if (spatial.IsInstant)
        {
            ResetModal(dialogSurface, scrim, visible: true);
            return;
        }

        dialogSurface.RenderTransformOrigin = RelativePoint.Center;
        dialogSurface.RenderTransform = new ScaleTransform(EntranceStartScale, EntranceStartScale);
        dialogSurface.Opacity = 0.0;

        var scaleAnim = CreateSpringAnimation(spatial,
            (ScaleTransform.ScaleXProperty, EntranceStartScale, 1.0),
            (ScaleTransform.ScaleYProperty, EntranceStartScale, 1.0));
        var fadeAnim = CreateSpringAnimation(effects, (Visual.OpacityProperty, 0.0, 1.0));

        var tasks = new List<Task>(3) { scaleAnim.RunAsync(dialogSurface, ct), fadeAnim.RunAsync(dialogSurface, ct) };
        if (scrim is not null) { scrim.Opacity = 0.0; tasks.Add(fadeAnim.RunAsync(scrim, ct)); }

        try { await Task.WhenAll(tasks).ConfigureAwait(true); }
        finally { if (!ct.IsCancellationRequested) ResetModal(dialogSurface, scrim, visible: true); }
    }

    public static async Task AnimateCloseAsync(Visual dialogSurface, Visual? scrim = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        var effects = M3MotionTokens.ResolveCurrent(M3MotionRole.EffectsFast);
        if (effects.IsInstant)
        {
            ResetModal(dialogSurface, scrim, visible: false);
            return;
        }

        dialogSurface.RenderTransformOrigin = RelativePoint.Center;
        dialogSurface.RenderTransform = new ScaleTransform(1.0, 1.0);

        var closeSurface = CreateSpringAnimation(effects,
            (Visual.OpacityProperty, 1.0, 0.0),
            (ScaleTransform.ScaleXProperty, 1.0, ExitEndScale),
            (ScaleTransform.ScaleYProperty, 1.0, ExitEndScale));

        var tasks = new List<Task>(2) { closeSurface.RunAsync(dialogSurface, ct) };
        if (scrim is not null)
            tasks.Add(CreateSpringAnimation(effects, (Visual.OpacityProperty, 1.0, 0.0)).RunAsync(scrim, ct));

        try { await Task.WhenAll(tasks).ConfigureAwait(true); }
        finally { if (!ct.IsCancellationRequested) ResetModal(dialogSurface, scrim, visible: false); }
    }

    private static void ResetModal(Visual surface, Visual? scrim, bool visible)
    {
        surface.IsVisible = visible;
        surface.Opacity = 1.0;
        surface.RenderTransform = null;
        if (scrim is not null) { scrim.IsVisible = visible; scrim.Opacity = 1.0; }
    }
}
