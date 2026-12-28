using AsarNexus.Contracts.Coop;

namespace AsarNexus.Contracts.Environment;

public enum LaunchIntentMode { StandbyLocal = 1, MainMenu = 2 }
public enum ForgeScreenMode { Window, FullScreen, Borderless }
public enum ForgeSliceKind { PackageFile, ImageHeaders, Exports, SourceRegistry }
public enum ForgePerfOverlayMode { Off = 0, FpsOnly = 1, FullTelemetry = 2 }

public sealed record ForgeEnvironmentRequest(
    string? CacheRoot = null,
    string? DsRuntimeRoot = null,
    OverlayProgramSource OverlayProgramSource = OverlayProgramSource.StorePackage,
    string? OverlayUnpackedProgramRoot = null,
    string? OverlayX1SourceRoot = null,
    DsRuntimeKind? DsExpectedKind = null,
    long DsQuerySequence = 0)
{
    public DsRuntimeQuery GetDsRuntimeQuery() =>
        new(DsRuntimeRoot, DsExpectedKind, OverlayProgramSource, OverlayUnpackedProgramRoot, OverlayX1SourceRoot, DsQuerySequence);
}

public sealed record ForgeDisplayOptions(bool HighFrameRate = false, int FrameRate = 60,
    float FieldOfView = 78, ForgeScreenMode ScreenMode = ForgeScreenMode.FullScreen,
    ForgeScreenMode FullScreenKind = ForgeScreenMode.FullScreen, int ResolutionHeight = 0)
{
    public static ReadOnlySpan<int> PresetResolutionHeights => [720, 900, 1080, 1440, 2160];
}

public sealed record ForgePerfOverlayOptions(ForgePerfOverlayMode Mode = ForgePerfOverlayMode.Off, string? ToggleKey = "F4");

public sealed record ForgeSpartanOptions(bool Enabled = false, byte? Osiris = null, byte? BlueTeam = null, bool InGameSelection = false);

public sealed record ForgeLaunchRequest(string CacheRoot, LaunchIntentMode Intent = LaunchIntentMode.MainMenu,
    ForgeDisplayOptions? Display = null, ForgeSpartanOptions? Spartans = null,
    ForgePerfOverlayOptions? PerfOverlay = null);

public sealed record ForgeLiveOptions(ForgeSpartanOptions? Spartans = null,
    int? ResolutionHeight = null, ForgePerfOverlayOptions? PerfOverlay = null);

public sealed record ForgeSliceRequest(
    ForgeSliceKind Kind,
    string? RelativePath = null,
    ulong Offset = 0,
    int Count = 65536,
    string? DestinationPath = null);

public sealed record ForgeSliceResult(
    ForgeSliceKind Kind,
    ulong Offset,
    ulong Length,
    byte[] Bytes,
    string? WrittenPath = null,
    long LastWriteFileTime = 0,
    string? Sha256 = null);

public sealed record ForgeStagedMapInfo(
    string SourcePath,
    string CachePath,
    string Sha256);

public sealed record ForgeConversionCaptureRequest(
    string CacheRoot,
    string[]? AudioPackagePaths = null,
    bool CaptureNativeSchemas = true,
    bool CaptureSourceRegistry = true,
    bool CaptureExecutableSha256 = true,
    ForgeStagedMapInfo[]? StagedMaps = null,
    bool ActivateIfNotRunning = true);

public sealed record ForgeSourceRegistrySlot(
    int Index,
    uint MapId,
    int Mission,
    int Sublevel,
    byte[] Modules);

public sealed record ForgeAudioHeaderSnapshot(
    string RelativePath,
    long Length,
    long LastWriteFileTime,
    string TableRelativePath,
    string TableSha256,
    int TableLength);

public sealed record ForgeConversionCaptureResult(
    string PackageFullName,
    string InstallDirectory,
    string? ExecutableSha256,
    long ExecutableLength,
    string? NativeSchemaSnapshotPath,
    string? NativeSchemaSnapshotSha256,
    int NativeSchemaCount,
    ForgeSourceRegistrySlot[] SourceRegistrySlots,
    ForgeAudioHeaderSnapshot[] AudioHeaderSnapshots,
    bool ActivatedByCapture = false,
    int CapturedForgePid = 0,
    long CapturedForgeCreationFileTime = 0);

public sealed record ForgeReleaseCaptureRequest(
    int Pid,
    long CreationFileTime,
    int GracefulTimeoutMs = 10000);
