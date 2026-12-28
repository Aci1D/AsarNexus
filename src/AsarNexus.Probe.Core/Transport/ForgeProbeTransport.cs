using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AsarNexus.Probe.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Transport;

internal sealed class ProbeFrame
{
    internal const int Size = 67624, DataOffset = 2088, DataCapacity = 65536;
    private const uint Magic = 0x50525341, Version = 1;
    internal byte[] Bytes { get; }

    internal ProbeFrame(uint opcode)
    {
        Bytes = new byte[Size];
        Put(0, Magic);
        Put(4, Version);
        Put(8, opcode);
    }

    internal ProbeFrame(byte[] bytes, uint opcode)
    {
        Bytes = bytes;
        if (bytes.Length != Size || Get(0) != Magic || Get(4) != Version || Opcode != opcode)
            throw new InvalidDataException("Forge returned a mismatched probe frame.");
    }

    internal uint Opcode => Get(8);
    internal uint Error => Get(12);
    internal uint Requested { get => Get(32); set => Put(32, value); }
    internal uint Returned => Get(36);
    internal ulong Offset
    {
        get => BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(16));
        set => BinaryPrimitives.WriteUInt64LittleEndian(Bytes.AsSpan(16), value);
    }
    internal ulong Length
    {
        get => BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(24));
        set => BinaryPrimitives.WriteUInt64LittleEndian(Bytes.AsSpan(24), value);
    }
    internal Span<byte> Data => Bytes.AsSpan(DataOffset);
    internal ReadOnlySpan<byte> Payload => Returned <= DataCapacity
        ? Data[..(int)Returned] : throw new InvalidDataException("Forge's returned payload exceeds the probe frame.");

    internal void SetRelative(string relative)
    {
        if (relative.Length >= 1024 || relative.Contains('\0'))
            throw new ArgumentException("Invalid probe relative path.", nameof(relative));
        Bytes.AsSpan(40, 2048).Clear();
        Encoding.Unicode.GetBytes(relative, Bytes.AsSpan(40, 2048));
    }

    internal void SetPayload(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > DataCapacity)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        bytes.CopyTo(Data);
        Requested = (uint)bytes.Length;
    }

    private uint Get(int at) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(at));
    private void Put(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(at), value);
}

internal sealed class ForgeSuspendedException() : IOException("Forge has been suspended by Windows.");

internal sealed partial class ForgeProbeTransport : IAsyncDisposable
{
    internal const uint EnvelopeMagic = 0x4e505242, EnvelopeVersion = 1;
    internal const int EnvelopeSize = 16;

    private readonly Stream stream;
    private readonly Func<SafeFileHandle, nint> duplicate;
    private readonly Action<nint> release;
    private readonly Func<CancellationToken, Task<bool>> inspectSuspended;
    private readonly Func<CancellationToken, Task>? resumeSuspended;
    private readonly Func<bool> hasExited;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly ConcurrentDictionary<ulong, nint> pendingHandles = new();
    private readonly object leases = new();
    private Task<ProbeFrame>? inFlight;
    private ulong nextRequestId, lobbyLease, gameSessionLease;
    private readonly CancellationTokenSource connectionLifetime = new();
    private TaskCompletionSource? disposal;

    // The four callbacks are the process and stream ownership boundary. Tests
    // use the same frame and lifetime path without a Forge process.
    internal ForgeProbeTransport(Stream stream, Func<SafeFileHandle, nint> duplicate, Action<nint> release,
        Func<CancellationToken, Task<bool>> inspectSuspended, Func<bool> hasExited,
        Func<CancellationToken, Task>? resumeSuspended = null)
    {
        this.stream = stream;
        this.duplicate = duplicate;
        this.release = release;
        this.inspectSuspended = inspectSuspended;
        this.hasExited = hasExited;
        this.resumeSuspended = resumeSuspended;
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<ForgeProbeTransport> AttachAsync(WindowsPackages.ForgeProcess forge,
        ProbeStager.StagedProbe staged, SecurityIdentifier forgeSid, CancellationToken cancellationToken)
    {
        var name = FormattableString.Invariant($"asarnexus-probe-{forge.Pid}-{forge.CreationFileTime}");
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new(forgeSid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        var pipe = CreateLocalProbePipe(name, security);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            await ProbeStager.InjectAndStartPipeAsync(staged, forge, name, deadline.Token).ConfigureAwait(false);
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != (uint)forge.Pid)
                throw new ForgeOperationException("FORGE_PROBE_PIPE_IDENTITY", "The probe pipe client is not the verified Forge process.");

            return new(pipe, file => DuplicateInto(forge.Handle, file), remote => ReleaseFrom(forge.Handle, remote),
                token => InspectSuspendedAsync(staged.Injector, token), () => HasExited(forge.Handle),
                async token =>
                {
                    var (exit, _) = await WindowsPackages.RunInjectorAsync(staged.Injector, ["--resume-forge"], token)
                        .ConfigureAwait(false);
                    if (exit != 0)
                        throw new ForgeOperationException("CAMPAIGN_FORGE_SUSPENDED", "InjectorHost could not resume Forge.");
                });
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal int PendingHandleCount => pendingHandles.Count;
    internal bool ProcessHasExited => hasExited();
    internal bool IsFaulted => Volatile.Read(ref inFlight)?.IsFaulted == true;

    internal async Task ResumeSuspendedAsync(CancellationToken ct)
    {
        if (ProcessHasExited || resumeSuspended is null)
            throw new ForgeOperationException("CAMPAIGN_FORGE_SUSPENDED", "The attached Forge process could not be resumed.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try { await resumeSuspended(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ForgeOperationException("CAMPAIGN_FORGE_SUSPENDED", "Timed out resuming Forge.", ex);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static unsafe NamedPipeServerStream CreateLocalProbePipe(string name, PipeSecurity security)
    {
        const uint duplexFirstOverlapped = 0x00000003 | 0x00080000 | 0x40000000;
        const uint rejectRemoteClients = 0x00000008;
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        fixed (byte* pointer = descriptor)
        {
            var attributes = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Descriptor = pointer };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, duplexFirstOverlapped, rejectRemoteClients, 1,
                ProbeFrame.Size, ProbeFrame.Size, 0, &attributes);
            try
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
                return new(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SecurityAttributes
    {
        internal uint Length;
        internal byte* Descriptor;
        internal int Inherit;
    }

    internal async Task<ProbeFrame> ExchangeAsync(ProbeFrame frame, TimeSpan timeout, CancellationToken cancellationToken,
        SafeFileHandle? file = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposal) is not null, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await serial.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposal) is not null, this);
                // A timed-out transaction still owns the physical pipe and its
                // remote handle. Drain its response before sending new bytes.
                if (inFlight is { } preceding)
                    _ = await preceding.WaitAsync(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                var id = checked(++nextRequestId);
                var wire = new byte[EnvelopeSize + ProbeFrame.Size];
                frame.Bytes.CopyTo(wire, EnvelopeSize);
                BinaryPrimitives.WriteUInt32LittleEndian(wire, EnvelopeMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(4), EnvelopeVersion);
                BinaryPrimitives.WriteUInt64LittleEndian(wire.AsSpan(8), id);
                if (file is not null)
                {
                    var remote = duplicate(file);
                    pendingHandles[id] = remote;
                    BinaryPrimitives.WriteUInt64LittleEndian(wire.AsSpan(EnvelopeSize + ProbeFrame.DataOffset), (ulong)remote);
                }
                inFlight = SendAndReadAsync(wire, id, frame.Opcode);
                var result = await inFlight.WaitAsync(deadline.Token).ConfigureAwait(false);
                if (result.Error is 1293 or 700 && await DetectSuspensionAsync(cancellationToken).ConfigureAwait(false))
                    throw new ForgeSuspendedException();
                return result;
            }
            finally { serial.Release(); }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref disposal) is not null && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(ForgeProbeTransport));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (await DetectSuspensionAsync(cancellationToken).ConfigureAwait(false))
                throw new ForgeSuspendedException();
            throw new TimeoutException($"Forge probe op {frame.Opcode} did not respond in time.");
        }
    }

    private async Task<ProbeFrame> SendAndReadAsync(byte[] wire, ulong id, uint opcode)
    {
        var written = false;
        try
        {
            // Caller timeout and cancellation only cancel the managed wait.
            var ct = connectionLifetime.Token;
            await stream.WriteAsync(wire, ct).ConfigureAwait(false);
            written = true;
            var header = new byte[EnvelopeSize];
            while (true)
            {
                await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                var replyId = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != EnvelopeMagic ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != EnvelopeVersion || replyId == 0 || replyId > id)
                    throw new InvalidDataException("Forge returned a mismatched probe envelope.");
                var data = new byte[ProbeFrame.Size];
                await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                if (replyId < id) continue;
                try
                {
                    return new ProbeFrame(data, opcode);
                }
                finally
                {
                    if (pendingHandles.TryRemove(id, out var remote)) release(remote);
                }
            }
        }
        catch when (!written && !connectionLifetime.IsCancellationRequested)
        {
            if (pendingHandles.TryRemove(id, out var remote)) release(remote);
            throw;
        }
    }

    private async Task<bool> DetectSuspensionAsync(CancellationToken cancellationToken)
    {
        if (hasExited()) return false;
        using var inspection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        inspection.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await inspectSuspended(inspection.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is IOException or ForgeOperationException or Win32Exception) { return false; }
    }

    internal void ConfirmProcessExit()
    {
        // Once the exact process exits, Windows owns reclamation of all its
        // handles. Never duplicate-close a handle value via a reused PID.
        if (hasExited()) pendingHandles.Clear();
    }

    internal ulong NextGrantLease(bool gameSession)
    {
        lock (leases) return gameSession ? checked(++gameSessionLease) : checked(++lobbyLease);
    }

    internal void ObserveGrantLease(bool gameSession, ulong highWater)
    {
        lock (leases)
        {
            if (gameSession) gameSessionLease = Math.Max(gameSessionLease, highWater);
            else lobbyLease = Math.Max(lobbyLease, highWater);
        }
    }

    public ValueTask DisposeAsync()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref disposal, closing, null);
        if (existing is not null) return new(existing.Task);
        _ = CloseAsync(closing);
        return new(closing.Task);
    }

    private async Task CloseAsync(TaskCompletionSource closing)
    {
        try
        {
            await connectionLifetime.CancelAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            await serial.WaitAsync().ConfigureAwait(false);
            try
            {
                if (inFlight is { } transaction)
                {
                    try { _ = await transaction.ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidDataException or OperationCanceledException) { }
                }
                ConfirmProcessExit();
            }
            finally
            {
                serial.Release();
                connectionLifetime.Dispose();
            }
            closing.TrySetResult();
        }
        catch (Exception ex) { closing.TrySetException(ex); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<bool> InspectSuspendedAsync(string injector, CancellationToken cancellationToken)
    {
        var (exit, state) = await WindowsPackages.RunInjectorAsync(injector, ["--inspect-forge-state"], cancellationToken)
            .ConfigureAwait(false);
        return exit == 0 && state.TryGetProperty("state", out var result) && result.TryGetInt32(out var value) && value is 2 or 3;
    }

    private static bool HasExited(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == 0;

    private static nint DuplicateInto(SafeProcessHandle forge, SafeFileHandle file)
    {
        const uint genericRead = 0x80000000;
        var current = GetCurrentProcess();
        var added = false;
        try
        {
            file.DangerousAddRef(ref added);
            if (!DuplicateHandleToProcess(current, file.DangerousGetHandle(), forge, out var remote, genericRead, false, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return remote;
        }
        finally { if (added) file.DangerousRelease(); }
    }

    private static void ReleaseFrom(SafeProcessHandle forge, nint handle)
    {
        const uint closeSourceAndKeepAccess = 3;
        _ = DuplicateHandleFromProcess(forge, handle, GetCurrentProcess(), out var local, 0, false, closeSourceAndKeepAccess);
        local.Dispose();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
        uint instances, uint outputBytes, uint inputBytes, uint timeout, SecurityAttributes* security);
    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandleToProcess(nint source, nint handle, SafeProcessHandle target,
        out nint copy, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandleFromProcess(SafeProcessHandle source, nint handle, nint target,
        out SafeFileHandle copy, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
