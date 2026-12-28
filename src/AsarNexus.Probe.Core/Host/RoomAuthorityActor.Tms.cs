using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

public sealed partial class RoomAuthorityActor
{
    private sealed record LeaderTmsSlotPullFinished(
        ulong RoomGeneration,
        ulong SeatXuid,
        int SlotId,
        string? Sha256Hex,
        long SaveRevision) : MailboxEvent;

    private sealed record TmsSeatWorkFinished(ulong RoomGeneration, ulong SeatXuid) : MailboxEvent;

    private readonly Dictionary<ulong, int> activeTmsWorkByXuid = new();
    private readonly Dictionary<int, (ulong RoomGen, ulong LeaderXuid, string Sha256Hex, long SaveRevision, CoopTmsBlobMetadata Meta, string TransferId)> latestCommittedLeaderSlots = new();
    private readonly Dictionary<int, (ulong RoomGen, ulong LeaderXuid, string Sha256Hex, long SaveRevision)> lastPulledLeaderSlots = new();

    internal bool TryGetActiveVerifiedResume(int slotId, [NotNullWhen(true)] out CoopTmsResumeIntent? intent)
    {
        if (room is { } current && current.Projector.TryGetVerifiedResume(slotId, out var found))
        {
            intent = found;
            return true;
        }

        intent = null;
        return false;
    }

    private void HandleTmsManifestSync(PeerFrameEnvelope env, CoopTmsPeerManifest req)
    {
        var current = room!;
        if (!TryGetBoundSeat(current, env, out _, out var seatXuid) ||
            !TryValidateOwnTmsXuid(env, req.TargetXuid, seatXuid,
                "Peers may only synchronize co-op TMS slots for their own verified XUID.", out var canonicalXuid) ||
            !TryValidatePeerTmsSlot(env, req.Scid, req.SlotPath, req.SlotId,
                "Only co-op TMS slots 5..9 with valid Halo 5 SCIDs are allowed.", out var canonicalScid, out var canonicalSlot))
        {
            return;
        }

        var connId = env.ConnectionId;
        var reqId = env.Frame.RequestId;
        var roomRev = current.Projector.RoomRevision;
        EnqueueTrackedTmsWork(current, seatXuid, async ct =>
        {
            var manifests = tmsStore.ListManifests(canonicalXuid, canonicalScid);
            var existing = manifests.FirstOrDefault(m => string.Equals(m.SlotPath, canonicalSlot, StringComparison.Ordinal));
            await current.TlsServer.SendPayloadAsync(
                connId, reqId, CoopPeerMessageTypes.Ack, new PeerAckPayload(true), PeerJson.PeerAckPayload, roomRev, ct).ConfigureAwait(false);

            if (existing is not null &&
                (existing.SaveRevision > req.SaveRevision ||
                 !string.Equals(existing.Sha256Hex, req.Sha256Hex, StringComparison.OrdinalIgnoreCase)))
            {
                var peerManifest = ToPeerManifest(existing, $"sync-{existing.SaveRevision}-{Guid.NewGuid():N}"[..24]);
                await current.TlsServer.SendPayloadAsync(
                    connId,
                    $"tms-sync-{existing.SaveRevision}-{existing.SlotId}",
                    CoopPeerMessageTypes.TmsManifestSync,
                    peerManifest,
                    PeerJson.CoopTmsPeerManifest,
                    roomRev,
                    ct).ConfigureAwait(false);
            }
        });
    }

    private void HandleTmsPullSlot(PeerFrameEnvelope env, TmsPullSlotRequest req)
    {
        var current = room!;
        if (!TryGetBoundSeat(current, env, out _, out var seatXuid) ||
            !TryValidatePeerTmsSlot(env, req.Scid, req.SlotPath, expectedSlotId: null,
                "Only co-op TMS slots 5..9 with valid Halo 5 SCIDs may be pulled.", out var canonicalScid, out var canonicalSlot))
        {
            return;
        }

        var connId = env.ConnectionId;
        var reqId = env.Frame.RequestId;
        var roomGen = roomGeneration;
        var roomRev = current.Projector.RoomRevision;
        var xuidStr = seatXuid.ToString(CultureInfo.InvariantCulture);
        var transferId = string.IsNullOrWhiteSpace(req.TransferId) ? Guid.NewGuid().ToString("N") : req.TransferId.Trim();
        _ = CoopTmsConstants.TryNormalizeSlotPath(canonicalSlot, out var pullSlotId, out _);

        EnqueueTrackedTmsWork(current, seatXuid, async ct =>
        {
            CoopTmsReadResult read;
            try
            {
                read = tmsStore.GetFile(xuidStr, canonicalScid, canonicalSlot);
            }
            catch (InvalidDataException ex)
            {
                await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.Error,
                    new PeerErrorPayload("TMS_STORE_CORRUPTED", ex.Message),
                    PeerJson.PeerErrorPayload, roomRev, ct).ConfigureAwait(false);
                await PostActorEventAsync(new LeaderTmsSlotPullFinished(roomGen, seatXuid, pullSlotId, null, 0), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (!read.Found || read.Metadata is null)
            {
                await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.TmsPullSlotReply,
                    new TmsPullSlotReply(Found: false, Manifest: null, UpToDate: false),
                    PeerJson.TmsPullSlotReply, roomRev, ct).ConfigureAwait(false);
                await PostActorEventAsync(new LeaderTmsSlotPullFinished(roomGen, seatXuid, pullSlotId, null, 0), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var meta = read.Metadata;
            var upToDate = meta.SaveRevision == req.KnownSaveRevision &&
                           string.Equals(meta.Sha256Hex, req.KnownSha256Hex, StringComparison.OrdinalIgnoreCase);
            var manifest = ToPeerManifest(meta, transferId);
            if (!await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.TmsPullSlotReply,
                    new TmsPullSlotReply(Found: true, Manifest: manifest, UpToDate: upToDate),
                    PeerJson.TmsPullSlotReply, roomRev, ct).ConfigureAwait(false))
            {
                return;
            }

            if (upToDate)
            {
                await PostActorEventAsync(new LeaderTmsSlotPullFinished(
                    roomGen, seatXuid, meta.SlotId, meta.Sha256Hex, meta.SaveRevision), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var payload = read.Payload;
            var chunkIndex = 0;
            var allSent = true;
            try
            {
                for (var offset = 0; offset < payload.Length; offset += CoopTmsConstants.PeerSyncFrameBytes)
                {
                    var length = Math.Min(CoopTmsConstants.PeerSyncFrameBytes, payload.Length - offset);
                    var slice = new byte[length];
                    Buffer.BlockCopy(payload, offset, slice, 0, length);
                    var isLast = offset + length >= payload.Length;
                    var frame = new CoopTmsPeerChunkFrame(
                        TransferId: transferId,
                        TargetXuid: meta.Xuid,
                        Scid: meta.Scid,
                        SlotId: meta.SlotId,
                        SlotPath: meta.SlotPath,
                        SaveRevision: meta.SaveRevision,
                        Offset: offset,
                        TotalBytes: payload.Length,
                        ExpectedSha256Hex: meta.Sha256Hex,
                        Data: slice,
                        IsLast: isLast,
                        SaveFields: isLast ? meta.SaveFields : null);
                    var sent = await current.TlsServer.SendBulkPayloadAsync(
                        connId,
                        $"{reqId}-c{chunkIndex++}",
                        CoopPeerMessageTypes.TmsChunkFrame,
                        frame,
                        PeerJson.CoopTmsPeerChunkFrame,
                        roomRev,
                        ct).ConfigureAwait(false);
                    if (!sent)
                    {
                        allSent = false;
                        break;
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.Error,
                    new PeerErrorPayload("TMS_PULL_FRAME_INVALID", ex.Message),
                    PeerJson.PeerErrorPayload, roomRev, ct).ConfigureAwait(false);
                await PostActorEventAsync(new LeaderTmsSlotPullFinished(roomGen, seatXuid, meta.SlotId, null, 0), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (allSent)
            {
                await PostActorEventAsync(new LeaderTmsSlotPullFinished(
                    roomGen, seatXuid, meta.SlotId, meta.Sha256Hex, meta.SaveRevision), CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    private void HandleTmsPushChunk(PeerFrameEnvelope env, CoopTmsPeerChunkFrame req)
    {
        var current = room!;
        if (!TryGetBoundSeat(current, env, out _, out var seatXuid) ||
            !TryValidateOwnTmsXuid(env, req.TargetXuid, seatXuid,
                "Peers may only push co-op TMS chunks for their own verified XUID.", out var canonicalXuid) ||
            !TryValidatePeerTmsSlot(env, req.Scid, req.SlotPath, req.SlotId,
                "Only co-op TMS slots 5..9 with valid Halo 5 SCIDs are writable.", out var canonicalScid, out var canonicalSlot))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(req.TransferId) ||
            req.Data is null ||
            req.Data.Length > CoopTmsConstants.PeerSyncFrameBytes ||
            req.TotalBytes is <= 0 or > CoopTmsConstants.MaxTotalBytes ||
            req.Offset < 0 ||
            req.Offset + req.Data.Length > req.TotalBytes ||
            (req.IsLast && req.Offset + req.Data.Length != req.TotalBytes))
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "TMS_CHUNK_FRAME_INVALID",
                "Invalid co-op TMS chunk framing, offset, or size limit (max 32 KiB/frame, 16 MiB total).");
            return;
        }

        var connId = env.ConnectionId;
        var reqId = env.Frame.RequestId;
        var roomGen = roomGeneration;
        var roomRev = current.Projector.RoomRevision;
        var txId = $"peer-{canonicalXuid}-{req.TransferId.Trim()}";

        EnqueueTrackedTmsWork(current, seatXuid, async ct =>
        {
            try
            {
                CoopTmsSaveFields? validatedFields = null;
                if (req.SaveFields is not null)
                {
                    validatedFields = TmsStore.ValidateOrSynthesizeDisplayMetadata(
                        req.SaveFields.ClientMetadataJson,
                        req.SaveFields);
                }

                var result = tmsStore.PutChunk(
                    new CoopTmsPutChunkRequest(
                        Xuid: canonicalXuid,
                        Scid: canonicalScid,
                        SlotPath: canonicalSlot,
                        TransactionId: txId,
                        ChunkOffset: req.Offset,
                        ChunkBytes: req.Data,
                        FinalBlock: req.IsLast,
                        ExpectedSha256Hex: req.ExpectedSha256Hex,
                        DisplayNameJson: validatedFields?.ClientMetadataJson),
                    validatedFields, expectedBaseSaveRevision: req.BaseSaveRevision);

                var ack = new TmsPushChunkAck(
                    Accepted: result.Accepted,
                    Completed: result.Finalized,
                    SaveRevision: result.SaveRevision,
                    Sha256Hex: result.Sha256Hex);
                await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.TmsPushChunkAck, ack, PeerJson.TmsPushChunkAck, roomRev, ct).ConfigureAwait(false);

                if (result.Finalized && result.Metadata is { } committed)
                {
                    await PostActorEventAsync(new TmsPeerCommitted(roomGen, seatXuid, committed, req.TransferId), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
            {
                var ack = new TmsPushChunkAck(
                    Accepted: false,
                    Completed: false,
                    SaveRevision: 0,
                    Sha256Hex: null,
                    ErrorCode: ex.Message);
                await current.TlsServer.SendPayloadAsync(
                    connId, reqId, CoopPeerMessageTypes.TmsPushChunkAck, ack, PeerJson.TmsPushChunkAck, roomRev, ct).ConfigureAwait(false);
            }
        });
    }

    private void HandleVerifiedResumeUpdate(VerifiedResumeUpdate update)
    {
        if (!IsRunning)
        {
            update.Reply.TrySetResult((false, "HOST_NOT_RUNNING"));
            return;
        }

        var current = room!;
        var ok = current.Projector.SetVerifiedResume(update.Intent, out var code);
        if (ok)
        {
            AdvanceAndBroadcast(current);
        }

        update.Reply.TrySetResult((ok, code));
    }

    private void HandleHostTmsCommitted(HostTmsCommitted committed)
    {
        if (!IsActiveRoom(committed.RoomGeneration))
        {
            return;
        }

        ApplyCommittedTmsMetadata(
            room!,
            committed.Metadata,
            $"ds-{committed.MatchGeneration}-{committed.Metadata.SaveRevision}",
            fromHostDs: true);
    }

    private void HandleTmsPeerCommitted(TmsPeerCommitted committed)
    {
        if (!IsActiveRoom(committed.RoomGeneration))
        {
            return;
        }

        ApplyCommittedTmsMetadata(room!, committed.Metadata, committed.TransferId, fromHostDs: false);
    }

    private void ApplyCommittedTmsMetadata(
        ActiveRoomState current,
        CoopTmsBlobMetadata meta,
        string transferId,
        bool fromHostDs)
    {
        if (meta.SlotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
        {
            return;
        }

        var leader = current.Ledger.Seats.FirstOrDefault(static s => s.IsOccupied && s.IsLeader);
        var resumeChanged = false;
        if (leader?.VerifiedXuid is { } leaderXuid &&
            string.Equals(leaderXuid.ToString(CultureInfo.InvariantCulture), meta.Xuid, StringComparison.Ordinal))
        {
            if (fromHostDs)
            {
                latestCommittedLeaderSlots[meta.SlotId] = (roomGeneration, leaderXuid, meta.Sha256Hex, meta.SaveRevision, meta, transferId);
            }
            else
            {
                lastPulledLeaderSlots[meta.SlotId] = (roomGeneration, leaderXuid, meta.Sha256Hex, meta.SaveRevision);
            }

            if (meta.SaveFields is { } fields)
            {
                resumeChanged = current.Projector.SetVerifiedResume(BuildResumeIntent(meta, fields), out _);
            }
        }

        if (resumeChanged)
        {
            AdvanceAndBroadcast(current);
        }

        // 4P-P0-1: During HandingOff / InGame, keep checkpoint saves persisted in Host TmsStore and coalesce
        // only the newest revision per (Xuid, Scid, SlotPath) until return-to-lobby so 4P checkpoint pulls
        // never compete with live gameplay UDP traffic.
        if (roomPhase is CoopRoomPhase.HandingOff or CoopRoomPhase.InGame)
        {
            current.DeferredTmsSyncs[(meta.Xuid, meta.Scid, meta.SlotPath)] = (meta, transferId);
            return;
        }

        _ = DispatchTmsManifestToMatchingSeats(current, meta, transferId);
    }

    private void FlushDeferredTmsSyncs(ActiveRoomState current)
    {
        if (current.DeferredTmsSyncs.Count == 0)
        {
            return;
        }

        List<(string Xuid, string Scid, string SlotPath)>? deliveredKeys = null;
        foreach (var (key, entry) in current.DeferredTmsSyncs)
        {
            var sent = DispatchTmsManifestToMatchingSeats(current, entry.Metadata, entry.TransferId);
            if (sent || !HasDisconnectedGraceSeatForXuid(current, key.Xuid))
            {
                (deliveredKeys ??= []).Add(key);
            }
        }

        if (deliveredKeys is not null)
        {
            foreach (var key in deliveredKeys)
            {
                current.DeferredTmsSyncs.Remove(key);
            }
        }
    }

    private void FlushDeferredTmsSyncsForSeat(ActiveRoomState current, SeatRecord seat)
    {
        if (current.DeferredTmsSyncs.Count == 0 ||
            !seat.IsOnline ||
            seat.ConnectionId == Guid.Empty ||
            seat.VerifiedXuid is not { } seatXuid)
        {
            return;
        }

        var xuidStr = seatXuid.ToString(CultureInfo.InvariantCulture);
        List<(string Xuid, string Scid, string SlotPath)>? deliveredKeys = null;
        var roomRev = current.Projector.RoomRevision;
        foreach (var (key, entry) in current.DeferredTmsSyncs)
        {
            if (!string.Equals(key.Xuid, xuidStr, StringComparison.Ordinal))
            {
                continue;
            }

            SendCommittedManifestToSeat(current, seat, entry.Metadata, entry.TransferId, roomRev);
            (deliveredKeys ??= []).Add(key);
        }

        if (deliveredKeys is not null)
        {
            foreach (var key in deliveredKeys)
            {
                current.DeferredTmsSyncs.Remove(key);
            }
        }
    }

    private static bool DispatchTmsManifestToMatchingSeats(ActiveRoomState current, CoopTmsBlobMetadata meta, string transferId)
    {
        var roomRev = current.Projector.RoomRevision;
        var sentAny = false;
        foreach (var seat in current.Ledger.Seats)
        {
            if (!seat.IsOnline ||
                seat.ConnectionId == Guid.Empty ||
                seat.VerifiedXuid is not { } seatXuid ||
                !string.Equals(seatXuid.ToString(CultureInfo.InvariantCulture), meta.Xuid, StringComparison.Ordinal))
            {
                continue;
            }

            SendCommittedManifestToSeat(current, seat, meta, transferId, roomRev);
            sentAny = true;
        }

        return sentAny;
    }

    private static void SendCommittedManifestToSeat(
        ActiveRoomState current, SeatRecord seat, CoopTmsBlobMetadata meta, string transferId, long roomRev) =>
        current.TlsServer.TrySendPayload(
            seat.ConnectionId,
            $"tms-commit-{meta.SaveRevision}-{meta.SlotId}",
            CoopPeerMessageTypes.TmsManifestSync,
            ToPeerManifest(meta, transferId),
            PeerJson.CoopTmsPeerManifest,
            roomRev);

    private static bool HasDisconnectedGraceSeatForXuid(ActiveRoomState current, string xuidText)
    {
        foreach (var seat in current.Ledger.Seats)
        {
            if (seat.IsOccupied &&
                seat.Lifecycle == CoopSeatLifecycle.DisconnectedGrace &&
                seat.VerifiedXuid is { } seatXuid &&
                string.Equals(seatXuid.ToString(CultureInfo.InvariantCulture), xuidText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void EnqueueBoundSeatManifestSync(ActiveRoomState current, Guid connectionId, ulong xuid, long roomRev)
    {
        var xuidStr = xuid.ToString(CultureInfo.InvariantCulture);
        EnqueueTrackedTmsWork(current, xuid, async ct =>
        {
            var manifests = tmsStore.ListManifests(xuidStr);
            foreach (var meta in manifests)
            {
                var peerManifest = ToPeerManifest(meta, $"bind-{meta.SaveRevision}-{meta.SlotId}");
                await current.TlsServer.SendPayloadAsync(
                    connectionId,
                    $"tms-bind-{meta.SaveRevision}-{meta.SlotId}",
                    CoopPeerMessageTypes.TmsManifestSync,
                    peerManifest,
                    PeerJson.CoopTmsPeerManifest,
                    roomRev,
                    ct).ConfigureAwait(false);
            }
        });
    }

    private void SeedLeaderVerifiedResumeFromStore(ActiveRoomState current, ulong leaderXuid, bool overwriteExisting = false)
    {
        var xuidStr = leaderXuid.ToString(CultureInfo.InvariantCulture);
        if (overwriteExisting)
        {
            current.Projector.ClearVerifiedResumes();
        }

        IReadOnlyList<CoopTmsBlobMetadata> manifests;
        try
        {
            manifests = tmsStore.ListManifests(xuidStr);
        }
        catch (Exception)
        {
            return;
        }

        for (var slotId = CoopTmsConstants.FirstCoopSlotId; slotId <= CoopTmsConstants.LastCoopSlotId; slotId++)
        {
            if (!overwriteExisting &&
                current.Projector.TryGetVerifiedResume(slotId, out var existing) &&
                string.Equals(existing.LeaderXuid, xuidStr, StringComparison.Ordinal))
            {
                continue;
            }

            CoopTmsBlobMetadata? best = null;
            foreach (var candidate in manifests)
            {
                if (candidate.SlotId != slotId || candidate.SaveFields is null)
                {
                    continue;
                }

                if (best is null || IsPreferredResumeManifest(candidate, best))
                {
                    best = candidate;
                }
            }

            if (best is { SaveFields: { } fields })
            {
                _ = current.Projector.SetVerifiedResume(BuildResumeIntent(best, fields), out _);
            }
        }
    }

    private static bool IsPreferredResumeManifest(CoopTmsBlobMetadata candidate, CoopTmsBlobMetadata currentBest)
    {
        var updatedCmp = candidate.UpdatedAtUtc.CompareTo(currentBest.UpdatedAtUtc);
        if (updatedCmp != 0)
        {
            return updatedCmp > 0;
        }

        var revCmp = candidate.SaveRevision.CompareTo(currentBest.SaveRevision);
        if (revCmp != 0)
        {
            return revCmp > 0;
        }

        return string.Equals(candidate.Scid, CoopTmsConstants.ServerScid, StringComparison.Ordinal) &&
               !string.Equals(currentBest.Scid, CoopTmsConstants.ServerScid, StringComparison.Ordinal);
    }

    private static CoopTmsResumeIntent BuildResumeIntent(CoopTmsBlobMetadata meta, CoopTmsSaveFields fields) =>
        new(
            LeaderXuid: meta.Xuid,
            SlotId: meta.SlotId,
            SlotPath: meta.SlotPath,
            SaveRevision: meta.SaveRevision,
            SaveGameVersion: fields.SaveGameVersion,
            MissionId: fields.MissionId,
            ActiveZoneSet: fields.ActiveZoneSet,
            Difficulty: fields.Difficulty,
            SkullMask: fields.SkullMask,
            ExpectedSha256Hex: meta.Sha256Hex,
            IssuedAtUtc: meta.UpdatedAtUtc,
            LevelOffset: fields.LevelOffset,
            Scid: meta.Scid);

    private void EnqueueTrackedTmsWork(ActiveRoomState current, ulong seatXuid, Func<CancellationToken, Task> work)
    {
        if (current.IsTearingDown)
        {
            return;
        }

        var gen = roomGeneration;
        activeTmsWorkByXuid[seatXuid] = activeTmsWorkByXuid.TryGetValue(seatXuid, out var count) ? count + 1 : 1;
        current.EnqueueTmsWork(seatXuid, async ct =>
        {
            try
            {
                await work(ct).ConfigureAwait(false);
            }
            finally
            {
                await PostActorEventAsync(new TmsSeatWorkFinished(gen, seatXuid), CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    private void HandleLeaderTmsSlotPullFinished(LeaderTmsSlotPullFinished finished)
    {
        if (!IsActiveRoom(finished.RoomGeneration))
        {
            return;
        }

        if (finished.SlotId is >= CoopTmsConstants.FirstCoopSlotId and <= CoopTmsConstants.LastCoopSlotId &&
            !string.IsNullOrEmpty(finished.Sha256Hex))
        {
            lastPulledLeaderSlots[finished.SlotId] =
                (finished.RoomGeneration, finished.SeatXuid, finished.Sha256Hex, finished.SaveRevision);
        }

        if (pendingPostMatchClearGame is { } wait &&
            wait.LeaderXuid == finished.SeatXuid &&
            wait.PendingExpectedShaBySlot.TryGetValue(finished.SlotId, out var expectedSha) &&
            (string.IsNullOrEmpty(expectedSha) ||
             string.IsNullOrEmpty(finished.Sha256Hex) ||
             string.Equals(expectedSha, finished.Sha256Hex, StringComparison.OrdinalIgnoreCase)))
        {
            wait.PendingExpectedShaBySlot.Remove(finished.SlotId);
            TryCompletePendingPostMatchLeaderTmsWait(room!);
        }
    }

    private void HandleTmsSeatWorkFinished(TmsSeatWorkFinished finished)
    {
        if (!IsActiveRoom(finished.RoomGeneration))
        {
            return;
        }

        if (activeTmsWorkByXuid.TryGetValue(finished.SeatXuid, out var count))
        {
            if (count <= 1)
            {
                activeTmsWorkByXuid.Remove(finished.SeatXuid);
            }
            else
            {
                activeTmsWorkByXuid[finished.SeatXuid] = count - 1;
            }
        }

        TryCompletePendingPostMatchLeaderTmsWait(room!);
    }

    private void ResetPostMatchTmsTracking()
    {
        CancelPendingPostMatchLeaderTmsWait();
        activeTmsWorkByXuid.Clear();
        latestCommittedLeaderSlots.Clear();
        lastPulledLeaderSlots.Clear();
    }

    private int GetActiveTmsWorkCount(ulong seatXuid) =>
        activeTmsWorkByXuid.TryGetValue(seatXuid, out var count) ? count : 0;

    private static Dictionary<int, (CoopTmsBlobMetadata Metadata, string TransferId)> FindDeferredSlotsForXuid(
        ActiveRoomState current,
        string xuidStr)
    {
        var bestBySlot = new Dictionary<int, (CoopTmsBlobMetadata Metadata, string TransferId)>();
        foreach (var (key, entry) in current.DeferredTmsSyncs)
        {
            var slotId = entry.Metadata.SlotId;
            if (!string.Equals(key.Xuid, xuidStr, StringComparison.Ordinal) ||
                slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
            {
                continue;
            }

            if (!bestBySlot.TryGetValue(slotId, out var existing) ||
                entry.Metadata.SaveRevision >= existing.Metadata.SaveRevision)
            {
                bestBySlot[slotId] = entry;
            }
        }

        return bestBySlot;
    }

    private Dictionary<int, (CoopTmsBlobMetadata Meta, string TransferId, string Sha256Hex)> GetUnpulledLeaderSlots(ulong leaderXuid)
    {
        var unpulled = new Dictionary<int, (CoopTmsBlobMetadata Meta, string TransferId, string Sha256Hex)>();
        foreach (var (slotId, committed) in latestCommittedLeaderSlots)
        {
            if (committed.RoomGen != roomGeneration || committed.LeaderXuid != leaderXuid)
            {
                continue;
            }

            if (lastPulledLeaderSlots.TryGetValue(slotId, out var pulled) &&
                pulled.RoomGen == roomGeneration &&
                pulled.LeaderXuid == leaderXuid &&
                pulled.SaveRevision >= committed.SaveRevision &&
                string.Equals(pulled.Sha256Hex, committed.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            unpulled[slotId] = (committed.Meta, committed.TransferId, committed.Sha256Hex);
        }

        return unpulled;
    }

    private bool TryGetBoundSeat(ActiveRoomState current, PeerFrameEnvelope env, out SeatRecord seat, out ulong verifiedXuid)
    {
        seat = current.Ledger.FindByConnection(env.ConnectionId)!;
        if (seat is null || seat.VerifiedXuid is not { } xuid)
        {
            verifiedXuid = 0;
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "IDENTITY_NOT_BOUND",
                "Bind Forge identity before using co-op TMS synchronization.");
            return false;
        }

        verifiedXuid = xuid;
        return true;
    }

    private bool TryValidateOwnTmsXuid(
        PeerFrameEnvelope env, string? targetXuidText, ulong seatXuid, string errorMessage, out string canonicalXuid)
    {
        if (!CoopTmsConstants.TryValidateXuid(targetXuidText, out var targetXuid, out canonicalXuid) ||
            targetXuid != seatXuid)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "TMS_XUID_MISMATCH", errorMessage);
            return false;
        }

        return true;
    }

    private bool TryValidatePeerTmsSlot(
        PeerFrameEnvelope env,
        string? scid,
        string? slotPath,
        int? expectedSlotId,
        string errorMessage,
        out string canonicalScid,
        out string canonicalSlot)
    {
        canonicalSlot = string.Empty;
        if (!CoopTmsConstants.TryNormalizeScid(scid, out canonicalScid) ||
            !CoopTmsConstants.TryNormalizeSlotPath(slotPath, out var slotId, out canonicalSlot) ||
            (expectedSlotId is { } expected && slotId != expected) ||
            slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
        {
            SendPeerError(env.ConnectionId, env.Frame.RequestId, "TMS_SLOT_NOT_COOP", errorMessage);
            return false;
        }

        return true;
    }

    private static CoopTmsPeerManifest ToPeerManifest(CoopTmsBlobMetadata meta, string transferId) =>
        new(
            TransferId: transferId,
            TargetXuid: meta.Xuid,
            Scid: meta.Scid,
            SlotId: meta.SlotId,
            SlotPath: meta.SlotPath,
            SaveRevision: meta.SaveRevision,
            TotalBytes: meta.TotalBytes,
            Sha256Hex: meta.Sha256Hex,
            UpdatedAtUtc: meta.UpdatedAtUtc,
            SaveFields: meta.SaveFields);
}
