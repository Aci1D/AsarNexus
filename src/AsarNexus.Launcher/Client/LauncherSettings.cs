using System.Globalization;
using System.Text.Json.Serialization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Theming;
using Avalonia.Media;

namespace AsarNexus.Launcher.Client;

/// <summary>Co-op room host participation mode.</summary>
public enum CoopHostMode
{
    LocalHostLeader = 0,
    DedicatedUnattended = 1,
}

/// <summary>Persisted window size and position for restoring across sessions.</summary>
public sealed record WindowBoundsDraft(
    double Left,
    double Top,
    double Width,
    double Height,
    bool IsMaximized = false)
{
    public bool IsValid =>
        double.IsFinite(Left) && double.IsFinite(Top) &&
        double.IsFinite(Width) && double.IsFinite(Height) &&
        Width >= 720 && Height >= 540;
}

/// <summary>Editable local draft for Halo 5: Forge display preferences.</summary>
public sealed record LaunchDisplayDraft(
    bool HighFrameRate = false,
    int TargetFps = 60,
    float FieldOfView = 78f,
    ForgeScreenMode ScreenMode = ForgeScreenMode.FullScreen,
    int ResolutionHeight = 0,
    ForgePerfOverlayMode PerfOverlayMode = ForgePerfOverlayMode.Off)
{
    public ForgeDisplayOptions ToForgeDisplayOptions()
    {
        var screen = ScreenMode;
        var fullScreenKind = screen == ForgeScreenMode.Borderless
            ? ForgeScreenMode.Borderless
            : ForgeScreenMode.FullScreen;
        return new ForgeDisplayOptions(
            HighFrameRate: HighFrameRate,
            FrameRate: Math.Clamp(TargetFps, 30, 360),
            FieldOfView: Math.Clamp(FieldOfView, 60f, 120f),
            ScreenMode: screen,
            FullScreenKind: fullScreenKind,
            ResolutionHeight: Math.Max(0, ResolutionHeight));
    }

    public ForgePerfOverlayOptions ToForgePerfOverlayOptions() =>
        new(Enum.IsDefined(PerfOverlayMode) ? PerfOverlayMode : ForgePerfOverlayMode.Off, "F4");

    public LaunchDisplayDraft Sanitize() => this with
    {
        TargetFps = Math.Clamp(TargetFps <= 0 ? 60 : TargetFps, 30, 360),
        FieldOfView = Math.Clamp(float.IsFinite(FieldOfView) ? FieldOfView : 78f, 60f, 120f),
        ResolutionHeight = Math.Max(0, ResolutionHeight),
        PerfOverlayMode = Enum.IsDefined(PerfOverlayMode) ? PerfOverlayMode : ForgePerfOverlayMode.Off,
    };
}

/// <summary>Editable local draft for Halo 5 Spartan character overrides.</summary>
public sealed record SpartanDraft(
    bool Enabled = false,
    byte? Osiris = null,
    byte? BlueTeam = null,
    bool InGameSelection = false)
{
    public ForgeSpartanOptions ToForgeSpartanOptions() =>
        new(Enabled, Osiris, BlueTeam, InGameSelection);

    public SpartanDraft Sanitize() => this with
    {
        Osiris = Osiris is <= 3 ? Osiris : null,
        BlueTeam = BlueTeam is <= 3 ? BlueTeam : null,
    };
}

/// <summary>
/// Editable local draft for unified manual dual-endpoint Co-op hosting &amp; staging identity.
/// Strictly separated from active backend <see cref="HostSnapshot"/> / <see cref="CoopRoomView"/>.
/// </summary>
public sealed record CoopNetworkDraft(
    string AdvertisedTcpEndpoint = "",
    string AdvertisedUdpEndpoint = "",
    bool UdpMatchesTcp = true,
    string ListenAddress = "0.0.0.0",
    int ListenPort = 1343,
    CoopHostMode HostMode = CoopHostMode.LocalHostLeader,
    string PlayerDisplayName = "")
{
    public string EffectiveAdvertisedUdpEndpoint =>
        UdpMatchesTcp ? AdvertisedTcpEndpoint : AdvertisedUdpEndpoint;

    public CoopNetworkOptions ToCoopNetworkOptions() => new(
        ListenAddress: string.IsNullOrWhiteSpace(ListenAddress) ? "0.0.0.0" : ListenAddress.Trim(),
        ListenPort: Math.Clamp(ListenPort <= 0 ? 1343 : ListenPort, 1, 65535),
        AdvertisedTcpEndpoint: AdvertisedTcpEndpoint?.Trim() ?? string.Empty,
        AdvertisedUdpEndpoint: EffectiveAdvertisedUdpEndpoint?.Trim() ?? string.Empty);

    public CoopNetworkDraft Sanitize()
    {
        var tcp = AdvertisedTcpEndpoint?.Trim() ?? string.Empty;
        var udp = UdpMatchesTcp ? tcp : (AdvertisedUdpEndpoint?.Trim() ?? string.Empty);
        var listen = string.IsNullOrWhiteSpace(ListenAddress) ? "0.0.0.0" : ListenAddress.Trim();
        var port = ListenPort is >= 1 and <= 65535 ? ListenPort : 1343;
        var name = PlayerDisplayName?.Trim() ?? string.Empty;
        if (name.Length > 32)
            name = name[..32];
        return this with
        {
            AdvertisedTcpEndpoint = tcp,
            AdvertisedUdpEndpoint = udp,
            ListenAddress = listen,
            ListenPort = port,
            PlayerDisplayName = name,
        };
    }
}

/// <summary>Editable local draft for asset conversion paths and LocalDS runtime build modes.</summary>
public sealed record ConverterPathsDraft(
    string X1SourcePath = "",
    string PcCacheOutputPath = "",
    string DsOutputPath = "",
    DsRuntimeKind DsMode = DsRuntimeKind.Overlay,
    string Language = "English(US)",
    bool KeepRebuildData = false)
{
    public ConverterPathsDraft Sanitize() => this with
    {
        X1SourcePath = X1SourcePath?.Trim() ?? string.Empty,
        PcCacheOutputPath = PcCacheOutputPath?.Trim() ?? string.Empty,
        DsOutputPath = DsOutputPath?.Trim() ?? string.Empty,
        Language = string.IsNullOrWhiteSpace(Language) ? "English(US)" : Language.Trim(),
    };
}

/// <summary>
/// Co-op server runtime and shared dedicated server directory, edited on the Resources page.
/// The Overlay X1 root is deliberately absent: it follows <see cref="ConverterPathsDraft.X1SourcePath"/>.
/// </summary>
public sealed record CoopServerSettingsDraft(
    string RuntimeRoot = "",
    string OverlayUnpackedProgramRoot = "",
    OverlayProgramSource? OverlayProgramSource = null,
    string? RuntimeUnpackedProgramRootOverride = null)
{
    public CoopServerSettingsDraft Sanitize() => this with
    {
        RuntimeRoot = RuntimeRoot?.Trim() ?? string.Empty,
        OverlayUnpackedProgramRoot = OverlayUnpackedProgramRoot?.Trim() ?? string.Empty,
        OverlayProgramSource = OverlayProgramSource is { } source && Enum.IsDefined(source) ? source : null,
        RuntimeUnpackedProgramRootOverride = string.IsNullOrWhiteSpace(RuntimeUnpackedProgramRootOverride)
            ? null : RuntimeUnpackedProgramRootOverride.Trim(),
    };
}

/// <summary>
/// Editable local draft for optional built-in Virtual LAN relay preferences.
/// Network secrets and session join codes are NEVER persisted here.
/// </summary>
public sealed record VirtualLanDraft(string CustomRelayNodes = "")
{
    public VirtualLanDraft Sanitize()
    {
        var raw = CustomRelayNodes?.Trim() ?? string.Empty;
        if (raw.Length > 1024)
            raw = raw[..1024];
        return this with { CustomRelayNodes = raw };
    }
}

/// <summary>
/// Strict Draft-only local launcher settings persisted atomically to
/// <c>%LOCALAPPDATA%\AsarNexus\launcher-settings.json</c>.
/// Active daemon/game state is NEVER stored here.
/// </summary>
public sealed record LauncherSettings
{
    public const int CurrentSchemaVersion = 2;
    public const string DefaultSeedHex = "#006B5E";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public ThemeModePreference ThemeMode { get; init; } = ThemeModePreference.Dark;
    public bool FollowSystemAccent { get; init; } = true;
    public string SeedColorHex { get; init; } = DefaultSeedHex;
    public string Language { get; init; } = string.Empty;
    public WindowBoundsDraft? WindowBounds { get; init; }
    public LaunchDisplayDraft LaunchDisplayDraft { get; init; } = new();
    public SpartanDraft SpartanDraft { get; init; } = new();
    public CoopNetworkDraft CoopNetworkDraft { get; init; } = new();
    public CoopServerSettingsDraft CoopServerSettingsDraft { get; init; } = new();
    public VirtualLanDraft VirtualLanDraft { get; init; } = new();
    public ConverterPathsDraft ConverterPathsDraft { get; init; } = new();
    public string? LastSeenAboutVersion { get; init; }

    public static LauncherSettings CreateDefault() => new();

    public LauncherSettings Sanitize()
    {
        var normalizedHex = TryParseSeedColor(SeedColorHex, out var parsed)
            ? FormatColorHex(parsed)
            : DefaultSeedHex;

        var lang = Language?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(lang))
        {
            lang = lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
        }

        return this with
        {
            SchemaVersion = CurrentSchemaVersion,
            ThemeMode = ThemeMode == ThemeModePreference.Light ? ThemeModePreference.Light : ThemeModePreference.Dark,
            SeedColorHex = normalizedHex,
            Language = lang,
            WindowBounds = WindowBounds is { IsValid: true } bounds ? bounds : null,
            LaunchDisplayDraft = (LaunchDisplayDraft ?? new LaunchDisplayDraft()).Sanitize(),
            SpartanDraft = (SpartanDraft ?? new SpartanDraft()).Sanitize(),
            CoopNetworkDraft = (CoopNetworkDraft ?? new CoopNetworkDraft()).Sanitize(),
            CoopServerSettingsDraft = (CoopServerSettingsDraft ?? new CoopServerSettingsDraft()).Sanitize(),
            VirtualLanDraft = (VirtualLanDraft ?? new VirtualLanDraft()).Sanitize(),
            ConverterPathsDraft = (ConverterPathsDraft ?? new ConverterPathsDraft()).Sanitize(),
        };
    }

    public static bool TryParseSeedColor(string? hex, out Color color)
    {
        color = AppThemeService.DefaultSeed;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        var span = hex.AsSpan().Trim();
        if (span.StartsWith('#'))
            span = span[1..];

        if (span.Length == 6 && uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            color = Color.FromUInt32(0xFF000000u | rgb);
            return true;
        }

        if (span.Length == 8 && uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
        {
            color = Color.FromUInt32(0xFF000000u | argb);
            return true;
        }

        return false;
    }

    public static string FormatColorHex(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LauncherSettings))]
[JsonSerializable(typeof(WindowBoundsDraft))]
[JsonSerializable(typeof(LaunchDisplayDraft))]
[JsonSerializable(typeof(ForgePerfOverlayMode))]
[JsonSerializable(typeof(SpartanDraft))]
[JsonSerializable(typeof(CoopNetworkDraft))]
[JsonSerializable(typeof(CoopServerSettingsDraft))]
[JsonSerializable(typeof(VirtualLanDraft))]
[JsonSerializable(typeof(ConverterPathsDraft))]
public sealed partial class LauncherSettingsJsonContext : JsonSerializerContext;
