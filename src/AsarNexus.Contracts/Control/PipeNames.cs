namespace AsarNexus.Contracts.Control;

public readonly record struct PipeNames(string Pipe, string MutexName)
{
    public const int ExitCodeAlreadyRunning = 3;

    public static PipeNames ForDaemon(DaemonRole role, string sid) => ForRole(RoleArgument(role), sid);

    public static PipeNames ForUi(string sid) => ForRole("ui", sid);

    public static string ForWorker(Guid jobId) => $"asarnexus-v2-worker-{jobId:N}";

    public static string RoleArgument(DaemonRole role) => role switch
    {
        DaemonRole.Agent => "agent",
        DaemonRole.Host => "host",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    private static PipeNames ForRole(string role, string sid)
    {
        if (string.IsNullOrEmpty(sid) || sid.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ArgumentException("Invalid account SID for control endpoint.", nameof(sid));
        return new($"asarnexus-v2-{role}-{sid}", $@"Local\asarnexus-v2-{role}-mutex-{sid}");
    }
}
