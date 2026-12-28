using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

/// <summary>
/// Transactional archive store for solo Halo 5: Forge WGS directories (slots 0..4).
/// Gates every mutating or backup operation on Forge being closed and an exclusive save.lock,
/// writes v2 CampaignWgs ZIP archives with per-file SHA-256 manifests, and performs two-phase
/// journaled restores with automatic crash rollback and startup recovery.
/// </summary>
public sealed class SaveArchiveStore
{
    public const string DefaultPackageVersion = "1.194.6192.2";
    public const string CampaignArchiveKind = "CampaignWgs";

    private readonly string account;
    private readonly string packageVersion;
    private readonly IGameProcessGate game;

    public string Root { get; }
    public bool HasPendingRecovery => Pending().Length > 0;

    /// <summary>Optional fault-injection hook invoked before replacing each file during forward restore.</summary>
    internal Action<string>? BeforeWriteFileForTest { get; set; }

    /// <summary>
    /// Test-only switch to simulate abrupt process termination/power loss during forward restore,
    /// leaving journal.json in Replacing so a fresh store instance can exercise startup crash recovery.
    /// </summary>
    internal bool SkipInlineRollbackForTest { get; set; }

    public SaveArchiveStore(
        string root,
        string? account = null,
        IGameProcessGate? gameProcessGate = null,
        string packageVersion = DefaultPackageVersion)
    {
        Root = Paths.Absolute(root);
        this.account = account is null
            ? WgsLocator.ResolveCurrentAccountId()
            : string.IsNullOrWhiteSpace(account)
                ? throw new ArgumentException("Missing account identity.", nameof(account))
                : account;
        game = gameProcessGate ?? new Win32ForgeProcessGate();
        this.packageVersion = packageVersion;
    }

    private string ArchivePath(string id) => Paths.Child(Root, Paths.Id(id) + ".zip");
    private string Transactions => Paths.Child(Root, "transactions");

    private FileStream Lease(string? target = null)
    {
        if (target is not null) Paths.Separate(Root, target);
        Directory.CreateDirectory(Root);
        try { return new(Paths.Child(Root, "save.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new CoreFailure("SAVE_BUSY", "Another save operation holds the archive lock.", error); }
    }

    public BackupSummary[] List()
    {
        if (!Directory.Exists(Root)) return [];
        var items = new List<BackupSummary>();
        foreach (var path in Directory.EnumerateFiles(Root, "*.zip"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                using var archive = ZipFile.OpenRead(path);
                var metadata = RestoreTransaction.ReadArchiveMetadata(archive);
                using (var json = JsonDocument.Parse(metadata))
                {
                    if (json.RootElement.TryGetProperty("Version", out var version) && version.GetInt32() == 1)
                    {
                        items.Add(new(id, "LocalSettings", "Legacy settings backup", File.GetLastWriteTimeUtc(path), 0, 0,
                            "Contains local settings only; not restorable as a WGS campaign save."));
                        continue;
                    }
                }
                var manifest = RestoreTransaction.ValidateArchive(archive, metadata);
                items.Add(CreateSummary(id, manifest));
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                items.Add(new(id, "Unknown", "Invalid backup", File.GetLastWriteTimeUtc(path), 0, 0, error.Message));
            }
        }
        return items.OrderByDescending(x => x.CreatedUtc).ToArray();
    }

    public SaveRecovery[] Pending() => RestoreTransaction.ListPending(Transactions, account);

    public BackupSummary Backup(SaveLocation location, string? label = null, string? cacheIdentity = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        using var lease = Lease(location.Path);
        game.EnsureForgeClosed();
        EnsureNoPending(location.Id);
        return Capture(location, label, cacheIdentity, ct);
    }

    public string Restore(string id, SaveLocation location, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        using var lease = Lease(location.Path);
        game.EnsureForgeClosed();
        EnsureNoPending(location.Id);
        location = WgsLocator.Inspect(location.Path);

        var archivePath = ArchivePath(id);
        if (!File.Exists(archivePath)) throw new CoreFailure("SAVE_BACKUP_MISSING", "Backup archive was not found: " + id);

        using var zip = ZipFile.OpenRead(archivePath);
        var manifest = RestoreTransaction.ValidateArchive(zip, RestoreTransaction.ReadArchiveMetadata(zip));
        EnsureIdentityMatches(manifest, location);

        var transactionId = Guid.NewGuid().ToString("N");
        var transaction = Paths.Child(Transactions, transactionId);
        Directory.CreateDirectory(transaction);
        RestoreJournal? journal = null;

        try
        {
            RestoreTransaction.ExtractArchive(zip, manifest, Paths.Child(transaction, "incoming"), ct);
            var safety = Capture(location, "Automatic backup before restore", manifest.CacheIdentity, ct);
            using var safetyZip = ZipFile.OpenRead(ArchivePath(safety.Id));
            var safetyManifest = RestoreTransaction.ValidateArchive(safetyZip, RestoreTransaction.ReadArchiveMetadata(safetyZip));
            EnsureIdentityMatches(safetyManifest, location);
            RestoreTransaction.ExtractArchive(safetyZip, safetyManifest, Paths.Child(transaction, "rollback"), ct);

            ct.ThrowIfCancellationRequested();
            game.EnsureForgeClosed();

            journal = RestoreTransaction.WriteJournal(Transactions, transactionId,
                new(RestoreTransaction.JournalVersion, account, location.Path, location.Id, safety.Id, RestorePhase.Prepared.ToString()));

            // Once commit starts, cancellation cannot interrupt the durable transaction.
            try
            {
                journal = RestoreTransaction.WriteJournal(Transactions, transactionId,
                    RestoreTransaction.Move(journal, RestorePhase.Replacing));

                RestoreTransaction.ApplyTree(location.Path, Paths.Child(transaction, "incoming"), manifest, game, BeforeWriteFileForTest);

                journal = RestoreTransaction.WriteJournal(Transactions, transactionId,
                    RestoreTransaction.Move(journal, RestorePhase.Committed));
            }
            catch (Exception failure)
            {
                if (SkipInlineRollbackForTest) throw;
                try
                {
                    journal = RestoreTransaction.WriteJournal(Transactions, transactionId,
                        RestoreTransaction.Move(journal, RestorePhase.RollingBack));

                    RestoreTransaction.ApplyTree(location.Path, Paths.Child(transaction, "rollback"), safetyManifest, game, beforeWriteFile: null);

                    journal = RestoreTransaction.WriteJournal(Transactions, transactionId,
                        RestoreTransaction.Move(journal, RestorePhase.RolledBack));
                }
                catch (Exception rollbackFailure)
                {
                    MarkRecoveryRequired(transactionId, journal);
                    throw new CoreFailure(
                        "SAVE_RECOVERY_REQUIRED",
                        $"Restore failed and rollback did not complete; recovery record {transactionId}, safety backup {safety.Id}, rollback error: {rollbackFailure.Message}",
                        failure);
                }
                throw new CoreFailure("SAVE_RESTORE_ROLLED_BACK", $"Restore failed and was rolled back; safety backup {safety.Id}.", failure);
            }

            return safety.Id;
        }
        finally
        {
            if (journal is null || RestoreTransaction.IsTerminal(RestoreTransaction.Parse(journal.State)))
            {
                try { RestoreTransaction.CleanupWorkspace(Transactions, transaction); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Cleanup is best effort once no recovery is needed.
                }
            }
        }
    }

    public string Recover(string transactionId, SaveLocation? location = null, CancellationToken ct = default)
    {
        using var lease = Lease(location?.Path);
        game.EnsureForgeClosed();
        return RecoverSingle(transactionId, location, ct).SafetyBackupId;
    }

    public SaveRecovery[] RecoverPending(SaveLocation? location = null, CancellationToken ct = default)
    {
        using var lease = Lease(location?.Path);
        game.EnsureForgeClosed();
        var pending = RestoreTransaction.ListPending(Transactions, account);
        var targets = location is null
            ? pending
            : pending.Where(x => x.LocationId.Equals(location.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (targets.Length == 0) return [];

        var recovered = new List<SaveRecovery>(targets.Length);
        foreach (var item in targets)
        {
            ct.ThrowIfCancellationRequested();
            recovered.Add(RecoverSingle(item.Id, location, ct));
        }
        return recovered.ToArray();
    }

    public Task<SaveRecovery[]> RecoverPendingAsync(SaveLocation? location = null, CancellationToken ct = default) =>
        Task.Run(() => RecoverPending(location, ct), ct);

    public void Delete(string id)
    {
        using var lease = Lease();
        var validated = Paths.Id(id);
        if (Pending().Any(x => x.SafetyBackupId.Equals(validated, StringComparison.OrdinalIgnoreCase)))
            throw new CoreFailure("SAVE_BACKUP_IN_USE", "Backup is the safety backup of an unfinished restore; cannot delete.");
        File.Delete(ArchivePath(validated));
    }

    private SaveRecovery RecoverSingle(string transactionId, SaveLocation? location, CancellationToken ct)
    {
        var id = Paths.Id(transactionId);
        var journal = RestoreTransaction.ReadJournal(Transactions, id, account);
        var phase = RestoreTransaction.Parse(journal.State);
        var targetPath = Paths.Absolute(journal.TargetPath);
        Paths.Separate(Root, targetPath);

        if (!RestoreTransaction.IsPending(phase) ||
            (location is not null && (!journal.LocationId.Equals(location.Id, StringComparison.OrdinalIgnoreCase) ||
                !targetPath.Equals(Paths.Absolute(location.Path), StringComparison.OrdinalIgnoreCase))))
            throw new CoreFailure("SAVE_RECOVERY_INVALID", "Recovery record does not match the current save location or is already complete.");

        var transaction = Paths.Child(Transactions, id);
        var stage = Paths.Child(transaction, "recovery-" + Guid.NewGuid().ToString("N"));
        var safetyArchivePath = ArchivePath(journal.SafetyBackupId);
        if (!File.Exists(safetyArchivePath))
            throw new CoreFailure("SAVE_RECOVERY_REQUIRED", "Safety backup archive is missing: " + journal.SafetyBackupId);

        using var zip = ZipFile.OpenRead(safetyArchivePath);
        var manifest = RestoreTransaction.ValidateArchive(zip, RestoreTransaction.ReadArchiveMetadata(zip));
        EnsureRecoveryIdentityMatches(manifest, targetPath, location);
        try
        {
            RestoreTransaction.ExtractArchive(zip, manifest, stage, ct);

            journal = RestoreTransaction.WriteJournal(Transactions, id, RestoreTransaction.BeginRollback(journal));
            try
            {
                RestoreTransaction.ApplyTree(targetPath, stage, manifest, game, beforeWriteFile: null);
                journal = RestoreTransaction.WriteJournal(Transactions, id,
                    RestoreTransaction.Move(journal, RestorePhase.RolledBack));
            }
            catch (Exception error)
            {
                MarkRecoveryRequired(id, journal);
                throw new CoreFailure("SAVE_RECOVERY_REQUIRED", "Rollback did not complete; safety backup: " + journal.SafetyBackupId, error);
            }
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try { RestoreTransaction.CleanupWorkspace(Transactions, stage); } catch { }
            }
        }

        RestoreTransaction.CleanupWorkspace(Transactions, transaction);
        return new(id, journal.LocationId, journal.SafetyBackupId, RestorePhase.RolledBack.ToString());
    }

    private void MarkRecoveryRequired(string id, RestoreJournal journal)
    {
        if (RestoreTransaction.Parse(journal.State) != RestorePhase.RollingBack)
            return;

        try
        {
            RestoreTransaction.WriteJournal(Transactions, id, RestoreTransaction.Move(journal, RestorePhase.RecoveryRequired));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // RollingBack remains the durable recovery record.
        }
    }

    private BackupSummary Capture(SaveLocation location, string? label, string? cacheIdentity, CancellationToken ct)
    {
        if (!Version.TryParse(packageVersion, out _))
            throw new CoreFailure("SAVE_GAME_VERSION_UNKNOWN", "Installed Forge package version could not be determined; cannot create a campaign backup.");

        ct.ThrowIfCancellationRequested();
        location = WgsLocator.Inspect(location.Path);
        game.EnsureForgeClosed();

        var tree = WgsLocator.Scan(location.Path);
        var handles = new List<(WgsTreeEntry File, FileStream Input)>();
        var id = Guid.NewGuid().ToString("N");
        var temporary = Paths.Child(Root, id + ".tmp");

        try
        {
            // Hold read handles on every WGS file across hashing and archiving to prevent mid-backup mutation.
            foreach (var file in tree.Where(x => !x.Directory))
            {
                ct.ThrowIfCancellationRequested();
                handles.Add((file, new(Paths.Child(location.Path, file.Path), FileMode.Open, FileAccess.Read, FileShare.Read)));
            }

            location = WgsLocator.Inspect(location.Path);
            var files = new List<ArchivedFile>(handles.Count);
            SaveArchive manifest;

            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var (file, input) in handles)
                    {
                        ct.ThrowIfCancellationRequested();
                        var hash = Convert.ToHexString(SHA256.HashData(input));
                        input.Position = 0;
                        using (var entry = zip.CreateEntry("wgs/" + file.Path, CompressionLevel.Optimal).Open())
                            input.CopyTo(entry);
                        files.Add(new(file.Path, input.Length, hash, file.ModifiedUtc));
                    }

                    game.EnsureForgeClosed();
                    if (!tree.SequenceEqual(WgsLocator.Scan(location.Path)))
                        throw new CoreFailure("SAVE_CHANGED", "WGS changed during backup.");

                    var trimmedLabel = string.IsNullOrWhiteSpace(label) ? "Campaign save backup" : label.Trim();
                    if (trimmedLabel.Length > 80) trimmedLabel = trimmedLabel[..80];

                    manifest = new(
                        Version: 2,
                        Kind: CampaignArchiveKind,
                        Family: WgsLocator.PackageFamily,
                        Account: account,
                        PackageVersion: packageVersion,
                        Label: trimmedLabel,
                        CreatedUtc: DateTimeOffset.UtcNow,
                        SourcePath: location.Path,
                        Profiles: location.Profiles,
                        Directories: tree.Where(x => x.Directory).Select(x => x.Path).ToArray(),
                        Files: files.ToArray(),
                        CacheIdentity: cacheIdentity);

                    using var metadataEntry = zip.CreateEntry("manifest.json").Open();
                    JsonSerializer.Serialize(metadataEntry, manifest, SavesJsonContext.Default.SaveArchive);
                }
                output.Flush(true);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, ArchivePath(id));
            return CreateSummary(id, manifest);
        }
        finally
        {
            foreach (var (_, input) in handles) input.Dispose();
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void EnsureIdentityMatches(SaveArchive manifest, SaveLocation location)
    {
        if (!Version.TryParse(packageVersion, out _))
            throw new CoreFailure("SAVE_GAME_VERSION_UNKNOWN", "Installed Forge package version could not be determined; cannot restore a campaign backup.");
        if (manifest.Account != account || manifest.PackageVersion != packageVersion ||
            !manifest.Profiles.Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(location.Profiles.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new CoreFailure("SAVE_IDENTITY_MISMATCH", "Backup Windows account, game version or Xbox profile does not match the current install.");
    }

    private void EnsureRecoveryIdentityMatches(SaveArchive manifest, string targetPath, SaveLocation? location)
    {
        if (location is not null) { EnsureIdentityMatches(manifest, location); return; }
        if (!Version.TryParse(packageVersion, out _))
            throw new CoreFailure("SAVE_GAME_VERSION_UNKNOWN", "Installed Forge package version could not be determined; cannot recover a campaign backup.");
        if (manifest.Account != account || manifest.PackageVersion != packageVersion ||
            !Paths.Absolute(manifest.SourcePath).Equals(targetPath, StringComparison.OrdinalIgnoreCase))
            throw new CoreFailure("SAVE_IDENTITY_MISMATCH", "Safety backup identity does not match the pending recovery target.");
    }

    private void EnsureNoPending(string locationId)
    {
        if (Pending().Any(x => x.LocationId.Equals(locationId, StringComparison.OrdinalIgnoreCase)))
            throw new CoreFailure("SAVE_RECOVERY_REQUIRED", "An unfinished restore exists for this save location.");
    }

    private static BackupSummary CreateSummary(string id, SaveArchive manifest) =>
        new(id, manifest.Kind, manifest.Label, manifest.CreatedUtc, manifest.Files.Length, manifest.Files.Sum(x => x.Bytes));
}
