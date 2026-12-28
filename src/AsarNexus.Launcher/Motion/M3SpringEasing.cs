using Avalonia.Animation.Easings;

namespace AsarNexus.Launcher.Motion;

/// <summary>
/// Analytical closed-form damped harmonic spring easing implementing Avalonia's <see cref="Easing"/>.
/// Supports underdamped (<c>zeta &lt; 1</c>), critically damped (<c>zeta == 1</c>), and overdamped (<c>zeta &gt; 1</c>) regimes.
/// </summary>
public sealed class M3SpringEasing(M3SpringSpec spec) : Easing
{
    private const double CriticalTolerance = 1e-6;
    private const double TailBlendStart = 0.85;

    public M3SpringSpec Spec { get; } = spec;

    public override double Ease(double progress) => Evaluate(progress, Spec);

    /// <summary>
    /// Evaluates normalized spring progress on <c>[0, 1]</c>, returning exact <c>0.0</c> at <c>t = 0</c>,
    /// restrained analytical curve when <c>zeta &lt; 1</c>, and exact settled <c>1.0</c> at <c>t = 1</c>.
    /// </summary>
    public static double Evaluate(double progress, M3SpringSpec spec)
    {
        if (double.IsNaN(progress) || progress <= 0.0)
            return 0.0;
        if (progress >= 1.0 || spec.IsInstant)
            return 1.0;

        var elapsedSeconds = progress * spec.SettlingDuration.TotalSeconds;
        var raw = EvaluateUnclamped(elapsedSeconds, spec);
        if (progress <= TailBlendStart)
            return raw;

        // C1-continuous hermite residual taper over the final 15% guarantees exact 1.0 settlement.
        var u = (progress - TailBlendStart) / (1.0 - TailBlendStart);
        var residualWeight = 1.0 - (u * u * (3.0 - 2.0 * u));
        return 1.0 + (raw - 1.0) * residualWeight;
    }

    /// <summary>
    /// Closed-form solution of <c>m * x'' + c * x' + k * (x - 1) = 0</c> with <c>x(0) = 0, x'(0) = 0</c>.
    /// </summary>
    public static double EvaluateUnclamped(double elapsedSeconds, M3SpringSpec spec)
    {
        if (elapsedSeconds <= 0.0)
            return 0.0;
        if (spec.IsInstant)
            return 1.0;

        var omega0 = Math.Sqrt(spec.Stiffness / spec.Mass);
        var zeta = Math.Max(0.0, spec.DampingRatio);

        if (zeta < 1.0 - CriticalTolerance)
        {
            var root = Math.Sqrt(1.0 - zeta * zeta);
            var omegaD = omega0 * root;
            var decay = Math.Exp(-zeta * omega0 * elapsedSeconds);
            return 1.0 - decay * (Math.Cos(omegaD * elapsedSeconds) + (zeta / root) * Math.Sin(omegaD * elapsedSeconds));
        }

        if (zeta <= 1.0 + CriticalTolerance)
        {
            var wt = omega0 * elapsedSeconds;
            return 1.0 - Math.Exp(-wt) * (1.0 + wt);
        }

        var gamma = omega0 * Math.Sqrt(zeta * zeta - 1.0);
        var r1 = -omega0 * zeta + gamma;
        var r2 = -omega0 * zeta - gamma;
        return 1.0 - (r2 * Math.Exp(r1 * elapsedSeconds) - r1 * Math.Exp(r2 * elapsedSeconds)) / (r2 - r1);
    }
}
