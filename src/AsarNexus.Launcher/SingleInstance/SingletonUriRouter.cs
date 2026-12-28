using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using Microsoft.Win32;

namespace AsarNexus.Launcher.SingleInstance;

internal sealed class SingletonUriRouter(PipeNames names, TimeProvider? clock = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(3);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<CoopInvite, long> delivered = new();

    public static string? Preflight(string[] args, DateTimeOffset now)
    {
        if (args.Length == 0)
            return null;
        var uri = args switch
        {
            ["--invite", var value] => value,
            [var value] => value,
            _ => throw new CoopInviteWireException("INVITE_ARGUMENTS_INVALID")
        };
        CoopInviteWire.ParseInviteUri(uri, now);
        return uri;
    }

    public bool ShouldDeliver(string? inviteUri)
    {
        if (inviteUri is null)
            return true;
        var invite = CoopInviteWire.ParseInviteUri(inviteUri, time.GetUtcNow());
        var now = time.GetTimestamp();
        foreach (var expired in delivered.Where(entry => time.GetElapsedTime(entry.Value, now) >= DeliveryTimeout).ToArray())
            delivered.Remove(expired.Key);
        return delivered.TryAdd(invite, now);
    }

    public async Task<bool> ForwardAsync(string? inviteUri, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DeliveryTimeout);
        await using var client = new NamedPipeClientStream(".", names.Pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var bytes = inviteUri is null ? [] : Utf8.GetBytes(inviteUri);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await client.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            if (bytes.Length != 0)
                await client.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
            await client.ReadExactlyAsync(header.AsMemory(0, 1), deadline.Token).ConfigureAwait(false);
            return header[0] == 1;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
    }

    public async Task ListenAsync(string? startupInvite, Action<string?> deliver, CancellationToken ct)
    {
        if (startupInvite is not null)
        {
            try
            {
                if (ShouldDeliver(startupInvite))
                    deliver(startupInvite);
            }
            catch (CoopInviteWireException)
            {
                deliver(startupInvite);
            }
        }

        while (!ct.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(names.Pipe, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(DeliveryTimeout);
            try
            {
                var header = new byte[4];
                await server.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 0 or > CoopInviteWire.MaxUriBytes)
                    throw new CoopInviteWireException("INVITE_URI_TOO_LONG");
                string? inviteUri = null;
                if (length > 0)
                {
                    var bytes = new byte[length];
                    await server.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
                    inviteUri = Utf8.GetString(bytes);
                }
                if (ShouldDeliver(inviteUri))
                    deliver(inviteUri);
                await server.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CoopInviteWireException or DecoderFallbackException)
            {
                try { await server.WriteAsync(new byte[] { 0 }, deadline.Token).ConfigureAwait(false); }
                catch (IOException) { }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    public static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    [SupportedOSPlatform("windows")]
    public static void RegisterProtocol(string executable, bool replaceExisting)
    {
        var command = $"\"{executable}\" --invite \"%1\"";
        using var scheme = Registry.CurrentUser.CreateSubKey(@"Software\Classes\asarnexus");
        using var open = scheme.CreateSubKey(@"shell\open\command");
        var current = open.GetValue(null) as string;
        if (current is not null && !StringComparer.OrdinalIgnoreCase.Equals(current, command) && !replaceExisting)
            return;
        if (scheme.GetValue(null) as string != "URL:AsarNexus Invite")
            scheme.SetValue(null, "URL:AsarNexus Invite");
        if (scheme.GetValue("URL Protocol") is null)
            scheme.SetValue("URL Protocol", "");
        if (current != command)
            open.SetValue(null, command);
    }
}
