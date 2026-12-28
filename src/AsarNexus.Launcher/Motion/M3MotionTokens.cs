using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AsarNexus.Launcher.Motion;

/// <summary>Semantic Material 3 Standard motion role.</summary>
public enum M3MotionRole
{
    SpatialFast,
    SpatialDefault,
    SpatialSlow,
    EffectsFast,
    EffectsDefault,
    EffectsSlow,
}

/// <summary>
/// Immutable physical spring parameters following the Material 3 Standard spring model
/// (<c>m * x'' + c * x' + k * (x - 1) = 0</c>, with <c>c = 2 * zeta * sqrt(k * m)</c>).
/// </summary>
public readonly record struct M3SpringSpec(
    double Stiffness,
    double DampingRatio,
    TimeSpan SettlingDuration,
    double Mass = 1.0)
{
    public static M3SpringSpec Instant { get; } = new(0.0, 1.0, TimeSpan.Zero, 1.0);

    public bool IsInstant => Stiffness <= 0.0 || Mass <= 0.0 || SettlingDuration <= TimeSpan.Zero;
}

/// <summary>
/// Material 3 Standard spring tokens and automatic Windows reduced-motion resolver.
/// Zero reflection, 100% NativeAOT safe.
/// </summary>
public static class M3MotionTokens
{
    private static readonly Lock Sync = new();
    private static bool? systemReducedMotionOverride;

    // Material 3 Standard spatial springs (restrained, zero bouncy overshoot)
    public static M3SpringSpec StandardSpatialFast { get; } = new(1400.0, 0.95, TimeSpan.FromMilliseconds(200));
    public static M3SpringSpec StandardSpatialDefault { get; } = new(700.0, 0.95, TimeSpan.FromMilliseconds(280));
    public static M3SpringSpec StandardSpatialSlow { get; } = new(300.0, 0.95, TimeSpan.FromMilliseconds(380));

    // Material 3 Effects springs (critically damped zeta = 1.0, zero overshoot)
    public static M3SpringSpec EffectsFast { get; } = new(3800.0, 1.0, TimeSpan.FromMilliseconds(150));
    public static M3SpringSpec EffectsDefault { get; } = new(1600.0, 1.0, TimeSpan.FromMilliseconds(200));
    public static M3SpringSpec EffectsSlow { get; } = new(800.0, 1.0, TimeSpan.FromMilliseconds(280));

    /// <summary>Optional test/override hook for OS reduced-motion detection (null queries live OS).</summary>
    internal static bool? SystemReducedMotionOverride
    {
        get { lock (Sync) return systemReducedMotionOverride; }
        set { lock (Sync) systemReducedMotionOverride = value; }
    }

    public static M3SpringSpec Resolve(M3MotionRole role, bool osReducedMotion = false) =>
        osReducedMotion ? M3SpringSpec.Instant : role switch
        {
            M3MotionRole.SpatialFast => StandardSpatialFast,
            M3MotionRole.SpatialDefault => StandardSpatialDefault,
            M3MotionRole.SpatialSlow => StandardSpatialSlow,
            M3MotionRole.EffectsFast => EffectsFast,
            M3MotionRole.EffectsDefault => EffectsDefault,
            M3MotionRole.EffectsSlow => EffectsSlow,
            _ => StandardSpatialDefault,
        };

    public static M3SpringSpec ResolveCurrent(M3MotionRole role) =>
        Resolve(role, QuerySystemReducedMotion());

    public static bool QuerySystemReducedMotion()
    {
        lock (Sync)
        {
            if (systemReducedMotionOverride is { } forced)
                return forced;
        }
        return OperatingSystem.IsWindows() && ReadWindowsReducedMotion();
    }

    /// <summary>
    /// Pure parser for Windows accessibility animation settings:
    /// <c>MinAnimate == "0"</c> or cleared UIEFFECTS (<c>mask[3] &amp; 0x80</c>) / CLIENTAREAANIMATION (<c>mask[4] &amp; 0x02</c>) bits.
    /// </summary>
    public static bool ParseWindowsReducedMotion(byte[]? userPreferencesMask, string? minAnimate)
    {
        if (string.Equals(minAnimate?.Trim(), "0", StringComparison.Ordinal))
            return true;

        if (userPreferencesMask is { Length: >= 5 })
        {
            var uiEffectsEnabled = (userPreferencesMask[3] & 0x80) != 0;
            var clientAreaAnimationEnabled = (userPreferencesMask[4] & 0x02) != 0;
            if (!uiEffectsEnabled || !clientAreaAnimationEnabled)
                return true;
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadWindowsReducedMotion()
    {
        try
        {
            byte[]? mask;
            string? minAnimate;
            using (var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                mask = desktop?.GetValue("UserPreferencesMask") as byte[];
            using (var metrics = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics"))
                minAnimate = metrics?.GetValue("MinAnimate") as string;
            return ParseWindowsReducedMotion(mask, minAnimate);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
