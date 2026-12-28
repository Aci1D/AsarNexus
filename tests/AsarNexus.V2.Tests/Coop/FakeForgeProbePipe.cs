using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.V2.Tests.Coop;

[SupportedOSPlatform("windows")]
internal sealed partial class FakeForgeProbePipe : IAsyncDisposable
{
    private readonly NamedPipeServerStream server;
    private readonly NamedPipeClientStream nativeSide;
    private readonly CancellationTokenSource cts = new();
    private readonly Task pumpTask;
    private readonly object gate = new();

    private ulong mailboxSeq;
    private readonly List<SubmittedMailboxEntry> mailboxEntries = [];
    private readonly List<CoopBridgeEventRecord> bridgeEvents = [];
    private ulong bridgeSeq;
    private ulong bridgeCmdGen;
    private ulong bridgeArmedInstGen;
    private ulong bridgeArmedCmdGen;
    private int bridgeArmedNonce;
    private bool bridgeEnabled;
    private string bridgeAddress = string.Empty;

    private uint providerKind = CoopNativeFrames.LobbyProviderCore;
    private int offlineReadsRemaining;
    private bool coreLobbyConnected;
    private uint coreLobbyGeneration = 1;
    private Guid currentPartyGuid;
    private bool partyCreationRequested;
    private int pendingPartyObservations;
    private ulong lobbyGrantLeaseId;
    private Guid lobbyGrantPartyGuid;
    private int lobbyGrantNonce;
    private uint lobbyGrantRev;
    private uint lobbyGrantScope;
    private bool lobbyGrantActive;
    private byte[]? lobbyGrantSnapshot;

    private ulong gameGrantLeaseId;
    private ulong highestGameGrantLeaseId;
    private Guid gameGrantGameId;

    private uint joinHandleState = CoopNativeFrames.JoinHandleStateNone;
    private Guid joinHandleSourceParty;
    private Guid joinHandleTargetParty;
    private byte[] joinHandleBytes = new byte[16];
    private uint joinHandleAnswers;

    private ulong lanJoinAttempts;
    private uint lanJoinState = CoopNativeFrames.LanJoinStateIdle;
    private bool standbyConnectPending;
    private byte[]? pendingBridgeDisable;

    private readonly List<string> eventLog = [];
    private readonly List<(Guid GameId, uint Revision, byte[] Snapshot)> gameGrantUploads = [];
    private readonly List<(Guid PartyGuid, uint Scope, uint Revision, byte[] Snapshot)> lobbyGrantUploads = [];
    private readonly List<ulong> action28AfterOffsets = [];
    private readonly List<uint> forceRecheckFlags = [];
    private readonly List<ulong> action1ObserveOffsets = [];
    private readonly ManualResetEvent processExitEvent = new(false);
    private int processExited;
    private WindowsPackages.ForgeProcess? lastIssuedProcess;

    internal bool FailAction2WithNotReady { get; set; }
    internal bool FailNextAction35Issue { get; set; }
    internal Action? OnAction35Issued { get; set; }
    internal bool HoldAction36Completion { get; set; }
    internal Action? OnAction36Held { get; set; }
    internal bool HoldAction3Completion { get; set; }
    internal bool HoldStandbyConnect { get; set; }
    internal bool FailNextOp12 { get; set; }
    internal Action<ulong>? OnAction28BatchReturned { get; set; }
    internal Action? OnOp12Requested { get; set; }
    internal Func<CancellationToken, Task>? OnOp12GateAsync { get; set; }
    internal Func<uint, byte[], (uint Error, byte[] Payload)?>? BootstrapReply { get; set; }
    internal bool Op12CoopPgcr { get; set; }
    private int op12RequestCount;
    internal int Op12RequestCount => Volatile.Read(ref op12RequestCount);
    internal int? Op12LifecycleState { get; set; }
    internal bool? Op12InCampaignWorld { get; set; }
    internal bool Op12ScreenReady { get; set; } = true;
    internal bool ReturnEmptyOp12Payload { get; set; }
    internal uint Op12PostgameUi { get; set; }
    internal bool Op12SelectionAssets { get; set; } = true;
    internal bool Op12ReturnLatched { get; set; }
    internal uint Op12NodeHash { get; set; } = CoopNativeFrames.TheaterLobbyNodeHash;
    internal uint Op12MenuPhase { get; set; } = 4;
    internal bool LanFlag { get; set; }
    internal bool DedicatedGate { get; set; }
    internal uint RouteInitializingGate { get; set; }

    internal uint TmsDirtySlotMask { get; set; }
    internal bool FailNextTmsAck { get; set; }
    internal bool FailNextTmsRecheck { get; set; }
    private ulong tmsConfiguredXuid;
    internal int TmsConfigureCalls { get; private set; }
    internal int PendingPartyObservations => Volatile.Read(ref pendingPartyObservations);
    internal int TmsForceRecheckCalls { get; private set; }
    internal Action? OnTmsForceRecheck { get; set; }
    internal int TmsRemountCalls { get; private set; }
    internal string? TmsConfiguredLocalRoot { get; private set; }
    internal TmsClientMode TmsConfiguredMode { get; private set; }
    internal bool AutoEmitJoinAndInitOnSwitch { get; set; } = true;
    internal bool SimulateConnectedOnTargetSwitch { get; set; } = true;
    internal bool RequirePopulatedRosterToConnectOnSwitch { get; set; }
    internal uint Action26ReadError { get; set; }
    internal volatile bool FailObservationOfGrantedStandby;
    internal bool IsLeaderPeer { get; set; }
    internal ulong Xuid { get; }
    internal ulong IdentityRevision { get; }
    internal int SimulatedPid { get; }
    internal long SimulatedCreation { get; }

    internal ForgeProbeTransport Transport { get; }
    internal Guid CurrentPartyGuid { get { lock (gate) return currentPartyGuid; } }
    internal bool CoreLobbyConnected { get { lock (gate) return coreLobbyConnected; } }
    internal ulong CurrentMailboxSequence { get { lock (gate) return mailboxSeq; } }
    internal ulong ActiveGameGrantLeaseId { get { lock (gate) return gameGrantLeaseId; } }
    internal Guid ActiveLobbyGrantParty { get { lock (gate) return lobbyGrantActive ? lobbyGrantPartyGuid : Guid.Empty; } }
    internal bool BridgeEnabled { get { lock (gate) return bridgeEnabled; } }
    internal string BridgeAddress { get { lock (gate) return bridgeAddress; } }

    internal IReadOnlyList<string> SnapshotEvents() { lock (gate) return eventLog.ToArray(); }
    internal IReadOnlyList<(Guid GameId, uint Revision, byte[] Snapshot)> SnapshotGameGrants() { lock (gate) return gameGrantUploads.ToArray(); }
    internal IReadOnlyList<(Guid PartyGuid, uint Revision, byte[] Snapshot)> SnapshotLobbyGrants() { lock (gate) return lobbyGrantUploads.Select(static x => (x.PartyGuid, x.Revision, x.Snapshot)).ToArray(); }
    internal IReadOnlyList<(Guid PartyGuid, uint Scope, uint Revision, byte[] Snapshot)> SnapshotLobbyGrantDetails() { lock (gate) return lobbyGrantUploads.ToArray(); }
    internal IReadOnlyList<ulong> SnapshotAction28AfterOffsets() { lock (gate) return action28AfterOffsets.ToArray(); }
    internal IReadOnlyList<uint> SnapshotForceRecheckFlags() { lock (gate) return forceRecheckFlags.ToArray(); }
    internal IReadOnlyList<ulong> SnapshotAction1ObserveOffsets() { lock (gate) return action1ObserveOffsets.ToArray(); }

    private FakeForgeProbePipe(
        NamedPipeServerStream server,
        NamedPipeClientStream nativeSide,
        ForgeProbeTransport transport,
        ulong xuid,
        ulong idRev,
        Guid initialPartyGuid,
        int offlineReadsBeforeCore,
        bool isLeader,
        int? simulatedPid,
        long? simulatedCreation)
    {
        this.server = server;
        this.nativeSide = nativeSide;
        Transport = transport;
        Xuid = xuid;
        IdentityRevision = idRev;
        currentPartyGuid = initialPartyGuid;
        offlineReadsRemaining = offlineReadsBeforeCore > 0 ? offlineReadsBeforeCore : -1;
        if (offlineReadsBeforeCore > 0)
            providerKind = CoopNativeFrames.LobbyProviderOffline;
        IsLeaderPeer = isLeader;
        SimulatedPid = simulatedPid ?? Environment.ProcessId;
        SimulatedCreation = simulatedCreation ?? (DateTime.UtcNow.ToFileTimeUtc() - 10_000_000L);
        pumpTask = Task.Run(() => PumpAsync(cts.Token));
    }

    internal static async Task<FakeForgeProbePipe> CreateAsync(
        ulong xuid,
        ulong idRev,
        Guid initialPartyGuid,
        bool isLeader,
        int offlineReadsBeforeCore = 0,
        CancellationToken ct = default,
        int? simulatedPid = null,
        long? simulatedCreation = null,
        Func<CancellationToken, Task<bool>>? inspectSuspended = null,
        Func<CancellationToken, Task>? resumeSuspended = null)
    {
        var name = "asarnexus-fake-forge-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var nativeSide = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listen = server.WaitForConnectionAsync(ct);
        await nativeSide.ConnectAsync(ct).ConfigureAwait(false);
        await listen.ConfigureAwait(false);
        var pipeRef = new StrongBox<FakeForgeProbePipe>();
        var transport = new ForgeProbeTransport(server, _ => 0, _ => { }, inspectSuspended ?? (_ => Task.FromResult(false)),
            () => pipeRef.Value is { } p && Volatile.Read(ref p.processExited) != 0, resumeSuspended);
        var created = new FakeForgeProbePipe(server, nativeSide, transport, xuid, idRev, initialPartyGuid, offlineReadsBeforeCore, isLeader, simulatedPid, simulatedCreation);
        pipeRef.Value = created;
        return created;
    }

    internal CoopLaunchResult CreateLaunchResult(
        ulong initialMailboxCursor = 0,
        SubmittedMailboxEntry[]? initialMailboxEntries = null)
    {
        var cur = GetCurrentProcess();
        if (!DuplicateHandle(cur, processExitEvent.SafeWaitHandle.DangerousGetHandle(), cur, out var dup, 0, false, DuplicateSameAccess))
        {
            throw new InvalidOperationException($"DuplicateHandle failed: {Marshal.GetLastWin32Error()}");
        }
        var procHandle = new SafeProcessHandle(dup, ownsHandle: true);
        var process = new WindowsPackages.ForgeProcess(
            SimulatedPid, SimulatedCreation, WindowsPackages.ForgeFullName, WasAlreadyRunning: true, procHandle);
        lastIssuedProcess = process;
        var boot = new CampaignBootstrap.Result(
            ReusedRunningForge: false,
            StorageReady: true,
            Xuid: Xuid,
            IdentityRevision: IdentityRevision,
            MailboxCursor: initialMailboxCursor,
            MailboxTruncated: false,
            BridgeSequence: 0,
            CommandGeneration: 0,
            ScreenShared: 0,
            InitialMailboxEntries: initialMailboxEntries);
        return new CoopLaunchResult(process, Transport, @"C:\fake-cache", "fake-snap-1", boot);
    }

    internal void SimulateProcessExit()
    {
        Volatile.Write(ref processExited, 1);
        try { processExitEvent.Set(); } catch (ObjectDisposedException) { }
    }

    internal void DisconnectNativePipe() => nativeSide.Dispose();

    internal void CompleteHeldAction36(bool executed)
    {
        lock (gate)
        {
            HoldAction36Completion = false;
            lanJoinState = executed ? CoopNativeFrames.LanJoinStateExecuted : CoopNativeFrames.LanJoinStateRejected;
            if (executed)
            {
                joinHandleState = CoopNativeFrames.JoinHandleStateAnswered;
                joinHandleAnswers = 1;
            }
        }
    }

    internal void CompleteHeldAction3()
    {
        lock (gate)
        {
            var command = pendingBridgeDisable ?? throw new InvalidOperationException("No pending Action 3.");
            pendingBridgeDisable = null;
            HoldAction3Completion = false;
            _ = HandleAction3Disable(command);
        }
    }

    internal void PublishUnrelatedAction3Completion()
    {
        lock (gate)
        {
            bridgeEvents.Add(new CoopBridgeEventRecord(++bridgeSeq, bridgeArmedInstGen, bridgeArmedCmdGen + 1,
                bridgeArmedNonce, CoopNativeFrames.CoopBridgeActionDisable, CoopNativeFrames.ErrorSuccess, 1, false, string.Empty));
        }
    }

    internal void EnqueueMailboxEntry(uint method, string path, string typeName, byte[] body)
    {
        lock (gate)
        {
            var seq = ++mailboxSeq;
            mailboxEntries.Add(new SubmittedMailboxEntry(seq, Kind: 1, ThreadId: 100, method, path, typeName, body));
        }
    }

    internal void SimulateInGameLeaveToSoloParty(Guid soloPartyGuid, bool emitLeaveLobbyMailbox = true)
    {
        lock (gate)
        {
            var departedParty = currentPartyGuid;
            if (emitLeaveLobbyMailbox && departedParty != Guid.Empty)
            {
                var body = BondCompact.EncodeStruct([[BondCompact.Field(0, BondType.String, "LeaveLobby"u8.ToArray())], []]);
                mailboxEntries.Add(new SubmittedMailboxEntry(++mailboxSeq, Kind: 1, ThreadId: 100, Method: 2,
                    $"/h5pc/lobbies/{departedParty:D}", "LeaveLobby", body));
            }

            currentPartyGuid = soloPartyGuid;
            coreLobbyConnected = false;
            eventLog.Add($"CoreLobby:DepartedToSolo:{soloPartyGuid:D}");
        }
    }

    internal void SimulateEnterOfflineLobby()
    {
        lock (gate)
        {
            providerKind = CoopNativeFrames.LobbyProviderOffline;
            offlineReadsRemaining = -1;
            currentPartyGuid = Guid.Empty;
            coreLobbyConnected = false;
            eventLog.Add("CoreLobby:EnteredOfflineLobby");
        }
    }

    internal void SimulatePendingPartyCreation()
    {
        lock (gate)
        {
            currentPartyGuid = Guid.Empty;
            providerKind = CoopNativeFrames.LobbyProviderCore;
            coreLobbyConnected = false;
            partyCreationRequested = true;
        }
    }

    internal void SimulateReturnFromOfflineToNewLocalParty(Guid freshLocalParty, bool connected = false)
    {
        lock (gate)
        {
            providerKind = CoopNativeFrames.LobbyProviderCore;
            currentPartyGuid = freshLocalParty;
            coreLobbyGeneration++;
            coreLobbyConnected = connected;
            partyCreationRequested = false;
            eventLog.Add($"CoreLobby:FreshLocalParty:{freshLocalParty:D}");
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await nativeSide.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
                var opcode = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(ForgeProbeTransport.EnvelopeSize + 8, 4));
                var requested = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(ForgeProbeTransport.EnvelopeSize + 32, 4));
                var dataIn = packet.AsSpan(ForgeProbeTransport.EnvelopeSize + ProbeFrame.DataOffset, (int)Math.Min(requested, ProbeFrame.DataCapacity)).ToArray();

                if (opcode == 12 && OnOp12GateAsync is { } op12Gate)
                {
                    await op12Gate(ct).ConfigureAwait(false);
                }

                var frameSpan = packet.AsSpan(ForgeProbeTransport.EnvelopeSize, ProbeFrame.Size);
                var (err, replyBytes) = HandleFrame(opcode, frameSpan, dataIn);

                frameSpan.Slice(ProbeFrame.DataOffset).Clear();
                if (replyBytes.Length > 0)
                {
                    replyBytes.CopyTo(frameSpan.Slice(ProbeFrame.DataOffset));
                }
                BinaryPrimitives.WriteUInt32LittleEndian(frameSpan.Slice(12, 4), err);
                BinaryPrimitives.WriteUInt32LittleEndian(frameSpan.Slice(36, 4), (uint)replyBytes.Length);
                await nativeSide.WriteAsync(packet, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private (uint Error, byte[] Payload) HandleFrame(uint opcode, Span<byte> header, byte[] data)
    {
        if (BootstrapReply?.Invoke(opcode, data) is { } bootstrapReply) return bootstrapReply;
        if (opcode == 12)
        {
            Action? onOp12;
            (uint Error, byte[] Payload) res;
            lock (gate)
            {
                Interlocked.Increment(ref op12RequestCount);
                onOp12 = OnOp12Requested;
                if (FailNextOp12)
                {
                    FailNextOp12 = false;
                    res = (31u, []);
                }
                else if (ReturnEmptyOp12Payload)
                {
                    res = (0, []);
                }
                else
                {
                    var inCampaignWorld = Op12InCampaignWorld switch { true => "true", false => "false", null => "null" };
                    var lifecycleState = Op12LifecycleState?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";
                    var json = $$"""{"screen":true,"screenReady":{{(Op12ScreenReady ? "true" : "false")}},"node":{{Op12NodeHash}},"menuPhase":{{Op12MenuPhase}},"mainMenu":false,"postgameUi":{{Op12PostgameUi}},"selectionAssets":{{(Op12SelectionAssets ? "true" : "false")}},"coopMatchReturnLatched":{{(Op12ReturnLatched ? "true" : "false")}},"coopPgcr":{{(Op12CoopPgcr ? "true" : "false")}},"inCampaignWorld":{{inCampaignWorld}},"lifecycleState":{{lifecycleState}}}""";
                    res = (0, Encoding.UTF8.GetBytes(json));
                }
            }
            onOp12?.Invoke();
            return res;
        }

        if (opcode == CoopNativeFrames.TmsClientOpcode)
        {
            return HandleOp49(data);
        }

        if (opcode == CoopNativeFrames.CoopOpcode)
        {
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(24, 8));
            lock (gate)
            {
                var reply = HandleOp39(offset, data);
                if (data.Length >= 32 && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4)) == CoopNativeFrames.LobbyGrantAction &&
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4)) == CoopNativeFrames.LobbyGrantQueryFlag)
                    BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(16, 8),
                        lobbyGrantActive && lobbyGrantScope == CoopNativeFrames.LobbyGrantLocalStandbyFlag ? lobbyGrantScope : 0);
                return reply;
            }
        }

        return (0, []);
    }

    private (uint Error, byte[] Payload) HandleOp39(ulong frameOffset, byte[] data)
    {
        var action = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        lock (gate)
        {
            return action switch
            {
                CoopNativeFrames.CoopBridgeActionObserve => BuildAction1Observation(frameOffset),
                CoopNativeFrames.CoopBridgeActionEnable => HandleAction2Enable(data),
                CoopNativeFrames.CoopBridgeActionDisable => HandleAction3Disable(data),
                CoopNativeFrames.CoopBridgeActionCancelQueued => (CoopNativeFrames.ErrorNotFound, []),
                CoopNativeFrames.LobbyEndpointAction => BuildAction26Observation(),
                CoopNativeFrames.LobbyGrantAction => HandleAction27(data),
                CoopNativeFrames.LobbyMailboxAction => HandleAction28(data),
                CoopNativeFrames.GameSessionGrantAction => HandleAction34(data),
                CoopNativeFrames.JoinHandleGrantAction => HandleAction35(data),
                CoopNativeFrames.LanJoinAction => HandleAction36(data),
                CoopNativeFrames.SessionDocumentBoundaryAction => BuildAction37Observation(),
                _ => (0, []),
            };
        }
    }

    private (uint, byte[]) BuildAction1Observation(ulong afterSeq)
    {
        action1ObserveOffsets.Add(afterSeq);
        if (afterSeq > bridgeSeq)
        {
            return (87u, []);
        }

        var buf = new byte[CoopNativeFrames.CoopBridgeObservationSize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.CoopBridgeVersion);
        W32(buf, 8, (uint)SimulatedPid);
        W64(buf, 16, (ulong)SimulatedCreation);
        W64(buf, 24, bridgeSeq);
        W64(buf, 40, Xuid);
        W32(buf, 48, 1u); // signedIn
        W32(buf, 52, 1u); // storageReady
        W64(buf, 64, bridgeCmdGen);
        W64(buf, 72, IdentityRevision);
        var matching = bridgeEvents.Where(e => e.Sequence > afterSeq).Take(16).ToArray();
        W32(buf, 60, (uint)matching.Length);
        for (var i = 0; i < matching.Length; i++)
        {
            var ev = matching[i];
            var baseOff = 80 + i * CoopNativeFrames.CoopBridgeEventSize;
            W64(buf, baseOff + 0, ev.Sequence);
            W64(buf, baseOff + 8, ev.InstanceGeneration);
            W64(buf, baseOff + 16, ev.Generation);
            WI32(buf, baseOff + 24, ev.ActivationNonce);
            W32(buf, baseOff + 28, ev.Action);
            W32(buf, baseOff + 32, ev.Error);
            W32(buf, baseOff + 36, ev.ThreadId);
            W32(buf, baseOff + 40, ev.Enabled ? 1u : 0u);
            Encoding.ASCII.GetBytes(ev.Address).CopyTo(buf.AsSpan(baseOff + 44));
        }
        return (0, buf);
    }

    private (uint, byte[]) HandleAction2Enable(byte[] data)
    {
        var port = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var instGen = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8));
        var cmdGen = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8));
        var nonce = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(32, 4));
        var ipRaw = data.AsSpan(36, 20);
        var nul = ipRaw.IndexOf((byte)0);
        var ip = Encoding.ASCII.GetString(nul >= 0 ? ipRaw[..nul] : ipRaw);
        var addr = $"{ip}:{port}";

        bridgeCmdGen = Math.Max(bridgeCmdGen, cmdGen);
        var seq = ++bridgeSeq;
        if (FailAction2WithNotReady)
        {
            eventLog.Add($"Action2:Enqueued:WillFailNotReady:{addr}");
            bridgeEvents.Add(new CoopBridgeEventRecord(seq, instGen, cmdGen, nonce,
                CoopNativeFrames.CoopBridgeActionEnable, CoopNativeFrames.ErrorNotReady, 1, false, string.Empty));
        }
        else
        {
            bridgeEnabled = true;
            bridgeArmedInstGen = instGen;
            bridgeArmedCmdGen = cmdGen;
            bridgeArmedNonce = nonce;
            bridgeAddress = addr;
            eventLog.Add($"Action2:Applied:{addr}:inst={instGen}:cmd={cmdGen}:nonce={nonce}");
            bridgeEvents.Add(new CoopBridgeEventRecord(seq, instGen, cmdGen, nonce,
                CoopNativeFrames.CoopBridgeActionEnable, CoopNativeFrames.ErrorSuccess, 1, true, addr));
        }
        return (0, []);
    }

    private (uint, byte[]) HandleAction3Disable(byte[] data)
    {
        if (HoldAction3Completion)
        {
            pendingBridgeDisable = data;
            eventLog.Add("Action3:Held");
            return (0, []);
        }

        var instGen = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8));
        var cmdGen = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8));
        var nonce = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(32, 4));
        var exactMatch = bridgeEnabled &&
                         instGen == bridgeArmedInstGen &&
                         cmdGen == bridgeArmedCmdGen &&
                         nonce == bridgeArmedNonce;
        if (exactMatch)
        {
            bridgeEnabled = false;
            bridgeArmedInstGen = 0;
            bridgeArmedCmdGen = 0;
            bridgeArmedNonce = 0;
            bridgeAddress = string.Empty;
        }
        var seq = ++bridgeSeq;
        var err = exactMatch ? CoopNativeFrames.ErrorSuccess : CoopNativeFrames.ErrorRevisionMismatch;
        eventLog.Add($"Action3:Disarmed:err={err}:inst={instGen}:cmd={cmdGen}:nonce={nonce}");
        bridgeEvents.Add(new CoopBridgeEventRecord(seq, instGen, cmdGen, nonce,
            CoopNativeFrames.CoopBridgeActionDisable, err, 1, bridgeEnabled, bridgeAddress));
        return (0, []);
    }

    private (uint, byte[]) BuildAction26Observation()
    {
        if (FailObservationOfGrantedStandby && currentPartyGuid == lobbyGrantPartyGuid &&
            lobbyGrantActive && lobbyGrantScope == CoopNativeFrames.LobbyGrantLocalStandbyFlag)
            return (1460u, []); // ERROR_TIMEOUT

        if (offlineReadsRemaining > 0)
        {
            offlineReadsRemaining--;
            providerKind = CoopNativeFrames.LobbyProviderOffline;
        }
        else if (offlineReadsRemaining == 0)
        {
            offlineReadsRemaining = -1;
            providerKind = CoopNativeFrames.LobbyProviderCore;
        }

        var buf = new byte[CoopNativeFrames.LobbyEndpointObservationSize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.LobbyEndpointVersion);
        W64(buf, 16, 1UL);
        W64(buf, 24, 1UL);
        W64(buf, 32 + 8, Xuid);
        W64(buf, 32 + 16, IdentityRevision);
        W32(buf, 32 + 36, providerKind);
        if (providerKind == CoopNativeFrames.LobbyProviderCore)
        {
            if (partyCreationRequested)
            {
                buf[32 + 42] = 1;
                Interlocked.Increment(ref pendingPartyObservations);
            }
            buf[32 + 43] = (byte)(coreLobbyConnected ? 1 : 0); // connected
            W32(buf, 32 + 52, coreLobbyGeneration);
            W32(buf, 32 + 64, Action26ReadError);
            currentPartyGuid.TryWriteBytes(buf.AsSpan(32 + 68, 16));
        }
        return (0, buf);
    }

    private (uint, byte[]) HandleAction27(byte[] data)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
        if (flags is CoopNativeFrames.LobbyGrantUploadFlag or CoopNativeFrames.LobbyGrantLocalStandbyFlag)
        {
            var xuid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8));
            var idRev = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(40, 8));
            var leaseId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(48, 8));
            var nonce = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(56, 4));
            var rev = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(60, 4));
            var party = new Guid(data.AsSpan(64, 16));
            var snapLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(80, 4));
            var snap = data.AsSpan(CoopNativeFrames.LobbyGrantCommandSize, (int)snapLen).ToArray();

            uint err = CoopNativeFrames.ErrorSuccess;
            if (leaseId <= lobbyGrantLeaseId)
            {
                err = CoopNativeFrames.ErrorRevisionMismatch;
            }
            else if (lobbyGrantActive && flags == CoopNativeFrames.LobbyGrantUploadFlag && lobbyGrantScope == flags &&
                     Xuid == xuid && IdentityRevision == idRev && lobbyGrantPartyGuid == party &&
                     (rev < lobbyGrantRev ||
                      (rev == lobbyGrantRev && !snap.AsSpan().SequenceEqual(lobbyGrantSnapshot))))
            {
                err = CoopNativeFrames.ErrorRevisionMismatch;
            }

            if (err == CoopNativeFrames.ErrorSuccess)
            {
                lobbyGrantLeaseId = leaseId;
                lobbyGrantPartyGuid = party;
                lobbyGrantNonce = nonce;
                lobbyGrantRev = rev;
                lobbyGrantScope = flags;
                lobbyGrantActive = true;
                lobbyGrantSnapshot = snap;
                lobbyGrantUploads.Add((party, flags, rev, snap));
                var tag = flags == CoopNativeFrames.LobbyGrantLocalStandbyFlag ? "LocalStandby" : "StandbyOrLobby";
                LobbySessionParameters? decodedParams = null;
                try
                {
                    decodedParams = ForgeLobbyCodec.DecodeLobbySessionParameters(snap);
                    if (decodedParams.SessionGameStartStatus == SessionGameStartStatus.Starting && decodedParams.GameSessionGrainId is not null)
                        tag = "StartingWithGameSessionGrainId";
                    else if (decodedParams.SessionGameStartStatus == SessionGameStartStatus.Ready)
                        tag = flags == CoopNativeFrames.LobbyGrantLocalStandbyFlag ? "LocalStandbyReady" : "Ready";
                }
                catch { }
                if (party == currentPartyGuid)
                {
                    var rosterReady = !RequirePopulatedRosterToConnectOnSwitch ||
                                      flags == CoopNativeFrames.LobbyGrantLocalStandbyFlag ||
                                      (decodedParams is { Players.Count: > 0, IsThunderheadCampaignAllowed: true });
                    if (rosterReady && !standbyConnectPending)
                    {
                        coreLobbyConnected = true;
                    }
                }
                eventLog.Add($"Action27:Upload:{party:D}:rev={rev}:{tag}");

                // Complete party switch if Forge answered join handle and now received target party grant!
                if (joinHandleState == CoopNativeFrames.JoinHandleStateAnswered && party == joinHandleTargetParty)
                {
                    currentPartyGuid = joinHandleTargetParty;
                    coreLobbyGeneration++;
                    standbyConnectPending = flags == CoopNativeFrames.LobbyGrantLocalStandbyFlag;
                    if (standbyConnectPending)
                    {
                        coreLobbyConnected = false;
                    }
                    else if (SimulateConnectedOnTargetSwitch && !RequirePopulatedRosterToConnectOnSwitch)
                    {
                        coreLobbyConnected = true;
                    }
                    else if (RequirePopulatedRosterToConnectOnSwitch)
                    {
                        coreLobbyConnected = decodedParams is { Players.Count: > 0, IsThunderheadCampaignAllowed: true };
                    }
                    joinHandleState = CoopNativeFrames.JoinHandleStateNone;
                    eventLog.Add($"CoreLobby:Switched:{currentPartyGuid:D}");

                    if (AutoEmitJoinAndInitOnSwitch)
                    {
                        var joinBody = ForgeJoinCodec.EncodeJoinRequest(new JoinRequest());
                        mailboxEntries.Add(new SubmittedMailboxEntry(++mailboxSeq, 1, 100, 2,
                            $"/lobbies/{currentPartyGuid:D}/members", "i343.NetProtocol.LobbyService.JoinLobbyRequest", joinBody));
                        if (IsLeaderPeer)
                        {
                            var initBody = ForgeInitializeCodec.EncodeInitializeLobby(new InitializeLobby
                            {
                                InitialFireteamJoinabilityStatus = (int)FireteamJoinabilityStatus.OpenToFriends,
                            });
                            mailboxEntries.Add(new SubmittedMailboxEntry(++mailboxSeq, 1, 100, 3,
                                $"/lobbies/{currentPartyGuid:D}", "i343.NetProtocol.LobbyService.InitializeLobby", initBody));
                        }
                    }
                }
            }
            else
            {
                eventLog.Add($"Action27:UploadRejected:{party:D}:err={err}");
            }

            var reply = new byte[CoopNativeFrames.LobbyGrantUploadReplySize];
            W32(reply, 0, (uint)reply.Length);
            W32(reply, 4, CoopNativeFrames.LobbyGrantVersion);
            W32(reply, 8, err);
            W64(reply, 16, xuid);
            W64(reply, 24, idRev);
            W64(reply, 32, leaseId);
            WI32(reply, 40, nonce);
            W32(reply, 44, rev);
            return (err, reply);
        }

        if (flags == CoopNativeFrames.LobbyGrantRevokeFlag)
        {
            var xuid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8));
            var idRev = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(40, 8));
            var leaseId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(48, 8));
            if (leaseId > lobbyGrantLeaseId) lobbyGrantLeaseId = leaseId;
            if (lobbyGrantActive && lobbyGrantLeaseId == leaseId) lobbyGrantActive = false;
            var revokeReply = new byte[CoopNativeFrames.LobbyGrantRevokeReplySize];
            W32(revokeReply, 0, (uint)revokeReply.Length);
            W32(revokeReply, 4, CoopNativeFrames.LobbyGrantVersion);
            W64(revokeReply, 16, xuid);
            W64(revokeReply, 24, idRev);
            W64(revokeReply, 32, leaseId);
            W32(revokeReply, 40, CoopNativeFrames.LobbyGrantAction);
            W32(revokeReply, 44, CoopNativeFrames.LobbyGrantRevokeFlag);
            return (0, revokeReply);
        }

        if (flags != CoopNativeFrames.LobbyGrantQueryFlag)
        {
            return (87u, []); // ERROR_INVALID_PARAMETER
        }

        var query = new byte[CoopNativeFrames.LobbyGrantQueryReplySize];
        W32(query, 0, (uint)query.Length);
        W32(query, 4, CoopNativeFrames.LobbyGrantVersion);
        W64(query, 16, lobbyGrantLeaseId);
        if (lobbyGrantActive)
        {
            W64(query, 24, lobbyGrantLeaseId);
            W64(query, 32, Xuid);
            W64(query, 40, IdentityRevision);
            WI32(query, 48, lobbyGrantNonce);
            W32(query, 52, lobbyGrantRev);
            lobbyGrantPartyGuid.TryWriteBytes(query.AsSpan(56, 16));
        }
        return (0, query);
    }

    private (uint, byte[]) HandleAction28(byte[] data)
    {
        if (standbyConnectPending && !HoldStandbyConnect)
        {
            standbyConnectPending = false;
            coreLobbyConnected = true;
        }

        var after = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8));
        action28AfterOffsets.Add(after);
        var pending = mailboxEntries.Where(e => e.Sequence > after).ToArray();
        var poolSize = 0;
        var encoded = new (SubmittedMailboxEntry E, byte[] Path, byte[] Type)[pending.Length];
        for (var i = 0; i < pending.Length; i++)
        {
            var p = Encoding.UTF8.GetBytes(pending[i].Path);
            var t = Encoding.UTF8.GetBytes(pending[i].TypeName);
            encoded[i] = (pending[i], p, t);
            poolSize += p.Length + t.Length + pending[i].Body.Length;
        }

        var tableStart = CoopNativeFrames.LobbyMailboxHeaderSize;
        var poolStart = tableStart + pending.Length * CoopNativeFrames.LobbyMailboxWireEntrySize;
        var buf = new byte[poolStart + poolSize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.LobbyMailboxVersion);
        var nextSeq = pending.Length > 0 ? pending[^1].Sequence : after;
        W64(buf, 16, nextSeq);
        W32(buf, 24, (uint)pending.Length);

        var poolCursor = 0;
        for (var i = 0; i < encoded.Length; i++)
        {
            var (e, p, t) = encoded[i];
            var w = tableStart + i * CoopNativeFrames.LobbyMailboxWireEntrySize;
            W64(buf, w + 0, e.Sequence);
            W32(buf, w + 8, e.Kind);
            W32(buf, w + 12, e.ThreadId);
            W32(buf, w + 16, e.Method);
            W32(buf, w + 20, (uint)p.Length);
            W32(buf, w + 24, (uint)t.Length);
            W32(buf, w + 28, (uint)e.Body.Length);
            W32(buf, w + 32, (uint)poolCursor);

            p.CopyTo(buf.AsSpan(poolStart + poolCursor)); poolCursor += p.Length;
            t.CopyTo(buf.AsSpan(poolStart + poolCursor)); poolCursor += t.Length;
            e.Body.CopyTo(buf.AsSpan(poolStart + poolCursor)); poolCursor += e.Body.Length;
        }
        if (pending.Length > 0 && OnAction28BatchReturned is { } cb)
        {
            _ = Task.Run(() => cb(nextSeq));
        }
        return (0, buf);
    }

    private (uint, byte[]) HandleAction34(byte[] data)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        if (flags == CoopNativeFrames.GameSessionGrantUploadFlag)
        {
            var xuid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8));
            var idRev = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8));
            var leaseId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8));
            var gameId = new Guid(data.AsSpan(40, 16));
            var rev = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(56, 4));
            gameGrantLeaseId = leaseId;
            if (leaseId > highestGameGrantLeaseId) highestGameGrantLeaseId = leaseId;
            gameGrantGameId = gameId;
            gameGrantUploads.Add((gameId, rev, data[CoopNativeFrames.GameSessionGrantCommandSize..]));
            eventLog.Add($"Action34:Upload:{gameId:D}:lease={leaseId}");
            var reply = new byte[CoopNativeFrames.GameSessionGrantReplySize];
            W32(reply, 0, (uint)reply.Length);
            W32(reply, 4, CoopNativeFrames.GameSessionGrantVersion);
            W64(reply, 16, xuid);
            W64(reply, 24, idRev);
            W64(reply, 32, leaseId);
            W32(reply, 44, flags);
            W32(reply, 48, rev);
            return (0, reply);
        }

        if (flags == CoopNativeFrames.GameSessionGrantRevokeFlag)
        {
            var xuid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8));
            var idRev = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8));
            var leaseId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8));
            if (leaseId > highestGameGrantLeaseId) highestGameGrantLeaseId = leaseId;
            if (gameGrantLeaseId == leaseId)
            {
                gameGrantLeaseId = 0;
            }
            eventLog.Add($"Action34:Revoke:lease={leaseId}");
            var reply = new byte[CoopNativeFrames.GameSessionGrantReplySize];
            W32(reply, 0, (uint)reply.Length);
            W32(reply, 4, CoopNativeFrames.GameSessionGrantVersion);
            W64(reply, 16, xuid);
            W64(reply, 24, idRev);
            W64(reply, 32, leaseId);
            W32(reply, 44, flags);
            return (0, reply);
        }

        var query = new byte[CoopNativeFrames.GameSessionGrantQueryReplySize];
        W32(query, 0, (uint)query.Length);
        W32(query, 4, CoopNativeFrames.GameSessionGrantVersion);
        W64(query, 16, highestGameGrantLeaseId);
        W64(query, 24, gameGrantLeaseId);
        W64(query, 32, Xuid);
        W64(query, 40, IdentityRevision);
        gameGrantGameId.TryWriteBytes(query.AsSpan(48, 16));
        return (0, query);
    }

    private (uint, byte[]) HandleAction35(byte[] data)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        if (flags == CoopNativeFrames.JoinHandleGrantIssueFlag)
        {
            if (FailNextAction35Issue)
            {
                FailNextAction35Issue = false;
                eventLog.Add("Action35:InjectedFailure");
                return (0u, BuildAction35Reply(31u));
            }
            var src = new Guid(data.AsSpan(40, 16));
            var handle = data.AsSpan(56, 16).ToArray();
            var target = new Guid(data.AsSpan(88, 16));
            if (src != currentPartyGuid || target == currentPartyGuid || target == Guid.Empty)
                return (87, BuildAction35Reply(87));

            joinHandleSourceParty = src;
            joinHandleTargetParty = target;
            joinHandleBytes = handle;
            joinHandleState = CoopNativeFrames.JoinHandleStateIssued;
            joinHandleAnswers = 0;
            eventLog.Add($"Action35:Issue:{src:D}->{target:D}");
            OnAction35Issued?.Invoke();
        }
        else if (flags == CoopNativeFrames.JoinHandleGrantRevokeFlag)
        {
            var source = new Guid(data.AsSpan(40, 16));
            if (joinHandleState != CoopNativeFrames.JoinHandleStateIssued ||
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8)) != Xuid ||
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8)) != IdentityRevision ||
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8)) != lobbyGrantLeaseId ||
                source != joinHandleSourceParty || !data.AsSpan(56, 16).SequenceEqual(joinHandleBytes))
            {
                return (87, BuildAction35Reply(87));
            }

            joinHandleState = CoopNativeFrames.JoinHandleStateRevoked;
            eventLog.Add($"Action35:Revoke:{source:D}");
        }
        return (0, BuildAction35Reply(0));
    }

    private byte[] BuildAction35Reply(uint err)
    {
        var buf = new byte[CoopNativeFrames.JoinHandleGrantReplySize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.JoinHandleGrantVersion);
        W32(buf, 8, err);
        W64(buf, 16, Xuid);
        W64(buf, 24, IdentityRevision);
        W64(buf, 32, lobbyGrantLeaseId);
        joinHandleSourceParty.TryWriteBytes(buf.AsSpan(40, 16));
        joinHandleBytes.CopyTo(buf.AsSpan(56, 16));
        W32(buf, 76, joinHandleState);
        W32(buf, 84, joinHandleAnswers);
        joinHandleTargetParty.TryWriteBytes(buf.AsSpan(112, 16));
        return buf;
    }

    private (uint, byte[]) HandleAction36(byte[] data)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        if (flags == CoopNativeFrames.LanJoinFlagJoin)
        {
            var src = new Guid(data.AsSpan(40, 16));
            if (src != currentPartyGuid || !data.AsSpan(72, 16).ToArray().All(static b => b == 0))
                return (87, BuildAction36Reply(87, CoopNativeFrames.LanJoinStateRejected));

            lanJoinAttempts++;
            if (HoldAction36Completion)
            {
                lanJoinState = CoopNativeFrames.LanJoinStateIdle;
                eventLog.Add($"Action36:Held:{src:D}");
                OnAction36Held?.Invoke();
                return (CoopNativeFrames.ErrorIoPending, BuildAction36Reply(CoopNativeFrames.ErrorIoPending, CoopNativeFrames.LanJoinStateIdle));
            }
            lanJoinState = CoopNativeFrames.LanJoinStateExecuted;
            joinHandleState = CoopNativeFrames.JoinHandleStateAnswered;
            joinHandleAnswers = 1;
            eventLog.Add($"Action36:Join:{src:D}");
            return (CoopNativeFrames.ErrorIoPending, BuildAction36Reply(CoopNativeFrames.ErrorIoPending, CoopNativeFrames.LanJoinStateIdle));
        }

        // Strict zero-check on FlagObserve!
        if (!data.AsSpan(16, 72).ToArray().All(static b => b == 0))
            return (87, BuildAction36Reply(87, CoopNativeFrames.LanJoinStateFaulted));

        if (DedicatedGate)
            eventLog.Add("Action36:ObservedDedicatedGate");
        var pending = HoldAction36Completion && lanJoinState == CoopNativeFrames.LanJoinStateIdle;
        return (0, BuildAction36Reply(pending ? CoopNativeFrames.ErrorIoPending : 0, lanJoinState));
    }

    private byte[] BuildAction36Reply(uint err, uint state)
    {
        var buf = new byte[CoopNativeFrames.LanJoinObservationSize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.LanJoinVersion);
        W32(buf, 8, err);
        W64(buf, 16, lanJoinAttempts);
        W32(buf, 24, state);
        W32(buf, 36, joinHandleState);
        W32(buf, 44, joinHandleAnswers);
        // Latest sample at offset 312
        W32(buf, 312 + 12, providerKind);
        currentPartyGuid.TryWriteBytes(buf.AsSpan(312 + 24, 16));
        buf[312 + 48] = 1; // connected
        buf[312 + 49] = (byte)(LanFlag ? 1 : 0);
        buf[312 + 50] = 1; // sessionReady
        buf[312 + 51] = (byte)(DedicatedGate ? 1 : 0);
        return buf;
    }

    private (uint, byte[]) BuildAction37Observation()
    {
        var buf = new byte[CoopNativeFrames.SessionDocumentBoundaryObservationSize];
        W32(buf, 0, (uint)buf.Length);
        W32(buf, 4, CoopNativeFrames.SessionDocumentBoundaryVersion);
        W32(buf, 20, 0xFFu);
        W32(buf, 24, RouteInitializingGate);
        return (0, buf);
    }

    private (uint, byte[]) HandleOp49(byte[] data)
    {
        var action = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        lock (gate)
        {
            if (action == CoopNativeFrames.TmsActionConfigureBridge)
            {
                var mode = (TmsClientMode)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16, 2));
                if (mode != TmsClientMode.LocalOnly)
                {
                    return (87u, BuildTmsEventReply(TmsDirtySlotMask));
                }

                TmsConfigureCalls++;
                TmsConfiguredMode = mode;
                var rootRaw = Encoding.Unicode.GetString(data, 32, 520);
                var nul = rootRaw.IndexOf('\0');
                var root = nul >= 0 ? rootRaw[..nul] : rootRaw;
                var xuid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8));
                var configureFlags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
                if ((configureFlags & 1) != 0)
                    eventLog.Add("Op49:ConfigureRecheck");
                if (tmsConfiguredXuid != xuid ||
                    !string.Equals(TmsConfiguredLocalRoot, root, StringComparison.OrdinalIgnoreCase) ||
                    (configureFlags & 2) != 0)
                {
                    TmsDirtySlotMask = 0;
                }
                tmsConfiguredXuid = xuid;
                TmsConfiguredLocalRoot = root;
                eventLog.Add($"Op49:Configure:{TmsConfiguredMode}");
                return (0, BuildTmsEventReply(TmsDirtySlotMask));
            }

            if (action == CoopNativeFrames.TmsActionForceRecheck)
            {
                TmsForceRecheckCalls++;
                OnTmsForceRecheck?.Invoke();
                if (FailNextTmsRecheck)
                {
                    FailNextTmsRecheck = false;
                    return (31, BuildTmsEventReply(TmsDirtySlotMask));
                }
                forceRecheckFlags.Add(flags);
                if ((flags & CoopNativeFrames.TmsForceRecheckFlagRemountIfOnTheater) != 0 &&
                    Op12NodeHash == CoopNativeFrames.TheaterLobbyNodeHash)
                {
                    TmsRemountCalls++;
                }

                eventLog.Add($"Op49:ForceRecheck:flags={flags}");
                return (0, BuildTmsEventReply(TmsDirtySlotMask));
            }

            if (action == CoopNativeFrames.TmsActionObserveEvents)
            {
                if ((flags & 2u) != 0)
                {
                    if (FailNextTmsAck)
                    {
                        FailNextTmsAck = false;
                        return (31, BuildTmsEventReply(TmsDirtySlotMask));
                    }
                    if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4)) == 1)
                        TmsDirtySlotMask &= ~(flags >> 8);
                }
                return (0, BuildTmsEventReply(TmsDirtySlotMask));
            }

            return (50u, []);
        }
    }

    private byte[] BuildTmsEventReply(uint dirtyMask)
    {
        var buf = new byte[CoopNativeFrames.TmsEventReplySize];
        W32(buf, 0, CoopNativeFrames.TmsClientMagic);
        W16(buf, 4, CoopNativeFrames.TmsClientVersion);
        W16(buf, 6, (ushort)TmsConfiguredMode);
        W32(buf, 12, 0x0Fu);
        W64(buf, 16, tmsConfiguredXuid);
        W32(buf, 24, dirtyMask);
        W32(buf, 36, 1);
        W32(buf, 48, (uint)TmsForceRecheckCalls);
        W32(buf, 52, (uint)TmsRemountCalls);
        return buf;
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync().ConfigureAwait(false);
        try { nativeSide.Dispose(); } catch { }
        try { await pumpTask.ConfigureAwait(false); } catch { }
        try { await Transport.DisposeAsync().ConfigureAwait(false); } catch { }
        try { server.Dispose(); } catch { }
        try { processExitEvent.Dispose(); } catch { }
        cts.Dispose();
    }

    private static void W16(byte[] b, int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), v);
    private static void W32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void WI32(byte[] b, int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);
    private static void W64(byte[] b, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), v);

    private const uint DuplicateSameAccess = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        nint hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle,
        out nint lpTargetHandle, uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwOptions);

    private sealed class StrongBox<T> where T : class
    {
        public T? Value;
    }
}
