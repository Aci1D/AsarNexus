using AsarNexus.Contracts.Control;
using AsarNexus.Launcher.Localization;

namespace AsarNexus.Launcher.Client;

/// <summary>One-click remediation kind paired with a mapped backend error.</summary>
public enum ErrorSuggestedActionKind
{
    None = 0,
    OpenResources = 1,
    ViewCoopRoom = 2,
    ReviewNetworkSettings = 3,
    RetryLater = 4,
    OpenDiagnostics = 5,
    CopyErrorCode = 6,
}

/// <summary>
/// Structured three-part error presentation: human title/summary, untouched raw backend code &amp; detail,
/// and optional one-click remediation action.
/// </summary>
public sealed record MappedErrorPresentation(
    string Title,
    string Summary,
    string RawCode,
    string? Detail,
    ErrorSuggestedActionKind SuggestedActionKind,
    string? ActionLabelKey)
{
    public string FormatMessage(Loc localization) => string.IsNullOrWhiteSpace(Summary)
        ? Title
        : localization.Format("Format.Reason", Title, Summary);
}

/// <summary>
/// Single-point error mapper translating backend <see cref="ControlError"/> values into accurate,
/// user-facing guidance (H1–H16) while preserving raw codes and details for diagnostics.
/// </summary>
public static class ErrorMapper
{
    public static MappedErrorPresentation Map(ControlError error, Loc? localization = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        return Map(error.Code, error.Message, error.Detail, localization);
    }

    public static MappedErrorPresentation Map(
        string? rawCode,
        string? rawMessage,
        string? detail = null,
        Loc? localization = null)
    {
        var loc = localization ?? Loc.Instance;
        var code = string.IsNullOrWhiteSpace(rawCode) ? "UNKNOWN_ERROR" : rawCode.Trim();
        var rawDetail = !string.IsNullOrWhiteSpace(detail)
            ? detail.Trim()
            : string.IsNullOrWhiteSpace(rawMessage) ? null : rawMessage.Trim();

        if (code.Equals("FORGE_PROBE_RESTART_REQUIRED", StringComparison.OrdinalIgnoreCase))
            return new MappedErrorPresentation(loc["Error.ForgeProbeRestart.Title"], loc["Error.ForgeProbeRestart.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, ActionLabelKey: null);

        // Exact causes precede broad domain mappings.
        MappedErrorPresentation Exact(string key, ErrorSuggestedActionKind action = ErrorSuggestedActionKind.None,
            string? actionLabel = null) => new(loc[key + ".Title"], loc[key + ".Hint"], code, rawDetail, action, actionLabel);

        var normalized = code.ToUpperInvariant();
        if (normalized is "CACHE_NEEDS_SPACE" or "AUDIO_CACHE_SPACE" or "NATIVE_CACHE_SPACE" or "INSUFFICIENT_DISK_SPACE")
            return Exact("Error.DiskSpace", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "CACHE_BUSY" or "CACHE_IN_USE")
            return Exact("Error.CacheInUse");
        if (normalized is "FORGE_CACHE_ALREADY_BOUND")
            return Exact("Error.CacheAlreadyBound");
        if (normalized is "CACHE_REPLACE_REQUIRED")
            return Exact("Error.PcReplaceRequired");
        if (normalized is "CACHE_NOT_EMPTY")
            return Exact("Error.OutputNotEmpty", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "DS_OUTPUT_NOT_MANAGED")
            return Exact("Error.OutputNotManaged", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "CACHE_OVERLAPS_SOURCE" or "CACHE_OVERLAPS_FORGE" or "CACHE_INSIDE_PACKAGE" or "DS_RUNTIME_OUTPUT_OVERLAP")
            return Exact("Error.OutputOverlap", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "CACHE_REPARSE_POINT" or "DS_REPARSE_POINT_DETECTED")
            return Exact("Error.ReparsePoint", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "DS_PROGRAM_SOURCE_MISSING" or "DS_PROGRAM_SOURCE_INVALID")
            return Exact("Error.DsSourceMissing", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "LOCALDS_PACKAGE_UNAVAILABLE")
            return Exact("Error.DsStoreUnavailable", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        if (normalized is "DS_LIVENESS_STALLED")
            return Exact("Error.DsMatchStalled", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "DS_TRANSITION_TIMEOUT" or "DS_MISSION_ADVANCE_TIMEOUT")
            return Exact("Error.DsMatchTransitionTimeout", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "DS_PROGRESS_REGRESSED" or "DS_GSG_CHANGED" or "DS_REPORT_PIPE_FAULT" or "DS_STATE_PIPE_FAULT" or "DS_STATE_EVENT_INVALID" or "DS_SESSION_FAULT" or "DS_EXITED_UNEXPECTEDLY")
            return Exact("Error.DsMatchInterrupted", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_CODE_VERSION_UNSUPPORTED")
            return Exact("Error.VlanCodeVersion");
        if (normalized is "DS_PHYSICAL_INDEPENDENCE_FAILED")
            return Exact("Error.DsIndependence", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "UDP_PROBE_TIMEOUT")
            return Exact("Error.UdpTimeout", ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        if (normalized is "UDP_SERVER_RECEIPT_MISSING")
            return Exact("Error.UdpReceipt", ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        if (normalized is "CLIENT_UDP_RELAY_PORT_IN_USE")
            return Exact("Error.UdpRelayPort", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "TLS_FINGERPRINT_MISMATCH")
            return Exact("Error.TlsFingerprintMismatch");
        if (normalized is "TLS_FINGERPRINT_INVALID")
            return Exact("Error.TlsFingerprintInvalid");
        if (normalized is "TLS_HANDSHAKE_FAILED" or "TLS_HANDSHAKE_TIMEOUT")
            return Exact("Error.TlsHandshake", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "COOP_MATCH_ACTIVE")
            return Exact("Error.CoopMatchActive");
        if (normalized is "FORGE_IDENTITY_NOT_SIGNED_IN")
            return Exact("Error.XboxSignInRequired");
        if (normalized is "FORGE_LOOPBACK_EXEMPTION_REQUIRED")
            return Exact("Error.LoopbackRequired", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "FORGE_APP_CONTAINER_SID")
            return Exact("Error.AppContainerSid", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "ROOM_FULL")
            return Exact("Error.RoomFull");
        if (normalized is "COOP_KICKED" or "KICKED_BY_HOST" or "KICKED_BY_LEADER")
            return Exact("Error.KickedFromRoom");
        if (normalized is "MEMBER_KICKED_BLACKLISTED")
            return Exact("Error.MemberBlacklisted");
        if (normalized is "DS_PROBE_MISSING" or "DS_INJECTOR_MISSING")
            return Exact("Error.DsComponentMissing", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_RUNTIME_MISSING")
            return Exact("Error.VlanRuntimeMissing", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_RUNTIME_HASH_MISMATCH")
            return Exact("Error.VlanRuntimeCorrupt", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_CODE_INVALID" or "VLAN_CODE_TOO_LONG" or "VLAN_CODE_PEER_INVALID" or "VLAN_CODE_PORT_INVALID")
            return Exact("Error.VlanCodeInvalid");
        if (normalized is "VLAN_LOCAL_PORT_IN_USE")
            return Exact("Error.VlanPortInUse", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_RELAY_INVALID" or "VLAN_RELAY_REQUIRED")
            return Exact("Error.VlanRelayInvalid");
        if (normalized is "VLAN_RELAY_UNREACHABLE")
            return Exact("Error.VlanRelayUnreachable", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_HOST_UNREACHABLE")
            return Exact("Error.VlanHostUnreachable", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        if (normalized is "VLAN_CORE_START_FAILED" or "VLAN_CORE_START_TIMEOUT" or "VLAN_CORE_EXITED" or "VLAN_START_FAILED" or "VLAN_NOT_HOSTING" or "VLAN_PORT_INVALID" or "VLAN_VIRTUAL_IP_INVALID")
            return Exact("Error.VlanCoreFailed", ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");

        // H1: Only identified cache read / integrity failures use the corruption message.
        if (code.Equals("CACHE_NOT_READY", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("CACHE_OWNER_MISSING", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("CACHE_PATH_MISSING", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.CacheNotReady.Title"], loc["Error.CacheNotReady.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        }

        if (normalized is "CACHE_FORMAT_UNSUPPORTED")
            return Exact("Error.CacheVersionUnsupported", ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");

        if (normalized is "CACHE_IO_CORRUPT" or "CACHE_DAMAGED" or "CACHE_READ_FAILED" or
            "CACHE_HASH_INVALID" or "CACHE_HASH_MISMATCH" or "CACHE_SIZE_CHANGED" or
            "CACHE_INDEX_INVALID" or "CACHE_MAPPING_INVALID" or "CACHE_PAYLOAD_MISSING" or "CACHE_FORMAT_INVALID")
        {
            return new MappedErrorPresentation(
                loc["Error.CacheCorrupt.Title"], loc["Error.CacheCorrupt.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        }

        // H2: DS runtime / boot acceptance in use -> safe jump to Co-op room (never destructive auto-close)
        if (code.Equals("DS_RUNTIME_IN_USE", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("DS_RUNTIME_LOCK_CONFLICT", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("DS_BOOT_ACCEPTANCE_BUSY", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.DsInUse.Title"], loc["Error.DsInUse.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.ViewCoopRoom, "Error.DsInUse.Action");
        }

        // H3: Server runtime / program source / early-init failures
        if (IsDsSourceOrLaunchFailureCode(code) ||
            normalized is "DS_X1_SOURCE_ACL_MISSING" or "DS_BOOT_TIMEOUT" or "DS_STARTUP_TIMEOUT" or "DS_EXITED_UNEXPECTEDLY")
        {
            return new MappedErrorPresentation(
                loc["Error.DsSourceOrLaunch.Title"], rawDetail ?? loc["Error.DsSourceOrLaunch.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        if (code.Equals("DS_OUTPUT_REPLACE_REQUIRED", StringComparison.OrdinalIgnoreCase))
            return new MappedErrorPresentation(loc["Error.DsReplaceRequired.Title"], loc["Error.DsReplaceRequired.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, ActionLabelKey: null);

        if (IsDsRuntimeInvalidCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.DsRuntimeInvalid.Title"], loc["Error.DsRuntimeInvalid.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        }

        // H4: Split listen address/port, UDP unreachable, host connect failure, and endpoint format
        if (IsListenErrorCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.ListenInvalid.Title"], loc["Error.ListenInvalid.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        }

        if (IsUdpErrorCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.UdpUnreachable.Title"], loc["Error.UdpUnreachable.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        }

        if (IsConnectHostErrorCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.ConnectHostFailed.Title"], loc["Error.ConnectHostFailed.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        }

        if (IsEndpointFormatCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.InvalidEndpoint.Title"], loc["Error.InvalidEndpoint.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.ReviewNetworkSettings, "Error.ReviewNetwork.Action");
        }

        // H5: Cleanup in progress
        if (code.Equals("CLEANUP_IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.CleanupInProgress.Title"], loc["Error.CleanupInProgress.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.RetryLater, null);
        }

        // H6: Split match in progress / admission closed vs leader lobby / frontend readiness
        if (code.Equals("MATCH_IN_PROGRESS", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("MATCH_IN_PROGRESS_NO_DROP_IN", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.MatchInProgress.Title"], loc["Error.MatchInProgress.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, null);
        }

        if (code.Equals("LEADER_LOBBY_NOT_READY", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.LeaderLobbyNotReady.Title"], loc["Error.LeaderLobbyNotReady.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, null);
        }

        if (code.Equals("FRONTEND_NOT_READY_FOR_COOP", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.FrontendNotReady.Title"], loc["Error.FrontendNotReady.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, null);
        }

        // H7: Connection lost
        if (IsConnectionLostCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.ConnectionLost.Title"], loc["Error.ConnectionLost.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        // H8: Shutdown unconfirmed
        if (code.Equals("SHUTDOWN_UNCONFIRMED", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.ShutdownUnconfirmed.Title"], loc["Error.ShutdownUnconfirmed.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        // H9: Path error
        if (IsPathErrorCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.PathInvalid.Title"], loc["Error.PathInvalid.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenResources, "Error.CacheNotReady.Action");
        }

        // H10: Cancelled
        if (IsCancelledCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.Cancelled.Title"], loc["Error.Cancelled.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.None, null);
        }

        // H11: Split cleanup/shutdown timeout vs ordinary timeout
        if (IsCleanupTimeoutCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.CleanupTimeout.Title"], loc["Error.CleanupTimeout.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        if (IsTimeoutCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.Timeout.Title"], loc["Error.Timeout.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        // H12: Forge running
        if (IsForgeRunningCode(code))
        {
            return new MappedErrorPresentation(
                loc["Error.ForgeRunning.Title"], loc["Launch.Wgs.ForgeRunningHint"],
                code, rawDetail, ErrorSuggestedActionKind.None, null);
        }

        // H13: Invite invalid
        if (code.StartsWith("INVITE_", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.InviteInvalid.Title"], loc["Error.InviteInvalid.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.CopyErrorCode, "Error.CopyCode");
        }

        // H14: Worker not found
        if (code.Equals("WORKER_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.WorkerNotFound.Title"], loc["Error.WorkerNotFound.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
        }

        // H15: Worker busy
        if (code.Equals("WORKER_BUSY", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedErrorPresentation(
                loc["Error.WorkerBusy.Title"], loc["Error.WorkerBusy.Hint"],
                code, rawDetail, ErrorSuggestedActionKind.RetryLater, null);
        }

        // H16: Clean primary summary without raw exception dump; preserve raw code & detail for diagnostics
        return new MappedErrorPresentation(
            loc["Error.Generic.Title"], loc["Error.Generic.Hint"],
            code, rawDetail, ErrorSuggestedActionKind.OpenDiagnostics, "Error.OpenDiagnostics.Action");
    }

    private static bool IsDsSourceOrLaunchFailureCode(string code) =>
        code.Equals("LOCALDS_SOURCE_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_SOURCE_AMBIGUOUS", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_IMAGE_PROFILE_MISMATCH", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_EARLY_INIT_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_VFS_CONFIG_INVALID", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_PROCESS_EXITED_DURING_BOOT", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_PACKAGE_UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_IMAGE_MISSING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_ACTIVATE_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LOCALDS_OPEN_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_LAUNCH_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_EARLY_INIT_FAILED", StringComparison.OrdinalIgnoreCase);

    private static bool IsDsRuntimeInvalidCode(string code) =>
        code.Equals("DS_RUNTIME_MANIFEST_INVALID", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_AMBIGUOUS_MANIFEST", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_ARTIFACT_KIND_MISMATCH", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_NOT_READY", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_NOT_CONFIGURED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_MANIFEST_MISSING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_X1_MISSING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_X1_FILE_MISSING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("DS_RUNTIME_X1_SIZE_CHANGED", StringComparison.OrdinalIgnoreCase);

    private static bool IsListenErrorCode(string code) =>
        code.Equals("LISTEN_ADDRESS_INVALID", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LISTEN_PORT_INVALID", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("LISTEN_BIND_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("HOST_TCP_PORT_IN_USE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("UDP_1343_PORT_IN_USE", StringComparison.OrdinalIgnoreCase);

    private static bool IsUdpErrorCode(string code) =>
        code.Equals("SEAT_UDP_NOT_VERIFIED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("UDP_UNREACHABLE", StringComparison.OrdinalIgnoreCase) ||
        code.StartsWith("ENDPOINT_UDP_", StringComparison.OrdinalIgnoreCase);

    private static bool IsConnectHostErrorCode(string code) =>
        code.Equals("HOST_UNREACHABLE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("COOP_JOIN_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("PEER_CONNECT_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("PEER_CONNECT_TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
        code.StartsWith("ENDPOINT_CONNECT_", StringComparison.OrdinalIgnoreCase);

    private static bool IsEndpointFormatCode(string code) =>
        code.StartsWith("ENDPOINT_", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("NETWORK_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("INVITE_ENDPOINT_INVALID", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("UDP_ENDPOINT_INVALID", StringComparison.OrdinalIgnoreCase);

    private static bool IsConnectionLostCode(string code) =>
        code.Equals("CONTROL_CONNECTION_LOST", StringComparison.OrdinalIgnoreCase) ||
        code.StartsWith("DAEMON_", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("AGENT_PIPE_UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("FORGE_AGENT_UNREACHABLE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("FORGE_AGENT_START_FAILED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("FORGE_AGENT_NOT_FOUND", StringComparison.OrdinalIgnoreCase);

    private static bool IsPathErrorCode(string code) =>
        code.Equals("PATH_ESCAPE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("PATH_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("CAMPAIGN_FILE_OUTSIDE_CACHE", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("ACCESS_DENIED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("CACHE_GAME_ACCESS_DENIED", StringComparison.OrdinalIgnoreCase);

    internal static bool IsCancelledCode(string code) =>
        code.Equals("OPERATION_CANCELLED", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

    private static bool IsCleanupTimeoutCode(string code) =>
        code.Equals("CLEANUP_TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("SHUTDOWN_TIMEOUT", StringComparison.OrdinalIgnoreCase);

    private static bool IsTimeoutCode(string code) =>
        code.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase);

    private static bool IsForgeRunningCode(string code) =>
        code.Equals("GAME_RUNNING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("FORGE_RUNNING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("GAME_PROCESS_RUNNING", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("SAVE_GAME_RUNNING", StringComparison.OrdinalIgnoreCase);
}
