using System.Security.Cryptography;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.V2.Tests.Coop;

public static class TmsStoreSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("Coop.TmsStore", "Chunked9_5MiBCommitRevisionIncrementAndReadback", Chunked9_5MiBCommitRevisionIncrementAndReadback);
        registry.Add("Coop.TmsStore", "RejectsOutOfOrderOffsetOversizeCorruptShaAbortTxAndSoloSlots", RejectsOutOfOrderOffsetOversizeCorruptShaAbortTxAndSoloSlots);
        registry.Add("Coop.TmsStore", "DisplayMetadataValidationSynthesisAndBareSv3Rejection", DisplayMetadataValidationSynthesisAndBareSv3Rejection);
        registry.Add("Coop.TmsStore", "CommitFailureRollsBackAtomicallyAndRecoversPendingSlot", CommitFailureRollsBackAtomicallyAndRecoversPendingSlot);
        registry.Add("Coop.TmsStore", "NewerCommitRejectsStagedBase", NewerCommitRejectsStagedBase);
    }

    private static void NewerCommitRejectsStagedBase()
    {
        var root = CreateTempDirectory("tms-base-revision");
        try
        {
            var store = new TmsStore(root);
            var request = new CoopTmsPutChunkRequest("2535430000430099", CoopTmsConstants.ClientScid,
                "Auto/Campaign.gs", null, 0, [1], FinalBlock: true);
            var first = store.PutChunk(request);
            var stale = store.PutChunk(request with { FinalBlock = false }, expectedBaseSaveRevision: first.SaveRevision);
            var fresh = store.PutChunk(request with { ChunkBytes = [7] }, expectedBaseSaveRevision: first.SaveRevision);
            try
            {
                _ = store.PutChunk(request with { TransactionId = stale.ContinuationToken, ChunkOffset = 1, ChunkBytes = [2] });
                throw new Exception("The older staged save replaced the newer commit.");
            }
            catch (InvalidOperationException failure)
            {
                TestAssert.Equal("TMS_STALE_BASE_REVISION", failure.Message, "Commit checks the originally staged base revision.");
            }
            var committed = store.GetFile(request.Xuid, request.Scid, request.SlotPath);
            TestAssert.True(committed.Metadata?.SaveRevision == fresh.SaveRevision && committed.Payload.AsSpan().SequenceEqual(new byte[] { 7 }),
                "A stale continuation cannot alter the committed save or metadata.");
        }
        finally { TryDelete(root); }
    }

    private static Task Chunked9_5MiBCommitRevisionIncrementAndReadback()
    {
        var root = CreateTempDirectory("tms-95m");
        try
        {
            var store = new TmsStore(root);
            const string xuid = "2535430000430099";
            const string scid = CoopTmsConstants.ServerScid;
            const string slotPath = "Auto/Campaign.gs";

            // 9.5 MiB across 3 chunks: 4 MiB + 4 MiB + 1.5 MiB
            var payload = new byte[(9 * 1024 * 1024) + (512 * 1024)];
            RandomNumberGenerator.Fill(payload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload));

            var chunk1 = payload[..(4 * 1024 * 1024)];
            var chunk2 = payload[(4 * 1024 * 1024)..(8 * 1024 * 1024)];
            var chunk3 = payload[(8 * 1024 * 1024)..];
            const string displayJson = """{"cl":0,"cm":3,"di":3,"is":"65535","sv":19,"zi":""}""";

            var r1 = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, chunk1, FinalBlock: false));
            TestAssert.True(r1.Accepted && !r1.Finalized && !string.IsNullOrWhiteSpace(r1.ContinuationToken), "Chunk 1 staged with continuation token");

            var r2 = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, r1.ContinuationToken, chunk1.Length, chunk2, FinalBlock: false));
            TestAssert.True(r2.Accepted && !r2.Finalized && r2.ContinuationToken == r1.ContinuationToken, "Chunk 2 appended cleanly");

            var r3 = store.PutChunk(new CoopTmsPutChunkRequest(
                xuid, scid, slotPath, r1.ContinuationToken, chunk1.Length + chunk2.Length, chunk3,
                FinalBlock: true, ExpectedSha256Hex: expectedSha, DisplayNameJson: displayJson));

            TestAssert.True(r3.Accepted && r3.Finalized, "Final chunk committed atomically");
            TestAssert.Equal(1L, r3.SaveRevision, "Initial SaveRevision == 1");
            TestAssert.Equal((long)payload.Length, r3.TotalBytes, "TotalBytes == 9.5 MiB");
            TestAssert.Equal(expectedSha, r3.Sha256Hex, "SHA-256 matches 9.5 MiB payload");
            TestAssert.True(r3.Metadata?.SaveFields is { MissionId: 3, LevelOffset: 0, Difficulty: 3, SkullMask: 65535, SaveGameVersion: 19, ActiveZoneSet: "" },
                "Parsed canonical SaveFields including ActiveZoneSet == \"\"");

            // Staging directory must be clean after atomic commit.
            var stagingDir = Path.Combine(root, ".staging");
            TestAssert.Equal(0, Directory.Exists(stagingDir) ? Directory.GetFiles(stagingDir).Length : 0, "Staging cleaned up after commit");

            // Full readback + ListManifests
            var read = store.GetFile(xuid, scid, slotPath);
            TestAssert.True(read.Found && read.Payload.AsSpan().SequenceEqual(payload), "GetFile returned exact 9.5 MiB bytes");
            var manifests = store.ListManifests(xuid, scid);
            TestAssert.Equal(1, manifests.Count, "ListManifests returned 1 slot");
            TestAssert.Equal(1L, manifests[0].SaveRevision, "Manifest SaveRevision == 1");

            // Second commit increments SaveRevision monotonically
            var payload2 = RandomNumberGenerator.GetBytes(8192);
            var sha2 = Convert.ToHexString(SHA256.HashData(payload2));
            var r4 = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, payload2, FinalBlock: true, ExpectedSha256Hex: sha2, DisplayNameJson: displayJson));
            TestAssert.Equal(2L, r4.SaveRevision, "SaveRevision incremented monotonically to 2");
            TestAssert.Equal(sha2, store.GetFile(xuid, scid, slotPath).Metadata?.Sha256Hex, "Readback updated atomically");
        }
        finally
        {
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    private static Task RejectsOutOfOrderOffsetOversizeCorruptShaAbortTxAndSoloSlots()
    {
        var root = CreateTempDirectory("tms-neg");
        try
        {
            var store = new TmsStore(root);
            const string xuid = "2535430000430099";
            const string scid = CoopTmsConstants.ClientScid;
            const string slotPath = "Save/Campaign/Slot0.gs";

            // Seed committed v1 so we verify failed commits never corrupt existing slot data.
            var v1 = RandomNumberGenerator.GetBytes(4096);
            var v1Sha = Convert.ToHexString(SHA256.HashData(v1));
            _ = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, v1, FinalBlock: true, ExpectedSha256Hex: v1Sha));

            // Out-of-order offset rejected.
            var staged = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, new byte[1024], FinalBlock: false));
            ExpectThrows<InvalidOperationException>(() =>
                store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, staged.ContinuationToken, 2048, new byte[1024], FinalBlock: false)),
                "Out-of-order chunk offset rejected");

            // AbortTx rejects wrong XUID, succeeds for owning XUID, and cleans staging.
            TestAssert.True(!store.AbortTx("2535430000430100", staged.ContinuationToken!), "AbortTx rejects wrong XUID");
            TestAssert.True(store.AbortTx(xuid, staged.ContinuationToken!), "AbortTx succeeds for owner");
            TestAssert.True(!store.AbortTx(xuid, staged.ContinuationToken!), "Second AbortTx returns false");

            // > 4 MiB single chunk rejected.
            ExpectThrows<InvalidDataException>(() =>
                store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, new byte[(4 * 1024 * 1024) + 1], FinalBlock: false)),
                "Chunk > 4 MiB rejected");

            // > 16 MiB total size rejected.
            var maxChunk = new byte[4 * 1024 * 1024];
            var big = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, maxChunk, FinalBlock: false));
            for (var i = 1; i < 4; i++)
            {
                big = store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, big.ContinuationToken, i * maxChunk.Length, maxChunk, FinalBlock: false));
            }

            ExpectThrows<InvalidDataException>(() =>
                store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, big.ContinuationToken, 16 * 1024 * 1024, new byte[1], FinalBlock: true)),
                "Total size > 16 MiB rejected");

            // Corrupted SHA-256 on final block rejected and preserves committed v1.
            var corruptData = RandomNumberGenerator.GetBytes(2048);
            ExpectThrows<InvalidDataException>(() =>
                store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, slotPath, null, 0, corruptData, FinalBlock: true, ExpectedSha256Hex: new string('0', 64))),
                "Corrupted SHA-256 rejected");
            var preserved = store.GetFile(xuid, scid, slotPath);
            TestAssert.True(preserved.Found && preserved.Metadata?.SaveRevision == 1 && preserved.Payload.AsSpan().SequenceEqual(v1),
                "Failed SHA-256 commit preserved committed v1 untouched");

            // Solo WGS slots 0..4 & traversal paths rejected.
            foreach (var badSlot in new[] { "0", "4", "Save/Solo0.gs", "../Auto/Campaign.gs", "Auto\\Campaign.gs" })
            {
                ExpectThrows<ArgumentException>(() =>
                    store.PutChunk(new CoopTmsPutChunkRequest(xuid, scid, badSlot, null, 0, new byte[16], FinalBlock: true)),
                    $"Rejected non-coop/invalid slot '{badSlot}'");
            }
        }
        finally
        {
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    private static Task DisplayMetadataValidationSynthesisAndBareSv3Rejection()
    {
        // Bare {"sv":3} without fallback MUST throw.
        ExpectThrows<InvalidDataException>(() =>
            TmsStore.ValidateOrSynthesizeDisplayMetadata("""{"sv":3}""", fallbackFields: null),
            "Bare {\"sv\":3} rejected without fallback");

        // Bare {"sv":3} WITH fallback fields synthesizes full canonical metadata JSON (never bare {"sv":3}).
        var fallback = new CoopTmsSaveFields(
            MissionId: 5,
            LevelOffset: 6,
            Difficulty: 3,
            SkullMask: 0xFFFF,
            SaveGameVersion: 19,
            ActiveZoneSet: string.Empty,
            ClientMetadataJson: string.Empty);
        var synthesized = TmsStore.ValidateOrSynthesizeDisplayMetadata("""{"sv":3}""", fallback);
        TestAssert.Equal(5, synthesized.MissionId, "Synthesized cm");
        TestAssert.Equal(6, synthesized.LevelOffset, "Synthesized cl");
        TestAssert.Equal(3, synthesized.Difficulty, "Synthesized di");
        TestAssert.Equal((ushort)0xFFFF, synthesized.SkullMask, "Synthesized is");
        TestAssert.Equal(19, synthesized.SaveGameVersion, "Synthesized sv");
        TestAssert.Equal(string.Empty, synthesized.ActiveZoneSet, "Synthesized zi preserves empty string");
        TestAssert.Equal("""{"cl":6,"cm":5,"di":3,"is":"65535","sv":19,"zi":""}""", synthesized.ClientMetadataJson,
            "Synthesized canonical JSON includes all 6 keys");

        // Valid candidate JSON passes directly.
        var valid = TmsStore.ValidateOrSynthesizeDisplayMetadata("""{"cm":1,"cl":1,"di":2,"is":"16","sv":19,"zi":""}""");
        TestAssert.Equal(1, valid.MissionId, "Direct valid cm parsed");
        TestAssert.Equal((ushort)16, valid.SkullMask, "Direct valid skull mask parsed");
        return Task.CompletedTask;
    }

    private static Task CommitFailureRollsBackAtomicallyAndRecoversPendingSlot()
    {
        var root = CreateTempDirectory("tms-atomic");
        try
        {
            const string xuid = "2535430000430099";
            const string scid = CoopTmsConstants.ServerScid;
            const string slotPath = "Auto/Campaign.gs";
            const string rev1Display = """{"cl":0,"cm":1,"di":1,"is":"0","sv":19,"zi":""}""";
            const string rev2Display = """{"cl":0,"cm":1,"di":3,"is":"65535","sv":19,"zi":""}""";

            var store = new TmsStore(root);
            byte[] rev1Payload = [1, 2, 3];
            var rev1Sha = Convert.ToHexString(SHA256.HashData(rev1Payload));
            var c1 = store.PutChunk(new CoopTmsPutChunkRequest(
                xuid, scid, slotPath, null, 0, rev1Payload, FinalBlock: true, ExpectedSha256Hex: rev1Sha, DisplayNameJson: rev1Display));
            TestAssert.Equal(1L, c1.SaveRevision, "Seeded rev 1");

            var dataPath = store.GetCommittedDataPath(xuid, scid, slotPath);
            var displayPath = dataPath + ".display.txt";

            // Hold .display.txt with FileShare.Read so replacing it throws on Windows.
            byte[] rev2Payload = [4, 5, 6, 7];
            var rev2Sha = Convert.ToHexString(SHA256.HashData(rev2Payload));
            using (var holdDisplay = new FileStream(displayPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var threw = false;
                try
                {
                    _ = store.PutChunk(new CoopTmsPutChunkRequest(
                        xuid, scid, slotPath, null, 0, rev2Payload, FinalBlock: true, ExpectedSha256Hex: rev2Sha, DisplayNameJson: rev2Display));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    threw = true;
                }

                TestAssert.True(threw, "Overwrite failed when .display.txt was held open");
                _ = holdDisplay.Length;
            }

            // Reopen a fresh store: rev 1 payload, metadata, SHA-256, and display file MUST all match rev 1.
            var reopened = new TmsStore(root);
            var read = reopened.GetFile(xuid, scid, slotPath);
            TestAssert.True(read.Found && read.Payload.AsSpan().SequenceEqual(rev1Payload), "Rolled back payload to rev 1");
            TestAssert.Equal(1L, read.Metadata?.SaveRevision, "Rolled back SaveRevision to 1");
            TestAssert.Equal(rev1Sha, read.Metadata?.Sha256Hex, "Rolled back SHA-256 to rev 1");
            TestAssert.Equal(1, read.Metadata?.SaveFields?.Difficulty, "Rolled back metadata difficulty to 1");

            var nativeRead = reopened.ReadNativeOrCommittedSlot(xuid, scid, slotPath);
            TestAssert.Equal(rev1Display, nativeRead.DisplayNameJson, "Preserved rev 1 .display.txt");
            TestAssert.Equal(1L, nativeRead.Metadata?.SaveRevision, "Native/committed read aligned on rev 1");

            // 2) First-write slot (no previous version): mid-commit failure leaves zero orphaned files.
            const string freshSlot = "Save/Campaign/Slot1.gs";
            store.BeforeCommitStepForTest = step =>
            {
                if (step == 3)
                {
                    throw new IOException("simulated-first-write-fault");
                }
            };
            ExpectThrows<IOException>(() =>
                store.PutChunk(new CoopTmsPutChunkRequest(
                    xuid, scid, freshSlot, null, 0, rev2Payload, FinalBlock: true, ExpectedSha256Hex: rev2Sha, DisplayNameJson: rev2Display)),
                "First-write fault thrown");
            store.BeforeCommitStepForTest = null;

            var freshDataPath = store.GetCommittedDataPath(xuid, scid, freshSlot);
            TestAssert.True(!File.Exists(freshDataPath) && !File.Exists(freshDataPath + ".meta.json") && !File.Exists(freshDataPath + ".display.txt"),
                "First-write failure cleaned up partial meta and display files");
            TestAssert.True(!reopened.GetFile(xuid, scid, freshSlot).Found, "First-write slot remains uncommitted");

            // 3) Rollback itself blocked by external lock: preserves recovery record + backups across CleanupStaging/AbortTx,
            // blocks mixed reads with TMS_SLOT_RECOVERY_PENDING, and recovers idempotently once unlocked.
            FileStream? rollbackBlocker = null;
            try
            {
                store.BeforeCommitStepForTest = step =>
                {
                    if (step == 3)
                    {
                        // Step 1 (.display.txt) and Step 2 (.meta.json) already wrote rev 2; lock .display.txt before failing Step 3!
                        rollbackBlocker = new FileStream(displayPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("simulated-step3-with-locked-rollback");
                    }
                };

                ExpectThrows<IOException>(() =>
                    store.PutChunk(new CoopTmsPutChunkRequest(
                        xuid, scid, slotPath, "ds-blockedtx", 0, rev2Payload, FinalBlock: true, ExpectedSha256Hex: rev2Sha, DisplayNameJson: rev2Display)),
                    "Step 3 fault thrown while rollback blocked");
                store.BeforeCommitStepForTest = null;

                // Ordinary staging cleanup and AbortTx MUST NOT delete per-slot recovery records or backups.
                store.CleanupStaging("ds-");
                store.CleanupStaging();
                TestAssert.True(!store.AbortTx(xuid, "slot-recovery-2535430000430099-" + scid + "-5"),
                    "AbortTx rejects reserved slot-recovery prefix");

                // While rollback remains blocked, neither GetFile, ReadNativeOrCommittedSlot, nor ListManifests may return mixed state.
                ExpectThrows<IOException>(() => _ = reopened.GetFile(xuid, scid, slotPath), "GetFile blocked while recovery pending");
                ExpectThrows<IOException>(() => _ = reopened.ReadNativeOrCommittedSlot(xuid, scid, slotPath), "ReadNative blocked while recovery pending");
                ExpectThrows<IOException>(() => _ = reopened.ListManifests(xuid, scid), "ListManifests blocked while recovery pending");
            }
            finally
            {
                store.BeforeCommitStepForTest = null;
                rollbackBlocker?.Dispose();
            }

            // Lock released -> reopened store recovers rev 1 idempotently and cleans staging completely.
            var recoveredStore = new TmsStore(root);
            var recoveredRead = recoveredStore.GetFile(xuid, scid, slotPath);
            TestAssert.True(recoveredRead.Found && recoveredRead.Payload.AsSpan().SequenceEqual(rev1Payload), "Recovered rev 1 payload after lock release");
            TestAssert.Equal(1L, recoveredRead.Metadata?.SaveRevision, "Recovered rev 1 metadata");
            TestAssert.Equal(1, recoveredRead.Metadata?.SaveFields?.Difficulty, "Recovered rev 1 difficulty");
            TestAssert.Equal(rev1Display, recoveredStore.ReadNativeOrCommittedSlot(xuid, scid, slotPath).DisplayNameJson, "Recovered rev 1 .display.txt");
            var stagingDir = Path.Combine(root, ".staging");
            TestAssert.Equal(0, Directory.Exists(stagingDir) ? Directory.GetFiles(stagingDir).Length : 0, "Staging clean after recovery");

            // Second read is idempotent.
            TestAssert.Equal(1L, recoveredStore.GetFile(xuid, scid, slotPath).Metadata?.SaveRevision, "Idempotent post-recovery read");

            // 4) Newer complete native Forge write after interrupted commit is preserved instead of overwritten by older backup.
            FileStream? forgeCaseBlocker = null;
            try
            {
                store.BeforeCommitStepForTest = step =>
                {
                    if (step == 3)
                    {
                        forgeCaseBlocker = new FileStream(displayPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("interrupt-before-forge-write");
                    }
                };
                ExpectThrows<IOException>(() =>
                    store.PutChunk(new CoopTmsPutChunkRequest(
                        xuid, scid, slotPath, null, 0, rev2Payload, FinalBlock: true, ExpectedSha256Hex: rev2Sha, DisplayNameJson: rev2Display)),
                    "Interrupted commit armed recovery record");
            }
            finally
            {
                store.BeforeCommitStepForTest = null;
                forgeCaseBlocker?.Dispose();
            }

            // 4a) Corrupted dataPath WITHOUT an external displayPath write MUST NOT be mistaken for a Forge save -> rolls back to rev 1!
            File.WriteAllBytes(dataPath, [0xDE, 0xAD, 0xBE, 0xEF]);
            var rollbackCorruptStore = new TmsStore(root);
            var rolledBackFromCorrupt = rollbackCorruptStore.ReadNativeOrCommittedSlot(xuid, scid, slotPath);
            TestAssert.True(rolledBackFromCorrupt.Found && rolledBackFromCorrupt.Payload.AsSpan().SequenceEqual(rev1Payload),
                "Corrupt dataPath with unupdated displayPath rolled back to rev 1 instead of adopting corruption");

            // 4b) Newer complete native Forge write (both dataPath and displayPath freshly written after interrupted commit) is preserved!
            FileStream? forgeCaseBlocker2 = null;
            try
            {
                store.BeforeCommitStepForTest = step =>
                {
                    if (step == 3)
                    {
                        forgeCaseBlocker2 = new FileStream(displayPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("interrupt-before-genuine-forge-write");
                    }
                };
                ExpectThrows<IOException>(() =>
                    store.PutChunk(new CoopTmsPutChunkRequest(
                        xuid, scid, slotPath, null, 0, rev2Payload, FinalBlock: true, ExpectedSha256Hex: rev2Sha, DisplayNameJson: rev2Display)),
                    "Interrupted commit armed second recovery record");
            }
            finally
            {
                store.BeforeCommitStepForTest = null;
                forgeCaseBlocker2?.Dispose();
            }

            byte[] forgeNewerPayload = [9, 8, 7, 6, 5];
            var forgeNewerSha = Convert.ToHexString(SHA256.HashData(forgeNewerPayload));
            const string forgeNewerDisplay = """{"cl":2,"cm":4,"di":2,"is":"16","sv":19,"zi":""}""";
            File.WriteAllBytes(dataPath, forgeNewerPayload);
            File.WriteAllText(displayPath, forgeNewerDisplay);
            File.SetLastWriteTimeUtc(displayPath, File.GetLastWriteTimeUtc(displayPath).AddMilliseconds(50));

            var clientStore = new TmsStore(root);
            var adopted = clientStore.ReadNativeOrCommittedSlot(xuid, scid, slotPath);
            TestAssert.True(adopted.Found && adopted.Payload.AsSpan().SequenceEqual(forgeNewerPayload), "Preserved newer native Forge save payload");
            TestAssert.Equal(forgeNewerSha, adopted.Sha256Hex, "Preserved newer native Forge SHA-256");
            TestAssert.Equal(forgeNewerDisplay, adopted.DisplayNameJson, "Preserved newer native Forge display JSON");
            TestAssert.True(adopted.Metadata is null, "Cleared stale managed metadata after adopting native Forge save");
            TestAssert.Equal(0, Directory.Exists(stagingDir) ? Directory.GetFiles(stagingDir).Length : 0, "Retired recovery record after adopting native Forge save");
        }
        finally
        {
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    private static void ExpectThrows<TException>(Action action, string label) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}: {label}");
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"asarnexus-v2-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
