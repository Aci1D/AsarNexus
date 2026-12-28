using System.Net.Sockets;

namespace AsarNexus.Probe.Core.Networking;

internal static class PeerDisconnectFormatting
{
    internal static string FormatExceptionReason(Exception ex)
    {
        if (ex is IOException && ex.Message is "PEER_INACTIVITY_TIMEOUT" or "PEER_WRITE_TIMEOUT" or "PEER_FRAME_LENGTH_INVALID")
            return ex.Message;

        return (ex as SocketException ?? ex.InnerException as SocketException) is { } socketError
            ? $"SocketError:{socketError.SocketErrorCode}"
            : ex.GetType().Name;
    }
}
