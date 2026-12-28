using System.Security.Cryptography;

namespace AsarNexus.Contracts.Networking;

public enum PeerOriginKind
{
    LocalControlStaged = 0,
    VerifiedLocalProcess = 1,
    AuthenticatedRemotePeer = 2,
}

public readonly record struct ForgeProcessIdentity(int Pid, long CreationFileTime, ulong Xuid)
{
    public bool IsValid => Pid > 0 && CreationFileTime > 0 && Xuid != 0;
}

public sealed class LocalBootstrapSecret
{
    private const string Prefix = "local-";
    private readonly byte[] bytes;

    private LocalBootstrapSecret(byte[] bytes) => this.bytes = bytes;

    public static LocalBootstrapSecret FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 32)
            throw new ArgumentException("Local bootstrap requires 32 bytes.", nameof(bytes));
        return new LocalBootstrapSecret(bytes.ToArray());
    }

    public static LocalBootstrapSecret? Parse(string? protectedValue) =>
        protectedValue is { Length: 70 } && protectedValue.StartsWith(Prefix, StringComparison.Ordinal) &&
        CoopInviteWire.IsLowerHex(protectedValue[Prefix.Length..])
            ? new LocalBootstrapSecret(Convert.FromHexString(protectedValue.AsSpan(Prefix.Length)))
            : null;

    public string ExportForLocalControl() => Prefix + Convert.ToHexStringLower(bytes);

    public bool Matches(LocalBootstrapSecret other) => CryptographicOperations.FixedTimeEquals(bytes, other.bytes);

    public void Clear() => CryptographicOperations.ZeroMemory(bytes);
}

public readonly record struct CoopPeerRoute
{
    public CoopPeerRoute(PeerOriginKind origin, EndpointTarget gameEndpoint)
    {
        if (origin == PeerOriginKind.LocalControlStaged)
            throw new ArgumentException("Staged local control connections cannot issue a peer handoff route.", nameof(origin));
        if (!Enum.IsDefined(origin))
            throw new ArgumentOutOfRangeException(nameof(origin));
        Origin = origin;
        GameEndpoint = gameEndpoint;
    }

    public PeerOriginKind Origin { get; }
    public EndpointTarget GameEndpoint { get; }

    public static CoopPeerRoute ForAuthenticatedInvite(EndpointTarget advertisedUdp) =>
        new(PeerOriginKind.AuthenticatedRemotePeer, advertisedUdp);
}
