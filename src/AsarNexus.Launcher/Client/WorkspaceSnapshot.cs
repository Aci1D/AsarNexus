using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;

namespace AsarNexus.Launcher.Client;

public enum ChannelLinkState { Detached, Starting, Connected, Reconnecting, Faulted }

public sealed record WorkspaceSnapshot(
    ChannelLinkState AgentLink,
    AgentSnapshot? Agent,
    ChannelLinkState HostLink,
    HostSnapshot? Host,
    bool HasInFlightCommand,
    string? PendingIncomingInviteUri,
    ControlError? BannerError);

internal sealed class SnapshotRevisionGuard
{
    public string? InstanceId { get; private set; }
    private ulong maxAppliedRevision;
    public long DroppedStaleSnapshots { get; private set; }

    // Only the first frame of a new physical connection may change the instance.
    public void Bind(string instanceId)
    {
        if (instanceId == InstanceId)
            return;

        InstanceId = instanceId;
        maxAppliedRevision = 0;
    }

    public bool TryApply(string instanceId, ulong revision)
    {
        if (instanceId != InstanceId || revision <= maxAppliedRevision)
        {
            ++DroppedStaleSnapshots;
            return false;
        }
        maxAppliedRevision = revision;
        return true;
    }
}

public enum CloseChoice { Detach, StopServices, Cancel }
public enum CloseAction { ExitDetached, Ask, StopAndExitAfterCleanup, KeepOpen }

public static class ClosePolicyEvaluator
{
    public static CloseAction Evaluate(WorkspaceSnapshot snapshot, CloseChoice? choice = null)
    {
        if (choice == CloseChoice.Cancel)
            return CloseAction.KeepOpen;
        var hasActivity = snapshot.Host is { CleanupInProgress: true } or { ActiveInviteUri: not null } or
                { Room: { Phase: not CoopRoomPhase.Stopped } } or
                { Phase: "RoomOpen" or "Hosting" or "StartingMatch" or "MatchActive" or "InGame" } ||
            snapshot.Agent is { CleanupInProgress: true } or
                { OperationActive: true } or { ForgeState: ForgeRuntimeState.AttachingOrBootstrapping } or
                { JoinedRoom: { Phase: not CoopRoomPhase.Stopped } } or
                { Phase: "InGame" or "MatchActive" or "ArmingHandoff" or "InDedicatedMatch" };

        if (!hasActivity)
            return CloseAction.ExitDetached;

        return choice switch
        {
            CloseChoice.Detach => CloseAction.ExitDetached,
            CloseChoice.StopServices => CloseAction.StopAndExitAfterCleanup,
            _ => CloseAction.Ask
        };
    }
}
