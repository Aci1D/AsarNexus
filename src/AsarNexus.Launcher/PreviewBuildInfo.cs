using System.Globalization;
using System.Reflection;

namespace AsarNexus.Launcher;

/// <summary>Release version and UTC build identity for diagnostics.</summary>
internal static class PreviewBuildInfo
{
    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";
    private static readonly Assembly Assembly = typeof(PreviewBuildInfo).Assembly;

    internal static string? BuildId { get; } = Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "PreviewBuildUtc")?.Value;

    internal static string ReleaseVersion { get; } =
        Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";

    internal static string DisplayVersion { get; } = FormatVersion(ReleaseVersion, BuildId);

    internal static string FormatVersion(string version, string? buildId) =>
        buildId is null ? version + " (Dev)" : version + " · " + buildId;

    internal static bool TryParseBuildUtc(string stamp, out DateTimeOffset builtAt) =>
        DateTimeOffset.TryParseExact(stamp, StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out builtAt);
}
