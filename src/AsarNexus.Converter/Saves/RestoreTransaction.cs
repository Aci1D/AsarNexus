using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

public enum RestorePhase
{
    Prepared,
    Replacing,
    Committed,
    RollingBack,
    RolledBack,
    RecoveryRequired,
}

/// <summary>
/// Defines the legal durable restore transitions (Prepared -&gt; Replacing -&gt; Committed,
/// with transactional rollback and crash-recovery phases), archive envelope validation/extraction,
/// and atomic WGS tree replacement.
/// </summary>
public static class RestoreTransaction
{
    public const int JournalVersion = 1;
    private const int MaxJournalBytes = 65536;
    private const int MaxMetadataBytes = 8 * 1024 * 1024;

    public static RestorePhase Parse(string? value)
    {
        if (string.Equals(value, "Applying", StringComparison.Ordinal)) return RestorePhase.Replacing;
        if (!Enum.TryParse<RestorePhase>(value, ignoreCase: false, out var phase) || value != phase.ToString())
            throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record contains an unknown phase.");
        return phase;
    }

    public static bool IsPending(RestorePhase phase) => phase is
        RestorePhase.Prepared or RestorePhase.Replacing or RestorePhase.RollingBack or RestorePhase.RecoveryRequired;

    public static bool IsTerminal(RestorePhase phase) => phase is RestorePhase.Committed or RestorePhase.RolledBack;

    public static RestoreJournal Move(RestoreJournal journal, RestorePhase next)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var current = Parse(journal.State);
        var allowed = (current, next) switch
        {
            (RestorePhase.Prepared, RestorePhase.Replacing) => true,
            (RestorePhase.Prepared, RestorePhase.RollingBack) => true,
            (RestorePhase.Replacing, RestorePhase.Committed) => true,
            (RestorePhase.Replacing, RestorePhase.RollingBack) => true,
            (RestorePhase.RollingBack, RestorePhase.RolledBack) => true,
            (RestorePhase.RollingBack, RestorePhase.RecoveryRequired) => true,
            (RestorePhase.RecoveryRequired, RestorePhase.RollingBack) => true,
            _ => false,
        };
        if (!allowed)
            throw new CoreFailure("SAVE_RECOVERY_INVALID", $"Restore phase transition not allowed: {current} -> {next}.");
        return journal with { State = next.ToString() };
    }

    /// <summary>
    /// Re-enters a rollback after an interrupted process exit. A persisted RollingBack
    /// journal already describes the active phase, so no synthetic transition is written.
    /// </summary>
    public static RestoreJournal BeginRollback(RestoreJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var phase = Parse(journal.State);
        if (!IsPending(phase)) throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record is already complete.");
        return phase == RestorePhase.RollingBack ? journal : Move(journal, RestorePhase.RollingBack);
    }

    internal static RestoreJournal ReadJournal(string transactionsRoot, string transactionId, string expectedAccount) =>
        ReadJournalCore(transactionsRoot, transactionId, expectedAccount, skipOtherAccount: false)
            ?? throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record invalid or belongs to another account.");

    private static RestoreJournal? ReadJournalCore(string transactionsRoot, string transactionId, string expectedAccount, bool skipOtherAccount)
    {
        var path = Paths.Child(Paths.Child(transactionsRoot, Paths.Id(transactionId)), "journal.json");
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxJournalBytes)
                throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record exceeds the size limit.");

            var result = JsonSerializer.Deserialize(input, SavesJsonContext.Default.RestoreJournal);
            if (result is null || result.Version != JournalVersion ||
                string.IsNullOrWhiteSpace(result.TargetPath) || string.IsNullOrWhiteSpace(result.LocationId) ||
                string.IsNullOrWhiteSpace(result.SafetyBackupId))
                throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record invalid or belongs to another account.");

            if (!string.Equals(result.Account, expectedAccount, StringComparison.Ordinal))
                return skipOtherAccount ? null : throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record invalid or belongs to another account.");

            Paths.Id(result.SafetyBackupId);
            _ = Parse(result.State);
            return result;
        }
        catch (CoreFailure) { throw; }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or ArgumentException or FormatException)
        {
            throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record invalid or belongs to another account.", error);
        }
    }

    internal static RestoreJournal WriteJournal(string transactionsRoot, string transactionId, RestoreJournal journal)
    {
        Paths.AtomicJson(
            Paths.Child(Paths.Child(transactionsRoot, Paths.Id(transactionId)), "journal.json"),
            journal,
            SavesJsonContext.Default.RestoreJournal);
        return journal;
    }

    internal static SaveRecovery[] ListPending(string transactionsRoot, string expectedAccount)
    {
        if (!Directory.Exists(transactionsRoot)) return [];
        var pending = new List<SaveRecovery>();
        foreach (var path in Directory.EnumerateDirectories(transactionsRoot))
        {
            var id = Path.GetFileName(path);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            if (!File.Exists(Paths.Child(path, "journal.json"))) continue;
            var journal = ReadJournalCore(transactionsRoot, id, expectedAccount, skipOtherAccount: true);
            if (journal is null) continue;
            var phase = Parse(journal.State);
            if (IsPending(phase)) pending.Add(new(id, journal.LocationId, journal.SafetyBackupId, phase.ToString()));
        }
        return pending.ToArray();
    }

    internal static void CleanupWorkspace(string transactionsRoot, string workspacePath)
    {
        var fullRoot = Paths.Absolute(transactionsRoot);
        var fullPath = Paths.Absolute(workspacePath);
        if (!Paths.Contains(fullRoot, fullPath) || fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new CoreFailure("PATH_ESCAPE", "Cleanup directory is outside the restore workspace.");
        if (Directory.Exists(fullPath))
            Directory.Delete(fullPath, recursive: new DirectoryInfo(fullPath).LinkTarget is null);
    }

    internal static byte[] ReadArchiveMetadata(ZipArchive archive)
    {
        var metadata = archive.GetEntry("manifest.json");
        if (metadata is null || metadata.Length > MaxMetadataBytes)
            throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup manifest missing or too large.");
        using var input = metadata.Open();
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (output.Length + read > MaxMetadataBytes)
                throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup manifest too large.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static SaveArchive ValidateArchive(ZipArchive archive, byte[] metadata)
    {
        SaveArchive? manifest;
        try { manifest = JsonSerializer.Deserialize(metadata, SavesJsonContext.Default.SaveArchive); }
        catch (JsonException error) { throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup manifest is not valid JSON.", error); }

        if (manifest is null || manifest.Version != 2 || manifest.Kind != SaveArchiveStore.CampaignArchiveKind ||
            manifest.Family != WgsLocator.PackageFamily || string.IsNullOrEmpty(manifest.Account) ||
            string.IsNullOrEmpty(manifest.PackageVersion) || manifest.Label is null ||
            manifest.Files is null || manifest.Directories is null || manifest.Profiles is null ||
            manifest.Files.Length == 0 || manifest.Files.Length + manifest.Directories.Length > WgsLocator.MaxEntries ||
            manifest.Files.Any(x => x is null || x.Bytes < 0 || x.Bytes > WgsLocator.MaxBytes ||
                x.Sha256 is null || x.Sha256.Length != 64 || x.Sha256.Any(c => !char.IsAsciiHexDigit(c))) ||
            manifest.Files.Sum(x => x.Bytes) > WgsLocator.MaxBytes ||
            manifest.Profiles.Length == 0 || manifest.Profiles.Any(x => !WgsLocator.IsProfileDirectoryName(x)))
            throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup manifest format or type invalid.");

        var paths = manifest.Files.Select(x => x.Path).ToArray();
        foreach (var path in paths.Concat(manifest.Directories)) Paths.Relative(path);
        var all = paths.Concat(manifest.Directories).ToArray();
        if (all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Length)
            throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup contains duplicate paths.");

        var directories = manifest.Directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in all)
        {
            var slash = path.LastIndexOf('/');
            if (slash >= 0 && !directories.Contains(path[..slash]))
                throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup directory structure incomplete.");
        }

        var indexes = paths.Where(x => x.EndsWith("/containers.index", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (indexes.Any(x => x.Split('/').Length != 2) ||
            !indexes.Select(x => x.Split('/')[0]).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(manifest.Profiles.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup container index mismatch.");

        var entries = archive.Entries.Select(x => x.FullName).ToArray();
        if (entries.Length != paths.Length + 1 ||
            entries.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length ||
            !entries.ToHashSet(StringComparer.Ordinal).SetEquals(paths.Select(x => "wgs/" + x).Append("manifest.json")))
            throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup entries do not match the manifest.");

        foreach (var file in manifest.Files)
            if (archive.GetEntry("wgs/" + file.Path)!.Length != file.Bytes)
                throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup entry size mismatch.");
        return manifest;
    }

    internal static void ExtractArchive(ZipArchive archive, SaveArchive manifest, string stage, CancellationToken ct)
    {
        Directory.CreateDirectory(stage);
        foreach (var directory in manifest.Directories) Directory.CreateDirectory(Paths.Child(stage, directory));
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            var path = Paths.Child(stage, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var source = archive.GetEntry("wgs/" + file.Path)!.Open())
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long length = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    length += read;
                    if (length > file.Bytes) throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup data exceeds the declared size.");
                    output.Write(buffer, 0, read);
                }
                if (length != file.Bytes) throw new CoreFailure("SAVE_ARCHIVE_INVALID", "Backup data incomplete.");
            }
            using var input = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new CoreFailure("SAVE_HASH_MISMATCH", "Backup data corrupt: " + file.Path);
        }
    }

    internal static void ApplyTree(string target, string stage, SaveArchive manifest, IGameProcessGate game, Action<string>? beforeWriteFile = null)
    {
        game.EnsureForgeClosed();
        Directory.CreateDirectory(target);
        var current = WgsLocator.Scan(target);

        var leases = new List<FileStream>(current.Length);
        try { foreach (var file in current.Where(x => !x.Directory)) leases.Add(new(Paths.Child(target, file.Path), FileMode.Open, FileAccess.ReadWrite, FileShare.None)); }
        finally { foreach (var lease in leases) lease.Dispose(); }

        foreach (var directory in manifest.Directories) Directory.CreateDirectory(Paths.Child(target, directory));

        // Container data precedes indexes so containers.index is published after its blobs.
        foreach (var file in manifest.Files
            .OrderBy(x => x.Path.EndsWith("/containers.index", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            game.EnsureForgeClosed();
            var destination = Paths.Child(target, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            beforeWriteFile?.Invoke(file.Path);
            ReplaceFileAtomically(Paths.Child(stage, file.Path), destination, file.ModifiedUtc);
        }

        var wantedFiles = manifest.Files.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in current.Where(x => !x.Directory && !wantedFiles.Contains(x.Path)))
        {
            game.EnsureForgeClosed();
            var stale = Paths.Child(target, file.Path);
            if (File.Exists(stale)) File.Delete(stale);
        }

        var wantedDirectories = manifest.Directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in current.Where(x => x.Directory && !wantedDirectories.Contains(x.Path)).OrderByDescending(x => x.Path.Length))
        {
            game.EnsureForgeClosed();
            var stale = Paths.Child(target, directory.Path);
            if (Directory.Exists(stale)) Directory.Delete(stale, recursive: false);
        }

        var verifiedTree = WgsLocator.Scan(target);
        if (!verifiedTree.Where(x => !x.Directory).Select(x => x.Path)
                .SequenceEqual(manifest.Files.Select(x => x.Path).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) ||
            !verifiedTree.Where(x => x.Directory).Select(x => x.Path)
                .SequenceEqual(manifest.Directories.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new CoreFailure("SAVE_CHANGED", "Save directory changed during restore.");

        foreach (var file in manifest.Files)
        {
            using var input = new FileStream(Paths.Child(target, file.Path), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != file.Bytes || !Convert.ToHexString(SHA256.HashData(input)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new CoreFailure("SAVE_HASH_MISMATCH", "Post-restore verification failed: " + file.Path);
        }
        game.EnsureForgeClosed();
    }

    private static void ReplaceFileAtomically(string sourcePath, string destinationPath, DateTime modifiedUtc)
    {
        var tempPath = destinationPath + ".asarnexus-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var input = File.OpenRead(sourcePath))
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(tempPath, destinationPath, overwrite: true);
            File.SetLastWriteTimeUtc(destinationPath, modifiedUtc);
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }
}
