using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using System.Threading.Channels;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Agent;

internal enum ManifestSyncResult { Pending, Settled, Refreshed }

/// <summary>
/// Off-actor bidirectional local-authority co-op TMS synchronization engine (<c>op 49</c> Actions 3, 4, 6 + TLS peer
/// <c>TmsManifestSync / TmsPullSlot / TmsChunkFrame / TmsPushChunk</c>). Strictly isolated to
/// co-op slots <c>5..9</c> and completely compatible with native <c>TmsLocalStore</c> (<c>.display.txt</c>).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class TmsClientSync : IAsyncDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChunkReceiveTimeout = TimeSpan.FromSeconds(15);
    private const int MaxPullQueueFrames = (CoopTmsConstants.MaxTotalBytes / CoopTmsConstants.PeerSyncFrameBytes) + 16;

    private readonly string? configuredLocalRoot;
    private readonly bool applyForgeAcl;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly ConcurrentDictionary<string, Channel<CoopTmsPeerChunkFrame>> activePulls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, string> lastSyncedShaBySlot = new();
    private readonly ConcurrentDictionary<int, CoopTmsSaveFields> lastKnownFieldsBySlot = new();
    private readonly ConcurrentDictionary<int, long> lastKnownHostRevisionBySlot = new();

    private TmsStore? store;
    private ForgeProbeTransport? boundTransport;
    private int boundForgePid;
    private long boundForgeCreation;
    private ulong boundXuid;
    private string canonicalXuid = string.Empty;
    private TmsClientMode lockedMode = TmsClientMode.Unknown;
    private TmsBridgeEventFact? lastEventFact;
    private int disposed;

    internal TmsClientSync(string? localRoot = null, bool applyForgeAcl = true, TimeProvider? timeProvider = null)
    {
        configuredLocalRoot = localRoot;
        this.applyForgeAcl = applyForgeAcl;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal bool IsConfigured => Volatile.Read(ref disposed) == 0 && Volatile.Read(ref boundTransport) is not null;
    internal TmsClientMode LockedMode => lockedMode;
    internal string? LocalRoot => store?.RootDirectory;
    internal TmsBridgeEventFact? LastEventFact => lastEventFact;
    internal uint PendingDirtySlotMask => lastEventFact?.DirtySlotMask ?? 0;

    internal void NotifyForgeDetached()
    {
        Volatile.Write(ref boundTransport, null);
        boundForgePid = 0;
        boundForgeCreation = 0;
        lastSyncedShaBySlot.Clear();
    }

    internal async Task<TmsBridgeEventFact> InitializeAsync(
        ForgeProbeTransport transport,
        ulong xuid,
        CancellationToken ct,
        int forgePid = 0,
        long forgeCreation = 0)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (xuid == 0)
            throw new ArgumentOutOfRangeException(nameof(xuid), "Verified XUID is required for TMS initialization.");

        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
        var token = linked.Token;

        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var localRoot = Path.TrimEndingDirectorySeparator(ResolveLocalRoot());
            Directory.CreateDirectory(localRoot);
            if (applyForgeAcl)
            {
                var forgeSid = AppContainerSecurity.DeriveForgeSid();
                AppContainerSecurity.EnsureDirectoryWritable(localRoot, forgeSid);
            }

            var sameStoreBinding = boundXuid == xuid &&
                string.Equals(store?.RootDirectory, localRoot, StringComparison.OrdinalIgnoreCase);

            var sameProcessBinding = sameStoreBinding && ReferenceEquals(Volatile.Read(ref boundTransport), transport) &&
                boundForgePid == forgePid && boundForgeCreation == forgeCreation;

            // op 49 Action 3: arm unconditional LocalOnly bridge for co-op slots 5..9
            var cfgFrame = CoopNativeFrames.ToOp49Frame(CoopNativeFrames.EncodeTmsConfigureBridge(
                TmsClientMode.LocalOnly,
                expectedXuid: xuid,
                localRoot: localRoot,
                triggerRecheck: !sameProcessBinding || lockedMode != TmsClientMode.LocalOnly,
                clearDirtyFlags: false));
            var cfgReply = await transport.ExchangeAsync(cfgFrame, ProbeTimeout, token).ConfigureAwait(false);
            TmsBridgeEventFact? fact = null;
            if (cfgReply.Returned == CoopNativeFrames.TmsEventReplySize)
            {
                fact = CoopNativeFrames.DecodeTmsEventReply(cfgReply.Payload);
                lastEventFact = fact;
            }
            if (cfgReply.Error != CoopNativeFrames.ErrorSuccess)
            {
                throw new ForgeOperationException("TMS_BRIDGE_CONFIGURE_FAILED",
                    $"op 49 Action 3 ConfigureBridge failed with Win32 error {cfgReply.Error}.");
            }

            token.ThrowIfCancellationRequested();
            fact ??= CoopNativeFrames.DecodeTmsEventReply(cfgReply.Payload);
            lastEventFact = fact;
            if (!sameStoreBinding)
            {
                store = new TmsStore(localRoot, timeProvider);
                boundXuid = xuid;
                canonicalXuid = xuid.ToString(CultureInfo.InvariantCulture);
                lastKnownFieldsBySlot.Clear();
                lastKnownHostRevisionBySlot.Clear();
            }
            if (!sameProcessBinding)
                lastSyncedShaBySlot.Clear();
            boundForgePid = forgePid;
            boundForgeCreation = forgeCreation;
            lockedMode = TmsClientMode.LocalOnly;
            Volatile.Write(ref boundTransport, transport);
            return fact;
        }
        finally
        {
            syncGate.Release();
        }
    }

    internal void OnChunkFrameReceived(CoopTmsPeerChunkFrame chunk)
    {
        if (string.IsNullOrWhiteSpace(chunk.TransferId))
            return;
        if (activePulls.TryGetValue(chunk.TransferId, out var channel))
        {
            _ = channel.Writer.TryWrite(chunk);
        }
    }

    internal Task<ManifestSyncResult> HandleManifestSyncAsync(
        CoopTmsPeerManifest manifest,
        PeerSessionClient peer,
        ForgeProbeTransport transport,
        bool remountLobbyIfOnTheater,
        CancellationToken ct) =>
        HandleManifestSyncAsync(
            manifest,
            peer,
            transport,
            shouldRemountIfOnTheater: _ => Task.FromResult(remountLobbyIfOnTheater),
            ct);

    internal async Task<ManifestSyncResult> HandleManifestSyncAsync(
        CoopTmsPeerManifest manifest,
        PeerSessionClient peer,
        ForgeProbeTransport transport,
        Func<CancellationToken, Task<bool>> shouldRemountIfOnTheater,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(shouldRemountIfOnTheater);

        if (!IsConfigured || store is null)
            return ManifestSyncResult.Pending;

        if (!CoopTmsConstants.TryValidateXuid(manifest.TargetXuid, out var targetXuid, out _) ||
            targetXuid != boundXuid)
            return ManifestSyncResult.Settled;

        if (!CoopTmsConstants.TryNormalizeScid(manifest.Scid, out var remoteScid) ||
            !CoopTmsConstants.TryNormalizeSlotPath(manifest.SlotPath, out var slotId, out var canonicalSlot) ||
            slotId != manifest.SlotId ||
            slotId is < CoopTmsConstants.FirstCoopSlotId or > CoopTmsConstants.LastCoopSlotId)
            return ManifestSyncResult.Settled;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
        var token = linked.Token;

        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0 || store is null || !ReferenceEquals(Volatile.Read(ref boundTransport), transport))
                return ManifestSyncResult.Pending;

            var hostRevision = lastKnownHostRevisionBySlot.GetValueOrDefault(slotId);
            if (manifest.SaveRevision < hostRevision)
                return ManifestSyncResult.Settled;
            if (lastSyncedShaBySlot.TryGetValue(slotId, out var cachedSha) &&
                string.Equals(cachedSha, manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase) &&
                (manifest.SaveFields is null || manifest.SaveFields == lastKnownFieldsBySlot.GetValueOrDefault(slotId)))
            {
                RecordSyncedHostRevision(slotId, manifest.SaveRevision);
                return ManifestSyncResult.Settled;
            }

            var existing = store.ReadNativeOrCommittedSlot(canonicalXuid, CoopTmsConstants.ServerScid, canonicalSlot);
            var knownRev = Math.Max(existing.Metadata?.SaveRevision ?? 0, hostRevision);
            var knownSha = existing.Found ? existing.Sha256Hex : null;
            if (existing.Found &&
                (manifest.SaveFields is not null || !string.IsNullOrWhiteSpace(existing.DisplayNameJson)) &&
                string.Equals(knownSha, manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                return await RefreshLocalMetadataAsync(manifest).ConfigureAwait(false);

            async Task<ManifestSyncResult> RefreshLocalMetadataAsync(CoopTmsPeerManifest current)
            {
                CoopTmsMetadataJson.TryParseDisplayNameJson(existing.DisplayNameJson, out var localFields, out _);
                var fields = current.SaveFields;
                if (fields is not null && (fields != localFields || fields != existing.Metadata?.SaveFields))
                    store.UpdateSlotMetadata(canonicalXuid, canonicalSlot, existing.Payload.LongLength,
                        current.Sha256Hex, current.UpdatedAtUtc, fields);

                var remount = await shouldRemountIfOnTheater(token).ConfigureAwait(false);
                await NotifyNativeForceRecheckAsync(transport, remount, token).ConfigureAwait(false);
                if ((fields ?? localFields) is { } applied)
                    lastKnownFieldsBySlot[slotId] = applied;
                RecordSyncedHostRevision(slotId, current.SaveRevision);
                lastSyncedShaBySlot[slotId] = current.Sha256Hex.ToUpperInvariant();
                return ManifestSyncResult.Refreshed;
            }

            var transferId = $"pull-{slotId}-{Guid.NewGuid():N}"[..24];
            var chunkChannel = Channel.CreateBounded<CoopTmsPeerChunkFrame>(new BoundedChannelOptions(MaxPullQueueFrames)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
            });
            activePulls[transferId] = chunkChannel;
            var txId = $"cpull-{slotId}-{Guid.NewGuid():N}"[..24];
            var staged = false;
            try
            {
                var pullReply = await peer.PullTmsSlotAsync(
                    new TmsPullSlotRequest(remoteScid, canonicalSlot, knownRev, knownSha, transferId),
                    token).ConfigureAwait(false);
                if (!pullReply.Found || pullReply.UpToDate)
                {
                    if (pullReply.UpToDate && pullReply.Manifest is { } current &&
                        string.Equals(knownSha, current.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                        return await RefreshLocalMetadataAsync(current).ConfigureAwait(false);
                    return ManifestSyncResult.Pending;
                }

                var effectiveManifest = pullReply.Manifest ?? manifest;
                long expectedOffset = 0;
                CoopTmsPutChunkResult? committed = null;
                while (true)
                {
                    CoopTmsPeerChunkFrame chunk;
                    using (var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        chunkTimeout.CancelAfter(ChunkReceiveTimeout);
                        chunk = await chunkChannel.Reader.ReadAsync(chunkTimeout.Token).ConfigureAwait(false);
                    }

                    if (!string.Equals(chunk.TransferId, transferId, StringComparison.Ordinal) ||
                        chunk.SlotId != slotId ||
                        chunk.Offset != expectedOffset ||
                        chunk.Data is null ||
                        chunk.Data.Length > CoopTmsConstants.PeerSyncFrameBytes ||
                        chunk.TotalBytes is <= 0 or > CoopTmsConstants.MaxTotalBytes ||
                        chunk.Offset + chunk.Data.Length > chunk.TotalBytes ||
                        (chunk.IsLast && chunk.Offset + chunk.Data.Length != chunk.TotalBytes))
                    {
                        throw new InvalidDataException("TMS_PULL_CHUNK_INVALID");
                    }

                    CoopTmsSaveFields? finalFields = null;
                    string? expectedSha = null;
                    if (chunk.IsLast)
                    {
                        var candidate = chunk.SaveFields ?? effectiveManifest.SaveFields ??
                            (lastKnownFieldsBySlot.TryGetValue(slotId, out var prev) ? prev : null);
                        finalFields = TmsStore.ValidateOrSynthesizeDisplayMetadata(candidate?.ClientMetadataJson, candidate);

                        var manifestSha = string.IsNullOrWhiteSpace(effectiveManifest.Sha256Hex) ? null : effectiveManifest.Sha256Hex;
                        var chunkSha = string.IsNullOrWhiteSpace(chunk.ExpectedSha256Hex) ? null : chunk.ExpectedSha256Hex;
                        if (manifestSha is not null && chunkSha is not null &&
                            !string.Equals(manifestSha, chunkSha, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("TMS_PULL_SHA256_MISMATCH");
                        }

                        expectedSha = chunkSha ?? manifestSha;
                    }

                    staged = true;
                    var putResult = store.PutChunk(
                        new CoopTmsPutChunkRequest(
                            Xuid: canonicalXuid,
                            Scid: CoopTmsConstants.ServerScid,
                            SlotPath: canonicalSlot,
                            TransactionId: txId,
                            ChunkOffset: chunk.Offset,
                            ChunkBytes: chunk.Data,
                            FinalBlock: chunk.IsLast,
                            ExpectedSha256Hex: expectedSha,
                            DisplayNameJson: finalFields?.ClientMetadataJson,
                            ClientTimestampUtc: effectiveManifest.UpdatedAtUtc),
                        fallbackSaveFields: finalFields);

                    expectedOffset += chunk.Data.Length;
                    if (chunk.IsLast)
                    {
                        committed = putResult;
                        staged = false;
                        break;
                    }
                }

                if (committed?.Metadata is not { } meta || meta.SaveFields is not { } fields)
                {
                    return ManifestSyncResult.Pending;
                }

                lastKnownFieldsBySlot[slotId] = fields;
                RecordSyncedHostRevision(slotId, Math.Max(effectiveManifest.SaveRevision, manifest.SaveRevision));

                var remountCommitted = await shouldRemountIfOnTheater(token).ConfigureAwait(false);
                await NotifyNativeForceRecheckAsync(transport, remountCommitted, token).ConfigureAwait(false);
                lastSyncedShaBySlot[slotId] = meta.Sha256Hex.ToUpperInvariant();
                return ManifestSyncResult.Refreshed;
            }
            catch
            {
                if (staged)
                {
                    store.AbortTx(canonicalXuid, txId);
                }
                throw;
            }
            finally
            {
                activePulls.TryRemove(transferId, out _);
                chunkChannel.Writer.TryComplete();
            }
        }
        finally
        {
            syncGate.Release();
        }
    }

    internal async Task<int> PollDirtyAndPushAsync(
        PeerSessionClient peer,
        ForgeProbeTransport transport,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(transport);

        if (!IsConfigured || store is null)
            return 0;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
        var token = linked.Token;

        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0 || store is null || !ReferenceEquals(Volatile.Read(ref boundTransport), transport))
                return 0;

            var obsFrame = CoopNativeFrames.ToOp49Frame(CoopNativeFrames.EncodeTmsObserveEvents());
            var obsReply = await transport.ExchangeAsync(obsFrame, ProbeTimeout, token).ConfigureAwait(false);
            if (obsReply.Error != CoopNativeFrames.ErrorSuccess)
            {
                throw new ForgeOperationException("TMS_OBSERVE_EVENTS_FAILED",
                    $"op 49 Action 6 ObserveEvents failed with Win32 error {obsReply.Error}.");
            }

            var ev = CoopNativeFrames.DecodeTmsEventReply(obsReply.Payload);
            lastEventFact = ev;

            var mask = ev.DirtySlotMask & 0x1Fu;

            var pushed = 0;
            for (var bit = 0; bit < 5; bit++)
            {
                var bitFlag = 1u << bit;
                if ((mask & bitFlag) == 0)
                    continue;

                var slotId = CoopTmsConstants.FirstCoopSlotId + bit;
                if (!CoopTmsConstants.TryGetSlotPath(slotId, out var canonicalSlot))
                    continue;

                var read = store.ReadNativeOrCommittedSlot(canonicalXuid, CoopTmsConstants.ServerScid, canonicalSlot);
                if (!read.Found || read.Payload.Length == 0 || string.IsNullOrEmpty(read.Sha256Hex))
                    continue;

                var baseHostRev = lastKnownHostRevisionBySlot.GetValueOrDefault(slotId);
                lastKnownFieldsBySlot.TryGetValue(slotId, out var fallback);
                CoopTmsSaveFields validatedFields;
                try
                {
                    validatedFields = TmsStore.ValidateOrSynthesizeDisplayMetadata(read.DisplayNameJson, fallback);
                }
                catch (InvalidDataException)
                {
                    // Leave the slot pending until metadata can be validated.
                    continue;
                }

                if (baseHostRev > 0 && lastSyncedShaBySlot.TryGetValue(slotId, out var lastSha) &&
                    string.Equals(read.Sha256Hex, lastSha, StringComparison.OrdinalIgnoreCase))
                {
                    if (validatedFields == fallback)
                    {
                        await AcknowledgeSlotAsync(bitFlag).ConfigureAwait(false);
                        continue;
                    }
                    if (validatedFields != read.Metadata?.SaveFields)
                        store.UpdateSlotMetadata(canonicalXuid, canonicalSlot, read.Payload.LongLength,
                            read.Sha256Hex, timeProvider.GetUtcNow(), validatedFields);
                    await NotifyNativeForceRecheckAsync(transport, false, token).ConfigureAwait(false);
                }

                long committedRev;
                try
                {
                    committedRev = await PushSlotChunksToHostAsync(peer, slotId, canonicalSlot, read.Payload, read.Sha256Hex, validatedFields, baseHostRev, token)
                        .ConfigureAwait(false);
                }
                catch (ForgeOperationException ex) when (string.Equals(ex.Code, "TMS_STALE_BASE_REVISION", StringComparison.Ordinal))
                {
                    continue;
                }

                // Cache the commit before acknowledging so an ack retry does not republish it.
                lastSyncedShaBySlot[slotId] = read.Sha256Hex.ToUpperInvariant();
                lastKnownFieldsBySlot[slotId] = validatedFields;
                if (committedRev > 0)
                {
                    lastKnownHostRevisionBySlot[slotId] = Math.Max(baseHostRev, committedRev);
                }

                pushed++;
                await AcknowledgeSlotAsync(bitFlag).ConfigureAwait(false);
            }

            return pushed;

            async Task AcknowledgeSlotAsync(uint slotMask)
            {
                var ackFrame = CoopNativeFrames.ToOp49Frame(CoopNativeFrames.EncodeTmsAcknowledgeEvents(slotMask, ev.SaveCalls));
                var ack = await transport.ExchangeAsync(ackFrame, ProbeTimeout, token).ConfigureAwait(false);
                if (ack.Error != CoopNativeFrames.ErrorSuccess)
                {
                    throw new ForgeOperationException("TMS_ACK_EVENTS_FAILED",
                        $"op 49 Action 6 acknowledge failed with Win32 error {ack.Error}.");
                }
                lastEventFact = CoopNativeFrames.DecodeTmsEventReply(ack.Payload);
            }
        }
        finally
        {
            syncGate.Release();
        }
    }

    private async Task NotifyNativeForceRecheckAsync(
        ForgeProbeTransport transport,
        bool remountLobbyIfOnTheater,
        CancellationToken ct)
    {
        var recheckFrame = CoopNativeFrames.ToOp49Frame(
            CoopNativeFrames.EncodeTmsForceRecheck(remountLobbyIfOnTheater));
        var reply = await transport.ExchangeAsync(recheckFrame, ProbeTimeout, ct).ConfigureAwait(false);
        if (reply.Returned == CoopNativeFrames.TmsEventReplySize)
        {
            lastEventFact = CoopNativeFrames.DecodeTmsEventReply(reply.Payload);
        }
        if (reply.Error != CoopNativeFrames.ErrorSuccess)
        {
            throw new ForgeOperationException("TMS_FORCE_RECHECK_FAILED",
                $"op 49 Action 4 ForceRecheck failed with Win32 error {reply.Error}.");
        }
    }

    private void RecordSyncedHostRevision(int slotId, long saveRevision)
    {
        if (saveRevision <= 0)
            return;

        var prev = lastKnownHostRevisionBySlot.GetValueOrDefault(slotId);
        if (saveRevision > prev)
        {
            lastKnownHostRevisionBySlot[slotId] = saveRevision;
        }
    }

    private async Task<long> PushSlotChunksToHostAsync(
        PeerSessionClient peer,
        int slotId,
        string canonicalSlot,
        byte[] payload,
        string sha256Hex,
        CoopTmsSaveFields saveFields,
        long baseSaveRevision,
        CancellationToken ct)
    {
        var transferId = $"push-{slotId}-{Guid.NewGuid():N}"[..24];
        long finalSaveRevision = 0;
        for (var offset = 0; offset < payload.Length; offset += CoopTmsConstants.PeerSyncFrameBytes)
        {
            var length = Math.Min(CoopTmsConstants.PeerSyncFrameBytes, payload.Length - offset);
            var slice = new byte[length];
            Buffer.BlockCopy(payload, offset, slice, 0, length);
            var isLast = offset + length >= payload.Length;
            var frame = new CoopTmsPeerChunkFrame(
                TransferId: transferId,
                TargetXuid: canonicalXuid,
                Scid: CoopTmsConstants.ServerScid,
                SlotId: slotId,
                SlotPath: canonicalSlot,
                SaveRevision: 0,
                Offset: offset,
                TotalBytes: payload.Length,
                ExpectedSha256Hex: sha256Hex,
                Data: slice,
                IsLast: isLast,
                SaveFields: isLast ? saveFields : null,
                BaseSaveRevision: baseSaveRevision);

            var ack = await peer.PushTmsChunkAsync(frame, ct).ConfigureAwait(false);
            if (!ack.Accepted || (isLast && !ack.Completed))
            {
                throw new ForgeOperationException(
                    ack.ErrorCode ?? "TMS_PUSH_CHUNK_REJECTED",
                    $"Host rejected co-op TMS chunk at offset {offset} for slot {slotId} ({ack.ErrorCode ?? "rejected"}).");
            }

            if (isLast)
            {
                finalSaveRevision = ack.SaveRevision;
            }
        }

        return finalSaveRevision;
    }

    private string ResolveLocalRoot()
    {
        if (!string.IsNullOrWhiteSpace(configuredLocalRoot))
        {
            return Path.GetFullPath(configuredLocalRoot);
        }

        var forge = WindowsPackages.InspectForge();
        if (!string.IsNullOrWhiteSpace(forge.LocalState))
        {
            return Path.Combine(forge.LocalState, "AsarNexus", "tms");
        }

        return Path.Combine(TmsStore.DefaultRootDirectory, "client");
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return ValueTask.CompletedTask;

        try { disposeCts.Cancel(); }
        catch (ObjectDisposedException) { }

        foreach (var kv in activePulls)
        {
            if (activePulls.TryRemove(kv.Key, out var ch))
            {
                ch.Writer.TryComplete();
            }
        }

        // Do not dispose syncGate/disposeCts while in-flight callers may still unwind through finally { syncGate.Release(); }.
        return ValueTask.CompletedTask;
    }
}
