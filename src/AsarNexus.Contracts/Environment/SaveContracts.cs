using System.Text.Json.Serialization;

namespace AsarNexus.Contracts.Environment;

public enum WgsSaveAction
{
    List = 0,
    Backup = 1,
    Restore = 2,
    Delete = 3,
    Recover = 4,
    ControlsApply = 5,
    ControlsRepair = 6,
    ControlsRead = 7,
}

public sealed record SaveLocation(
    string Id,
    string Path,
    string[] Profiles,
    bool HasCampaign,
    int Files,
    long Bytes);

public sealed record BackupSummary(
    string Id,
    string Kind,
    string Label,
    DateTimeOffset CreatedUtc,
    int Files,
    long Bytes,
    string? Error = null)
{
    [JsonIgnore]
    public string Display => Kind == "LocalSettings"
        ? $"{CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Label} (settings)"
        : Error is null
            ? $"{CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Label} · {Bytes / 1048576d:F2} MiB"
            : $"{Id} · invalid backup: {Error}";
}

public sealed record SaveRecovery(
    string Id,
    string LocationId,
    string SafetyBackupId,
    string State);

public sealed record SaveStatus(
    SaveLocation[] Locations,
    BackupSummary[] Backups,
    SaveRecovery[] Recovery,
    string BackupDirectory,
    string[] DiscoveryErrors,
    string? SelectedLocationId = null,
    string? SafetyBackupId = null);

public sealed record ForgeControlState(string Revision, string? SquadCommandKey, string? SpartanScanKey, bool ForgeRunning = false);

public sealed record ForgeControlEdit(string Revision, string? SquadCommandKey = null,
    string? SpartanScanKey = null, bool Overwrite = false);

public sealed record ForgeControlConflict(string Key, string Action);

public sealed record ForgeControlWriteSummary(
    string Profile,
    string BlobPath,
    string BackupDirectory,
    bool Changed,
    string Sha256,
    string? BeforeSha256 = null,
    ForgeControlState? State = null,
    ForgeControlConflict[]? Conflicts = null);

public sealed record WgsSaveRequest(
    WgsSaveAction Action,
    string BackupDirectory,
    string? SaveLocationPath = null,
    string? SaveLocationId = null,
    string? BackupId = null,
    string? BackupLabel = null,
    string? RecoveryId = null,
    string? CacheIdentity = null,
    string? PackageVersion = null,
    ForgeControlEdit? Controls = null);

public sealed record WgsSaveResult(
    WgsSaveAction Action,
    SaveLocation[] Locations,
    BackupSummary[] Backups,
    SaveRecovery[] Recovery,
    string BackupDirectory,
    string[] DiscoveryErrors,
    string? SelectedLocationId = null,
    string? CreatedBackupId = null,
    string? SafetyBackupId = null,
    ForgeControlWriteSummary? ControlsWrite = null,
    ForgeControlState? ControlsState = null);

public static class ForgeControlValidation
{
    public static bool IsSupportedKey(string? key) =>
        key is { Length: 1 } && (key[0] is (>= 'a' and <= 'z') or (>= '0' and <= '9')) ||
        key is { Length: 5 } && key.StartsWith("pad_", StringComparison.Ordinal) && key[4] is >= '0' and <= '9';
}
