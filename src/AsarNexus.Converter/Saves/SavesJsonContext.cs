using System.Text.Json.Serialization;

namespace AsarNexus.Converter.Saves;

/// <summary>Per-file digest metadata inside a v2 CampaignWgs backup archive.</summary>
public sealed record ArchivedFile(
    string Path,
    long Bytes,
    string Sha256,
    DateTime ModifiedUtc);

/// <summary>Envelope manifest stored as manifest.json inside a v2 CampaignWgs backup ZIP.</summary>
public sealed record SaveArchive(
    int Version,
    string Kind,
    string Family,
    string Account,
    string PackageVersion,
    string Label,
    DateTimeOffset CreatedUtc,
    string SourcePath,
    string[] Profiles,
    string[] Directories,
    ArchivedFile[] Files,
    string? CacheIdentity = null);

/// <summary>Durable restore transaction journal stored as journal.json under transactions/&lt;id&gt;/.</summary>
public sealed record RestoreJournal(
    int Version,
    string Account,
    string TargetPath,
    string LocationId,
    string SafetyBackupId,
    string State);

internal sealed record ControlPendingFile(
    string Path,
    string Backup,
    string Before,
    string After);

internal sealed record ControlTransactionJournal(
    string State,
    ControlPendingFile[] Files);

// Strictly default PascalCase options to maintain byte-level interoperability
// with existing v2 CampaignWgs manifests, restore journals, and control transactions.
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(ArchivedFile))]
[JsonSerializable(typeof(SaveArchive))]
[JsonSerializable(typeof(RestoreJournal))]
[JsonSerializable(typeof(ControlPendingFile))]
[JsonSerializable(typeof(ControlTransactionJournal))]
internal sealed partial class SavesJsonContext : JsonSerializerContext;
