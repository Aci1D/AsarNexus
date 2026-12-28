using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

/// <summary>
/// High-level facade dispatching WgsSaveRequest -&gt; WgsSaveResult
/// for solo Forge WGS backups, transactional restores/recovery, and offline ControlsComponent keybinding edits.
/// </summary>
public sealed class WgsSaveService
{
    private const string ControlBackupsFolder = "control-backups";

    private readonly IGameProcessGate game;
    private readonly Func<string?, SaveDiscovery> discover;
    private readonly string? accountOverride;
    private readonly Func<DateTimeOffset> clock;

    public WgsSaveService(
        IGameProcessGate? gameProcessGate = null,
        string? account = null,
        Func<DateTimeOffset>? clock = null)
        : this(gameProcessGate, discover: null, account, clock)
    {
    }

    internal WgsSaveService(
        IGameProcessGate? gameProcessGate,
        Func<string?, SaveDiscovery>? discover,
        string? account = null,
        Func<DateTimeOffset>? clock = null)
    {
        game = gameProcessGate ?? new Win32ForgeProcessGate();
        this.discover = discover ?? DefaultDiscover;
        accountOverride = account;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public WgsSaveResult Execute(WgsSaveRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var backupDir = Paths.Absolute(request.BackupDirectory);
        var packageVersion = string.IsNullOrWhiteSpace(request.PackageVersion)
            ? SaveArchiveStore.DefaultPackageVersion
            : request.PackageVersion;

        var store = new SaveArchiveStore(backupDir, accountOverride, game, packageVersion);
        var controls = new ForgeControlStore(game, lockDirectory: backupDir);
        var controlBackupDir = Path.Combine(backupDir, ControlBackupsFolder);

        var initial = discover(request.SaveLocationPath);
        var selected = SelectLocation(initial.Locations, request.SaveLocationId);

        SaveLocation RequireLocation(string errorCode)
        {
            if (selected is not null)
                return selected;

            var detail = initial.Errors.Length > 0
                ? " " + string.Join("; ", initial.Errors)
                : string.Empty;
            throw new CoreFailure(errorCode, "No save location selected for the current account." + detail);
        }

        string? createdBackupId = null;
        string? safetyBackupId = null;
        ForgeControlWriteSummary? controlsWrite = null;
        ForgeControlState? controlsState = null;

        switch (request.Action)
        {
            case WgsSaveAction.List:
                break;

            case WgsSaveAction.Backup:
                var backupTarget = RequireLocation("SAVE_LOCATION_REQUIRED");
                var created = store.Backup(backupTarget, request.BackupLabel, request.CacheIdentity, ct);
                createdBackupId = created.Id;
                break;

            case WgsSaveAction.Restore:
                var restoreTarget = RequireLocation("SAVE_LOCATION_REQUIRED");
                if (string.IsNullOrWhiteSpace(request.BackupId))
                    throw new CoreFailure("SAVE_BACKUP_REQUIRED", "Backup identifier is required for restore.");
                safetyBackupId = store.Restore(request.BackupId, restoreTarget, ct);
                break;

            case WgsSaveAction.Delete:
                if (string.IsNullOrWhiteSpace(request.BackupId))
                    throw new CoreFailure("SAVE_BACKUP_REQUIRED", "Backup identifier is required for delete.");
                store.Delete(request.BackupId);
                break;

            case WgsSaveAction.Recover:
                if (!string.IsNullOrWhiteSpace(request.RecoveryId))
                {
                    if (selected is null && !string.IsNullOrWhiteSpace(request.SaveLocationId))
                        _ = RequireLocation("SAVE_LOCATION_REQUIRED");
                    safetyBackupId = store.Recover(request.RecoveryId, selected, ct);
                }
                else
                {
                    var recovered = store.RecoverPending(selected, ct);
                    safetyBackupId = recovered.Length > 0 ? recovered[^1].SafetyBackupId : null;
                }
                break;

            case WgsSaveAction.ControlsRead:
                if (request.SaveLocationId is not null && selected is null)
                    throw new CoreFailure("SAVE_CHANGED", "The selected WGS location is no longer available.");
                var candidates = selected is null ? initial.Locations : [selected];
                foreach (var candidate in candidates)
                {
                    ForgeControlState profile;
                    try { profile = controls.ReadControls(candidate.Path, controlBackupDir); }
                    catch (CoreFailure error) when (error.Code == "CONTROLS_NOT_FOUND") { continue; }
                    if (controlsState is not null)
                        throw new CoreFailure("CONTROLS_AMBIGUOUS", "Multiple WGS locations contain Forge controls.");
                    controlsState = profile;
                    selected = candidate;
                }
                if (controlsState is null)
                    throw new CoreFailure(initial.Errors.Length == 0 ? "CONTROLS_NOT_FOUND" : "CONTROLS_READ_FAILED",
                        initial.Errors.Length == 0 ? "No Forge controls configuration exists." : string.Join(" | ", initial.Errors));
                break;

            case WgsSaveAction.ControlsApply:
                if (request.Controls is null)
                    throw new CoreFailure("CONTROLS_REQUIRED", "Explicit control settings are missing; game configuration not written.");

                var applyTarget = RequireLocation(request.SaveLocationId is null ? "CONTROLS_AMBIGUOUS" : "SAVE_CHANGED");
                try
                {
                    controlsWrite = controls.Apply(applyTarget.Path, controlBackupDir, request.Controls, clock());
                }
                catch (UnauthorizedAccessException error)
                {
                    throw new CoreFailure("CONTROLS_ACCESS_DENIED", "Access to Forge control settings denied.", error);
                }
                break;

            case WgsSaveAction.ControlsRepair:
                var repairTarget = RequireLocation("CONTROLS_LOCATION_REQUIRED");
                try
                {
                    controlsWrite = controls.Repair(repairTarget.Path, controlBackupDir, clock());
                }
                catch (UnauthorizedAccessException error)
                {
                    throw new CoreFailure("CONTROLS_ACCESS_DENIED", "Access to Forge control settings denied.", error);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(request), request.Action, "Unsupported WGS save action.");
        }

        if (request.Action is WgsSaveAction.ControlsRead or WgsSaveAction.ControlsApply)
            return new(request.Action, initial.Locations, [], [], store.Root, initial.Errors,
                SelectedLocationId: selected?.Id, ControlsWrite: controlsWrite, ControlsState: controlsState ?? controlsWrite?.State);

        SaveDiscovery refreshed;
        BackupSummary[] backups;
        try
        {
            refreshed = request.Action == WgsSaveAction.List ? initial : discover(request.SaveLocationPath);
            backups = store.List();
        }
        catch (Exception ex) when (request.Action != WgsSaveAction.List)
        {
            refreshed = new([], ["Post-action refresh failed: " + ex.Message]);
            backups = [];
        }
        var selectedId = SelectLocation(refreshed.Locations, request.SaveLocationId)?.Id ?? selected?.Id;

        return new(
            Action: request.Action,
            Locations: refreshed.Locations,
            Backups: backups,
            Recovery: store.Pending(),
            BackupDirectory: store.Root,
            DiscoveryErrors: refreshed.Errors,
            SelectedLocationId: selectedId,
            CreatedBackupId: createdBackupId,
            SafetyBackupId: safetyBackupId,
            ControlsWrite: controlsWrite);
    }

    public Task<WgsSaveResult> ExecuteAsync(WgsSaveRequest request, CancellationToken ct = default) =>
        Task.Run(() => Execute(request, ct), ct);

    private static SaveDiscovery DefaultDiscover(string? saveLocationPath) =>
        string.IsNullOrWhiteSpace(saveLocationPath)
            ? WgsLocator.Discover()
            : WgsLocator.Discover(saveLocationPath);

    private static SaveLocation? SelectLocation(SaveLocation[] locations, string? requestedId)
    {
        if (!string.IsNullOrWhiteSpace(requestedId))
            return locations.FirstOrDefault(x => x.Id.Equals(requestedId, StringComparison.OrdinalIgnoreCase));

        return locations.Length == 1 ? locations[0] : null;
    }
}
