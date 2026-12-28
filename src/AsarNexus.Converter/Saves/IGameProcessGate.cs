namespace AsarNexus.Converter.Saves;

public interface IGameProcessGate
{
    bool IsForgeRunning();
    void EnsureForgeClosed();
}

public sealed class GameProcessRunningException(string processName, string message)
    : IOException(message)
{
    public string Code => "SAVE_GAME_RUNNING";
    public string ProcessName { get; } = processName;
}
