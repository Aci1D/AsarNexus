using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Saves;
using AsarNexus.Converter.Storage;

namespace AsarNexus.V2.Tests.Converter;

internal static class WgsSavesSuite
{
    private const string TestAccount = "S-1-5-21-3623811015-3361044348-30300820-1001";
    private const string ProfileHex = "0009000001234567_0000000000000000000000006E8A1234";
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    internal static void Register(TestRegistry registry)
    {
        registry.Add("WgsSaves", "ProcessGateBlockingAndWgsLocatorDiscovery", ProcessGateBlockingAndWgsLocatorDiscovery);
        registry.Add("WgsSaves", "SaveArchiveBackupRestoreAndMidWriteCrashRollback", SaveArchiveBackupRestoreAndMidWriteCrashRollback);
        if (OperatingSystem.IsWindows())
            registry.Add("WgsSaves", "JournalPublicationFailurePreservesRecovery", JournalPublicationFailurePreservesRecovery);
        registry.Add("WgsSaves", "ForgeControlBondRebindEtagPreservationAndCrashRollback", ForgeControlBondRebindEtagPreservationAndCrashRollback);
        registry.Add("WgsSaves", "ForgeGameplayControlsConflictConfirmationAndDefaults", ForgeGameplayControlsConflictConfirmationAndDefaults);
        registry.Add("WgsSaves", "WgsSaveServiceAllActions", WgsSaveServiceAllActions);
    }

    private static void ProcessGateBlockingAndWgsLocatorDiscovery() => WithTempDir("gate-locator", root =>
    {
        TestAssert.True(WgsLocator.IsProfileDirectoryName(ProfileHex), "Valid 16_32 hex profile folder must match.");
        foreach (var bad in new[] { null, "", "default", "1234_5678", "GGGG000001234567_0000000000000000000000006E8A1234" })
            TestAssert.True(!WgsLocator.IsProfileDirectoryName(bad), $"Invalid profile folder '{bad ?? "<null>"}' must fail.");

        var wgsRoot = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "backups");
        var controlBackupDir = Path.Combine(root, "control-backups");
        var fixture = BuildSyntheticWgsTree(wgsRoot);

        var discovery = WgsLocator.Discover(wgsRoot);
        var expectedFiles = Directory.GetFiles(wgsRoot, "*", SearchOption.AllDirectories);
        var expectedBytes = expectedFiles.Sum(static f => new FileInfo(f).Length);
        TestAssert.True(discovery.Errors.Length == 0 && discovery.Locations.Length == 1, "Custom WGS root must discover 1 SaveLocation.");
        var loc = discovery.Locations[0];
        TestAssert.True(loc.HasCampaign && loc.Profiles.SequenceEqual([ProfileHex]) &&
            loc.Files == 6 && loc.Files == expectedFiles.Length && loc.Bytes == expectedBytes,
            "Discovered SaveLocation must report exact profile, HasCampaign, file count (6), and byte total.");

        var gate = new FakeGameProcessGate { Running = false };
        var store = new SaveArchiveStore(backupDir, TestAccount, gate);
        var controlStore = new ForgeControlStore(gate);
        var baseline = store.Backup(loc, "Baseline", "CACHE-ID-01");

        // Block all 4 mutating paths while IsForgeRunning() == true.
        gate.Running = true;
        TestAssert.True(gate.IsForgeRunning(), "Fake process gate must report Forge running.");
        TestAssert.Equal("SAVE_GAME_RUNNING", AssertThrows<GameProcessRunningException>(() => _ = store.Backup(loc, "Blocked"), "Backup must block.").Code, "Backup gate code.");
        TestAssert.Equal("SAVE_GAME_RUNNING", AssertThrows<GameProcessRunningException>(() => _ = store.Restore(baseline.Id, loc), "Restore must block.").Code, "Restore gate code.");
        TestAssert.Equal("SAVE_GAME_RUNNING", AssertThrows<GameProcessRunningException>(() => _ = controlStore.Apply(fixture.WgsRoot, controlBackupDir, new("fixture", "u", "n"), FixedNow), "Apply must block.").Code, "Apply gate code.");
        TestAssert.Equal("SAVE_GAME_RUNNING", AssertThrows<GameProcessRunningException>(() => _ = controlStore.Repair(fixture.WgsRoot, controlBackupDir, FixedNow), "Repair must block.").Code, "Repair gate code.");
    });

    private static Task SaveArchiveBackupRestoreAndMidWriteCrashRollback() => WithTempDirAsync("archive-rollback", async root =>
    {
        var wgsRoot = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "backups");
        var fixture = BuildSyntheticWgsTree(wgsRoot);
        var loc = WgsLocator.Discover(wgsRoot).Locations[0];
        var stateA = SnapshotTree(wgsRoot);

        var gate = new FakeGameProcessGate();
        var store = new SaveArchiveStore(backupDir, TestAccount, gate);
        var backupA = store.Backup(loc, "Golden State A", "CACHE-A");
        TestAssert.True(backupA.Kind == "CampaignWgs" && backupA.Files == stateA.Count, "Backup summary kind/count mismatch.");

        using (var zip = ZipFile.OpenRead(Path.Combine(backupDir, backupA.Id + ".zip")))
        {
            var entry = zip.GetEntry("manifest.json");
            TestAssert.True(entry is not null, "Backup ZIP must contain manifest.json.");
            using var ms = entry!.Open();
            var manifest = JsonSerializer.Deserialize(ms, SavesJsonContext.Default.SaveArchive);
            TestAssert.True(manifest is { Version: 2, Kind: "CampaignWgs", Family: WgsLocator.PackageFamily } &&
                manifest.Files.Length == stateA.Count, "manifest.json must be v2 CampaignWgs with all files.");
            foreach (var f in manifest!.Files)
                TestAssert.Equal(Sha256Hex(stateA[f.Path]), f.Sha256, $"Archive SHA-256 mismatch for {f.Path}.");
        }

        // Mutate live files + add extra stale file, restore cleanly, assert bit-for-bit match.
        File.WriteAllBytes(fixture.CampaignBlobPath, Encoding.UTF8.GetBytes("MUTATED-CAMPAIGN-DATA-V2"));
        var extraStale = Path.Combine(fixture.ControlsContainerDir, "stale-extra.bin");
        File.WriteAllBytes(extraStale, [1, 2, 3, 4]);
        var safetyId = store.Restore(backupA.Id, loc);
        TestAssert.True(!string.IsNullOrWhiteSpace(safetyId) && !File.Exists(extraStale) && !store.HasPendingRecovery,
            "Clean restore must create safety backup, delete stale extra files, and leave no pending recovery.");
        AssertTreeMatches(stateA, SnapshotTree(wgsRoot), "Clean restore must match original state A bit-for-bit.");

        // Prepare live state B (multiple files differ from A so file #1 is mutated before file #2 fails).
        File.WriteAllBytes(fixture.CampaignBlobPath, Encoding.UTF8.GetBytes("STATE-B-CAMPAIGN-PAYLOAD-99999"));
        File.WriteAllBytes(fixture.ControlsBlobPath, BuildSyntheticControlsBond("h", "r", "c"));
        var stateB = SnapshotTree(wgsRoot);

        // 1) Inline rollback (SkipInlineRollbackForTest = false).
        var inlineWrites = 0;
        store.BeforeWriteFileForTest = _ => { if (++inlineWrites == 2) throw new IOException("Inline fault on file #2."); };
        store.SkipInlineRollbackForTest = false;
        TestAssert.Equal("SAVE_RESTORE_ROLLED_BACK",
            AssertThrows<CoreFailure>(() => _ = store.Restore(backupA.Id, loc), "Inline failure must roll back.").Code,
            "Inline rollback error code.");
        TestAssert.True(!store.HasPendingRecovery, "Inline rollback must leave no pending journal.");
        AssertTreeMatches(stateB, SnapshotTree(wgsRoot), "Inline rollback must keep state B bit-for-bit intact.");

        // 2) Simulated power loss mid-write on file #2 (SkipInlineRollbackForTest = true) + startup RecoverPendingAsync!
        var crashWrites = 0;
        store.BeforeWriteFileForTest = _ => { if (++crashWrites == 2) throw new IOException("Sudden power loss on file #2."); };
        store.SkipInlineRollbackForTest = true;
        _ = AssertThrows<IOException>(() => _ = store.Restore(backupA.Id, loc), "Mid-write crash must throw IOException on file #2.");
        TestAssert.Equal(2, crashWrites, "Fault must trigger specifically on file #2.");
        var midCrashTree = SnapshotTree(wgsRoot);
        TestAssert.True(stateB.Any(kv => !midCrashTree[kv.Key].AsSpan().SequenceEqual(kv.Value)),
            "Simulated crash must happen after file #1 was already overwritten.");

        var restarted = new SaveArchiveStore(backupDir, TestAccount, gate);
        var pending = restarted.Pending();
        TestAssert.True(restarted.HasPendingRecovery && pending.Length == 1 &&
            pending[0].LocationId == loc.Id && pending[0].State == "Replacing",
            "Restarted store must report 1 pending Replacing journal.");
        TestAssert.Equal("SAVE_RECOVERY_REQUIRED", AssertThrows<CoreFailure>(() => _ = restarted.Backup(loc, "Blocked"), "Pending blocks backup.").Code, "Pending guard code.");
        TestAssert.Equal("SAVE_BACKUP_IN_USE", AssertThrows<CoreFailure>(() => restarted.Delete(pending[0].SafetyBackupId), "In-use safety backup blocks delete.").Code, "In-use guard code.");

        var recovered = await restarted.RecoverPendingAsync(loc);
        TestAssert.True(recovered.Length == 1 && recovered[0].State == "RolledBack" &&
            !restarted.HasPendingRecovery && restarted.Pending().Length == 0,
            "RecoverPendingAsync must settle interrupted journal and clear HasPendingRecovery.");
        AssertTreeMatches(stateB, SnapshotTree(wgsRoot), "RecoverPendingAsync must restore original state B 100% bit-for-bit.");
    });

    private static void JournalPublicationFailurePreservesRecovery() => WithTempDir("journal-publication", root =>
    {
        var wgsRoot = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "backups");
        var transactions = Path.Combine(backupDir, "transactions");
        var fixture = BuildSyntheticWgsTree(wgsRoot);
        var location = WgsLocator.Discover(wgsRoot).Locations[0];
        var gate = new FakeGameProcessGate();
        var store = new SaveArchiveStore(backupDir, TestAccount, gate);
        var archive = store.Backup(location, "Original");
        File.WriteAllBytes(fixture.CampaignBlobPath, [10, 20, 30]);
        var previous = SnapshotTree(wgsRoot);

        FileStream? journalLease = null;
        string? journalPath = null;
        store.BeforeWriteFileForTest = _ =>
        {
            if (journalLease is not null) return;
            journalPath = Path.Combine(Directory.GetDirectories(transactions).Single(), "journal.json");
            journalLease = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        };

        try
        {
            var failure = AssertThrows<CoreFailure>(() => store.Restore(archive.Id, location), "Blocked Committed journal must retain recovery");
            TestAssert.Equal("SAVE_RECOVERY_REQUIRED", failure.Code, "The persistent phase still requires recovery");
            TestAssert.True(failure.InnerException is IOException or UnauthorizedAccessException,
                $"Report the original journal I/O failure, got {failure.InnerException?.GetType().Name}");
        }
        finally
        {
            journalLease?.Dispose();
            journalLease = null;
        }

        var pending = store.Pending().Single();
        TestAssert.Equal("Replacing", pending.State, "Committed without a journal publication leaves Replacing durable");
        TestAssert.True(File.Exists(Path.Combine(backupDir, pending.SafetyBackupId + ".zip")), "The recovery backup remains usable");
        var checks = 0;
        gate.BeforeEnsureClosed = () =>
        {
            if (++checks == 2)
                journalLease = new FileStream(journalPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        };

        try
        {
            var failure = AssertThrows<CoreFailure>(() => store.Recover(pending.Id, location), "Blocked RolledBack journal must retain recovery");
            TestAssert.Equal("SAVE_RECOVERY_REQUIRED", failure.Code, "Rollback completion was unconfirmed");
            TestAssert.True(failure.InnerException is IOException or UnauthorizedAccessException,
                $"Report the original RolledBack journal I/O failure, got {failure.InnerException?.GetType().Name}");
        }
        finally
        {
            journalLease?.Dispose();
            gate.BeforeEnsureClosed = null;
        }

        TestAssert.Equal("RollingBack", store.Pending().Single().State, "A failed rollback publication retains its durable phase");
        TestAssert.Equal(pending.SafetyBackupId, store.Recover(pending.Id, location), "Retry reuses the original safety backup");
        TestAssert.True(!store.HasPendingRecovery, "Recovery completes after the sharing failure clears");
        AssertTreeMatches(previous, SnapshotTree(wgsRoot), "Recovery returns the live tree to its pre-restore state");
    });

    private static void ForgeControlBondRebindEtagPreservationAndCrashRollback() => WithTempDir("controls-bond", root =>
    {
        var wgsRoot = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "control-backups");
        var fixture = BuildSyntheticWgsTree(wgsRoot, regroupKey: "z", reloadKey: "r", scanKey: "c");

        var initial = ForgeControlStore.ReadProfile(wgsRoot);
        TestAssert.True(initial.ReconciledAt == "2026-01-01T00:00:00.000Z" && initial.Bindings.Count == 4,
            "Initial synthetic Bond v2 ControlsComponent must parse 4 bindings.");

        var origIndex = File.ReadAllBytes(fixture.IndexPath);
        var gate = new FakeGameProcessGate();
        var store = new ForgeControlStore(gate);
        var initialState = store.ReadControls(wgsRoot, backupDir);
        TestAssert.True(initialState is { SquadCommandKey: "z", SpartanScanKey: "c" },
            "Read Controls uses Gameplay regroup and the native campaign scan fallback.");
        var custom = new ForgeControlEdit(initialState.Revision, "u", "n");
        var summary = store.Apply(wgsRoot, backupDir, custom, FixedNow);
        TestAssert.True(summary is { Changed: true, State: { SquadCommandKey: "u", SpartanScanKey: "n" } },
            "Controls Apply must return the persisted keys.");

        var updatedBlob = File.ReadAllBytes(fixture.ControlsBlobPath);
        var updatedSnap = ForgeControlProfile.Read(updatedBlob);
        TestAssert.True(updatedSnap.ReconciledAt == "2026-11-22T12:00:00.000Z" && updatedSnap.Bindings.Count == 5,
            "Rebind must update ReconciledAt and synthesize on-foot spartan_tracking binding.");
        AssertBindingKey(updatedSnap, "Gameplay", "regroup", "u");
        AssertBindingKey(updatedSnap, "Vehicle", "regroup", "z");
        AssertBindingKey(updatedSnap, "Gameplay", "spartan_tracking", "n");
        AssertBindingKey(updatedSnap, "Vehicle", "spartan_tracking", "c");
        AssertBindingKey(updatedSnap, "Gameplay", "reload", "r");

        // Verify 56B metadata cloud ETag (bytes 16..47) and containers.index sync flags (tail+29..36) are 100% untouched!
        var updatedMeta = File.ReadAllBytes(fixture.ControlsMetadataPath);
        TestAssert.True(updatedMeta.Length == 56 &&
            updatedMeta.AsSpan(16, 32).SequenceEqual(fixture.CloudEtagBytes) &&
            BinaryPrimitives.ReadUInt64LittleEndian(updatedMeta.AsSpan(48)) == (ulong)updatedBlob.Length,
            "Metadata must keep bytes 16..47 (cloud ETag) verbatim and update length at bytes 48..55.");

        var updatedIndex = File.ReadAllBytes(fixture.IndexPath);
        var tail = fixture.ControlsIndexTail;
        TestAssert.True(updatedIndex.Length == origIndex.Length &&
            updatedIndex.AsSpan(tail + 29, 8).SequenceEqual(fixture.IndexSyncFlagBytes) &&
            updatedIndex.AsSpan(0, tail + 21).SequenceEqual(origIndex.AsSpan(0, tail + 21)) &&
            updatedIndex.AsSpan(tail + 45).SequenceEqual(origIndex.AsSpan(tail + 45)) &&
            BinaryPrimitives.ReadUInt64LittleEndian(updatedIndex.AsSpan(tail + 37)) == (ulong)(updatedBlob.Length + 56),
            "containers.index must preserve sync flags and every byte outside timestamp and size.");
        TestAssert.True(!store.Apply(wgsRoot, backupDir, custom with { Revision = summary.State!.Revision }, FixedNow.AddMinutes(1)).Changed,
            "Re-applying identical bindings must be idempotent (Changed==false).");

        // Mid-commit crash rollback (BeforeCommitForTest + SkipInlineRollbackForTest = true).
        var preBlob = File.ReadAllBytes(fixture.ControlsBlobPath);
        var preMeta = File.ReadAllBytes(fixture.ControlsMetadataPath);
        var preIndex = File.ReadAllBytes(fixture.IndexPath);
        var commitStep = 0;
        store.BeforeCommitForTest = _ => { if (++commitStep == 3) throw new IOException("Crash before containers.index."); };
        store.SkipInlineRollbackForTest = true;

        _ = AssertThrows<IOException>(
            () => _ = store.Apply(wgsRoot, backupDir, new ForgeControlEdit(summary.State!.Revision, "h", "j"), FixedNow.AddMinutes(2)),
            "Simulated mid-commit crash must throw IOException.");
        TestAssert.True(!File.ReadAllBytes(fixture.ControlsBlobPath).AsSpan().SequenceEqual(preBlob) &&
            ForgeControlStore.HasPendingTransaction(backupDir),
            "Mid-commit crash must leave gamedata partially updated and HasPendingTransaction==true.");

        var restarted = new ForgeControlStore(gate);
        TestAssert.Equal(1, restarted.RecoverPending(wgsRoot, backupDir), "RecoverPending must recover 1 transaction.");
        TestAssert.True(!ForgeControlStore.HasPendingTransaction(backupDir) &&
            File.ReadAllBytes(fixture.ControlsBlobPath).AsSpan().SequenceEqual(preBlob) &&
            File.ReadAllBytes(fixture.ControlsMetadataPath).AsSpan().SequenceEqual(preMeta) &&
            File.ReadAllBytes(fixture.IndexPath).AsSpan().SequenceEqual(preIndex),
            "RecoverPending must restore gamedata, metadata, and containers.index bit-for-bit.");

        // The explicit legacy repair only updates Reload.
        var repairWgs = Path.Combine(root, "wgs-repair");
        _ = BuildSyntheticWgsTree(repairWgs, regroupKey: "u", reloadKey: "v", scanKey: "c");
        TestAssert.True(restarted.Repair(repairWgs, Path.Combine(root, "repair-backups"), FixedNow).Changed, "Repair must update legacy 'v' reload.");
        var repairedSnap = ForgeControlStore.ReadProfile(repairWgs);
        AssertBindingKey(repairedSnap, "Gameplay", "reload", "r");
        AssertBindingKey(repairedSnap, "Gameplay", "regroup", "u");
        AssertBindingKey(repairedSnap, "Vehicle", "regroup", "u");
    });

    private static void ForgeGameplayControlsConflictConfirmationAndDefaults() => WithTempDir("controls-conflict", root =>
    {
        var wgs = Path.Combine(root, "wgs");
        var backups = Path.Combine(root, "backups");
        var extra = BuildBindingStruct("Gameplay", "e", "None", "melee_attack");
        var vehicle = BuildBindingStruct("Vehicle", "e", "None", "melee_attack");
        var fixture = BuildSyntheticWgsTree(wgs, regroupKey: "z", extraBindings: [extra, vehicle], omitGameplayRegroup: true);
        var store = new ForgeControlStore(new FakeGameProcessGate());
        var initial = store.ReadControls(wgs, backups);
        TestAssert.True(initial is { SquadCommandKey: null, SpartanScanKey: "c" }, "Missing Gameplay regroup is unbound.");

        var before = SnapshotTree(wgs);
        var edit = new ForgeControlEdit(initial.Revision, "w", "e");
        var pending = store.Apply(wgs, backups, edit, FixedNow);
        TestAssert.True(!pending.Changed && pending.Conflicts is [{ Key: "e", Action: "melee_attack" }],
            "Only the real Gameplay occupant requires confirmation.");
        AssertTreeMatches(before, SnapshotTree(wgs), "Conflict preview leaves all WGS files untouched.");

        var saved = store.Apply(wgs, backups, edit with { Overwrite = true }, FixedNow);
        var updated = ForgeControlStore.ReadProfile(wgs);
        TestAssert.True(saved is { Changed: true, State: { SquadCommandKey: "w", SpartanScanKey: "e" } },
            "Confirmation fills both targets, including a now-free key from the old static list.");
        TestAssert.True(!updated.Bindings.Any(b => b.Map == ForgeControlProfile.NameHash("Gameplay") &&
            b.Actions.Contains(ForgeControlProfile.NameHash("melee_attack"))), "The confirmed Gameplay occupant was unbound.");
        AssertBindingKey(updated, "Vehicle", "melee_attack", "e");
        AssertBindingKey(updated, "Vehicle", "regroup", "z");
        AssertBindingKey(updated, "Vehicle", "spartan_tracking", "c");
        AssertBindingKey(updated, "Gameplay", "reload", "r");
        TestAssert.Equal("SAVE_CHANGED", AssertThrows<CoreFailure>(
            () => store.Apply(wgs, backups, edit with { Overwrite = true }, FixedNow), "Old confirmation must fail.").Code,
            "The old consent cannot overwrite a different file revision.");
        TestAssert.Equal("CONTROLS_RELOAD_CONFLICT", AssertThrows<CoreFailure>(
            () => store.Apply(wgs, backups, new(saved.State!.Revision, SpartanScanKey: "r", Overwrite: true), FixedNow),
            "Reload conflict must fail.").Code, "A confirmed request cannot clear Reload.");

        var defaults = store.Apply(wgs, backups, new(saved.State!.Revision, "x", "c"), FixedNow);
        TestAssert.True(defaults.State is { SquadCommandKey: "x", SpartanScanKey: "c" }, "Restore commits real C and X.");
        updated = ForgeControlStore.ReadProfile(wgs);
        AssertBindingKey(updated, "Gameplay", "spartan_tracking", "c");
        AssertBindingKey(updated, "Gameplay", "regroup", "x");
        AssertBindingKey(updated, "Gameplay", "reload", "r");
        AssertBindingKey(updated, "Vehicle", "regroup", "z");
    });

    private static void WgsSaveServiceAllActions() => WithTempDir("service-7", root =>
    {
        var wgsRoot = Path.Combine(root, "wgs");
        var backupDir = Path.Combine(root, "backups");
        var fixture = BuildSyntheticWgsTree(wgsRoot, regroupKey: "z", reloadKey: "r", scanKey: "c");
        var gate = new FakeGameProcessGate();
        var service = new WgsSaveService(gate, TestAccount, () => FixedNow);

        // 1. List
        var listed = service.Execute(new(WgsSaveAction.List, backupDir, SaveLocationPath: wgsRoot));
        TestAssert.True(listed.Action == WgsSaveAction.List && listed.Locations.Length == 1 && listed.Backups.Length == 0,
            "List must discover 1 location and 0 backups.");
        var locId = listed.SelectedLocationId!;

        // 2. Backup
        var backed = service.Execute(new(WgsSaveAction.Backup, backupDir, wgsRoot, locId, BackupLabel: "Initial"));
        TestAssert.True(!string.IsNullOrWhiteSpace(backed.CreatedBackupId) && backed.Backups.Length == 1, "Backup must create 1 archive.");
        var firstBackupId = backed.CreatedBackupId!;

        var controls = service.Execute(new(WgsSaveAction.ControlsRead, backupDir, wgsRoot, locId));
        TestAssert.True(controls.ControlsState is { SquadCommandKey: "z", SpartanScanKey: "c" }, "Read must return the actual control state.");

        // 3. ControlsApply
        var applied = service.Execute(new(WgsSaveAction.ControlsApply, backupDir, wgsRoot, locId,
            Controls: new ForgeControlEdit(controls.ControlsState!.Revision, "u", "n")));
        TestAssert.True(applied.ControlsWrite is { Changed: true }, "ControlsApply must succeed with Changed=true.");
        AssertBindingKey(ForgeControlStore.ReadProfile(wgsRoot), "Gameplay", "regroup", "u");

        // 4. Restore
        var restored = service.Execute(new(WgsSaveAction.Restore, backupDir, wgsRoot, locId, BackupId: firstBackupId));
        TestAssert.True(!string.IsNullOrWhiteSpace(restored.SafetyBackupId) && restored.Backups.Length == 2, "Restore must return SafetyBackupId.");
        AssertBindingKey(ForgeControlStore.ReadProfile(wgsRoot), "Gameplay", "regroup", "z");

        // 5. Recover (simulate crash via SaveArchiveStore, then recover via WgsSaveService)
        File.WriteAllBytes(fixture.CampaignBlobPath, Encoding.UTF8.GetBytes("PRE-CRASH-SERVICE-RECOVER"));
        var preRecover = File.ReadAllBytes(fixture.CampaignBlobPath);
        var crashing = new SaveArchiveStore(backupDir, TestAccount, gate) { SkipInlineRollbackForTest = true };
        var writes = 0;
        crashing.BeforeWriteFileForTest = _ => { if (++writes == 2) throw new IOException("Crash for service Recover."); };
        _ = AssertThrows<IOException>(() => _ = crashing.Restore(firstBackupId, listed.Locations[0]), "Simulated crash must throw.");

        var recovered = service.Execute(new(WgsSaveAction.Recover, backupDir, wgsRoot, locId));
        TestAssert.True(!string.IsNullOrWhiteSpace(recovered.SafetyBackupId) && recovered.Recovery.Length == 0 &&
            File.ReadAllBytes(fixture.CampaignBlobPath).AsSpan().SequenceEqual(preRecover),
            "WgsSaveAction.Recover must settle pending recovery and restore pre-crash bytes.");

        // 6. ControlsRepair
        var repairWgs = Path.Combine(root, "wgs-svc-repair");
        _ = BuildSyntheticWgsTree(repairWgs, regroupKey: "u", reloadKey: "v", scanKey: "c");
        var repaired = service.Execute(new(WgsSaveAction.ControlsRepair, backupDir, SaveLocationPath: repairWgs));
        TestAssert.True(repaired.ControlsWrite is { Changed: true }, "ControlsRepair must repair legacy reload key.");
        AssertBindingKey(ForgeControlStore.ReadProfile(repairWgs), "Gameplay", "reload", "r");

        // 7. Delete
        var beforeCount = recovered.Backups.Length;
        var deleted = service.Execute(new(WgsSaveAction.Delete, backupDir, wgsRoot, locId, BackupId: firstBackupId));
        TestAssert.True(deleted.Backups.Length == beforeCount - 1 && deleted.Backups.All(b => b.Id != firstBackupId),
            "Delete must remove the target backup.");
    });

    private sealed class FakeGameProcessGate : IGameProcessGate
    {
        public bool Running { get; set; }
        public Action? BeforeEnsureClosed { get; set; }
        public bool IsForgeRunning() => Running;
        public void EnsureForgeClosed()
        {
            BeforeEnsureClosed?.Invoke();
            if (Running) throw new GameProcessRunningException("Halo5Forge.exe", "Halo 5: Forge is running.");
        }
    }

    private sealed record SyntheticWgsFixture(
        string WgsRoot, string IndexPath, int ControlsIndexTail, string CampaignBlobPath,
        string ControlsContainerDir, string ControlsBlobPath, string ControlsMetadataPath,
        byte[] CloudEtagBytes, byte[] IndexSyncFlagBytes);

    private static SyntheticWgsFixture BuildSyntheticWgsTree(string wgsRoot, string regroupKey = "z", string reloadKey = "r", string scanKey = "c",
        byte[][]? extraBindings = null, bool omitGameplayRegroup = false)
    {
        var profileDir = Path.Combine(wgsRoot, ProfileHex);
        Directory.CreateDirectory(profileDir);

        var campGuid = new Guid("11111111-2222-3333-4444-555555555555");
        var campBlobGuid = new Guid("11111111-2222-3333-4444-666666666666");
        var ctrlGuid = new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
        var ctrlBlobGuid = new Guid("AAAAAAAA-BBBB-CCCC-DDDD-111111111111");
        var ctrlMetaGuid = new Guid("AAAAAAAA-BBBB-CCCC-DDDD-222222222222");

        var campDir = Path.Combine(profileDir, campGuid.ToString("N").ToUpperInvariant());
        var ctrlDir = Path.Combine(profileDir, ctrlGuid.ToString("N").ToUpperInvariant());
        Directory.CreateDirectory(campDir);
        Directory.CreateDirectory(ctrlDir);

        var campBytes = Encoding.UTF8.GetBytes("CAMPAIGN-SLOT-0-CHECKPOINT-BYTES-V1");
        var campBlobPath = Path.Combine(campDir, campBlobGuid.ToString("N").ToUpperInvariant());
        File.WriteAllBytes(Path.Combine(campDir, "container.1"), BuildContainerDescriptor([("gamedata", campBlobGuid)]));
        File.WriteAllBytes(campBlobPath, campBytes);

        var ctrlBlob = BuildSyntheticControlsBond(regroupKey, reloadKey, scanKey, extraBindings, omitGameplayRegroup);
        var ctrlBlobPath = Path.Combine(ctrlDir, ctrlBlobGuid.ToString("N").ToUpperInvariant());
        File.WriteAllBytes(ctrlBlobPath, ctrlBlob);

        var cloudEtag = Enumerable.Range(0, 32).Select(static i => (byte)(0xA0 + i)).ToArray();
        var meta = new byte[56];
        var initFileTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToFileTime();
        BinaryPrimitives.WriteInt64LittleEndian(meta.AsSpan(0), initFileTime);
        BinaryPrimitives.WriteInt64LittleEndian(meta.AsSpan(8), initFileTime);
        cloudEtag.CopyTo(meta.AsSpan(16));
        BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(48), (ulong)ctrlBlob.Length);
        var ctrlMetaPath = Path.Combine(ctrlDir, ctrlMetaGuid.ToString("N").ToUpperInvariant());
        File.WriteAllBytes(ctrlMetaPath, meta);
        File.WriteAllBytes(Path.Combine(ctrlDir, "container.1"), BuildContainerDescriptor([("gamedata", ctrlBlobGuid), ("metadata", ctrlMetaGuid)]));

        byte[] syncFlags = [0x5A, 0xA5, 0x3C, 0xC3, 0x11, 0x22, 0x33, 0x44];
        var (indexBytes, controlsTail) = BuildContainersIndex(campGuid, (ulong)campBytes.Length, ctrlGuid, (ulong)(ctrlBlob.Length + meta.Length), initFileTime, syncFlags);
        var indexPath = Path.Combine(profileDir, "containers.index");
        File.WriteAllBytes(indexPath, indexBytes);
        return new(wgsRoot, indexPath, controlsTail, campBlobPath, ctrlDir, ctrlBlobPath, ctrlMetaPath, cloudEtag, syncFlags);
    }

    private static byte[] BuildContainerDescriptor((string Name, Guid Id)[] entries)
    {
        var data = new byte[8 + entries.Length * 160];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var off = 8 + i * 160;
            Encoding.Unicode.GetBytes(entries[i].Name).CopyTo(data.AsSpan(off));
            var gb = entries[i].Id.ToByteArray();
            gb.CopyTo(data.AsSpan(off + 128));
            gb.CopyTo(data.AsSpan(off + 144));
        }
        return data;
    }

    private static (byte[] Bytes, int ControlsTail) BuildContainersIndex(Guid campGuid, ulong campSize, Guid ctrlGuid, ulong ctrlSize, long fileTime, byte[] syncFlags)
    {
        using var ms = new MemoryStream();
        void W32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void WI64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); ms.Write(b); }
        void WU64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); ms.Write(b); }
        void WText(string s) { W32((uint)s.Length); ms.Write(Encoding.Unicode.GetBytes(s)); }

        W32(14); W32(2); W32(0); WText("00000000-0000-0000-0000-000000000000"); WI64(fileTime); W32(1); WText("Halo5Forge"); WU64(0);
        WText("Auto/Campaign.gs"); WText("Auto/Campaign.gs"); WText("\"etag-campaign\"");
        ms.WriteByte(1); W32(1); ms.Write(campGuid.ToByteArray()); WI64(fileTime); ms.Write(syncFlags); WU64(campSize);

        WText(ForgeControlStore.ControlsContainerName); WText(ForgeControlStore.ControlsContainerName); WText("\"etag-controls-cloud\"");
        var controlsTail = (int)ms.Position;
        ms.WriteByte(1); W32(1); ms.Write(ctrlGuid.ToByteArray()); WI64(fileTime); ms.Write(syncFlags); WU64(ctrlSize);
        return (ms.ToArray(), controlsTail);
    }

    private static byte[] BuildSyntheticControlsBond(string regroupKey, string reloadKey, string scanKey,
        byte[][]? extraBindings = null, bool omitGameplayRegroup = false)
    {
        var tsUtf8 = Encoding.UTF8.GetBytes("2026-01-01T00:00:00.000Z");
        var tsStruct = BuildBondStruct(s => { s.WriteByte(0x09); WriteVarUInt(s, (ulong)tsUtf8.Length); s.Write(tsUtf8); });
        byte[][] entries =
        [
            BuildBindingStruct("Gameplay", regroupKey, "None", "regroup"),
            BuildBindingStruct("Vehicle", regroupKey, "None", "regroup"),
            BuildBindingStruct("Vehicle", scanKey, "None", "spartan_tracking"),
            BuildBindingStruct("Gameplay", reloadKey, "None", "reload"),
            .. extraBindings ?? [],
        ];
        if (omitGameplayRegroup) entries = entries[1..];
        return BuildBondStruct(r =>
        {
            r.WriteByte(0xCA); r.WriteByte(10); r.Write(tsStruct);
            r.WriteByte(0xC5); r.WriteByte(15); WriteVarUInt(r, 0x12345678u); // untouched field 15
            r.WriteByte(0xCB); r.WriteByte(29); r.WriteByte(10); WriteVarUInt(r, (ulong)entries.Length);
            foreach (var e in entries) r.Write(e);
        });
    }

    private static byte[] BuildBindingStruct(string map, string key, string context, string action) =>
        BuildBondStruct(s =>
        {
            s.WriteByte(0x05); WriteVarUInt(s, ForgeControlProfile.NameHash(map));
            s.WriteByte(0x30); WriteVarUInt(s, 1); // Native no-hold value: ZigZag(-1).
            s.WriteByte(0x50); WriteVarUInt(s, 2);
            s.WriteByte(0x70); WriteVarUInt(s, 2);
            s.WriteByte(0x8B); s.WriteByte(2); WriteVarUInt(s, 1); s.WriteByte(0);
            s.WriteByte(0xAB); s.WriteByte(5); WriteVarUInt(s, 1); WriteVarUInt(s, ForgeControlProfile.NameHash(key));
            s.WriteByte(0xCB); s.WriteByte(6); s.WriteByte(5); WriteVarUInt(s, 1); WriteVarUInt(s, ForgeControlProfile.NameHash(context));
            s.WriteByte(0xCB); s.WriteByte(7); s.WriteByte(5); WriteVarUInt(s, 1); WriteVarUInt(s, ForgeControlProfile.NameHash(action));
        });

    private static byte[] BuildBondStruct(Action<MemoryStream> writeFields)
    {
        using var body = new MemoryStream();
        writeFields(body);
        body.WriteByte(0x00);
        var bytes = body.ToArray();
        using var wrapped = new MemoryStream(bytes.Length + 4);
        WriteVarUInt(wrapped, (ulong)bytes.Length);
        wrapped.Write(bytes);
        return wrapped.ToArray();
    }

    private static void WriteVarUInt(Stream s, ulong value)
    {
        do { var part = (byte)(value & 127); value >>= 7; s.WriteByte((byte)(part | (value == 0 ? 0 : 128))); }
        while (value != 0);
    }

    private static void AssertBindingKey(ForgeControlSnapshot snap, string map, string action, string expectedKey)
    {
        var mapHash = ForgeControlProfile.NameHash(map);
        var actionHash = ForgeControlProfile.NameHash(action);
        var entry = snap.Bindings.SingleOrDefault(b => b.Map == mapHash && b.Actions.Contains(actionHash));
        TestAssert.True(entry is not null, $"Missing binding {map}/{action}.");
        TestAssert.Equal(ForgeControlProfile.NameHash(expectedKey), entry!.Keys[0], $"Key mismatch for {map}/{action} (expected '{expectedKey}').");
    }

    private static Dictionary<string, byte[]> SnapshotTree(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    private static void AssertTreeMatches(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual, string message)
    {
        TestAssert.Equal(expected.Count, actual.Count, $"{message} (file count mismatch)");
        foreach (var (path, bytes) in expected)
            TestAssert.True(actual.TryGetValue(path, out var got) && got.AsSpan().SequenceEqual(bytes), $"{message} (mismatch at '{path}')");
    }

    private static void WithTempDir(string tag, Action<string> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-wgs-{tag}-").FullName; try { body(root); } finally { Directory.Delete(root, recursive: true); } }
    private static async Task WithTempDirAsync(string tag, Func<string, Task> body)
    { var root = Directory.CreateTempSubdirectory($"asarnexus-wgs-{tag}-").FullName; try { await body(root).ConfigureAwait(false); } finally { Directory.Delete(root, recursive: true); } }
    private static T AssertThrows<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T ex) { return ex; } throw new InvalidOperationException($"{message} (expected {typeof(T).Name})"); }
    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
