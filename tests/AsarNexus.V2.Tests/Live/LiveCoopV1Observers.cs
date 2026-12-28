using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Coop;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.V2.Tests.Live;

[SupportedOSPlatform("windows")]
internal sealed class LiveCoopV1Observers : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string[] DsProbeKeyTokens =
    [
        "ds-selection-observe",
        "load campaign variant",
        "DTMS",
        "0x6A84A20",
        "6a84a20",
        "membership",
        "campaign_client_state",
        "report campaign won",
        "protocol control",
        "state-result",
        "gamehoststate",
        "tms-",
        "platform-",
        "fault",
        "error",
        "fail",
    ];

    private readonly object logLock = new();
    private readonly StreamWriter consoleLog;
    private readonly StreamWriter stream1Writer;
    private readonly StreamWriter stream2Writer;
    private readonly StreamWriter stream3Writer;
    private readonly StreamWriter stream4Writer;

    private readonly List<HostMailboxObservation> mailboxLog = [];
    private readonly List<string> transitionEvents = [];
    private readonly List<string> dsEvents = [];

    private string? lastOp12Digest;
    private string? lastOp41Raw;
    private string? lastAction26Digest;
    private string? latestOp12Raw;
    private string? latestOp41Raw;
    private string? mainMenuReadyOp12Raw;
    private bool enteredTheaterLobby;
    private bool observedOfflineFallbackInRoom;
    private string? lastDsr1Digest;
    private int dsProbeMatchedLines;
    private int forgeTransitionLines;
    private int gameJsonlLines;

    internal LiveCoopV1Observers(string runDir)
    {
        RunDirectory = runDir;
        Directory.CreateDirectory(runDir);
        consoleLog = OpenWriter(Path.Combine(runDir, "console.log"));
        stream1Writer = OpenWriter(Path.Combine(runDir, "stream1-op12-op41.jsonl"));
        stream2Writer = OpenWriter(Path.Combine(runDir, "stream2-forge-transitions.jsonl"));
        stream3Writer = OpenWriter(Path.Combine(runDir, "stream3-mailbox-action28.jsonl"));
        stream4Writer = OpenWriter(Path.Combine(runDir, "stream4-ds-events.jsonl"));
    }

    internal string RunDirectory { get; }
    internal string? LatestOp12Raw { get { lock (logLock) return latestOp12Raw; } }
    internal string? MainMenuReadyOp12Raw { get { lock (logLock) return mainMenuReadyOp12Raw; } }
    internal bool EnteredTheaterLobby { get { lock (logLock) return enteredTheaterLobby; } }
    internal bool ObservedOfflineFallbackInRoom { get { lock (logLock) return observedOfflineFallbackInRoom; } }
    internal string? LatestOp41Raw { get { lock (logLock) return latestOp41Raw; } }
    internal int ForgeTransitionCount { get { lock (logLock) return forgeTransitionLines; } }
    internal int GameJsonlCount { get { lock (logLock) return gameJsonlLines; } }
    internal int DsProbeMatchedLineCount { get { lock (logLock) return dsProbeMatchedLines; } }

    internal IReadOnlyList<HostMailboxObservation> SnapshotMailbox()
    {
        lock (logLock) return mailboxLog.ToArray();
    }

    internal void LogLine(string tag, string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{tag}] {message}";
        lock (logLock)
        {
            Console.WriteLine(line);
            consoleLog.WriteLine(line);
            consoleLog.Flush();
        }
    }

    // Stream 3: Host Action 28 Mailbox callback (invoked synchronously on RoomAuthorityActor)
    internal void OnMailboxObserved(HostMailboxObservation obs)
    {
        var json = BuildMailboxJson(obs);
        lock (logLock)
        {
            mailboxLog.Add(obs);
            stream3Writer.WriteLine(json);
            stream3Writer.Flush();
        }

        LogLine("S3:Action28",
            $"seq={obs.Sequence} slot={obs.Slot} method={obs.Method} path={obs.Path} type={obs.TypeName} " +
            $"cmd={obs.ResolvedCommand} => {obs.Disposition}({obs.Code}) " +
            $"rev={obs.RoomRevision} init={obs.LobbyInitialized} act={obs.CurrentActivity} " +
            $"focus={obs.FocusActivity?.ToString(CultureInfo.InvariantCulture) ?? "null"} selBytes={obs.CampaignSelectionBytes}");
    }

    // Stream 4A: LocalDS DSR1 report frame callback
    internal void OnDsReportFrame(DsReportFrame frame)
    {
        var digest = string.Create(CultureInfo.InvariantCulture,
            $"valid={frame.Valid} lc={frame.Lifecycle} ws={frame.WorldState} proc={frame.Processed} hs={frame.HostState} udp1343={frame.Udp1343} paused={frame.SimulationPaused} members={frame.Members} map={frame.LoadedMap} gsg=0x{frame.HostObject:x} game={frame.GameId16} err={frame.Error} " +
            $"flags=0x{frame.Flags:x} campaignWon={frame.CampaignWon} protocolActive={frame.ProtocolActive} stateResults={frame.StateResults} stateFailed={frame.StateFailed}");

        bool changed;
        lock (logLock)
        {
            changed = !string.Equals(lastDsr1Digest, digest, StringComparison.Ordinal);
            if (changed)
            {
                lastDsr1Digest = digest;
                var json = $$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","kind":"dsr1","pid":{{frame.Pid}},"seq":{{frame.Sequence}},"valid":{{Bool(frame.Valid)}},"lifecycle":{{frame.Lifecycle}},"worldState":{{frame.WorldState}},"processed":{{frame.Processed}},"hostState":{{frame.HostState}},"udp1343":{{Bool(frame.Udp1343)}},"simulationPaused":{{Bool(frame.SimulationPaused)}},"members":{{frame.Members}},"loadedMap":{{JsonStr(frame.LoadedMap)}},"hostObject":"0x{{frame.HostObject:x}}","gameId16":{{JsonStr(frame.GameId16)}},"error":{{frame.Error}},"flags":"0x{{frame.Flags:x}}","campaignWon":{{Bool(frame.CampaignWon)}},"protocolActive":{{Bool(frame.ProtocolActive)}},"stateResults":{{frame.StateResults}},"stateFailed":{{frame.StateFailed}}}""";
                stream4Writer.WriteLine(json);
                stream4Writer.Flush();
                dsEvents.Add(digest);
            }
        }

        if (changed)
        {
            LogLine("S4:DSR1", $"pid={frame.Pid} seq={frame.Sequence} {digest}");
        }
    }

    // Stream 1: Forge op 12 + op 41 polling loop
    internal async Task RunOp12AndOp41PollerAsync(ForgeAgentActor agent, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (agent.TryGetActiveForge(out var transport, out _, out _) && !transport.ProcessHasExited)
                {
                    await PollOp12OnceAsync(transport, ct).ConfigureAwait(false);
                    await PollOp41OnceAsync(transport, ct).ConfigureAwait(false);
                    await PollAction26OnceAsync(transport, agent.CurrentCoopPhase == CoopClientPhase.InRoomLobby, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ForgeSuspendedException) { }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or ForgeOperationException)
            {
                // Transient pipe or exit condition; retry while alive.
            }

            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollOp12OnceAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        var reply = await transport.ExchangeAsync(new ProbeFrame(12), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (reply.Error != 0 || reply.Returned == 0)
            return;

        var raw = Encoding.UTF8.GetString(reply.Bytes, ProbeFrame.DataOffset, checked((int)reply.Returned));
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var summary = FormatOp12Summary(root);

        var isMainMenuReady =
            root.TryGetProperty("mainMenu", out var mm) && mm.ValueKind == JsonValueKind.True &&
            root.TryGetProperty("menuPhase", out var mp) && mp.TryGetUInt32(out var mpv) && mpv == 4 &&
            root.TryGetProperty("localEntry", out var le) && le.ValueKind == JsonValueKind.Object &&
            le.TryGetProperty("coop", out var coop) && coop.ValueKind == JsonValueKind.Object &&
            coop.TryGetProperty("error", out var ce) && ce.TryGetUInt32(out var cev) && cev == 0 &&
            coop.TryGetProperty("solo", out var sp) && sp.TryGetUInt32(out var spv) && spv == 1;
        var isTheaterLobby =
            root.TryGetProperty("node", out var nd) && nd.TryGetUInt32(out var ndv) &&
            ndv == CoopNativeFrames.TheaterLobbyNodeHash &&
            root.TryGetProperty("screen", out var sc) && sc.ValueKind == JsonValueKind.True;

        bool changed;
        lock (logLock)
        {
            latestOp12Raw = raw;
            if (isMainMenuReady) mainMenuReadyOp12Raw = raw;
            if (isTheaterLobby) enteredTheaterLobby = true;
            changed = !string.Equals(lastOp12Digest, summary, StringComparison.Ordinal);
            if (changed)
            {
                lastOp12Digest = summary;
                stream1Writer.WriteLine($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","op":12,"summary":{{JsonStr(summary)}},"raw":{{raw}}}""");
                stream1Writer.Flush();
            }
        }

        if (changed)
        {
            LogLine("S1:op12", summary);
        }
    }

    private async Task PollOp41OnceAsync(ForgeProbeTransport transport, CancellationToken ct)
    {
        var reply = await transport.ExchangeAsync(new ProbeFrame(41), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (reply.Error != 0 || reply.Returned == 0)
            return;

        var raw = Encoding.UTF8.GetString(reply.Bytes, ProbeFrame.DataOffset, checked((int)reply.Returned));
        bool changed;
        lock (logLock)
        {
            latestOp41Raw = raw;
            changed = !string.Equals(lastOp41Raw, raw, StringComparison.Ordinal);
            if (changed)
            {
                lastOp41Raw = raw;
                stream1Writer.WriteLine($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","op":41,"raw":{{raw}}}""");
                stream1Writer.Flush();
            }
        }

        if (changed)
        {
            LogLine("S1:op41", raw);
        }
    }

    private async Task PollAction26OnceAsync(ForgeProbeTransport transport, bool inRoomLobby, CancellationToken ct)
    {
        var reply = await transport.ExchangeAsync(
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction26Observe()),
            TimeSpan.FromSeconds(3),
            ct).ConfigureAwait(false);
        if (reply.Error != 0 || reply.Returned == 0)
            return;

        var ep = CoopNativeFrames.DecodeAction26Observation(reply.Payload);
        var kindName = ep.Current.ProviderKind switch
        {
            CoopNativeFrames.LobbyProviderCore => "CoreLobby(1)",
            CoopNativeFrames.LobbyProviderOffline => "OfflineLobby(2)",
            _ => $"Other({ep.Current.ProviderKind})",
        };
        var digest = $"provider={kindName} connected={ep.Current.Connected} party={ep.Current.LobbyGuid:D}";

        bool changed;
        lock (logLock)
        {
            if (inRoomLobby && ep.Current.ProviderKind != CoopNativeFrames.LobbyProviderCore)
            {
                observedOfflineFallbackInRoom = true;
            }
            changed = !string.Equals(lastAction26Digest, digest, StringComparison.Ordinal);
            if (changed)
            {
                lastAction26Digest = digest;
                stream1Writer.WriteLine($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","op":"39:action26","providerKind":{{ep.Current.ProviderKind}},"connected":{{Bool(ep.Current.Connected)}},"lobbyGuid":"{{ep.Current.LobbyGuid:D}}","inRoomLobby":{{Bool(inRoomLobby)}}}""");
                stream1Writer.Flush();
            }
        }

        if (changed)
        {
            LogLine("S1:A26", digest);
        }
    }

    // Stream 2: Forge CampaignRecordTransition (*.map.render.jsonl) + game-<pid>.jsonl tailer
    internal async Task RunForgeTelemetryTailerAsync(
        Func<(int Pid, long Creation)> getForgeIdentity,
        string? forgeLocalState,
        CancellationToken ct)
    {
        string? renderPath = null;
        string? gameJsonlPath = null;
        long renderOffset = 0;
        long gameOffset = 0;
        var prepRoot = string.IsNullOrWhiteSpace(forgeLocalState)
            ? null
            : Path.Combine(forgeLocalState, "AsarNexus", "preparation");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (pid, creation) = getForgeIdentity();
                if (pid > 0 && creation > 0 && prepRoot is not null && Directory.Exists(prepRoot))
                {
                    if (renderPath is null)
                    {
                        var targetName = $"{pid}-{creation}.map.render.jsonl";
                        renderPath = FindFirstFile(prepRoot, targetName);
                        if (renderPath is not null)
                        {
                            LogLine("S2:File", $"Tailing render transitions: {renderPath}");
                        }
                    }

                    if (gameJsonlPath is null)
                    {
                        var sessionName = $"{pid}-{creation}.map.session.json";
                        var sessionPath = FindFirstFile(prepRoot, sessionName);
                        if (sessionPath is not null && TryReadSessionDirectory(sessionPath, out var sessionDir))
                        {
                            var candidate = Path.Combine(sessionDir, $"game-{pid}.jsonl");
                            if (File.Exists(candidate))
                            {
                                gameJsonlPath = candidate;
                                LogLine("S2:File", $"Tailing collector game log: {gameJsonlPath}");
                            }
                        }
                    }
                }

                if (renderPath is not null)
                {
                    foreach (var line in ReadAppendedLines(renderPath, ref renderOffset))
                    {
                        RecordStream2("render", renderPath, line, isRender: true);
                    }
                }

                if (gameJsonlPath is not null)
                {
                    foreach (var line in ReadAppendedLines(gameJsonlPath, ref gameOffset))
                    {
                        RecordStream2("game", gameJsonlPath, line, isRender: false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void RecordStream2(string source, string path, string line, bool isRender)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (logLock)
        {
            if (isRender) forgeTransitionLines++;
            else gameJsonlLines++;
            stream2Writer.WriteLine($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","source":{{JsonStr(source)}},"line":{{JsonStr(line)}}}""");
            stream2Writer.Flush();
            if (isRender) transitionEvents.Add(line);
        }

        // All lines are written to stream2-forge-transitions.jsonl; keep stdout focused on engine/campaign/crash signals.
        var isNoisy =
            line.Contains("\"render.gpu-deferred-stats\"", StringComparison.Ordinal) ||
            line.Contains("\"exception.first-chance\"", StringComparison.Ordinal) ||
            line.Contains("\"payload.heartbeat\"", StringComparison.Ordinal);
        if (!isNoisy)
        {
            var display = line.Length > 320 ? line[..320] + "..." : line;
            LogLine(isRender ? "S2:Transition" : "S2:GameLog", display);
        }
    }

    // Stream 4B: LocalDS dsprobe.log key-line tailer
    internal async Task RunDsProbeLogTailerAsync(RoomAuthorityActor host, CancellationToken ct)
    {
        string? currentRunDir = null;
        string? dsProbeLogPath = null;
        long offset = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var activeDir = host.OwnedMatchRunner?.ActiveRunDirectory;
                if (!string.IsNullOrWhiteSpace(activeDir) &&
                    !string.Equals(activeDir, currentRunDir, StringComparison.OrdinalIgnoreCase))
                {
                    currentRunDir = activeDir;
                    dsProbeLogPath = Path.Combine(activeDir, "dsprobe.log");
                    offset = 0;
                    LogLine("S4:DsLog", $"Watching LocalDS log: {dsProbeLogPath}");
                }

                if (dsProbeLogPath is not null && File.Exists(dsProbeLogPath))
                {
                    foreach (var line in ReadAppendedLines(dsProbeLogPath, ref offset))
                    {
                        if (!MatchesDsKeyToken(line)) continue;
                        lock (logLock)
                        {
                            dsProbeMatchedLines++;
                            stream4Writer.WriteLine($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","kind":"dsprobe.log","line":{{JsonStr(line)}}}""");
                            stream4Writer.Flush();
                            dsEvents.Add(line);
                        }
                        LogLine("S4:DsProbe", line);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void WriteSummaryFile(string summaryText)
    {
        File.WriteAllText(Path.Combine(RunDirectory, "summary.txt"), summaryText, Utf8NoBom);
    }

    public void Dispose()
    {
        lock (logLock)
        {
            consoleLog.Dispose();
            stream1Writer.Dispose();
            stream2Writer.Dispose();
            stream3Writer.Dispose();
            stream4Writer.Dispose();
        }
    }

    private static string FormatOp12Summary(JsonElement root)
    {
        var node = ReadRaw(root, "node");
        var screen = ReadRaw(root, "screen");
        var screenReady = ReadRaw(root, "screenReady");
        var inCampaignWorld = ReadRaw(root, "inCampaignWorld");
        var lifecycleState = ReadRaw(root, "lifecycleState");
        var coopPgcr = ReadRaw(root, "coopPgcr");
        var mainMenu = ReadRaw(root, "mainMenu");
        var postgameUi = ReadRaw(root, "postgameUi");
        var selectionAssets = ReadRaw(root, "selectionAssets");
        var dispatches = ReadRaw(root, "coopCarrierDispatches");
        var menuPhase = ReadRaw(root, "menuPhase");
        var reportPhase = ReadRaw(root, "reportPhase");
        var returnLatched = ReadRaw(root, "coopMatchReturnLatched");
        var error = ReadRaw(root, "error");
        var localCoop = root.TryGetProperty("localEntry", out var localEntry) &&
                        localEntry.ValueKind == JsonValueKind.Object &&
                        localEntry.TryGetProperty("coop", out var coop)
            ? coop.GetRawText()
            : "missing";

        return $"node={node} screen={screen} screenReady={screenReady} mainMenu={mainMenu} postgameUi={postgameUi} " +
               $"inCampaignWorld={inCampaignWorld} lifecycleState={lifecycleState} coopPgcr={coopPgcr} " +
               $"selectionAssets={selectionAssets} coopCarrierDispatches={dispatches} " +
               $"menuPhase={menuPhase} reportPhase={reportPhase} returnLatched={returnLatched} " +
               $"err={error} localEntry.coop={localCoop}";
    }

    private static string BuildMailboxJson(HostMailboxObservation o) =>
        $$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","slot":{{o.Slot}},"actorXuid":"{{o.ActorXuid}}","seq":{{o.Sequence}},"method":{{o.Method}},"path":{{JsonStr(o.Path)}},"typeName":{{JsonStr(o.TypeName)}},"resolvedCommand":{{JsonStr(o.ResolvedCommand)}},"disposition":{{JsonStr(o.Disposition)}},"code":{{JsonStr(o.Code)}},"roomRevision":{{o.RoomRevision}},"lobbyInitialized":{{Bool(o.LobbyInitialized)}},"currentActivity":{{JsonStr(o.CurrentActivity.ToString())}},"focusActivity":{{(o.FocusActivity is { } f ? f.ToString(CultureInfo.InvariantCulture) : "null")}},"campaignSelectionBytes":{{o.CampaignSelectionBytes}}}""";

    private static bool MatchesDsKeyToken(string line)
    {
        foreach (var token in DsProbeKeyTokens)
        {
            if (line.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string? FindFirstFile(string root, string fileName)
    {
        try
        {
            foreach (var match in Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories))
            {
                return match;
            }
        }
        catch { }
        return null;
    }

    private static bool TryReadSessionDirectory(string sessionJsonPath, out string directory)
    {
        directory = string.Empty;
        try
        {
            using var fs = new FileStream(sessionJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("Directory", out var dirProp) &&
                dirProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(dirProp.GetString()))
            {
                directory = dirProp.GetString()!;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static List<string> ReadAppendedLines(string path, ref long offset)
    {
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < offset) offset = 0;
        if (fs.Length == offset) return lines;
        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[fs.Length - offset];
        var read = fs.Read(buf, 0, buf.Length);
        if (read <= 0) return lines;

        var lastNewline = Array.LastIndexOf(buf, (byte)'\n', read - 1);
        if (lastNewline < 0) return lines; // Wait for complete line.

        offset += lastNewline + 1;
        var text = Encoding.UTF8.GetString(buf, 0, lastNewline + 1);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }
        return lines;
    }

    private static StreamWriter OpenWriter(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), Utf8NoBom);

    private static string ReadRaw(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) ? prop.GetRawText() : "missing";

    private static string JsonStr(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";
    private static string Bool(bool value) => value ? "true" : "false";
}
