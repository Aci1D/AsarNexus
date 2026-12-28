using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Networking;
using AsarNexus.Probe.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Host;

internal readonly record struct LocalForgeVerificationResult(
    ForgeProcessIdentity Registered,
    ForgeProcessIdentity? VerifiedLive,
    string? FailureCode = null);

internal interface ILocalForgeIdentityVerifier
{
    Task<LocalForgeVerificationResult> VerifyAsync(
        int claimedPid,
        long claimedCreationFileTime,
        ulong claimedXuid,
        CancellationToken cancellationToken);
}

/// <summary>
/// Cross-process local Forge verifier used by <see cref="RoomAuthorityActor"/> during
/// <c>BindForgeIdentity</c>. Queries the current-user <c>asarnexus-v2-agent-&lt;sid&gt;</c> control pipe
/// for the registered <c>(AttachedForgePid, AttachedForgeCreation, SignedInXuid)</c> and independently
/// verifies live <c>Halo5Forge.exe</c> identity in this host process via Win32
/// <c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) + GetProcessTimes + QueryFullProcessImageNameW</c>.
/// </summary>
internal sealed partial class WindowsLocalForgeIdentityVerifier(string? agentPipeNameOverride = null)
    : ILocalForgeIdentityVerifier
{
    private static readonly ControlJsonContext ControlJson = ControlJsonContext.Default;
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(3);
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;

    public async Task<LocalForgeVerificationResult> VerifyAsync(
        int claimedPid,
        long claimedCreationFileTime,
        ulong claimedXuid,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new(default, null, "LOCAL_VERIFY_UNSUPPORTED_OS");
        }

        if (claimedPid <= 0 || claimedCreationFileTime <= 0 || claimedXuid == 0)
        {
            return new(default, null, "LOCAL_CLAIM_INVALID");
        }

        var agentSnapshot = await QueryAgentSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (agentSnapshot is null)
        {
            return new(default, null, "AGENT_PIPE_UNAVAILABLE");
        }

        var registered = new ForgeProcessIdentity(
            agentSnapshot.AttachedForgePid,
            agentSnapshot.AttachedForgeCreation,
            agentSnapshot.SignedInXuid);
        if (!registered.IsValid)
        {
            return new(registered, null, "AGENT_FORGE_NOT_REGISTERED");
        }

        var claimed = new ForgeProcessIdentity(claimedPid, claimedCreationFileTime, claimedXuid);
        if (claimed != registered)
        {
            return new(registered, null, "LOCAL_CLAIM_MISMATCH");
        }

        if (!VerifyLiveForgeProcess(registered.Pid, registered.CreationFileTime))
        {
            return new(registered, null, "LOCAL_FORGE_PROCESS_UNVERIFIED");
        }

        return new(registered, registered);
    }

    [SupportedOSPlatform("windows")]
    private async Task<AgentSnapshot?> QueryAgentSnapshotAsync(CancellationToken cancellationToken)
    {
        string pipeName;
        if (!string.IsNullOrWhiteSpace(agentPipeNameOverride))
        {
            pipeName = agentPipeNameOverride;
        }
        else
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value;
            if (string.IsNullOrEmpty(sid))
            {
                return null;
            }

            pipeName = PipeNames.ForDaemon(DaemonRole.Agent, sid).Pipe;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PipeTimeout);
        var ct = budget.Token;

        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(ct).ConfigureAwait(false);

            var requestId = "host-verify-" + Guid.NewGuid().ToString("N");
            var request = new ControlRequest(requestId, ControlCommands.QueryStatus);
            var encoded = DuplexControlProtocol.Encode(ControlFrameKind.Request, request, ControlJson.ControlRequest);
            await pipe.WriteAsync(encoded, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            var headerBytes = new byte[DuplexFrameHeader.Size];
            while (!ct.IsCancellationRequested)
            {
                await pipe.ReadExactlyAsync(headerBytes, ct).ConfigureAwait(false);
                var header = DuplexFrameHeader.Parse(headerBytes);
                var payload = new byte[header.PayloadLength];
                await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
                if (header.Kind != ControlFrameKind.Reply)
                {
                    continue;
                }

                var reply = DuplexControlProtocol.Decode(payload, ControlJson.ControlReply);
                if (string.Equals(reply.RequestId, requestId, StringComparison.Ordinal))
                {
                    return reply.Ok ? reply.Agent : null;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    internal static unsafe bool VerifyLiveForgeProcess(int pid, long expectedCreationFileTime)
    {
        if (pid <= 0 || expectedCreationFileTime <= 0)
        {
            return false;
        }

        using var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
        if (handle.IsInvalid)
        {
            return false;
        }

        // Confirm process is still running (WAIT_OBJECT_0 == 0 means already exited).
        if (WaitForSingleObject(handle, 0) == 0)
        {
            return false;
        }

        if (!GetProcessTimes(handle, out var creation, out _, out _, out _) ||
            creation != expectedCreationFileTime)
        {
            return false;
        }

        uint pathChars = 1024;
        var pathBuffer = new char[pathChars];
        fixed (char* ptr = pathBuffer)
        {
            if (!QueryFullProcessImageNameW(handle, 0, ptr, ref pathChars) || pathChars == 0)
            {
                return false;
            }
        }

        var imagePath = new string(pathBuffer, 0, (int)pathChars);
        if (!string.Equals(Path.GetFileName(imagePath), "Halo5Forge.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uint pkgChars = 256;
        char* pkgBuffer = stackalloc char[(int)pkgChars];
        var pkgStatus = GetPackageFullName(handle, ref pkgChars, pkgBuffer);
        if (pkgStatus != 0 || pkgChars is <= 1 or > 256)
        {
            return false;
        }

        return new ReadOnlySpan<char>(pkgBuffer, (int)pkgChars - 1)
            .Equals(WindowsPackages.ForgeFullName, StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(
        SafeProcessHandle process,
        out long creation,
        out long exit,
        out long kernel,
        out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        SafeProcessHandle process,
        uint flags,
        char* exeName,
        ref uint size);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetPackageFullName(
        SafeProcessHandle process,
        ref uint packageFullNameLength,
        char* packageFullName);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
