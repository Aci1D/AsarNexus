using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.Probe.Core.Saves;

public sealed record CoopTmsNativeSlotRead(
    bool Found,
    byte[] Payload,
    string? DisplayNameJson,
    string? Sha256Hex,
    CoopTmsBlobMetadata? Metadata);

/// <summary>
/// Atomic, thread-safe co-op Title Managed Storage (TMS) store shared by the Host DTMS pipe,
/// Host TLS peer sync, and client-side co-op storage sync.
/// Strictly restricts storage to co-op slots <c>5..9</c> and never touches solo WGS slots <c>0..4</c>.
/// </summary>
public sealed class TmsStore
{
    private const int MaxTxIdLength = 128;
    private const string SlotRecoveryPrefix = "slot-recovery-";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string rootDirectory;
    private readonly string stagingDirectory;
    private readonly TimeProvider timeProvider;
    private readonly object gate = new();

    internal Action<int>? BeforeCommitStepForTest { get; set; }

    public TmsStore(string rootDirectory, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("TMS root directory is required.", nameof(rootDirectory));
        }

        this.rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        stagingDirectory = Path.Combine(this.rootDirectory, ".staging");
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string RootDirectory => rootDirectory;

    public static string DefaultRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AsarNexus",
        "tms");

    /// <summary>
    /// Validates raw <c>displayName</c> JSON or synthesizes canonical Halo 5 metadata JSON
    /// (<c>{"cl":...,"cm":...,"di":...,"is":"...","sv":19,"zi":"..."}</c>) from <paramref name="fallbackFields"/>.
    /// Rejects bare <c>{"sv":3}</c> or missing required <c>cm</c>/<c>cl</c>/<c>di</c> fields.
    /// </summary>
    public static CoopTmsSaveFields ValidateOrSynthesizeDisplayMetadata(
        string? candidateDisplayJson,
        CoopTmsSaveFields? fallbackFields = null)
    {
        if (CoopTmsMetadataJson.TryParseDisplayNameJson(candidateDisplayJson, out var parsed, out _))
        {
            return parsed!;
        }

        if (fallbackFields is not null)
        {
            var synthesized = CoopTmsMetadataJson.SynthesizeDisplayNameJson(fallbackFields);
            if (!CoopTmsMetadataJson.TryParseDisplayNameJson(synthesized, out var verified, out var code))
            {
                throw new InvalidDataException(code);
            }

            return verified!;
        }

        throw new InvalidDataException("TMS_METADATA_REQUIRED_FIELDS_MISSING");
    }

    public CoopTmsPutChunkResult PutChunk(CoopTmsPutChunkRequest request, CoopTmsSaveFields? fallbackSaveFields = null,
        long? expectedBaseSaveRevision = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (xuid, scid, slotId, slotPath) = ValidateAddress(request.Xuid, request.Scid, request.SlotPath);
        if (request.ChunkBytes is null)
        {
            throw new ArgumentException("TMS_CHUNK_BYTES_NULL", nameof(request));
        }

        if (request.ChunkBytes.Length > CoopTmsConstants.MaxChunkBytes)
        {
            throw new InvalidDataException("TMS_CHUNK_TOO_LARGE");
        }

        if (request.ChunkOffset < 0 || request.ChunkOffset > CoopTmsConstants.MaxTotalBytes)
        {
            throw new InvalidDataException("TMS_CHUNK_OFFSET_INVALID");
        }

        if (request.ChunkOffset + request.ChunkBytes.Length > CoopTmsConstants.MaxTotalBytes)
        {
            throw new InvalidDataException("TMS_TOTAL_SIZE_EXCEEDED");
        }

        if (request.ChunkBytes.Length == 0 && (!request.FinalBlock || request.ChunkOffset == 0))
        {
            throw new InvalidDataException("TMS_CHUNK_EMPTY");
        }

        string? normalizedExpectedSha = null;
        if (!string.IsNullOrWhiteSpace(request.ExpectedSha256Hex))
        {
            normalizedExpectedSha = NormalizeSha256(request.ExpectedSha256Hex);
        }

        lock (gate)
        {
            Directory.CreateDirectory(stagingDirectory);
            string txId;
            StagingTransaction state;

            if (request.ChunkOffset == 0)
            {
                txId = string.IsNullOrWhiteSpace(request.TransactionId)
                    ? Guid.NewGuid().ToString("N")
                    : ValidateTxId(request.TransactionId);

                var (partPath, metaPath) = StagingPaths(txId);
                if (ReadStagingMeta(metaPath) is { } existing &&
                    (!string.Equals(existing.Xuid, xuid, StringComparison.Ordinal) ||
                     !string.Equals(existing.Scid, scid, StringComparison.Ordinal) ||
                     !string.Equals(existing.SlotPath, slotPath, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("TMS_TX_SCOPE_MISMATCH");
                }

                using (var part = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    part.Write(request.ChunkBytes);
                    part.Flush(flushToDisk: true);
                }

                state = new StagingTransaction(
                    TxId: txId,
                    Xuid: xuid,
                    Scid: scid,
                    SlotId: slotId,
                    SlotPath: slotPath,
                    BytesWritten: request.ChunkBytes.Length,
                    DisplayNameJson: string.IsNullOrWhiteSpace(request.DisplayNameJson) ? null : request.DisplayNameJson,
                    ExpectedSha256Hex: normalizedExpectedSha,
                    ExpectedBaseSaveRevision: expectedBaseSaveRevision,
                    ClientTimestampUtc: request.ClientTimestampUtc,
                    CreatedAtUtc: timeProvider.GetUtcNow());
                WriteStagingMeta(metaPath, state);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.TransactionId))
                {
                    throw new InvalidOperationException("TMS_CONTINUATION_TOKEN_REQUIRED");
                }

                txId = ValidateTxId(request.TransactionId);
                var (partPath, metaPath) = StagingPaths(txId);
                state = ReadStagingMeta(metaPath)
                    ?? throw new KeyNotFoundException("TMS_TX_NOT_FOUND");

                if (!string.Equals(state.Xuid, xuid, StringComparison.Ordinal) ||
                    !string.Equals(state.Scid, scid, StringComparison.Ordinal) ||
                    !string.Equals(state.SlotPath, slotPath, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("TMS_TX_SCOPE_MISMATCH");
                }

                if (request.ChunkOffset != state.BytesWritten)
                {
                    throw new InvalidOperationException(
                        $"TMS_CHUNK_OFFSET_MISMATCH: expected {state.BytesWritten}, received {request.ChunkOffset}.");
                }

                var nextTotal = state.BytesWritten + request.ChunkBytes.Length;
                if (nextTotal > CoopTmsConstants.MaxTotalBytes)
                {
                    DeleteStagingFiles(txId);
                    throw new InvalidDataException("TMS_TOTAL_SIZE_EXCEEDED");
                }

                if (request.ChunkBytes.Length > 0)
                {
                    using var part = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None);
                    if (part.Length != state.BytesWritten)
                    {
                        DeleteStagingFiles(txId);
                        throw new InvalidOperationException("TMS_STAGING_LENGTH_CORRUPTED");
                    }

                    part.Seek(0, SeekOrigin.End);
                    part.Write(request.ChunkBytes);
                    part.Flush(flushToDisk: true);
                }

                state = state with
                {
                    BytesWritten = nextTotal,
                    DisplayNameJson = !string.IsNullOrWhiteSpace(request.DisplayNameJson)
                        ? request.DisplayNameJson
                        : state.DisplayNameJson,
                    ExpectedSha256Hex = normalizedExpectedSha ?? state.ExpectedSha256Hex,
                    ClientTimestampUtc = request.ClientTimestampUtc ?? state.ClientTimestampUtc,
                    ExpectedBaseSaveRevision = state.ExpectedBaseSaveRevision ?? expectedBaseSaveRevision,
                };
                WriteStagingMeta(metaPath, state);
            }

            if (!request.FinalBlock)
            {
                return new CoopTmsPutChunkResult(
                    Accepted: true,
                    Finalized: false,
                    ContinuationToken: txId,
                    TransactionId: txId,
                    SaveRevision: 0,
                    TotalBytes: state.BytesWritten,
                    Sha256Hex: null,
                    Metadata: null);
            }

            return CommitLocked(state, fallbackSaveFields);
        }
    }

    public bool AbortTx(string xuid, string transactionId)
    {
        if (!CoopTmsConstants.TryValidateXuid(xuid, out _, out var canonicalXuid) ||
            string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        string txId;
        try
        {
            txId = ValidateTxId(transactionId);
        }
        catch (ArgumentException)
        {
            return false;
        }

        lock (gate)
        {
            var (partPath, metaPath) = StagingPaths(txId);
            var existing = ReadStagingMeta(metaPath);
            if (existing is null)
            {
                return false;
            }

            if (!string.Equals(existing.Xuid, canonicalXuid, StringComparison.Ordinal))
            {
                return false;
            }

            DeleteStagingFiles(txId);
            return !File.Exists(partPath) && !File.Exists(metaPath);
        }
    }

    public void CleanupStaging(string? txPrefix = null)
    {
        lock (gate)
        {
            if (!Directory.Exists(stagingDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(stagingDirectory))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.StartsWith(SlotRecoveryPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(txPrefix) &&
                    !fileName.StartsWith(txPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public CoopTmsReadResult GetFile(string xuid, string scid, string slotPath)
    {
        var (canonicalXuid, canonicalScid, slotId, canonicalSlot) = ValidateAddress(xuid, scid, slotPath);
        lock (gate)
        {
            EnsureSlotRecoveredLocked(canonicalXuid, canonicalScid, slotId, canonicalSlot);
            var (dataPath, metaPath) = CommittedPaths(canonicalXuid, canonicalScid, canonicalSlot);
            if (!File.Exists(dataPath) || !File.Exists(metaPath))
            {
                return new CoopTmsReadResult(false, [], null);
            }

            var meta = ReadCommittedMeta(metaPath);
            if (meta is null ||
                meta.SlotId != slotId ||
                !string.Equals(meta.Xuid, canonicalXuid, StringComparison.Ordinal) ||
                !string.Equals(meta.Scid, canonicalScid, StringComparison.Ordinal) ||
                !string.Equals(meta.SlotPath, canonicalSlot, StringComparison.Ordinal) ||
                meta.TotalBytes <= 0 ||
                meta.TotalBytes > CoopTmsConstants.MaxTotalBytes)
            {
                return new CoopTmsReadResult(false, [], null);
            }

            var payload = File.ReadAllBytes(dataPath);
            if (payload.Length != meta.TotalBytes)
            {
                throw new InvalidDataException("TMS_STORED_LENGTH_MISMATCH");
            }

            var actualSha = Convert.ToHexString(SHA256.HashData(payload));
            if (!string.Equals(actualSha, meta.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("TMS_STORED_SHA256_MISMATCH");
            }

            if (meta.SaveFields is null &&
                TryReadDisplayFields(dataPath + ".display.txt", out var diskFields))
            {
                meta = meta with { SaveFields = diskFields };
            }

            return new CoopTmsReadResult(true, payload, meta);
        }
    }

    /// <summary>
    /// Reads a co-op slot written either by <see cref="TmsStore"/> (<c>.meta.json</c> + <c>.display.txt</c>)
    /// or directly by native <c>ForgeProbe</c> <c>TmsLocalStore</c> (<c>&lt;slot&gt;</c> + <c>&lt;slot&gt;.display.txt</c>).
    /// </summary>
    public CoopTmsNativeSlotRead ReadNativeOrCommittedSlot(string xuid, string scid, string slotPath)
    {
        var (canonicalXuid, canonicalScid, slotId, canonicalSlot) = ValidateAddress(xuid, scid, slotPath);
        lock (gate)
        {
            EnsureSlotRecoveredLocked(canonicalXuid, canonicalScid, slotId, canonicalSlot);
            var (dataPath, metaPath) = CommittedPaths(canonicalXuid, canonicalScid, canonicalSlot);
            if (!File.Exists(dataPath))
            {
                return new CoopTmsNativeSlotRead(false, [], null, null, null);
            }

            var info = new FileInfo(dataPath);
            if (info.Length <= 0 || info.Length > CoopTmsConstants.MaxTotalBytes)
            {
                return new CoopTmsNativeSlotRead(false, [], null, null, null);
            }

            var payload = File.ReadAllBytes(dataPath);
            var shaHex = Convert.ToHexString(SHA256.HashData(payload));
            var displayPath = dataPath + ".display.txt";
            string? displayJson = null;
            if (File.Exists(displayPath))
            {
                try
                {
                    var text = File.ReadAllText(displayPath, Utf8NoBom).Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        displayJson = text;
                    }
                }
                catch (IOException) { }
            }

            var meta = ReadCommittedMeta(metaPath);
            if (meta is not null &&
                (meta.SlotId != slotId ||
                 !string.Equals(meta.Xuid, canonicalXuid, StringComparison.Ordinal) ||
                 !string.Equals(meta.Scid, canonicalScid, StringComparison.Ordinal) ||
                 !string.Equals(meta.SlotPath, canonicalSlot, StringComparison.Ordinal) ||
                 !string.Equals(meta.Sha256Hex, shaHex, StringComparison.OrdinalIgnoreCase)))
            {
                // Native ForgeProbe overwrote the slot directly after a previous TmsStore commit.
                meta = null;
            }

            displayJson ??= meta?.SaveFields?.ClientMetadataJson;
            return new CoopTmsNativeSlotRead(true, payload, displayJson, shaHex, meta);
        }
    }

    public string GetCommittedDataPath(string xuid, string scid, string slotPath)
    {
        var (canonicalXuid, canonicalScid, _, canonicalSlot) = ValidateAddress(xuid, scid, slotPath);
        return CommittedPaths(canonicalXuid, canonicalScid, canonicalSlot).DataPath;
    }

    public IReadOnlyList<CoopTmsBlobMetadata> ListManifests(string xuid, string? scid = null)
    {
        if (!CoopTmsConstants.TryValidateXuid(xuid, out _, out var canonicalXuid))
        {
            throw new ArgumentException("TMS_XUID_INVALID", nameof(xuid));
        }

        string[] scids;
        if (!string.IsNullOrWhiteSpace(scid))
        {
            if (!CoopTmsConstants.TryNormalizeScid(scid, out var canonicalScid))
            {
                throw new ArgumentException("TMS_SCID_INVALID", nameof(scid));
            }

            scids = [canonicalScid];
        }
        else
        {
            scids = [CoopTmsConstants.ServerScid, CoopTmsConstants.ClientScid];
        }

        lock (gate)
        {
            var results = new List<CoopTmsBlobMetadata>();
            foreach (var targetScid in scids)
            {
                foreach (var (slotId, slotPath) in CoopTmsConstants.AllCanonicalSlots)
                {
                    EnsureSlotRecoveredLocked(canonicalXuid, targetScid, slotId, slotPath);
                    var (dataPath, metaPath) = CommittedPaths(canonicalXuid, targetScid, slotPath);
                    if (!File.Exists(dataPath) || !File.Exists(metaPath))
                    {
                        continue;
                    }

                    var meta = ReadCommittedMeta(metaPath);
                    if (meta is not null &&
                        meta.SlotId == slotId &&
                        string.Equals(meta.Xuid, canonicalXuid, StringComparison.Ordinal) &&
                        string.Equals(meta.Scid, targetScid, StringComparison.Ordinal) &&
                        string.Equals(meta.SlotPath, slotPath, StringComparison.Ordinal))
                    {
                        if (meta.SaveFields is null &&
                            TryReadDisplayFields(dataPath + ".display.txt", out var diskFields))
                        {
                            meta = meta with { SaveFields = diskFields };
                        }

                        results.Add(meta);
                    }
                }
            }

            return results;
        }
    }

    internal void UpdateSlotMetadata(string xuid, string slotPath, long bytes, string sha,
        DateTimeOffset updatedAt, CoopTmsSaveFields fields)
    {
        var (user, scid, slot, path) = ValidateAddress(xuid, CoopTmsConstants.ServerScid, slotPath);
        var state = new StagingTransaction(Guid.NewGuid().ToString("N"), user, scid, slot, path,
            bytes, timeProvider.GetUtcNow(), fields.ClientMetadataJson, sha, updatedAt);
        lock (gate)
            CommitLocked(state, fields, metadataOnly: true);
    }

    private CoopTmsPutChunkResult CommitLocked(StagingTransaction state, CoopTmsSaveFields? fallbackSaveFields,
        bool metadataOnly = false)
    {
        EnsureSlotRecoveredLocked(state.Xuid, state.Scid, state.SlotId, state.SlotPath);
        var (partPath, _) = StagingPaths(state.TxId);
        var (dataPath, metaPath) = CommittedPaths(state.Xuid, state.Scid, state.SlotPath);
        var displayPath = dataPath + ".display.txt";
        EnsureUnderRoot(displayPath);
        var (recoveryJsonPath, dataBakPath, metaBakPath, displayBakPath) = SlotRecoveryPaths(state.Xuid, state.Scid, state.SlotId);
        string? tempMetaPath = null;
        string? tempDisplayPath = null;
        var recoveryArmed = false;
        try
        {
            var bodyPath = metadataOnly ? dataPath : partPath;
            if (!File.Exists(bodyPath))
                throw new KeyNotFoundException("TMS_STAGING_PART_MISSING");
            using var body = new FileStream(bodyPath, FileMode.Open, FileAccess.Read,
                metadataOnly ? FileShare.Read : FileShare.None);
            var actualLength = body.Length;
            if (actualLength <= 0 || actualLength != state.BytesWritten || actualLength > CoopTmsConstants.MaxTotalBytes)
                throw new InvalidDataException("TMS_STAGING_LENGTH_MISMATCH");
            var actualShaHex = Convert.ToHexString(SHA256.HashData(body));
            if (!metadataOnly)
                body.Dispose();

            if (state.ExpectedSha256Hex is not null &&
                !string.Equals(actualShaHex, state.ExpectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("TMS_SHA256_MISMATCH");
            }

            CoopTmsSaveFields? saveFields = null;
            if (!string.IsNullOrWhiteSpace(state.DisplayNameJson) || fallbackSaveFields is not null)
            {
                saveFields = ValidateOrSynthesizeDisplayMetadata(state.DisplayNameJson, fallbackSaveFields);
            }

            var existingMeta = ReadCommittedMeta(metaPath);
            if (state.ExpectedBaseSaveRevision is { } expected && existingMeta is { } existing && expected < existing.SaveRevision)
                throw new InvalidOperationException("TMS_STALE_BASE_REVISION");
            var nextRevision = (existingMeta?.SaveRevision ?? 0) + 1;
            var updatedUtc = state.ClientTimestampUtc ?? timeProvider.GetUtcNow();
            var metadata = new CoopTmsBlobMetadata(
                Xuid: state.Xuid,
                Scid: state.Scid,
                SlotId: state.SlotId,
                SlotPath: state.SlotPath,
                SaveRevision: nextRevision,
                TotalBytes: actualLength,
                Sha256Hex: actualShaHex,
                UpdatedAtUtc: updatedUtc,
                SaveFields: saveFields);

            var targetDirectory = Path.GetDirectoryName(dataPath)!;
            Directory.CreateDirectory(targetDirectory);
            Directory.CreateDirectory(stagingDirectory);

            tempMetaPath = Path.Combine(stagingDirectory, state.TxId + ".meta.tmp");
            var metaBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, CoopTmsJsonContext.Default.CoopTmsBlobMetadata);
            WriteAllBytesFlushed(tempMetaPath, metaBytes);

            if (saveFields is not null)
            {
                tempDisplayPath = Path.Combine(stagingDirectory, state.TxId + ".display.tmp");
                var displayBytes = Utf8NoBom.GetBytes(saveFields.ClientMetadataJson);
                WriteAllBytesFlushed(tempDisplayPath, displayBytes);
            }

            var hadData = File.Exists(dataPath);
            var hadMeta = File.Exists(metaPath);
            var hadDisplay = File.Exists(displayPath);
            string? prevDataShaHex = null;
            if (hadData)
            {
                prevDataShaHex = CopyFileFlushedAndHash(dataPath, dataBakPath);
            }

            if (hadMeta)
            {
                CopyFileFlushed(metaPath, metaBakPath);
            }

            if (hadDisplay)
            {
                CopyFileFlushed(displayPath, displayBakPath);
            }

            var prevDisplayTicks = hadDisplay ? File.GetLastWriteTimeUtc(displayPath).Ticks : 0L;
            var stagedDisplayTicks = tempDisplayPath is not null ? File.GetLastWriteTimeUtc(tempDisplayPath).Ticks : 0L;
            var recoveryRecord = new SlotRecoveryRecord(
                Xuid: state.Xuid,
                Scid: state.Scid,
                SlotId: state.SlotId,
                SlotPath: state.SlotPath,
                HadData: hadData,
                HadMeta: hadMeta,
                HadDisplay: hadDisplay,
                PrevDataSha256Hex: prevDataShaHex,
                TargetDataSha256Hex: actualShaHex,
                PrevDisplayWriteTicks: prevDisplayTicks,
                StagedDisplayWriteTicks: stagedDisplayTicks);
            var recoveryBytes = JsonSerializer.SerializeToUtf8Bytes(recoveryRecord, TmsStoreStagingJsonContext.Default.SlotRecoveryRecord);
            WriteAllBytesFlushed(recoveryJsonPath, recoveryBytes);
            recoveryArmed = true;

            BeforeCommitStepForTest?.Invoke(1);
            if (tempDisplayPath is not null)
            {
                File.Move(tempDisplayPath, displayPath, overwrite: true);
                tempDisplayPath = null;
            }
            else if (File.Exists(displayPath))
            {
                File.Delete(displayPath);
            }

            BeforeCommitStepForTest?.Invoke(2);
            File.Move(tempMetaPath, metaPath, overwrite: true);
            tempMetaPath = null;

            BeforeCommitStepForTest?.Invoke(3);
            if (!metadataOnly)
                File.Move(partPath, dataPath, overwrite: true);

            // Commit point: all 3 live slot files are in place. Remove recovery marker first, then backups.
            File.Delete(recoveryJsonPath);
            recoveryArmed = false;
            TryDeleteFileQuietly(dataBakPath);
            TryDeleteFileQuietly(metaBakPath);
            TryDeleteFileQuietly(displayBakPath);
            DeleteStagingFiles(state.TxId);

            return new CoopTmsPutChunkResult(
                Accepted: true,
                Finalized: true,
                ContinuationToken: null,
                TransactionId: state.TxId,
                SaveRevision: nextRevision,
                TotalBytes: actualLength,
                Sha256Hex: actualShaHex,
                Metadata: metadata);
        }
        catch
        {
            if (tempMetaPath is not null)
            {
                TryDeleteFileQuietly(tempMetaPath);
            }

            if (tempDisplayPath is not null)
            {
                TryDeleteFileQuietly(tempDisplayPath);
            }

            if (!recoveryArmed)
            {
                TryDeleteFileQuietly(dataBakPath);
                TryDeleteFileQuietly(metaBakPath);
                TryDeleteFileQuietly(displayBakPath);
            }
            else
            {
                try
                {
                    EnsureSlotRecoveredLocked(state.Xuid, state.Scid, state.SlotId, state.SlotPath);
                }
                catch
                {
                    // Preserve recovery record + backups for deterministic retry; rethrow original commit error.
                }
            }

            DeleteStagingFiles(state.TxId);
            throw;
        }
    }

    private (string Xuid, string Scid, int SlotId, string SlotPath) ValidateAddress(string xuid, string scid, string slotPath)
    {
        if (!CoopTmsConstants.TryValidateXuid(xuid, out _, out var canonicalXuid))
        {
            throw new ArgumentException("TMS_XUID_INVALID", nameof(xuid));
        }

        if (!CoopTmsConstants.TryNormalizeScid(scid, out var canonicalScid))
        {
            throw new ArgumentException("TMS_SCID_INVALID", nameof(scid));
        }

        if (!CoopTmsConstants.TryNormalizeSlotPath(slotPath, out var slotId, out var canonicalSlot) ||
            slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
        {
            throw new ArgumentException("TMS_SLOT_NOT_COOP", nameof(slotPath));
        }

        return (canonicalXuid, canonicalScid, slotId, canonicalSlot);
    }

    private (string DataPath, string MetaPath) CommittedPaths(string xuid, string scid, string canonicalSlotPath)
    {
        var relative = canonicalSlotPath.Replace('/', Path.DirectorySeparatorChar);
        var dataPath = Path.GetFullPath(Path.Combine(rootDirectory, xuid, scid, relative));
        EnsureUnderRoot(dataPath);
        var metaPath = dataPath + ".meta.json";
        EnsureUnderRoot(metaPath);
        return (dataPath, metaPath);
    }

    private (string PartPath, string MetaPath) StagingPaths(string txId)
    {
        var partPath = Path.GetFullPath(Path.Combine(stagingDirectory, txId + ".part"));
        var metaPath = Path.GetFullPath(Path.Combine(stagingDirectory, txId + ".json"));
        EnsureUnderRoot(partPath);
        EnsureUnderRoot(metaPath);
        return (partPath, metaPath);
    }

    private void EnsureUnderRoot(string fullPath)
    {
        var prefix = rootDirectory + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("TMS_PATH_ESCAPES_ROOT");
        }
    }

    private (string RecoveryJsonPath, string DataBakPath, string MetaBakPath, string DisplayBakPath) SlotRecoveryPaths(
        string xuid,
        string scid,
        int slotId)
    {
        var baseName = $"{SlotRecoveryPrefix}{xuid}-{scid}-{slotId}";
        var recoveryJsonPath = Path.GetFullPath(Path.Combine(stagingDirectory, baseName + ".json"));
        var dataBakPath = Path.GetFullPath(Path.Combine(stagingDirectory, baseName + ".data.bak"));
        var metaBakPath = Path.GetFullPath(Path.Combine(stagingDirectory, baseName + ".meta.bak"));
        var displayBakPath = Path.GetFullPath(Path.Combine(stagingDirectory, baseName + ".display.bak"));
        EnsureUnderRoot(recoveryJsonPath);
        EnsureUnderRoot(dataBakPath);
        EnsureUnderRoot(metaBakPath);
        EnsureUnderRoot(displayBakPath);
        return (recoveryJsonPath, dataBakPath, metaBakPath, displayBakPath);
    }

    private void EnsureSlotRecoveredLocked(string xuid, string scid, int slotId, string canonicalSlotPath)
    {
        var (recoveryJsonPath, dataBakPath, metaBakPath, displayBakPath) = SlotRecoveryPaths(xuid, scid, slotId);
        if (!File.Exists(recoveryJsonPath))
        {
            return;
        }

        SlotRecoveryRecord? record;
        try
        {
            var raw = File.ReadAllBytes(recoveryJsonPath);
            record = JsonSerializer.Deserialize(raw, TmsStoreStagingJsonContext.Default.SlotRecoveryRecord);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new IOException("TMS_SLOT_RECOVERY_PENDING", ex);
        }

        if (record is null ||
            record.SlotId != slotId ||
            !string.Equals(record.Xuid, xuid, StringComparison.Ordinal) ||
            !string.Equals(record.Scid, scid, StringComparison.Ordinal) ||
            !string.Equals(record.SlotPath, canonicalSlotPath, StringComparison.Ordinal))
        {
            throw new IOException("TMS_SLOT_RECOVERY_CORRUPT");
        }

        var (dataPath, metaPath) = CommittedPaths(xuid, scid, canonicalSlotPath);
        var displayPath = dataPath + ".display.txt";

        try
        {
            // If native ForgeProbe completed an independent newer write to this slot after an interrupted
            // managed commit (SHA matches neither PrevDataSha256Hex nor TargetDataSha256Hex and has canonical display JSON),
            // preserve Forge's newer save and retire the obsolete managed metadata + recovery record.
            if (File.Exists(dataPath))
            {
                var info = new FileInfo(dataPath);
                if (info.Length > 0 && info.Length <= CoopTmsConstants.MaxTotalBytes)
                {
                    string currentSha;
                    using (var currentStream = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        currentSha = Convert.ToHexString(SHA256.HashData(currentStream));
                    }

                    var isTarget = string.Equals(currentSha, record.TargetDataSha256Hex, StringComparison.OrdinalIgnoreCase);
                    var isPrev = record.PrevDataSha256Hex is not null &&
                                 string.Equals(currentSha, record.PrevDataSha256Hex, StringComparison.OrdinalIgnoreCase);
                    var currentDisplayTicks = File.Exists(displayPath) ? File.GetLastWriteTimeUtc(displayPath).Ticks : 0L;
                    var displayWrittenExternally = currentDisplayTicks != 0L &&
                                                   currentDisplayTicks != record.PrevDisplayWriteTicks &&
                                                   currentDisplayTicks != record.StagedDisplayWriteTicks;
                    if (!isTarget && !isPrev && displayWrittenExternally && TryReadDisplayFields(displayPath, out _))
                    {
                        if (File.Exists(metaPath))
                        {
                            var staleMeta = ReadCommittedMeta(metaPath);
                            if (staleMeta is null || !string.Equals(staleMeta.Sha256Hex, currentSha, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(metaPath);
                            }
                        }

                        File.Delete(recoveryJsonPath);
                        TryDeleteFileQuietly(dataBakPath);
                        TryDeleteFileQuietly(metaBakPath);
                        TryDeleteFileQuietly(displayBakPath);
                        return;
                    }
                }
            }

            // Copy from .bak (rather than Move) so backups remain intact if a subsequent restore step hits an external lock.
            if (record.HadDisplay)
            {
                if (!File.Exists(displayBakPath))
                {
                    throw new IOException("TMS_SLOT_RECOVERY_BACKUP_MISSING");
                }

                CopyFileFlushed(displayBakPath, displayPath);
            }
            else if (File.Exists(displayPath))
            {
                File.Delete(displayPath);
            }

            if (record.HadMeta)
            {
                if (!File.Exists(metaBakPath))
                {
                    throw new IOException("TMS_SLOT_RECOVERY_BACKUP_MISSING");
                }

                CopyFileFlushed(metaBakPath, metaPath);
            }
            else if (File.Exists(metaPath))
            {
                File.Delete(metaPath);
            }

            if (record.HadData)
            {
                if (!File.Exists(dataBakPath))
                {
                    throw new IOException("TMS_SLOT_RECOVERY_BACKUP_MISSING");
                }

                CopyFileFlushed(dataBakPath, dataPath);
            }
            else if (File.Exists(dataPath))
            {
                File.Delete(dataPath);
            }

            File.Delete(recoveryJsonPath);
            TryDeleteFileQuietly(dataBakPath);
            TryDeleteFileQuietly(metaBakPath);
            TryDeleteFileQuietly(displayBakPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("TMS_SLOT_RECOVERY_PENDING", ex);
        }
    }

    private static void WriteAllBytesFlushed(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void CopyFileFlushed(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }

    private static string CopyFileFlushedAndHash(string sourcePath, string destinationPath)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            dst.Write(buffer, 0, read);
        }

        dst.Flush(flushToDisk: true);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void DeleteStagingFiles(string txId)
    {
        var (partPath, metaPath) = StagingPaths(txId);
        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch { }
    }

    private static string ValidateTxId(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length is < 1 or > MaxTxIdLength ||
            trimmed.StartsWith(SlotRecoveryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("TMS_TX_ID_INVALID", nameof(raw));
        }

        foreach (var ch in trimmed)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_'))
            {
                throw new ArgumentException("TMS_TX_ID_INVALID", nameof(raw));
            }
        }

        return trimmed;
    }

    private static string NormalizeSha256(string sha256Hex)
    {
        var trimmed = sha256Hex.Trim();
        if (trimmed.Length != 64 || !trimmed.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("TMS_SHA256_FORMAT_INVALID");
        }

        return trimmed.ToUpperInvariant();
    }

    private static void WriteStagingMeta(string path, StagingTransaction state)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, TmsStoreStagingJsonContext.Default.StagingTransaction);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static StagingTransaction? ReadStagingMeta(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return JsonSerializer.Deserialize(bytes, TmsStoreStagingJsonContext.Default.StagingTransaction);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private static CoopTmsBlobMetadata? ReadCommittedMeta(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return JsonSerializer.Deserialize(bytes, CoopTmsJsonContext.Default.CoopTmsBlobMetadata);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private static bool TryReadDisplayFields(string displayPath, out CoopTmsSaveFields? fields)
    {
        fields = null;
        if (!File.Exists(displayPath))
        {
            return false;
        }

        try
        {
            var text = File.ReadAllText(displayPath, Utf8NoBom).Trim();
            return CoopTmsMetadataJson.TryParseDisplayNameJson(text, out fields, out _);
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal sealed record StagingTransaction(
        string TxId,
        string Xuid,
        string Scid,
        int SlotId,
        string SlotPath,
        long BytesWritten,
        DateTimeOffset CreatedAtUtc,
        string? DisplayNameJson = null,
        string? ExpectedSha256Hex = null,
        DateTimeOffset? ClientTimestampUtc = null,
        long? ExpectedBaseSaveRevision = null);

    internal sealed record SlotRecoveryRecord(
        string Xuid,
        string Scid,
        int SlotId,
        string SlotPath,
        bool HadData,
        bool HadMeta,
        bool HadDisplay,
        string? PrevDataSha256Hex,
        string TargetDataSha256Hex,
        long PrevDisplayWriteTicks = 0L,
        long StagedDisplayWriteTicks = 0L);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TmsStore.StagingTransaction))]
[JsonSerializable(typeof(TmsStore.SlotRecoveryRecord))]
internal sealed partial class TmsStoreStagingJsonContext : JsonSerializerContext;
