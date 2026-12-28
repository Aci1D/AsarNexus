using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Host;

namespace AsarNexus.Probe.Core.Platform;

internal sealed record DsRuntimeInspection(
    bool Ready,
    string? ArtifactRoot,
    string? ManifestPath,
    DsRuntimeKind? Kind = null,
    string? Schema = null,
    string? PayloadRoot = null,
    string? ManifestSha256 = null,
    string? X1Root = null,
    DsLaunchTransport? PlannedTransport = null,
    DsProgramSourceDiscovery? ProgramSource = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DsOverlayManifestDto? OverlayManifest = null,
    DsStandaloneManifestDto? StandaloneManifest = null)
{
    internal DsRuntimeQuickStatus ToQuickStatus() =>
        new(Ready, ArtifactRoot, Kind, Schema, PayloadRoot, ManifestSha256, X1Root,
            ProgramSource, PlannedTransport, ErrorCode, ErrorCode ?? ErrorMessage);
}

/// <summary>
/// Stateless reader for approved LocalDS runtimes (<c>asarnexus-ds-overlay/2</c> and
/// <c>asarnexus-ds-runtime/2</c>). Enforces single-manifest ambiguity checks, single-path
/// strict deserialization and canonical profile validation via <see cref="DsManifestValidator"/>,
/// and separates <c>ArtifactRoot</c> from <c>PayloadRoot</c>.
/// </summary>
internal static class DsRuntimeReader
{
    private const int ManifestLimitBytes = 16 * 1024 * 1024;
    internal const string OverlayManifestFileName = "ds-overlay-manifest.json";
    internal const string StandaloneManifestFileName = "runtime-manifest.json";
    internal const string RuntimeLockFileName = "runtime.lock";

    internal static DsRuntimeQuickStatus InspectQuick(DsServerSelection selection, bool checkProgramSource = true) =>
        Inspect(selection, checkProgramSource).ToQuickStatus();

    internal static DsRuntimeQuickStatus InspectQuick(string? runtimeRoot) =>
        Inspect(new DsServerSelection(runtimeRoot), checkProgramSource: false).ToQuickStatus();

    internal static DsRuntimeInspection Inspect(string? manifestOrDirPath) =>
        Inspect(new DsServerSelection(manifestOrDirPath), checkProgramSource: false);

    internal static DsRuntimeInspection Inspect(
        DsServerSelection selection,
        bool checkProgramSource = true,
        GamePackageStatus? storeStatusOverride = null,
        List<FileStream>? pinned = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (string.IsNullOrWhiteSpace(selection.RuntimeRoot))
        {
            return new(false, null, null, ErrorCode: "DS_RUNTIME_NOT_CONFIGURED",
                ErrorMessage: "A LocalDS runtime directory or manifest path is required.");
        }

        string? artifactRoot = null;
        string? manifestPath = null;
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selection.RuntimeRoot));
            if (IsUncOrDevicePath(fullPath))
            {
                return new(false, fullPath, fullPath, ErrorCode: "LOCAL_PATH_REQUIRED",
                    ErrorMessage: "Network/UNC DS runtime paths are not supported.");
            }

            bool isOverlay;
            if (File.Exists(fullPath))
            {
                var fileName = Path.GetFileName(fullPath);
                if (fileName.Equals(OverlayManifestFileName, StringComparison.OrdinalIgnoreCase))
                    isOverlay = true;
                else if (fileName.Equals(StandaloneManifestFileName, StringComparison.OrdinalIgnoreCase))
                    isOverlay = false;
                else
                    return new(false, Path.GetDirectoryName(fullPath), fullPath, ErrorCode: "DS_RUNTIME_MANIFEST_INVALID",
                        ErrorMessage: $"Unsupported DS runtime manifest filename '{fileName}'.");

                manifestPath = fullPath;
                artifactRoot = Path.GetDirectoryName(fullPath)
                    ?? throw Failure("DS_RUNTIME_MANIFEST_INVALID", "Manifest path has no parent directory.");
            }
            else if (Directory.Exists(fullPath))
            {
                artifactRoot = fullPath;
                var overlayPath = Path.Combine(fullPath, OverlayManifestFileName);
                var standalonePath = Path.Combine(fullPath, StandaloneManifestFileName);
                var hasOv = File.Exists(overlayPath);
                var hasSt = File.Exists(standalonePath);

                if (hasOv && hasSt)
                {
                    return new(false, fullPath, fullPath, ErrorCode: "DS_RUNTIME_AMBIGUOUS_MANIFEST",
                        ErrorMessage: $"Artifact root '{fullPath}' contains both {OverlayManifestFileName} and {StandaloneManifestFileName}.");
                }

                if (hasOv)
                {
                    manifestPath = overlayPath;
                    isOverlay = true;
                }
                else if (hasSt)
                {
                    manifestPath = standalonePath;
                    isOverlay = false;
                }
                else
                {
                    return new(false, fullPath, fullPath, ErrorCode: "DS_RUNTIME_MANIFEST_MISSING",
                        ErrorMessage: "No ds-overlay-manifest.json or runtime-manifest.json found in directory.");
                }
            }
            else
            {
                return new(false, fullPath, fullPath, ErrorCode: "DS_RUNTIME_MANIFEST_MISSING",
                    ErrorMessage: $"LocalDS manifest path does not exist: {fullPath}");
            }

            // Even when caller supplied a specific manifest filename, reject dual-manifest directories.
            if (File.Exists(Path.Combine(artifactRoot, OverlayManifestFileName)) &&
                File.Exists(Path.Combine(artifactRoot, StandaloneManifestFileName)))
            {
                return new(false, artifactRoot, manifestPath, ErrorCode: "DS_RUNTIME_AMBIGUOUS_MANIFEST",
                    ErrorMessage: $"Artifact root '{artifactRoot}' contains both {OverlayManifestFileName} and {StandaloneManifestFileName}.");
            }

            if (DsSourceDiscovery.HasReparsePointOrEscape(artifactRoot, null))
            {
                return new(false, artifactRoot, manifestPath, ErrorCode: "DS_REPARSE_POINT_DETECTED",
                    ErrorMessage: $"Artifact root '{artifactRoot}' uses a forbidden reparse point.");
            }

            var lockPath = Path.Combine(artifactRoot, RuntimeLockFileName);
            if (!File.Exists(lockPath))
            {
                return new(false, artifactRoot, manifestPath, isOverlay ? DsRuntimeKind.Overlay : DsRuntimeKind.Standalone,
                    ErrorCode: "DS_RUNTIME_MANIFEST_INVALID",
                    ErrorMessage: $"Missing pre-created '{RuntimeLockFileName}' in artifact root '{artifactRoot}'.");
            }

            if (DsSourceDiscovery.HasReparsePointOrEscape(lockPath, artifactRoot))
            {
                return new(false, artifactRoot, manifestPath, isOverlay ? DsRuntimeKind.Overlay : DsRuntimeKind.Standalone,
                    ErrorCode: "DS_REPARSE_POINT_DETECTED",
                    ErrorMessage: $"'{RuntimeLockFileName}' must not be a reparse point.");
            }

            using var runtimeLock = DsRuntimeLease.AcquireSharedReadLock(lockPath);
            if (DsSourceDiscovery.HasReparsePointOrEscape(manifestPath, artifactRoot))
                throw Failure("DS_REPARSE_POINT_DETECTED", $"Unsafe DS manifest: '{manifestPath}'.");
            var rawBytes = CampaignBundleIndex.ReadBytes(manifestPath, ManifestLimitBytes);
            var manifestSha = Convert.ToHexString(SHA256.HashData(rawBytes));

            DsOverlayManifestDto? overlay = null;
            DsStandaloneManifestDto? standalone = null;
            if (isOverlay)
            {
                overlay = JsonSerializer.Deserialize(rawBytes, DsWireJsonContext.Default.DsOverlayManifestDto)
                    ?? throw Failure("DS_RUNTIME_MANIFEST_INVALID", "Missing overlay manifest payload.");
                DsManifestValidator.ValidateOverlay(overlay);
            }
            else
            {
                standalone = JsonSerializer.Deserialize(rawBytes, DsWireJsonContext.Default.DsStandaloneManifestDto)
                    ?? throw Failure("DS_RUNTIME_MANIFEST_INVALID", "Missing standalone manifest payload.");
                DsManifestValidator.ValidateStandalone(standalone);
            }

            var payloadRoute = overlay?.PayloadRoot ?? standalone!.PayloadRoot;
            var payloadRoot = CampaignBundleIndex.Child(artifactRoot, payloadRoute);
            if (!Directory.Exists(payloadRoot) || DsSourceDiscovery.HasReparsePointOrEscape(payloadRoot, artifactRoot))
                throw Failure("CACHE_PAYLOAD_MISSING", $"DS payload directory missing or unsafe: {payloadRoute}");

            VerifyQuickPayloadLengths(payloadRoot, overlay?.Records ?? DsManifestValidator.StandaloneCoreRecords(standalone!.Records));

            var x1 = overlay is null ? null : ResolveOverlayX1Root(selection.OverlayX1SourceRoot, overlay.SuggestedX1Root, artifactRoot);
            var kind = isOverlay ? DsRuntimeKind.Overlay : DsRuntimeKind.Standalone;
            var configuredSource = isOverlay ? selection.OverlayProgramSource
                : string.IsNullOrWhiteSpace(selection.OverlayUnpackedProgramRoot)
                    ? OverlayProgramSource.StorePackage
                    : OverlayProgramSource.UnpackedDirectory;
            var transport = configuredSource == OverlayProgramSource.StorePackage
                ? DsLaunchTransport.UwpVfs : DsLaunchTransport.Win32OverlayVfs;
            DsProgramSourceDiscovery? program = null;
            if (checkProgramSource)
            {
                if (standalone is not null && File.Exists(Path.Combine(payloadRoot, "halo5server.exe")))
                {
                    transport = DsLaunchTransport.Win32Standalone;
                    program = DsSourceDiscovery.ResolveUnpackedSource(payloadRoot, pinned);
                }
                else
                {
                    program = DsSourceDiscovery.ResolveOverlayProgramSource(
                        selection with { OverlayProgramSource = configuredSource }, storeStatusOverride, pinned);
                }
            }
            var status = new DsRuntimeInspection(program?.Found != false, artifactRoot, manifestPath, kind,
                overlay?.Schema ?? standalone!.Schema, payloadRoot, manifestSha, x1,
                transport, program,
                program?.ErrorCode, program?.ErrorMessage, overlay, standalone);
            if (!checkProgramSource || program?.Found != true)
                return status;

            if (transport != DsLaunchTransport.Win32Standalone && program.ResolvedRoot is { } root &&
                (DsSourceDiscovery.PathsOverlap(artifactRoot, root) || (x1 is not null && DsSourceDiscovery.PathsOverlap(x1, root))))
            {
                throw Failure("DS_RUNTIME_OUTPUT_OVERLAP", "LocalDS payload overlaps a source directory.");
            }

            if (overlay is not null)
            {
                if (x1 is null)
                {
                    return status with { Ready = false, ErrorCode = "DS_RUNTIME_X1_MISSING",
                        ErrorMessage = "No usable Overlay X1 source directory contains deploy/any." };
                }
                if (DsSourceDiscovery.PathsOverlap(payloadRoot, x1))
                    throw Failure("DS_RUNTIME_OUTPUT_OVERLAP", "LocalDS payload overlaps a source directory.");

                var prefix = DsSourceDiscovery.GetCanonicalRootPrefix(x1);
                var verifiedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var source in overlay.X1AnyRecords)
                {
                    var file = CampaignBundleIndex.Child(x1, source.Path);
                    if (!File.Exists(file))
                        throw Failure("DS_RUNTIME_X1_FILE_MISSING", $"Required X1 overlay file missing: {source.Path}");
                    var identity = DsSourceDiscovery.VerifyFileInRoot(file, x1, prefix, verifiedDirs);
                    if (identity.Length != source.Bytes)
                        throw Failure("DS_RUNTIME_X1_SIZE_CHANGED", $"Required X1 overlay file size differs: {source.Path}");
                }
            }

            return status;

        }
        catch (ForgeOperationException error)
        {
            return new(false, artifactRoot ?? selection.RuntimeRoot, manifestPath ?? selection.RuntimeRoot,
                ErrorCode: error.Code, ErrorMessage: error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            return new(false, artifactRoot ?? selection.RuntimeRoot, manifestPath ?? selection.RuntimeRoot,
                ErrorCode: "DS_RUNTIME_MANIFEST_INVALID", ErrorMessage: error.Message);
        }
    }

    private static string? ResolveOverlayX1Root(string? configured, string? suggested, string artifactRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!IsAllowedLocalRoot(configured))
                throw Failure("DS_RUNTIME_X1_MISSING", "Configured Overlay X1 source must be a fully qualified local path.");
            var root = DsSourceDiscovery.ResolveX1ContentRoot(configured);
            if (DsSourceDiscovery.HasX1DeployAny(root))
                return root;
        }

        if (string.IsNullOrWhiteSpace(suggested))
            return null;
        var full = Path.GetFullPath(suggested, artifactRoot);
        if (!IsAllowedLocalRoot(full))
            return null;
        var fallback = DsSourceDiscovery.ResolveX1ContentRoot(full);
        return DsSourceDiscovery.HasX1DeployAny(fallback) ? fallback : null;
    }

    internal static bool IsAllowedLocalRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            return false;
        var trimmed = value.Trim();
        return !IsUncOrDevicePath(trimmed) && Path.IsPathFullyQualified(trimmed);
    }

    private static bool IsUncOrDevicePath(string value) =>
        value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);

    private static void VerifyQuickPayloadLengths(string payloadRoot, DsManifestRecordDto[] records)
    {
        foreach (var rec in records)
        {
            var full = CampaignBundleIndex.Child(payloadRoot, rec.Path);
            var info = new FileInfo(full);
            if (!info.Exists)
                throw Failure("CACHE_PAYLOAD_MISSING", $"DS payload file missing: {rec.Path}");
            if (info.Length != rec.Bytes)
                throw Failure("CACHE_SIZE_CHANGED", $"DS payload file size differs: {rec.Path}");
        }
    }

    private static ForgeOperationException Failure(string code, string message) => new(code, message);
}
