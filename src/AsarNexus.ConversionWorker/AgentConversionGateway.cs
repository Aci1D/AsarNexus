using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Storage;

namespace AsarNexus.ConversionWorker;

/// <summary>
/// Implements <see cref="IForgePreparationGateway"/> directly over the 8-byte
/// <see cref="DuplexControlProtocol"/> named pipe talking to <c>NexusProbe.exe --role agent</c>.
/// Supports attaching to a supervisor-managed <c>--agent-pipe</c> or auto-spawning an ephemeral
/// <c>NexusProbe.exe --role agent</c> for standalone CLI <c>convert-pc</c> runs, then releasing
/// the pipe immediately after Stage 3 so Stages 4..10 execute 100% offline.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class AgentConversionGateway(
    string? agentPipeName = null,
    string? probeExePath = null,
    string? injectorDirectory = null,
    Action<string, double?>? onProgress = null) : IForgePreparationGateway, IAsyncDisposable
{
    private static readonly ControlJsonContext Json = ControlJsonContext.Default;
    private static readonly int[] SpawnConnectBackoffMs = [75, 150, 300, 600, 1200, 2000, 2000];
    private const int InlineSliceCapacity = 256 * 1024;
    private const int ExplicitPipeConnectTimeoutMs = 15_000;
    private const int ExistingDaemonProbeTimeoutMs = 150;

    private readonly SemaphoreSlim gate = new(1, 1);
    private NamedPipeClientStream? pipe;
    private Process? ephemeralProbe;
    private bool ownsEphemeralProbe;
    private ForgeReleaseCaptureRequest? capturedForge;
    private string? captureInstanceId;
    private bool released;
    private bool disposed;
    private int requestSequence;

    public string ReaderMode => "forge-agent-ipc";

    public async Task<ForgeConversionCaptureResult> CaptureInputsAsync(ForgeConversionCaptureRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var controlRequest = new ControlRequest(NextRequestId("capture"), ControlCommands.CaptureForgeConversionInputs, ConversionCapture: request);
        var reply = await SendControlOperationAsync(controlRequest, ct).ConfigureAwait(false);
        EnsureApplied(reply, "CONVERSION_CAPTURE_FAILED", "Forge conversion input capture failed.");
        return reply.ConversionCapture
            ?? throw new CoreFailure("CONVERSION_CAPTURE_EMPTY", "Forge agent returned an applied capture reply without payload.");
    }

    public async Task<ForgeSliceData> ReadForgeSliceAsync(string relativePath, long offset, int count, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new CoreFailure("FORGE_SLICE_INVALID", "Forge slice relative path is required.");
        if (offset < 0 || count <= 0)
            throw new CoreFailure("FORGE_SLICE_INVALID", $"Invalid Forge slice range: offset={offset}, count={count}.");

        var normalized = relativePath.Replace('\\', '/');
        if (count <= InlineSliceCapacity)
            return await ReadSingleSliceAsync(normalized, offset, count, ct).ConfigureAwait(false);

        var buffer = new byte[count];
        long fileLength = 0;
        long lastWrite = 0;
        for (var position = 0; position < count;)
        {
            var chunkCount = Math.Min(InlineSliceCapacity, count - position);
            var chunk = await ReadSingleSliceAsync(normalized, offset + position, chunkCount, ct).ConfigureAwait(false);
            if (position != 0 && (chunk.FileLength != fileLength || chunk.LastWriteFileTime != lastWrite))
                throw new CoreFailure("FORGE_CHANGED", $"Forge file changed during multi-slice read: {normalized}.");
            fileLength = chunk.FileLength;
            lastWrite = chunk.LastWriteFileTime;
            chunk.Bytes.CopyTo(buffer, position);
            position += chunkCount;
        }
        return new ForgeSliceData(buffer, fileLength, lastWrite);
    }

    public async Task<ForgeModuleExportResult> ExportForgeModuleAsync(string relativePath, string destinationPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || string.IsNullOrWhiteSpace(destinationPath))
            throw new CoreFailure("FORGE_SLICE_INVALID", "Forge module export requires relativePath and destinationPath.");

        var normalized = relativePath.Replace('\\', '/');
        var fullDestination = Path.GetFullPath(destinationPath);
        var sliceRequest = new ForgeSliceRequest(ForgeSliceKind.PackageFile, normalized, Offset: 0, Count: 65536, DestinationPath: fullDestination);
        var controlRequest = new ControlRequest(NextRequestId("export"), ControlCommands.ReadForgeSlice, ForgeSlice: sliceRequest);

        var reply = await SendControlOperationAsync(controlRequest, ct).ConfigureAwait(false);
        EnsureApplied(reply, "FORGE_EXPORT_FAILED", $"Forge module export failed for {normalized}.");
        if (reply.ForgeSlice is not { WrittenPath.Length: > 0, Sha256.Length: > 0 } slice)
            throw new CoreFailure("FORGE_EXPORT_INCOMPLETE", $"Forge agent did not return export metadata for {normalized}.");

        return new ForgeModuleExportResult(normalized, slice.WrittenPath, checked((long)slice.Length), slice.LastWriteFileTime, slice.Sha256);
    }

    public async Task ReleaseForgeSessionAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!disposed) await ReleaseLockedAsync(ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task ReleaseLockedAsync(CancellationToken ct)
    {
        released = true;
        if (capturedForge is { } target)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            ControlReply reply;
            try
            {
                if (pipe is not { IsConnected: true })
                    await ReconnectCaptureOwnerLockedAsync(deadline.Token).ConfigureAwait(false);
                var request = new ControlRequest(NextRequestId("release-forge"), ControlCommands.ReleaseConversionForge,
                    ReleaseConversionForge: target);
                reply = await ExchangeLockedAsync(pipe!, request, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ResetPipeLockedAsync().ConfigureAwait(false);
                throw new CoreFailure("FORGE_EXIT_UNCONFIRMED", $"Release timed out for Forge PID {target.Pid}, creation {target.CreationFileTime}.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
            {
                await ResetPipeLockedAsync().ConfigureAwait(false);
                throw;
            }
            EnsureApplied(reply, "FORGE_EXIT_UNCONFIRMED", "The agent could not confirm capture cleanup.");
            capturedForge = null;
        }
        if (ownsEphemeralProbe && pipe is { IsConnected: true } activePipe)
            await TrySendShutdownLockedAsync(activePipe, ct).ConfigureAwait(false);
        await ResetPipeLockedAsync().ConfigureAwait(false);
        await StopEphemeralProbeLockedAsync().ConfigureAwait(false);
    }

    private async Task ReconnectCaptureOwnerLockedAsync(CancellationToken ct)
    {
        await ResetPipeLockedAsync().ConfigureAwait(false);
        using var identity = WindowsIdentity.GetCurrent();
        var endpoint = !string.IsNullOrWhiteSpace(agentPipeName) ? agentPipeName : PipeNames.ForDaemon(DaemonRole.Agent, identity.User!.Value).Pipe;
        var candidate = await TryConnectPipeAsync(endpoint, 2000, ct).ConfigureAwait(false)
            ?? throw new CoreFailure("FORGE_EXIT_UNCONFIRMED", "The capture agent is unreachable.");
        try
        {
            var (kind, payload) = await ReadFrameAsync(candidate, new byte[DuplexFrameHeader.Size], ct).ConfigureAwait(false);
            if (kind != ControlFrameKind.Push || string.IsNullOrEmpty(captureInstanceId) ||
                DuplexControlProtocol.Decode(payload, Json.ControlPush).InstanceId != captureInstanceId)
                throw new CoreFailure("FORGE_EXIT_UNCONFIRMED", "The connected daemon does not own this capture.");
            pipe = candidate;
        }
        finally { if (pipe is null) await candidate.DisposeAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            try { await ReleaseLockedAsync(CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                disposed = true;
                await ResetPipeLockedAsync().ConfigureAwait(false);
                if (capturedForge is null)
                    await StopEphemeralProbeLockedAsync().ConfigureAwait(false);
                else
                    ephemeralProbe?.Dispose(); // The daemon still owns an unconfirmed capture.
            }
        }
        finally { gate.Release(); }
    }

    private async Task<ForgeSliceData> ReadSingleSliceAsync(string normalized, long offset, int count, CancellationToken ct)
    {
        var sliceRequest = new ForgeSliceRequest(ForgeSliceKind.PackageFile, normalized, checked((ulong)offset), count);
        var controlRequest = new ControlRequest(NextRequestId("slice"), ControlCommands.ReadForgeSlice, ForgeSlice: sliceRequest);
        var reply = await SendControlOperationAsync(controlRequest, ct).ConfigureAwait(false);
        EnsureApplied(reply, "FORGE_SLICE_FAILED", $"Forge slice read failed for {normalized}.");
        if (reply.ForgeSlice is not { } slice || slice.Bytes.Length != count)
            throw new CoreFailure("FORGE_SLICE_PROTOCOL", $"Forge agent returned unexpected slice size for {normalized}.");

        var lastWrite = slice.LastWriteFileTime != 0 ? slice.LastWriteFileTime : unchecked((long)slice.Offset);
        return new ForgeSliceData(slice.Bytes, checked((long)slice.Length), lastWrite);
    }

    private async Task<ControlReply> SendControlOperationAsync(ControlRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (released)
                throw new CoreFailure("FORGE_SESSION_RELEASED", "Forge agent session was already released for offline conversion.");

            var activePipe = await EnsureConnectedLockedAsync(ct).ConfigureAwait(false);
            ControlReply reply;
            try { reply = await ExchangeLockedAsync(activePipe, request, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await TrySendCancelLockedAsync(activePipe, request.RequestId).ConfigureAwait(false);
                await ResetPipeLockedAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                await ResetPipeLockedAsync().ConfigureAwait(false);
                if (ex is CoreFailure) throw;
                throw new CoreFailure("FORGE_AGENT_IO", $"Forge agent control pipe failed: {ex.Message}", ex);
            }
            if (request.Command == ControlCommands.CaptureForgeConversionInputs && reply.Ok &&
                reply.Outcome == CommandOutcomeKind.Applied &&
                reply.ConversionCapture is { ActivatedByCapture: true, CapturedForgePid: > 0, CapturedForgeCreationFileTime: > 0 } capture)
            {
                capturedForge = new(capture.CapturedForgePid, capture.CapturedForgeCreationFileTime);
                captureInstanceId = reply.Agent?.InstanceId;
            }
            return reply;
        }
        finally { gate.Release(); }
    }

    private async Task<ControlReply> ExchangeLockedAsync(NamedPipeClientStream activePipe, ControlRequest request, CancellationToken ct)
    {
        var encoded = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, Json.ControlRequest);
        await activePipe.WriteAsync(encoded, ct).ConfigureAwait(false);
        await activePipe.FlushAsync(ct).ConfigureAwait(false);

        var headerBytes = new byte[DuplexFrameHeader.Size];
        while (true)
        {
            var (kind, payload) = await ReadFrameAsync(activePipe, headerBytes, ct).ConfigureAwait(false);
            if (kind == ControlFrameKind.Push)
            {
                var push = DuplexControlProtocol.Decode(payload, Json.ControlPush);
                if (!string.IsNullOrWhiteSpace(push.ProgressStage))
                    onProgress?.Invoke(push.ProgressStage, push.ProgressFraction);
                continue;
            }
            if (kind != ControlFrameKind.Reply)
            {
                throw new CoreFailure("FORGE_AGENT_PROTOCOL", $"Unexpected frame kind '{kind}' from Forge agent.");
            }

            var reply = DuplexControlProtocol.Decode(payload, Json.ControlReply);
            if (reply.ProtocolVersion != DuplexControlProtocol.Version)
            {
                throw new CoreFailure("PROTOCOL_VERSION_UNSUPPORTED", "Forge agent returned an unsupported control protocol version.");
            }
            if (!string.Equals(reply.RequestId, request.RequestId, StringComparison.Ordinal))
                continue;
            if (reply.Outcome == CommandOutcomeKind.AcceptedPending)
                continue;
            return reply;
        }
    }

    private async Task<NamedPipeClientStream> EnsureConnectedLockedAsync(CancellationToken ct)
    {
        if (pipe is { IsConnected: true })
            return pipe;
        if (capturedForge is not null)
        {
            await ReconnectCaptureOwnerLockedAsync(ct).ConfigureAwait(false);
            return pipe!;
        }
        await ResetPipeLockedAsync().ConfigureAwait(false);

        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value
            ?? throw new CoreFailure("FORGE_AGENT_IDENTITY", "Could not resolve current Windows user SID for NexusProbe.");
        var daemonPipe = PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe;

        if (!string.IsNullOrWhiteSpace(agentPipeName) &&
            (string.IsNullOrWhiteSpace(probeExePath) || !string.Equals(agentPipeName, daemonPipe, StringComparison.OrdinalIgnoreCase)))
        {
            pipe = await TryConnectPipeAsync(agentPipeName, ExplicitPipeConnectTimeoutMs, ct).ConfigureAwait(false)
                ?? throw new CoreFailure("FORGE_AGENT_UNREACHABLE", $"Could not connect to Forge agent pipe '{agentPipeName}'.");
            return pipe;
        }

        var existing = await TryConnectPipeAsync(daemonPipe, ExistingDaemonProbeTimeoutMs, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            pipe = existing;
            ownsEphemeralProbe = false;
            return existing;
        }

        var resolvedProbe = ResolveProbeExecutablePath();
        var startInfo = new ProcessStartInfo(resolvedProbe) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("--role");
        startInfo.ArgumentList.Add(PipeNames.RoleArgument(DaemonRole.Agent));
        if (!string.IsNullOrWhiteSpace(injectorDirectory))
            startInfo.Environment["ASARNEXUS_V2_NATIVE_DIRECTORY"] = Path.GetFullPath(injectorDirectory);

        ephemeralProbe = Process.Start(startInfo)
            ?? throw new CoreFailure("FORGE_AGENT_START_FAILED", $"Failed to start NexusProbe executable: {resolvedProbe}");
        ownsEphemeralProbe = true;

        foreach (var delayMs in SpawnConnectBackoffMs)
        {
            var spawned = await TryConnectPipeAsync(daemonPipe, ExistingDaemonProbeTimeoutMs, ct).ConfigureAwait(false);
            if (spawned is not null)
            {
                pipe = spawned;
                return spawned;
            }
            if (ephemeralProbe is { HasExited: true })
            {
                var exitCode = ephemeralProbe.ExitCode;
                ephemeralProbe.Dispose();
                ephemeralProbe = null;
                ownsEphemeralProbe = false;
                if (exitCode == PipeNames.ExitCodeAlreadyRunning &&
                    await TryConnectPipeAsync(daemonPipe, ExplicitPipeConnectTimeoutMs, ct).ConfigureAwait(false) is { } raced)
                {
                    pipe = raced;
                    return raced;
                }
                throw new CoreFailure("FORGE_AGENT_START_FAILED",
                    $"NexusProbe exited with code {exitCode} before its control pipe became ready.");
            }
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        await StopEphemeralProbeLockedAsync().ConfigureAwait(false);
        throw new CoreFailure("FORGE_AGENT_UNREACHABLE", "Timed out waiting for NexusProbe agent control pipe.");
    }

    private string ResolveProbeExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(probeExePath))
        {
            var full = Path.GetFullPath(probeExePath);
            return File.Exists(full)
                ? full
                : throw new CoreFailure("FORGE_AGENT_NOT_FOUND", $"Configured NexusProbe executable does not exist: {full}");
        }

        var candidates = new List<string>();
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidates.Add(Path.Combine(baseDir, "NexusProbe.exe"));
            if (new DirectoryInfo(baseDir).Parent is { } parent)
                candidates.Add(Path.Combine(parent.FullName, "probe", "NexusProbe.exe"));
        }
        if (Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } procDir)
            candidates.Add(Path.Combine(procDir, "NexusProbe.exe"));
        if (!string.IsNullOrWhiteSpace(injectorDirectory))
            candidates.Add(Path.Combine(Path.GetFullPath(injectorDirectory), "NexusProbe.exe"));

        for (var current = new DirectoryInfo(baseDir); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "AsarNexus.slnx")))
            {
                candidates.Add(Path.Combine(current.FullName, "artifacts", "aot", "probe", "NexusProbe.exe"));
                break;
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        throw new CoreFailure("FORGE_AGENT_NOT_FOUND",
            "Could not locate NexusProbe.exe for Forge conversion capture. Supply --agent-pipe or --probe-exe.");
    }

    private static async Task<NamedPipeClientStream?> TryConnectPipeAsync(string pipeName, int timeoutMs, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        var keep = false;
        try
        {
            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            keep = true;
            return client;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (TimeoutException) { return null; }
        catch (IOException) when (!ct.IsCancellationRequested) { return null; }
        finally
        {
            if (!keep)
                await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task TrySendCancelLockedAsync(NamedPipeClientStream activePipe, string targetRequestId)
    {
        try
        {
            using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var frame = DuplexControlProtocol.Encode(ControlFrameKind.Cancel, new ControlCancel(targetRequestId), Json.ControlCancel);
            await activePipe.WriteAsync(frame, cancelTimeout.Token).ConfigureAwait(false);
            await activePipe.FlushAsync(cancelTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task TrySendShutdownLockedAsync(NamedPipeClientStream activePipe, CancellationToken ct)
    {
        try
        {
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            shutdownCts.CancelAfter(TimeSpan.FromSeconds(10));
            var requestId = NextRequestId("shutdown");
            var frame = DuplexControlProtocol.Encode(ControlFrameKind.Request, new ControlRequest(requestId, ControlCommands.Shutdown), Json.ControlRequest);
            await activePipe.WriteAsync(frame, shutdownCts.Token).ConfigureAwait(false);
            await activePipe.FlushAsync(shutdownCts.Token).ConfigureAwait(false);

            var headerBytes = new byte[DuplexFrameHeader.Size];
            while (!shutdownCts.IsCancellationRequested)
            {
                var (kind, payload) = await ReadFrameAsync(activePipe, headerBytes, shutdownCts.Token).ConfigureAwait(false);
                if (kind == ControlFrameKind.Reply &&
                    string.Equals(DuplexControlProtocol.Decode(payload, Json.ControlReply).RequestId, requestId, StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ResetPipeLockedAsync()
    {
        var existing = pipe;
        pipe = null;
        if (existing is not null)
        {
            try { await existing.DisposeAsync().ConfigureAwait(false); }
            catch (IOException) { }
        }
    }

    private async Task StopEphemeralProbeLockedAsync()
    {
        var proc = ephemeralProbe;
        var owned = ownsEphemeralProbe;
        ephemeralProbe = null;
        ownsEphemeralProbe = false;
        if (proc is null)
            return;
        try
        {
            if (owned && !proc.HasExited)
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (!proc.HasExited)
                    {
                        try { proc.Kill(entireProcessTree: false); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }
        finally { proc.Dispose(); }
    }

    private static async Task<(ControlFrameKind Kind, byte[] Payload)> ReadFrameAsync(Stream stream, byte[] headerBytes, CancellationToken ct)
    {
        try { await stream.ReadExactlyAsync(headerBytes, ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("Forge agent pipe ended unexpectedly.", ex); }
        var header = DuplexFrameHeader.Parse(headerBytes);
        var payload = new byte[header.PayloadLength];
        try { await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("Forge agent pipe ended mid-frame.", ex); }
        return (header.Kind, payload);
    }

    private static void EnsureApplied(ControlReply reply, string fallbackCode, string fallbackMessage)
    {
        if (reply.Ok && reply.Outcome == CommandOutcomeKind.Applied)
            return;
        var code = string.IsNullOrWhiteSpace(reply.Error?.Code) ? fallbackCode : reply.Error.Code;
        var message = string.IsNullOrWhiteSpace(reply.Error?.Message) ? fallbackMessage : reply.Error.Message;
        if (!string.IsNullOrWhiteSpace(reply.Error?.Detail))
            message = $"{message} ({reply.Error.Detail})";
        throw new CoreFailure(code, message);
    }

    private string NextRequestId(string prefix) =>
        $"{prefix}-{Interlocked.Increment(ref requestSequence)}-{Guid.NewGuid():N}";
}
