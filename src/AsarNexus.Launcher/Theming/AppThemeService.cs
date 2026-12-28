using System.Collections.Frozen;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AsarNexus.Launcher.Client;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using MaterialColorUtilities.Palettes;

namespace AsarNexus.Launcher.Theming;

// System is retained only for deserializing older launcher settings.
public enum ThemeModePreference { System, Light, Dark }

/// <summary>Single-track M3 HCT theme service implementing <see cref="IAppThemeState"/> directly.</summary>
public sealed class AppThemeService : IAppThemeState, INotifyPropertyChanged, IDisposable
{
    public const uint DefaultSeedArgb = 0xFF006B5E;
    private const uint ReadySeedArgb = 0xFF1B873F, WarningSeedArgb = 0xFFC77700, InfoSeedArgb = 0xFF0B6BCB;

    private enum PaletteKind : byte { Primary, Secondary, Tertiary, Error, Neutral, NeutralVariant, Success, Warning, Info }

    private static readonly (string Key, PaletteKind Kind, byte LightTone, byte DarkTone)[] RoleSpecs =
    [
        ("Primary", PaletteKind.Primary, 40, 80), ("OnPrimary", PaletteKind.Primary, 100, 20),
        ("PrimaryContainer", PaletteKind.Primary, 90, 30), ("OnPrimaryContainer", PaletteKind.Primary, 10, 90),
        ("Secondary", PaletteKind.Secondary, 40, 80), ("OnSecondary", PaletteKind.Secondary, 100, 20),
        ("SecondaryContainer", PaletteKind.Secondary, 90, 30), ("OnSecondaryContainer", PaletteKind.Secondary, 10, 90),
        ("Tertiary", PaletteKind.Tertiary, 40, 80), ("OnTertiary", PaletteKind.Tertiary, 100, 20),
        ("TertiaryContainer", PaletteKind.Tertiary, 90, 30), ("OnTertiaryContainer", PaletteKind.Tertiary, 10, 90),
        ("Error", PaletteKind.Error, 40, 80), ("OnError", PaletteKind.Error, 100, 20),
        ("ErrorContainer", PaletteKind.Error, 90, 30), ("OnErrorContainer", PaletteKind.Error, 10, 90),
        ("Surface", PaletteKind.Neutral, 98, 6), ("OnSurface", PaletteKind.Neutral, 10, 90),
        ("SurfaceVariant", PaletteKind.NeutralVariant, 90, 30), ("OnSurfaceVariant", PaletteKind.NeutralVariant, 30, 80),
        ("SurfaceDim", PaletteKind.Neutral, 87, 6), ("SurfaceBright", PaletteKind.Neutral, 98, 24),
        ("SurfaceContainerLowest", PaletteKind.Neutral, 100, 4), ("SurfaceContainerLow", PaletteKind.Neutral, 96, 10),
        ("SurfaceContainer", PaletteKind.Neutral, 94, 12), ("SurfaceContainerHigh", PaletteKind.Neutral, 92, 17),
        ("SurfaceContainerHighest", PaletteKind.Neutral, 90, 22),
        ("InverseSurface", PaletteKind.Neutral, 20, 90), ("InverseOnSurface", PaletteKind.Neutral, 95, 20),
        ("InversePrimary", PaletteKind.Primary, 80, 40),
        ("Outline", PaletteKind.NeutralVariant, 50, 60), ("OutlineVariant", PaletteKind.NeutralVariant, 80, 30),
        ("Scrim", PaletteKind.Neutral, 0, 0), ("Shadow", PaletteKind.Neutral, 0, 0),
        ("Success", PaletteKind.Success, 40, 80), ("OnSuccess", PaletteKind.Success, 100, 20),
        ("SuccessContainer", PaletteKind.Success, 90, 30), ("OnSuccessContainer", PaletteKind.Success, 10, 90),
        ("Warning", PaletteKind.Warning, 40, 80), ("OnWarning", PaletteKind.Warning, 100, 20),
        ("WarningContainer", PaletteKind.Warning, 90, 30), ("OnWarningContainer", PaletteKind.Warning, 10, 90),
        ("Info", PaletteKind.Info, 40, 80), ("OnInfo", PaletteKind.Info, 100, 20),
        ("InfoContainer", PaletteKind.Info, 90, 30), ("OnInfoContainer", PaletteKind.Info, 10, 90),
    ];

    public static Color DefaultSeed { get; } = Color.FromUInt32(DefaultSeedArgb);
    public static IReadOnlyList<string> CanonicalM3RoleNames { get; } = RoleSpecs[..34].Select(static r => r.Key).ToArray();

    private readonly ResourceDictionary dynamicPalette = new();
    private Application? attachedApp;
    private IPlatformSettings? platformSettings;
    private ThemeModePreference themePreference = ThemeModePreference.Dark;
    private bool followSystemAccent = true, disposed;
    private Color seedColor = DefaultSeed;
    private Color? platformAccentColor;
    private IReadOnlyDictionary<string, Color> currentPalette;

    public AppThemeService()
    {
        currentPalette = BuildPalette(seedColor, isDark: true);
        ApplyToDictionary(dynamicPalette, currentPalette);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ThemeChanged;

    public ThemeModePreference ThemePreference
    {
        get => themePreference;
        set
        {
            value = value == ThemeModePreference.Light ? ThemeModePreference.Light : ThemeModePreference.Dark;
            if (themePreference == value) return;
            themePreference = value;
            Notify();
            RefreshPalette();
        }
    }
    public bool FollowSystemAccent { get => followSystemAccent; set { if (followSystemAccent == value) return; followSystemAccent = value; Notify(); RefreshPalette(); } }
    public Color SeedColor { get => seedColor; set { if (seedColor == value) return; seedColor = value; Notify(); RefreshPalette(); } }
    public Color EffectiveSeedColor => followSystemAccent && platformAccentColor is { A: > 0 } accent ? accent : seedColor;
    public bool IsDarkTheme => themePreference == ThemeModePreference.Dark;
    public IReadOnlyDictionary<string, Color> CurrentPalette => currentPalette;
    public ResourceDictionary DynamicPalette => dynamicPalette;

    public void Attach(Application app)
    {
        Detach();
        attachedApp = app;
        if (!app.Resources.MergedDictionaries.Contains(dynamicPalette)) app.Resources.MergedDictionaries.Add(dynamicPalette);
        if ((platformSettings = app.PlatformSettings) is not null)
        {
            platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
            ReadPlatformColors(platformSettings.GetColorValues());
        }
        RefreshPalette();
    }

    public void Detach()
    {
        if (platformSettings is not null) { platformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged; platformSettings = null; }
        attachedApp = null;
    }

    public void Dispose() { if (disposed) return; disposed = true; Detach(); }
    public void CycleThemePreference() => ThemePreference = IsDarkTheme ? ThemeModePreference.Light : ThemeModePreference.Dark;
    public void UpdatePlatformColorValues(PlatformColorValues values) { ReadPlatformColors(values); RefreshPalette(); }

    public static IReadOnlyDictionary<string, Color> BuildPalette(Color seed, bool isDark)
    {
        var core = CorePalette.Of(seed.ToUInt32() | 0xFF000000u);
        var (success, warning, info) = (CorePalette.Of(ReadySeedArgb).Primary, CorePalette.Of(WarningSeedArgb).Primary, CorePalette.Of(InfoSeedArgb).Primary);
        var dict = new Dictionary<string, Color>(RoleSpecs.Length, StringComparer.Ordinal);
        foreach (var (key, kind, lightTone, darkTone) in RoleSpecs)
        {
            var tones = kind switch
            {
                PaletteKind.Primary => core.Primary, PaletteKind.Secondary => core.Secondary,
                PaletteKind.Tertiary => core.Tertiary, PaletteKind.Error => core.Error,
                PaletteKind.Neutral => core.Neutral, PaletteKind.NeutralVariant => core.NeutralVariant,
                PaletteKind.Success => success, PaletteKind.Warning => warning, _ => info,
            };
            dict[key] = Color.FromUInt32(tones[isDark ? darkTone : lightTone]);
        }
        return dict.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static void ApplyToDictionary(IResourceDictionary target, IReadOnlyDictionary<string, Color> roles)
    {
        foreach (var (key, color) in roles) SetRole(target, $"{key}Color", key, color);
        var (primary, error, onSurface) = (roles["Primary"], roles["Error"], roles["OnSurface"]);

        SetRole(target, "PrimaryFillColor", "PrimaryFill", primary);
        SetRole(target, "OnPrimaryFillColor", "OnPrimaryFill", roles["OnPrimary"]);
        SetRole(target, "ErrorFillColor", "ErrorFill", error);
        SetRole(target, "OnErrorFillColor", "OnErrorFill", roles["OnError"]);
        SetRole(target, "ErrorLowColor", "ErrorLowBrush", roles["ErrorContainer"]);
        target["ErrorBrush"] = new SolidColorBrush(error);
        SetRole(target, "SurfaceTintColor", "SurfaceTint", primary);
        SetRole(target, "AccentColor", "Accent", primary);
        SetRole(target, "AccentStrongColor", "AccentStrong", primary);

        target["OnSurface12"] = new SolidColorBrush(WithAlpha(onSurface, 0x1F));
        target["OnSurface38"] = new SolidColorBrush(WithAlpha(onSurface, 0x61));
        SetRole(target, "OnSurfaceMutedColor", "OnSurfaceMuted", WithAlpha(roles["OnSurfaceVariant"], 0xCC));
        SetRole(target, "OnSurfaceStrongColor", "OnSurfaceStrong", onSurface);
        target["Scrim32"] = new SolidColorBrush(WithAlpha(roles["Scrim"], 0x52));
    }

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues v)
    {
        if (Dispatcher.UIThread.CheckAccess()) UpdatePlatformColorValues(v);
        else Dispatcher.UIThread.Post(() => UpdatePlatformColorValues(v));
    }

    private void ReadPlatformColors(PlatformColorValues v) => platformAccentColor = v.AccentColor1.A > 0 ? v.AccentColor1 : null;

    private void RefreshPalette()
    {
        currentPalette = BuildPalette(EffectiveSeedColor, IsDarkTheme);
        if (attachedApp is not null)
            attachedApp.RequestedThemeVariant = IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        ApplyToDictionary(dynamicPalette, currentPalette);
        Notify(nameof(EffectiveSeedColor));
        Notify(nameof(IsDarkTheme));
        Notify(nameof(CurrentPalette));
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void SetRole(IResourceDictionary t, string ck, string bk, Color c) { t[ck] = c; t[bk] = new SolidColorBrush(c); }
    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    private void Notify([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
