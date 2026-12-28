using System.Security.Cryptography;
using AsarNexus.Contracts.Networking;

namespace AsarNexus.Probe.Core.Control;

// Owned by the room authority's event loop. Stage redemption anchors a single
// loopback control connection without requiring Forge to be running yet; live
// process elevation later verifies the registered process on that same connection.
internal sealed class LocalBootstrapGrant
{
    private LocalBootstrapSecret? secret;
    private bool stageConsumed;
    private Guid boundConnectionId;
    private ulong? boundLeaderXuid;

    public LocalBootstrapGrant()
    {
        secret = LocalBootstrapSecret.FromBytes(RandomNumberGenerator.GetBytes(32));
    }

    public string ExportForLocalControl() =>
        secret?.ExportForLocalControl() ?? throw new InvalidOperationException("The one-time bootstrap secret has already been consumed.");

    public bool TryRedeemStage(LocalBootstrapSecret candidate, Guid connectionId, bool isLoopback)
    {
        if (stageConsumed || secret is null || candidate is null || connectionId == Guid.Empty || !isLoopback ||
            !secret.Matches(candidate))
            return false;

        stageConsumed = true;
        boundConnectionId = connectionId;
        secret.Clear();
        secret = null;
        return true;
    }

    public bool TryTransferLoopbackConnection(Guid newConnectionId, bool isLoopback)
    {
        if (!stageConsumed || !isLoopback || newConnectionId == Guid.Empty)
            return false;

        boundConnectionId = newConnectionId;
        return true;
    }

    public CoopPeerRoute? TryBindLiveProcess(
        Guid connectionId, ForgeProcessIdentity registered, ForgeProcessIdentity? verifiedLive,
        bool isLoopback, EndpointTarget localDs)
    {
        if (!stageConsumed || !isLoopback || connectionId == Guid.Empty || connectionId != boundConnectionId ||
            !registered.IsValid || verifiedLive != registered)
            return null;

        if (boundLeaderXuid is { } leaderXuid && registered.Xuid != leaderXuid)
            return null;

        boundLeaderXuid ??= registered.Xuid;
        return new CoopPeerRoute(PeerOriginKind.VerifiedLocalProcess, localDs);
    }
}
