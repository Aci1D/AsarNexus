using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;

namespace AsarNexus.Launcher.Client;

/// <summary>
/// Single deterministic builder mapping persisted <see cref="LauncherSettings"/> drafts
/// (and optional page-local overrides) into <see cref="ForgeEnvironmentRequest"/>.
/// </summary>
public static class LauncherEnvironmentRequestBuilder
{
    private static long nextDsQuerySequence;

    public static ForgeEnvironmentRequest Build(
        LauncherSettings? settings,
        string? cacheRootOverride = null,
        string? dsRuntimeRootOverride = null,
        string? overlayX1SourceRootOverride = null,
        DsRuntimeKind? dsExpectedKind = null)
    {
        var current = settings ?? LauncherSettings.CreateDefault();
        var paths = current.ConverterPathsDraft;
        var server = BuildServerSelection(current);

        return new ForgeEnvironmentRequest(
            CacheRoot: TrimOrNull(cacheRootOverride ?? paths?.PcCacheOutputPath),
            DsRuntimeRoot: TrimOrNull(dsRuntimeRootOverride ?? server.RuntimeRoot),
            OverlayProgramSource: server.OverlayProgramSource,
            OverlayUnpackedProgramRoot: server.OverlayUnpackedProgramRoot,
            OverlayX1SourceRoot: TrimOrNull(overlayX1SourceRootOverride) ?? server.OverlayX1SourceRoot,
            DsExpectedKind: dsExpectedKind,
            DsQuerySequence: NextDsQuerySequence());
    }

    /// <summary>
    /// The Overlay X1 root always follows the Resources Halo 5 source; when unset the backend
    /// falls back to the X1 root recorded in the Overlay manifest at build time.
    /// </summary>
    public static string? ResolveOverlayX1Root(LauncherSettings? settings) =>
        TrimOrNull(settings?.ConverterPathsDraft?.X1SourcePath);

    /// <summary>Server selection submitted by CreateRoom and boot acceptance.</summary>
    public static DsServerSelection BuildServerSelection(LauncherSettings? settings)
    {
        var current = settings ?? LauncherSettings.CreateDefault();
        var server = (current.CoopServerSettingsDraft ?? new CoopServerSettingsDraft()).Sanitize();
        var programRoot = ResolveRuntimeProgramRoot(server.OverlayProgramSource,
            server.RuntimeUnpackedProgramRootOverride ?? server.OverlayUnpackedProgramRoot);
        return new DsServerSelection(
            RuntimeRoot: TrimOrNull(server.RuntimeRoot),
            OverlayProgramSource: ResolveProgramSource(programRoot),
            OverlayUnpackedProgramRoot: programRoot,
            OverlayX1SourceRoot: ResolveOverlayX1Root(current));
    }

    internal static string? ResolveRuntimeProgramRoot(OverlayProgramSource? source, string? directory) =>
        source == OverlayProgramSource.StorePackage ? null : TrimOrNull(directory);

    internal static string? ResolveDedicatedServerRoot(LauncherSettings? settings) =>
        TrimOrNull(settings?.CoopServerSettingsDraft?.OverlayUnpackedProgramRoot);

    internal static OverlayProgramSource ResolveProgramSource(string? directory) =>
        string.IsNullOrWhiteSpace(directory) ? OverlayProgramSource.StorePackage : OverlayProgramSource.UnpackedDirectory;

    internal static long NextDsQuerySequence() => Interlocked.Increment(ref nextDsQuerySequence);

    internal static bool MatchesSelection(DsRuntimeQuery selected, DsRuntimeQuery reported) =>
        SamePath(selected.Root, reported.Root) &&
        (selected.Kind is null || selected.Kind == reported.Kind) &&
        selected.ProgramSource == reported.ProgramSource &&
        SamePath(selected.UnpackedProgramRoot, reported.UnpackedProgramRoot) &&
        SamePath(selected.X1Root, reported.X1Root);

    internal static bool SamePath(string? left, string? right)
    {
        if (string.Equals(TrimOrNull(left), TrimOrNull(right), StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim())),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim())), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
