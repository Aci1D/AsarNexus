using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Host;

public sealed partial class MatchRunner
{
    private async Task RunSessionLoopAsync(ActiveSession session, CancellationToken ct)
    {
        var req = session.Request ?? throw new ForgeOperationException("DS_NO_ACTIVE_MATCH", "Match launch request missing.");
        var process = session.Process ?? throw new ForgeOperationException("DS_NO_ACTIVE_MATCH", "Process handle missing.");
        var bridge = session.Bridge ?? throw new ForgeOperationException("DS_PIPES_NOT_BOUND", "Pipe bridge missing.");
        var earlyPublished = false;
        ulong earlyPublishedGsg = 0;
        var earlyPublishedGameId = string.Empty;
        long lastEarlyAttemptTicks = 0;

        long? pregameStableSinceTicks = null;
        ulong pregameGsg = 0;
        var pregameGameId = string.Empty;

        var readyTicketIssued = false;
        ulong publishedGsg = 0;
        var publishedGameId = string.Empty;
        var publishedGameGuid = Guid.Empty;
        ulong platformRevision = 0;
        var sawInGame = false;
        var sawCurrentMissionWon = false;
        var currentMatchId = session.MatchId;
        var currentLevel = req.TargetLevel;
        var currentRoster = req.StartupRoster;
        DsMissionAdvanceRequest? pendingMission = null;
        var lastAppliedMissionNonce = 0;
        long? advanceSinceTicks = null;
        var awaitingMissionEntry = false;

        long? transitionSinceTicks = null;
        bool? progressUsesUpdateCount = null;
        ulong lastProgressMetric = 0;
        long lastProgressAtTicks = 0;

        try
        {
            while (await session.Mailbox.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (session.Mailbox.TryDequeue(out var evt))
                {
                    switch (evt)
                    {
                        case ReportEvent report:
                            await HandleReportFrameAsync(report.Frame).ConfigureAwait(false);
                            break;

                        case UpdateRosterCommand update:
                            await HandleUpdateRosterAsync(update).ConfigureAwait(false);
                            break;

                        case StateEvent state:
                            await HandleStateAsync(state.Frame).ConfigureAwait(false);
                            break;

                        case AdvanceMissionCommand advance:
                            await HandleAdvanceAsync(advance).ConfigureAwait(false);
                            break;

                        case ReportFaultEvent fault:
                            if (!session.IsDraining)
                            {
                                var code = fault.Exception.Message == "DS_STATE_PIPE_FAULT" ? "DS_STATE_PIPE_FAULT" : "DS_REPORT_PIPE_FAULT";
                                await FailSessionAsync(code, fault.Exception.InnerException?.Message ?? fault.Exception.Message,
                                    source: "Pipe").ConfigureAwait(false);
                                return;
                            }

                            break;

                        case ProcessExitedEvent:
                            if (!session.IsDraining)
                            {
                                await FailSessionAsync("DS_EXITED_UNEXPECTEDLY", $"LocalDS PID {process.Pid} exited unexpectedly.",
                                    source: "ProcessExit").ConfigureAwait(false);
                                return;
                            }

                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ForgeOperationException ex)
        {
            if (!session.IsDraining)
            {
                await FailSessionAsync(ex.Code, ex.Message, source: "SessionLoop").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (!session.IsDraining)
            {
                await FailSessionAsync("DS_SESSION_FAULT", ex.Message, source: "SessionLoop").ConfigureAwait(false);
            }
        }
        finally
        {
            session.Mailbox.DrainPendingCommands();
        }

        async Task HandleReportFrameAsync(DsReportFrame frame)
        {
            if (frame.Pid != (uint)process.Pid || frame.Creation != process.CreationFileTime)
            {
                return;
            }

            session.LastReportFrame = frame;
            onReportFrame?.Invoke(frame);
            if (session.IsDraining)
            {
                // Suppress all post-completion 15->12/17 transitions, new GSG alerts, and stall faults while draining.
                return;
            }

            var nowTicks = timeProvider.GetTimestamp();

            if (!readyTicketIssued)
            {
                // Early DPC1 v4 publish as soon as GSG/GameId are non-zero so DsStart consumes CampaignClientState.
                if (frame.HostObject != 0 && IsNonZeroGameId(frame.GameId16))
                {
                    var gsgChanged = earlyPublishedGsg != frame.HostObject ||
                                     !string.Equals(earlyPublishedGameId, frame.GameId16, StringComparison.Ordinal);
                    if (gsgChanged ||
                        (!earlyPublished && (lastEarlyAttemptTicks == 0 ||
                                             timeProvider.GetElapsedTime(lastEarlyAttemptTicks) >= TimeSpan.FromMilliseconds(200))))
                    {
                        lastEarlyAttemptTicks = nowTicks;
                        if (gsgChanged)
                        {
                            earlyPublished = false;
                            earlyPublishedGsg = frame.HostObject;
                            earlyPublishedGameId = frame.GameId16;
                        }

                        var earlyHeader = BuildPlatformHeaderV4(
                            process.Pid,
                            process.CreationFileTime,
                            frame.HostObject,
                            revision: 1,
                            frame.GameId16,
                            expectedProtocolSequence: 0,
                            expectedProtocolEnabled: false,
                            expectedPeers: []);
                        try
                        {
                            var earlyAck = await bridge.PublishPlatformV4Async(
                                earlyHeader,
                                session.CurrentExpectationBytes,
                                session.CurrentHeartbeatBytes,
                                session.CurrentMatchSettingsBytes,
                                ct).ConfigureAwait(false);
                            session.LastPlatformAck = earlyAck;
                            if (earlyAck.Base.Error == 0)
                            {
                                earlyPublished = true;
                            }
                        }
                        catch (IOException)
                        {
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                        }
                    }
                }

                var pregameEligible =
                    frame.Valid &&
                    frame.HostObject != 0 &&
                    frame.Lifecycle == 13 &&
                    frame.WorldState == 4 &&
                    frame.Processed == 1 &&
                    frame.HostState == 4 &&
                    frame.Udp1343 &&
                    frame.UpdateCount > 0 &&
                    IsNonZeroGameId(frame.GameId16) &&
                    string.Equals(frame.LoadedMap, req.TargetLevel.Scenario, StringComparison.OrdinalIgnoreCase);

                if (!pregameEligible)
                {
                    pregameStableSinceTicks = null;
                    pregameGsg = 0;
                    pregameGameId = string.Empty;
                    return;
                }

                if (pregameGsg != frame.HostObject || !string.Equals(pregameGameId, frame.GameId16, StringComparison.Ordinal))
                {
                    pregameGsg = frame.HostObject;
                    pregameGameId = frame.GameId16;
                    pregameStableSinceTicks = nowTicks;
                }
                else
                {
                    pregameStableSinceTicks ??= nowTicks;
                }

                if (timeProvider.GetElapsedTime(pregameStableSinceTicks.Value) >= pregameStabilityDuration)
                {
                    var seq = session.NextProtocolSequence();
                    await bridge.SendProtocolCommandAsync(
                        DsProtocolCommandV2.ForUnicastSession(
                            process.Pid,
                            process.CreationFileTime,
                            frame.HostObject,
                            frame.GameId16,
                            seq,
                            DsProtocolCommandV2.DefaultUnicastPeers),
                        ct).ConfigureAwait(false);

                    var confirmAck = await ConfirmPlatformV4Async(
                        session,
                        frame.HostObject,
                        frame.GameId16,
                        revision: 1,
                        expectedProtocolSequence: seq,
                        requireAllFlagsGreen: true,
                        ct).ConfigureAwait(false);
                    session.LastPlatformAck = confirmAck;

                    publishedGsg = frame.HostObject;
                    publishedGameId = frame.GameId16;
                    publishedGameGuid = new Guid(Convert.FromHexString(publishedGameId));
                    platformRevision = 1;
                    readyTicketIssued = true;
                    progressUsesUpdateCount = true;
                    lastProgressMetric = frame.UpdateCount;
                    lastProgressAtTicks = nowTicks;

                    var (gameSessionBytes, grainId, scid, template, sessionName) = BuildGameSessionStateBytes(
                        session.RunId,
                        session.MatchId,
                        frame.GameId16,
                        req.StartupRoster,
                        session.CurrentMatchSettingsBytes);

                    var ticket = new MatchReadyTicket(
                        MatchGeneration: req.MatchGeneration,
                        SelectionRevision: platformRevision,
                        RunId: session.RunId,
                        DsCreation: process.CreationFileTime,
                        GameId16: frame.GameId16,
                        GameSessionGrainId: grainId,
                        LobbyActivityId: session.MatchId.ToString("D", CultureInfo.InvariantCulture),
                        ReadySinceUtc: timeProvider.GetUtcNow(),
                        GameSessionStateBytes: gameSessionBytes,
                        Scid: scid,
                        SessionTemplateName: template,
                        SessionName: sessionName);

                    session.ReadyTcs.TrySetResult(ticket);
                }

                return;
            }

            var sameSession = frame.HostObject == publishedGsg &&
                string.Equals(frame.GameId16, publishedGameId, StringComparison.Ordinal);
            if (!awaitingMissionEntry && sameSession)
                sawCurrentMissionWon |= frame.CampaignWon;

            // During teardown the DS may clear GSG before the next DSR1 sample.
            if (sawInGame && frame.Lifecycle is 17 or 12)
            {
                await FinishMatchAsync("DSR1.Lifecycle").ConfigureAwait(false);
                return;
            }

            if (!sameSession)
            {
                await FailSessionAsync("DS_GSG_CHANGED", "LocalDS session identity (GSG/GameId) changed unexpectedly during an active match.").ConfigureAwait(false);
                return;
            }

            if (sawInGame && frame.Lifecycle == 15)
                advanceSinceTicks ??= nowTicks;
            if (advanceSinceTicks is { } advanceStart)
            {
                if (awaitingMissionEntry && frame.Lifecycle == 14 && frame.WorldState == 4 &&
                    string.Equals(frame.LoadedMap, currentLevel.Scenario, StringComparison.OrdinalIgnoreCase))
                {
                    sawCurrentMissionWon = false;
                    awaitingMissionEntry = false;
                    advanceSinceTicks = null;
                    transitionSinceTicks = null;
                    progressUsesUpdateCount = null;
                }
                else
                {
                    if (timeProvider.GetElapsedTime(advanceStart) >= missionAdvanceTimeout)
                        await FailSessionAsync("DS_MISSION_ADVANCE_TIMEOUT",
                            $"LocalDS did not enter the next mission within {missionAdvanceTimeout.TotalSeconds:F0}s.").ConfigureAwait(false);
                    return;
                }
            }

            if (!sawInGame && frame.Lifecycle == 14 && frame.WorldState == 4)
            {
                sawInGame = true;
                transitionSinceTicks = null;
                progressUsesUpdateCount = frame.SimulationPaused;
                lastProgressMetric = frame.SimulationPaused ? frame.UpdateCount : frame.TickEntries;
                lastProgressAtTicks = nowTicks;
                if (onMatchInGame is not null)
                {
                    await onMatchInGame(req.RoomGeneration, req.MatchGeneration, CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            var inTransition = frame.Lifecycle == 16 || (frame.Lifecycle == 14 && frame.WorldState != 4);
            if (inTransition)
            {
                transitionSinceTicks ??= nowTicks;
                progressUsesUpdateCount = null;
                var elapsed = timeProvider.GetElapsedTime(transitionSinceTicks.Value);
                if (elapsed >= transitionLoadingTimeout)
                {
                    await FailSessionAsync("DS_TRANSITION_TIMEOUT", FormattableString.Invariant(
                        $"LocalDS remained in the loading window for {elapsed.TotalSeconds:F3}s (limit {transitionLoadingTimeout.TotalSeconds:F0}s, last lifecycle={frame.Lifecycle}/world={frame.WorldState}).")).ConfigureAwait(false);
                }

                return;
            }

            transitionSinceTicks = null;
            var useUpdateCount = frame.Lifecycle != 14 || frame.SimulationPaused;
            var metric = useUpdateCount ? frame.UpdateCount : frame.TickEntries;
            if (progressUsesUpdateCount != useUpdateCount)
            {
                progressUsesUpdateCount = useUpdateCount;
                lastProgressMetric = metric;
                lastProgressAtTicks = nowTicks;
            }
            else if (metric < lastProgressMetric)
            {
                await FailSessionAsync("DS_PROGRESS_REGRESSED", $"LocalDS {(useUpdateCount ? "UpdateCount" : "TickEntries")} regressed ({metric} < {lastProgressMetric}).").ConfigureAwait(false);
            }
            else if (metric > lastProgressMetric)
            {
                lastProgressMetric = metric;
                lastProgressAtTicks = nowTicks;
            }
            else
            {
                var elapsed = timeProvider.GetElapsedTime(lastProgressAtTicks);
                if (elapsed >= livenessStallTimeout)
                {
                    await FailSessionAsync("DS_LIVENESS_STALLED", FormattableString.Invariant(
                        $"LocalDS {(useUpdateCount ? "UpdateCount" : "TickEntries")} stalled at {metric} for {elapsed.TotalSeconds:F3}s (limit {livenessStallTimeout.TotalSeconds:F0}s).")).ConfigureAwait(false);
                }
            }
        }

        async Task HandleStateAsync(DsStateEventFrame frame)
        {
            if (!readyTicketIssued || session.IsDraining ||
                frame.Header.Pid != (uint)process.Pid || frame.Header.Creation != process.CreationFileTime ||
                frame.Header.Gsg != publishedGsg || frame.Header.GameId != publishedGameGuid)
                return;

            WireObject state;
            try
            {
                state = ForgeMatchCodec.DecodeGameHostStateUpdate(frame.Body);
            }
            catch (WireException ex)
            {
                await FailSessionAsync("DS_STATE_EVENT_INVALID", ex.Message, source: "DSU1.Decode").ConfigureAwait(false);
                return;
            }

            var matchId = Guid.TryParse(state["matchId"] as string, out var parsed) ? parsed : Guid.Empty;
            if (state["state"] is int hostState &&
                hostState is ForgeMatchCodec.GameHostState.MatchOver or ForgeMatchCodec.GameHostState.ServerShutdown)
            {
                if ((matchId == Guid.Empty || matchId == currentMatchId) && sawInGame)
                {
                    var source = hostState == ForgeMatchCodec.GameHostState.MatchOver ? "DSU1.MatchOver" : "DSU1.ServerShutdown";
                    await FinishMatchAsync(source, matchId).ConfigureAwait(false);
                }
                return;
            }

            if (matchId != currentMatchId || awaitingMissionEntry || pendingMission is not null ||
                state["campaignMissionUpdate"] is not WireObject mission ||
                mission["campaignMissionNonce"] is not int nonce || nonce <= lastAppliedMissionNonce ||
                mission["clientData"] is not byte[] { Length: > 0 } campaign)
                return;

            advanceSinceTicks ??= timeProvider.GetTimestamp();
            pendingMission = new DsMissionAdvanceRequest(matchId, nonce, campaign);
            if (onMissionAdvance is not null)
                await onMissionAdvance(req.RoomGeneration, req.MatchGeneration, pendingMission, ct).ConfigureAwait(false);
        }

        async Task HandleAdvanceAsync(AdvanceMissionCommand cmd)
        {
            var advance = cmd.Request;
            if (session.IsDraining || pendingMission is not { } pending || currentMatchId != advance.PreviousMatchId ||
                pending.MatchId != advance.PreviousMatchId || pending.MissionNonce != advance.MissionNonce ||
                advance.MatchId == Guid.Empty || advance.MatchId == currentMatchId ||
                !advance.CampaignClientStateBytes.AsSpan().SequenceEqual(pending.CampaignClientStateBytes))
            {
                cmd.Reject(new ForgeOperationException("DS_MISSION_ADVANCE_NOT_OBSERVED", "No matching pending native mission request."));
                return;
            }

            try
            {
                ValidateRuntimeRosterShrinkage(currentRoster, req.StarterXuid, advance.ActiveRoster);
                (session.Lease ?? throw new ForgeOperationException("DS_NO_ACTIVE_MATCH", "Runtime lease is missing."))
                    .VerifySceneAvailable(advance.TargetLevel);
                var next = req with
                {
                    TargetLevel = advance.TargetLevel,
                    CampaignClientStateBytes = advance.CampaignClientStateBytes,
                    StartupRoster = advance.ActiveRoster,
                };
                var matchId = advance.MatchId;
                session.CurrentMatchSettingsBytes = BuildPlatformMatchSettings(next, matchId);
                session.CurrentHeartbeatBytes = BuildPlatformHeartbeat(advance.ActiveRoster, req.SharedPartyGuid, matchId);
                session.CurrentExpectationBytes = BuildExpectation(matchId, req.SharedPartyGuid, advance.ActiveRoster, advance.TargetLevel, req.StarterXuid);
                session.LastPlatformAck = await ConfirmPlatformV4Async(session, publishedGsg, publishedGameId, ++platformRevision,
                    session.CurrentProtocolSequence, requireAllFlagsGreen: true, ct).ConfigureAwait(false);

                bridge.StartupCheckpoint?.Release();
                currentMatchId = matchId;
                currentLevel = advance.TargetLevel;
                currentRoster = advance.ActiveRoster;
                lastAppliedMissionNonce = advance.MissionNonce;
                pendingMission = null;
                awaitingMissionEntry = true;
                sawCurrentMissionWon = false;
                var output = BuildGameSessionStateBytes(session.RunId, matchId, publishedGameId, advance.ActiveRoster,
                    session.CurrentMatchSettingsBytes, advance.MissionNonce, advance.CampaignClientStateBytes);
                cmd.Reply.TrySetResult(output.Bytes);
            }
            catch (Exception ex)
            {
                cmd.Reject(ex);
                if (!ct.IsCancellationRequested)
                    await FailSessionAsync((ex as ForgeOperationException)?.Code ?? "DS_MISSION_ADVANCE_FAILED", ex.Message)
                        .ConfigureAwait(false);
            }
        }

        async Task HandleUpdateRosterAsync(UpdateRosterCommand cmd)
        {
            if (!readyTicketIssued || session.IsDraining)
            {
                cmd.Reply.TrySetException(new ForgeOperationException("DS_MATCH_NOT_READY", "Cannot shrink roster before match is ready or while draining."));
                return;
            }

            try
            {
                ValidateRuntimeRosterShrinkage(currentRoster, req.StarterXuid, cmd.ActiveRoster);
                var nextRev = ++platformRevision;
                var nextHeartbeat = BuildPlatformHeartbeat(cmd.ActiveRoster, req.SharedPartyGuid, currentMatchId);
                var nextExpectation = BuildExpectation(currentMatchId, req.SharedPartyGuid, cmd.ActiveRoster, currentLevel, req.StarterXuid);
                session.CurrentHeartbeatBytes = nextHeartbeat;
                session.CurrentExpectationBytes = nextExpectation;

                var ack = await ConfirmPlatformV4Async(
                    session,
                    publishedGsg,
                    publishedGameId,
                    nextRev,
                    session.CurrentProtocolSequence,
                    requireAllFlagsGreen: false,
                    ct).ConfigureAwait(false);
                session.LastPlatformAck = ack;
                currentRoster = cmd.ActiveRoster;
                cmd.Reply.TrySetResult();
            }
            catch (Exception ex)
            {
                cmd.Reply.TrySetException(ex);
            }
        }

        async Task FinishMatchAsync(string source, Guid? reportedMatchId = null)
        {
            session.MarkDraining();
            if (onMatchEnded is not null)
            {
                var detail = TerminationDetail(source, reportedMatchId);
                var result = sawCurrentMissionWon
                    ? new ControlError("MATCH_COMPLETED", "LocalDS ended the match with a recorded win.", detail)
                    : new ControlError("MATCH_ENDED_UNCOMPLETED", "LocalDS ended the match without a recorded win.", detail);
                await onMatchEnded(req.RoomGeneration, req.MatchGeneration, sawCurrentMissionWon, currentLevel,
                    result, CancellationToken.None).ConfigureAwait(false);
            }
        }

        async Task FailSessionAsync(string code, string message, string source = "DSR1")
        {
            session.MarkDraining();
            if (!readyTicketIssued)
            {
                session.ReadyTcs.TrySetException(new ForgeOperationException(code, message));
                return;
            }

            if (onMatchEnded is not null)
            {
                await onMatchEnded(
                    req.RoomGeneration,
                    req.MatchGeneration,
                    false,
                    currentLevel,
                    new ControlError(code, message, TerminationDetail(source)),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        string TerminationDetail(string source, Guid? reportedMatchId = null)
        {
            var detail = FormattableString.Invariant(
                $"source={source} run={session.RunId} pid={process.Pid} creation={process.CreationFileTime} match={currentMatchId:D} expectedGsg=0x{publishedGsg:x} expectedGameId={publishedGameId} sawInGame={sawInGame} wonLatched={sawCurrentMissionWon} awaitingMissionEntry={awaitingMissionEntry}");
            if (reportedMatchId is { } nativeMatch)
                detail += $" dsuMatch={nativeMatch:D}";
            if (session.LastReportFrame is { } frame)
            {
                detail += FormattableString.Invariant(
                    $" dsrSeq={frame.Sequence} qpc={frame.Qpc} frequency={frame.Frequency} lifecycle={frame.Lifecycle} next={frame.Next} transition={frame.Transition} world={frame.WorldState} worldObject=0x{frame.World:x} flags=0x{frame.Flags:x} paused={frame.SimulationPaused} tickEntries={frame.TickEntries} updateCount={frame.UpdateCount} frameRequested={frame.FrameRequested} frameExecuted={frame.FrameExecuted} gsg=0x{frame.HostObject:x} gameId={frame.GameId16} map={frame.LoadedMap}");
            }
            return detail;
        }
    }

    private async Task<DsPlatformAckV4> ConfirmPlatformV4Async(
        ActiveSession session,
        ulong gsg,
        string gameId16,
        ulong revision,
        ulong expectedProtocolSequence,
        bool requireAllFlagsGreen,
        CancellationToken ct)
    {
        var process = session.Process ?? throw new ForgeOperationException("DS_NO_ACTIVE_MATCH", "Process handle missing.");
        var bridge = session.Bridge ?? throw new ForgeOperationException("DS_PIPES_NOT_BOUND", "Pipe bridge missing.");
        var header = BuildPlatformHeaderV4(
            process.Pid,
            process.CreationFileTime,
            gsg,
            revision,
            gameId16,
            expectedProtocolSequence,
            expectedProtocolEnabled: true,
            expectedPeers: DsProtocolCommandV2.DefaultUnicastPeers);

        var startedTicks = timeProvider.GetTimestamp();
        DsPlatformAckV4? lastAck = null;
        while (true)
        {
            var ack = await bridge.PublishPlatformV4Async(
                header,
                session.CurrentExpectationBytes,
                session.CurrentHeartbeatBytes,
                session.CurrentMatchSettingsBytes,
                ct).ConfigureAwait(false);
            lastAck = ack;

            var flagsSatisfied = requireAllFlagsGreen
                ? ack.Base.AllFlagsGreen
                : ack.Base.ConfigurationReceived && ack.Base.HeartbeatParsed && ack.Base.RosterAppliedToNative;
            if (ack.Base.Error == 0 && flagsSatisfied && ack.ProtocolMatched)
            {
                return ack;
            }

            if (ack.Base.Error != 0 && ack.Base.Error != 1237u)
            {
                throw new ForgeOperationException(
                    "DS_PLATFORM_REJECTED",
                    $"DPA1 v4 rejected revision={revision} error={ack.Base.Error} flags=0x{ack.Base.Flags:x} protoMatched={ack.ProtocolMatchedFlags}.");
            }

            if (timeProvider.GetElapsedTime(startedTicks) >= platformConfirmTimeout)
            {
                throw new ForgeOperationException(
                    "DS_PLATFORM_CONFIRM_TIMEOUT",
                    $"DPA1 v4 did not reach green state for revision={revision} (last error={lastAck.Base.Error}, flags=0x{lastAck.Base.Flags:x}, protoMatched={lastAck.ProtocolMatchedFlags}).");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, ct).ConfigureAwait(false);
        }
    }
}
