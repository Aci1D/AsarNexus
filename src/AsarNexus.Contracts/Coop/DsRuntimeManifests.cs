using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AsarNexus.Contracts.Coop;

/// <summary>Explicit LocalDS program source when hosting an Overlay artifact.</summary>
public enum OverlayProgramSource
{
    StorePackage = 0,
    UnpackedDirectory = 1,
}

/// <summary>Authorized verification depth for <c>DsRuntimeLease</c> acquisition.</summary>
public enum DsLeaseVerificationDepth
{
    LaunchFastVerify = 0,
    FullContentVerify = 1,
}

/// <summary>Distinguishes real co-op match start from empty-roster native boot acceptance.</summary>
public enum DsMatchIntent
{
    CoopMatch = 0,
    HeadlessNativeBoot = 1,
}

/// <summary>Derived Win32/UWP execution channel per ADR-03.</summary>
public enum DsLaunchTransport
{
    Win32Standalone = 0,
    UwpVfs = 1,
    Win32OverlayVfs = 2,
}

/// <summary>Deployment-owned LocalDS runtime selection (separate from converter drafts).</summary>
public sealed record DsServerSelection(
    string? RuntimeRoot = null,
    OverlayProgramSource OverlayProgramSource = OverlayProgramSource.StorePackage,
    string? OverlayUnpackedProgramRoot = null,
    string? OverlayX1SourceRoot = null);

/// <summary>Deterministic approved profile digests generated from DsCache embedded catalogs.</summary>
public static class DsProfileDigests
{
    public const string ApprovedProfileId = "97230-1";
    public const string ApprovedAlgorithmProfile = "h5-v23-campaign-singleton-v2";
    public const string OfficialDsExeSha256 = "A45424D600E1FC5A9FF83638AC1F15C940170B8FF5CAF4E5F94B353BE0904703";

    public const int ExpectedOverlayRecordCount = 317;
    public const int ExpectedStandaloneCoreCount = ExpectedOverlayRecordCount + ExpectedX1AnyCount;
    public const int ExpectedStandaloneRecordCount = 1422;
    public const int ExpectedX1AnyCount = 285;
    public const int ExpectedOfficialGlobalsCount = 38;
    public const int ExpectedOfficialBaseCount = 782;
    public const int ExpectedLocalDsPeCount = 13;
    public const int ExpectedFixedSmallAssetCount = 32;
    public const int ExpectedSceneCount = 15;
    public const int ExpectedConvertedScnrCount = 37;
    public const int ExpectedEmptySlotCount = 248;
    public const long ExpectedOfficialBaseBytes = 3_077_849_223L;

    public const string OfficialBaseCatalogSha256 = "FFA897C5C78B07C98275C75C0EAF2F8C8AF5870F503BCC74A732FA12078A2DB1";
    public const string LocalDsPeCatalogSha256 = "9EF3356CC8C518E0A59C30CFA1E59A920A74A59AA35E215E2D9ECB60B8C7951E";
    public const string OfficialGlobalsCatalogSha256 = "80DA556367D730278B782FE8712F96F46235BE659C796C88F9147701FECD5ED6";
    public const string X1AnyCatalogSha256 = "6A408F2696F349075B959C0DDD239EFF46762EFE5C0CB65F7F324330B9493DF3";
    public const string FixedSmallAssetsCatalogSha256 = "C4E79ECB1D4ED5881B20532B869D32404AA7648E0120837D2A98AA47173E01CA";
    public const string OverlaySlotsCatalogSha256 = "E20081E3DD90F294564E335EEB1CCE7191EAA0B391893AAA8511F05651CE20A2";

    public static string ComputeCanonicalLinesSha256(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var sorted = lines.OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        var text = string.Join('\n', sorted) + '\n';
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public static bool IsLocalDsPeRoute(string relativeRoute) =>
        relativeRoute.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
        relativeRoute.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Read-only DS payload record DTO shared across Probe.Core, DsCache, and Contracts.</summary>
public sealed record DsManifestRecordDto(
    string Path,
    string Sha256,
    long Bytes,
    string Origin,
    string? Profile = null);

public sealed record DsStandaloneSceneDto(
    string Name,
    string Scenario,
    uint MapId,
    string Profile,
    string[] ModulePaths,
    string MetadataPath,
    string VariantPath,
    string Receipt,
    string ReceiptSha256);

public sealed record DsStandaloneManifestDto(
    string Schema,
    DateTimeOffset CreatedAt,
    string ProfileId,
    string AlgorithmProfile,
    string ToolSha256,
    string PayloadRoot,
    string ReceiptsRoot,
    DsManifestRecordDto[] Records,
    DsStandaloneSceneDto[] Scenes,
    string[] MutableFiles,
    string? DsExeSha256 = null,
    string? ContentClosureDigest = null)
{
    public const string ExpectedSchema = "asarnexus-ds-runtime/2";
}

public sealed record DsOverlayX1AnyRecordDto(
    string Path,
    string Sha256,
    long Bytes);

public sealed record DsOverlaySceneDto(
    string Name,
    string Scenario,
    uint MapId,
    string Profile,
    string MainModulePath,
    string MetadataPath,
    string VariantPath,
    string Receipt,
    string ReceiptSha256);

public sealed record DsOverlayManifestDto(
    string Schema,
    DateTimeOffset CreatedAt,
    string ProfileId,
    string AlgorithmProfile,
    string ToolSha256,
    string PayloadRoot,
    string ReceiptsRoot,
    string ContentClosureDigest,
    DsManifestRecordDto[] Records,
    DsOverlayX1AnyRecordDto[] X1AnyRecords,
    DsOverlaySceneDto[] Scenes,
    string[] MutableFiles,
    string? SuggestedX1Root = null)
{
    public const string ExpectedSchema = "asarnexus-ds-overlay/2";
}

/// <summary>
/// Pure in-memory validator for v2 DS manifests and canonical profile closures.
/// Contains zero storage/I/O/PInvoke operations.
/// </summary>
public static class DsManifestValidator
{
    private static readonly string[] CanonicalMutableRoutes =
        ["BootstrapLog.txt", "SessionTimerReport.csv", "TelemetrySessionID.txt", "autosave/"];

    public static IReadOnlyList<string> DefaultMutableRoutes => CanonicalMutableRoutes;

    public static bool IsValidSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(static ch => ch is (>= '0' and <= '9') or (>= 'A' and <= 'F'));

    public static bool IsCanonicalMutableRoutes(IReadOnlyList<string>? routes)
    {
        if (routes is null || routes.Count != CanonicalMutableRoutes.Length)
            return false;
        var sorted = routes.OrderBy(static r => r, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < CanonicalMutableRoutes.Length; i++)
        {
            if (!string.Equals(sorted[i], CanonicalMutableRoutes[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public static bool IsMutableRoute(string relativeRoute) =>
        CanonicalMutableRoutes.Any(m => m.EndsWith('/')
            ? relativeRoute.StartsWith(m, StringComparison.OrdinalIgnoreCase)
            : relativeRoute.Equals(m, StringComparison.OrdinalIgnoreCase));

    public static bool IsValidCanonicalRelativeRoute(string? route)
    {
        if (string.IsNullOrWhiteSpace(route) || route.Length > 1000 || route.IndexOf('\0') >= 0 || route.Contains(':'))
            return false;
        var segments = route.Replace('\\', '/').Split('/');
        foreach (var seg in segments)
        {
            if (seg is "" or "." or ".." ||
                seg.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 ||
                seg.Any(char.IsControl) ||
                seg.EndsWith(' ') || seg.EndsWith('.') ||
                Regex.IsMatch(seg, "^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])($|\\.)", RegexOptions.IgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    public static void ValidateOverlay(DsOverlayManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Schema != DsOverlayManifestDto.ExpectedSchema)
            throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Unsupported overlay schema '{manifest.Schema}'.");
        ValidateCommonHeader(
            manifest.ProfileId, manifest.AlgorithmProfile,
            manifest.ToolSha256, manifest.PayloadRoot, manifest.ReceiptsRoot, manifest.MutableFiles);

        if (manifest.Records is not { Length: DsProfileDigests.ExpectedOverlayRecordCount } ||
            manifest.X1AnyRecords is not { Length: DsProfileDigests.ExpectedX1AnyCount } ||
            manifest.Scenes is not { Length: DsProfileDigests.ExpectedSceneCount })
        {
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay manifest record or scene counts mismatch approved profile.");
        }

        CampaignCatalog.BuiltIn.VerifyRuntimeScenes(
            manifest.Scenes.Select(static s => (s.Name, s.Scenario, s.MapId, true)).ToArray());

        var recordMap = ValidateRecordSet(manifest.Records, manifest.AlgorithmProfile, allowBaseAndGlobals: false);
        var slotLines = new List<string>(DsProfileDigests.ExpectedConvertedScnrCount + DsProfileDigests.ExpectedEmptySlotCount);
        var smallLines = new List<string>(DsProfileDigests.ExpectedFixedSmallAssetCount);

        foreach (var r in manifest.Records)
        {
            if (r.Origin is "ds-converted" or "ds-empty")
            {
                if (r.Origin == "ds-empty" && r.Bytes != 48)
                    throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Empty slot '{r.Path}' must be 48 bytes.");
                slotLines.Add($"{r.Path.ToLowerInvariant()}|{r.Origin}");
            }
            else
            {
                smallLines.Add($"{r.Path.ToLowerInvariant()}|{r.Origin}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
            }
        }

        if (DsProfileDigests.ComputeCanonicalLinesSha256(slotLines) != DsProfileDigests.OverlaySlotsCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay DS slot set differs from approved profile.");
        if (DsProfileDigests.ComputeCanonicalLinesSha256(smallLines) != DsProfileDigests.FixedSmallAssetsCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay fixed small assets differ from approved profile.");

        var x1Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var x1Lines = new List<string>(DsProfileDigests.ExpectedX1AnyCount);
        foreach (var x in manifest.X1AnyRecords)
        {
            if (!IsValidCanonicalRelativeRoute(x.Path) ||
                !x.Path.StartsWith("deploy/any/", StringComparison.Ordinal) ||
                !x1Seen.Add(x.Path) ||
                x.Bytes <= 0 ||
                !IsValidSha256Hex(x.Sha256))
            {
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid overlay X1 dependency '{x.Path}'.");
            }
            x1Lines.Add($"{x.Path.ToLowerInvariant()}|{x.Sha256.ToUpperInvariant()}|{x.Bytes}");
        }

        if (DsProfileDigests.ComputeCanonicalLinesSha256(x1Lines) != DsProfileDigests.X1AnyCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay X1 dependency closure differs from approved profile.");

        foreach (var s in manifest.Scenes)
        {
            if (!string.Equals(s.Profile, manifest.AlgorithmProfile, StringComparison.Ordinal) ||
                !recordMap.ContainsKey(s.MainModulePath) ||
                !recordMap.ContainsKey(s.MetadataPath) ||
                !recordMap.ContainsKey(s.VariantPath) ||
                !s.MainModulePath.Equals("deploy/ds/" + s.Scenario + "-rtx-1.module", StringComparison.OrdinalIgnoreCase) ||
                !s.MetadataPath.Equals("__cms__/rtx/" + s.Scenario + ".mapinfo", StringComparison.OrdinalIgnoreCase) ||
                !s.VariantPath.Equals("__cms__/rtx/variants/" + s.Scenario + ".mvar", StringComparison.OrdinalIgnoreCase) ||
                !IsValidCanonicalRelativeRoute(s.Receipt) ||
                !s.Receipt.StartsWith(manifest.ReceiptsRoot + "/", StringComparison.OrdinalIgnoreCase) ||
                !IsValidSha256Hex(s.ReceiptSha256))
            {
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid overlay scene entry '{s.Name}'.");
            }
        }

        var expectedClosure = ComputeOverlayClosureDigest(manifest.Records, manifest.X1AnyRecords, manifest.Scenes);
        if (!string.Equals(manifest.ContentClosureDigest, expectedClosure, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Overlay content closure digest mismatch.");
    }

    public static void ValidateStandalone(DsStandaloneManifestDto manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Schema != DsStandaloneManifestDto.ExpectedSchema)
            throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Unsupported standalone schema '{manifest.Schema}'.");
        ValidateCommonHeader(
            manifest.ProfileId, manifest.AlgorithmProfile,
            manifest.ToolSha256, manifest.PayloadRoot, manifest.ReceiptsRoot, manifest.MutableFiles);

        if (manifest.Records is null || manifest.Scenes is not { Length: DsProfileDigests.ExpectedSceneCount })
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone manifest lacks records or scenes.");

        var coreRecords = StandaloneCoreRecords(manifest.Records);
        if (coreRecords.Length != DsProfileDigests.ExpectedStandaloneCoreCount)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone core record count differs from approved profile.");

        CampaignCatalog.BuiltIn.VerifyRuntimeScenes(
            manifest.Scenes.Select(static s => (s.Name, s.Scenario, s.MapId, true)).ToArray());

        var recordMap = ValidateRecordSet(manifest.Records, manifest.AlgorithmProfile, allowBaseAndGlobals: true);
        var slotLines = new List<string>(DsProfileDigests.ExpectedConvertedScnrCount + DsProfileDigests.ExpectedEmptySlotCount);
        var smallLines = new List<string>(DsProfileDigests.ExpectedFixedSmallAssetCount);
        var x1Lines = new List<string>(DsProfileDigests.ExpectedX1AnyCount);
        var globalsLines = new List<string>(DsProfileDigests.ExpectedOfficialGlobalsCount);
        var baseLines = new List<string>(DsProfileDigests.ExpectedOfficialBaseCount);

        foreach (var r in manifest.Records)
        {
            switch (r.Origin)
            {
                case "ds-converted":
                    slotLines.Add($"{r.Path.ToLowerInvariant()}|{r.Origin}");
                    break;
                case "ds-empty":
                    if (r.Bytes != 48)
                        throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Empty slot '{r.Path}' must be 48 bytes.");
                    slotLines.Add($"{r.Path.ToLowerInvariant()}|{r.Origin}");
                    break;
                case "mapinfo" or "mvar" or "campaign-variant":
                    smallLines.Add($"{r.Path.ToLowerInvariant()}|{r.Origin}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
                    break;
                case "x1-any":
                    if (!r.Path.StartsWith("deploy/any/", StringComparison.Ordinal))
                        throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid x1-any route '{r.Path}'.");
                    x1Lines.Add($"{r.Path.ToLowerInvariant()}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
                    break;
                case "official-globals":
                    globalsLines.Add($"{r.Path.ToLowerInvariant()}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
                    break;
                case "official-base":
                    baseLines.Add($"{r.Path.ToLowerInvariant()}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}");
                    break;
                default:
                    throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Unsupported record origin '{r.Origin}'.");
            }
        }

        if (DsProfileDigests.ComputeCanonicalLinesSha256(slotLines) != DsProfileDigests.OverlaySlotsCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone DS slot set differs from approved profile.");
        if (DsProfileDigests.ComputeCanonicalLinesSha256(smallLines) != DsProfileDigests.FixedSmallAssetsCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone fixed small assets differ from approved profile.");
        if (DsProfileDigests.ComputeCanonicalLinesSha256(x1Lines) != DsProfileDigests.X1AnyCatalogSha256)
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone X1 ANY set differs from approved profile.");
        if (manifest.Records.Length != coreRecords.Length)
        {
            if (DsProfileDigests.ComputeCanonicalLinesSha256(globalsLines) != DsProfileDigests.OfficialGlobalsCatalogSha256)
                throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone official globals differ from approved profile.");
            if (DsProfileDigests.ComputeCanonicalLinesSha256(baseLines) != DsProfileDigests.OfficialBaseCatalogSha256)
                throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone official base differs from approved profile.");

            if (!recordMap.TryGetValue("halo5server.exe", out var exeRec) ||
                exeRec.Origin != "official-base" ||
                exeRec.Sha256 != DsProfileDigests.OfficialDsExeSha256)
            {
                throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone runtime lacks canonical halo5server.exe record.");
            }
        }

        recordMap = coreRecords.ToDictionary(static record => record.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var s in manifest.Scenes)
        {
            if (!string.Equals(s.Profile, manifest.AlgorithmProfile, StringComparison.Ordinal) ||
                s.ModulePaths is not { Length: 38 } ||
                s.ModulePaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 38 ||
                s.ModulePaths.Any(p => !recordMap.ContainsKey(p)) ||
                !recordMap.ContainsKey(s.MetadataPath) ||
                !recordMap.ContainsKey(s.VariantPath) ||
                !s.MetadataPath.Equals("__cms__/rtx/" + s.Scenario + ".mapinfo", StringComparison.OrdinalIgnoreCase) ||
                !s.VariantPath.Equals("__cms__/rtx/variants/" + s.Scenario + ".mvar", StringComparison.OrdinalIgnoreCase) ||
                !IsValidCanonicalRelativeRoute(s.Receipt) ||
                !s.Receipt.StartsWith(manifest.ReceiptsRoot + "/", StringComparison.OrdinalIgnoreCase) ||
                !IsValidSha256Hex(s.ReceiptSha256))
            {
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid standalone scene entry '{s.Name}'.");
            }
        }

        if (!string.IsNullOrEmpty(manifest.ContentClosureDigest) &&
            !string.Equals(manifest.ContentClosureDigest, ComputeStandaloneClosureDigest(manifest.Records, manifest.Scenes),
                StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(manifest.ContentClosureDigest, ComputeStandaloneRecordDigest(manifest.Records, manifest.Scenes),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Standalone content closure digest mismatch.");
    }

    public static string ComputeOverlayClosureDigest(
        IReadOnlyList<DsManifestRecordDto> records,
        IReadOnlyList<DsOverlayX1AnyRecordDto> x1AnyRecords,
        IReadOnlyList<DsOverlaySceneDto> scenes)
    {
        var lines = new List<string>(records.Count + x1AnyRecords.Count + scenes.Count + 1)
        {
            "kind:overlay|profile:" + DsProfileDigests.ApprovedProfileId + "|algo:" + DsProfileDigests.ApprovedAlgorithmProfile,
        };
        foreach (var r in records)
            lines.Add($"rec:{r.Path.ToLowerInvariant()}|{r.Origin}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}|{r.Profile ?? "-"}");
        foreach (var x in x1AnyRecords)
            lines.Add($"x1:{x.Path.ToLowerInvariant()}|{x.Sha256.ToUpperInvariant()}|{x.Bytes}");
        foreach (var s in scenes)
            lines.Add($"sc:{s.Name}|{s.Scenario}|{s.MapId}|{s.MainModulePath}|{s.MetadataPath}|{s.VariantPath}|{s.ReceiptSha256}");
        return DsProfileDigests.ComputeCanonicalLinesSha256(lines);
    }

    public static DsManifestRecordDto[] StandaloneCoreRecords(IEnumerable<DsManifestRecordDto> records) =>
        records.Where(static record => record.Origin is not ("official-base" or "official-globals")).ToArray();

    public static string ComputeStandaloneClosureDigest(
        IReadOnlyList<DsManifestRecordDto> records,
        IReadOnlyList<DsStandaloneSceneDto> scenes) =>
        ComputeStandaloneRecordDigest(StandaloneCoreRecords(records), scenes);

    private static string ComputeStandaloneRecordDigest(
        IReadOnlyList<DsManifestRecordDto> records,
        IReadOnlyList<DsStandaloneSceneDto> scenes)
    {
        var lines = new List<string>(records.Count + scenes.Count + 1)
        {
            "kind:standalone|profile:" + DsProfileDigests.ApprovedProfileId + "|algo:" + DsProfileDigests.ApprovedAlgorithmProfile,
        };
        foreach (var r in records)
            lines.Add($"rec:{r.Path.ToLowerInvariant()}|{r.Origin}|{r.Sha256.ToUpperInvariant()}|{r.Bytes}|{r.Profile ?? "-"}");
        foreach (var s in scenes)
            lines.Add($"sc:{s.Name}|{s.Scenario}|{s.MapId}|{s.MetadataPath}|{s.VariantPath}|{s.ReceiptSha256}|{s.ModulePaths.Length}");
        return DsProfileDigests.ComputeCanonicalLinesSha256(lines);
    }

    private static void ValidateCommonHeader(
        string profileId,
        string algorithmProfile,
        string toolSha256,
        string payloadRoot,
        string receiptsRoot,
        string[] mutableFiles)
    {
        if (!string.Equals(profileId, DsProfileDigests.ApprovedProfileId, StringComparison.Ordinal))
            throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Unsupported profile '{profileId}'.");
        if (!string.Equals(algorithmProfile, DsProfileDigests.ApprovedAlgorithmProfile, StringComparison.Ordinal))
            throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Unsupported algorithm '{algorithmProfile}'.");
        if (!IsValidSha256Hex(toolSha256))
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Invalid ToolSha256.");
        if (!IsValidCanonicalRelativeRoute(payloadRoot) || !IsValidCanonicalRelativeRoute(receiptsRoot) ||
            payloadRoot.Contains('\\') || receiptsRoot.Contains('\\') ||
            payloadRoot.Equals(receiptsRoot, StringComparison.OrdinalIgnoreCase) ||
            payloadRoot.StartsWith(receiptsRoot + "/", StringComparison.OrdinalIgnoreCase) ||
            receiptsRoot.StartsWith(payloadRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Payload and receipt roots must be distinct canonical relative paths.");
        }
        if (!IsCanonicalMutableRoutes(mutableFiles))
            throw new InvalidDataException("DS_RUNTIME_MANIFEST_INVALID: Noncanonical MutableFiles list.");
    }

    private static Dictionary<string, DsManifestRecordDto> ValidateRecordSet(
        DsManifestRecordDto[] records,
        string expectedAlgorithm,
        bool allowBaseAndGlobals)
    {
        var map = new Dictionary<string, DsManifestRecordDto>(records.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            if (!IsValidCanonicalRelativeRoute(r.Path) ||
                IsMutableRoute(r.Path) ||
                !map.TryAdd(r.Path, r) ||
                r.Bytes < 0 ||
                !IsValidSha256Hex(r.Sha256))
            {
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid or duplicate record '{r.Path}'.");
            }

            var originOk = allowBaseAndGlobals
                ? r.Origin is "official-base" or "official-globals" or "x1-any" or "ds-converted" or "ds-empty" or "mapinfo" or "mvar" or "campaign-variant"
                : r.Origin is "ds-converted" or "ds-empty" or "mapinfo" or "mvar" or "campaign-variant";
            if (!originOk)
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Invalid record origin '{r.Origin}' on '{r.Path}'.");

            if (r.Origin == "ds-converted")
            {
                if (!string.Equals(r.Profile, expectedAlgorithm, StringComparison.Ordinal))
                    throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Record '{r.Path}' has unexpected algorithm '{r.Profile}'.");
            }
            else if (r.Profile is not null)
            {
                throw new InvalidDataException($"DS_RUNTIME_MANIFEST_INVALID: Non-converted record '{r.Path}' must not declare algorithm profile.");
            }
        }
        return map;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DsReportFrame))]
[JsonSerializable(typeof(DsManifestRecordDto))]
[JsonSerializable(typeof(DsStandaloneSceneDto))]
[JsonSerializable(typeof(DsStandaloneManifestDto))]
[JsonSerializable(typeof(DsOverlayX1AnyRecordDto))]
[JsonSerializable(typeof(DsOverlaySceneDto))]
[JsonSerializable(typeof(DsOverlayManifestDto))]
[JsonSerializable(typeof(DsServerSelection))]
[JsonSerializable(typeof(OverlayProgramSource))]
[JsonSerializable(typeof(DsLeaseVerificationDepth))]
[JsonSerializable(typeof(DsMatchIntent))]
[JsonSerializable(typeof(DsLaunchTransport))]
public sealed partial class DsWireJsonContext : JsonSerializerContext;
