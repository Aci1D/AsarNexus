using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;

namespace AsarNexus.Diagnostics;

// The launcher owns its own log and the captured output of its Job-pipe workers.
internal sealed class RollingDiagnosticLog : IAsyncDisposable
{
    internal const long RotationBytes = 2 * 1024 * 1024;
    internal const string LauncherFile = "launcher.jsonl";
    internal const string WorkerFile = "conversion-worker.jsonl";

    private readonly string root;
    private readonly string path;
    private readonly Channel<string> lines;
    private readonly Task drain;
    private int dropped;

    internal RollingDiagnosticLog(string root, string fileName)
    {
        this.root = root;
        path = Path.Combine(root, fileName);
        lines = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        }, _ => Interlocked.Increment(ref dropped));
        drain = DrainAsync();
    }

    internal static string DefaultRoot
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(local)
                ? Path.Combine(AppContext.BaseDirectory, "diagnostics")
                : Path.Combine(local, "AsarNexus", "diagnostics");
        }
    }

    internal static string ProbeFile(DaemonRole role) => $"nexusprobe-{PipeNames.RoleArgument(role)}.jsonl";

    private void WriteRawLine(string line) => lines.Writer.TryWrite(line);

    internal void WriteConsoleLine(string stream, string text, string? jobId = null)
    {
        var job = jobId is null ? string.Empty : $",\"jobId\":\"{JsonEncodedText.Encode(jobId)}\"";
        WriteRawLine(FormattableString.Invariant(
            $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"console\",\"stream\":\"{stream}\",\"text\":\"{JsonEncodedText.Encode(text)}\"{job}}}"));
    }

    internal void WriteError(ControlError error) => WriteError(error, null);

    internal void WriteError(ControlError error, string? jobId)
    {
        var job = jobId is null ? string.Empty : $",\"jobId\":\"{JsonEncodedText.Encode(jobId)}\"";
        var detail = error.Detail is null ? string.Empty : $",\"detail\":\"{JsonEncodedText.Encode(error.Detail)}\"";
        WriteRawLine(FormattableString.Invariant(
            $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"error\",\"errCode\":\"{JsonEncodedText.Encode(error.Code)}\",\"message\":\"{JsonEncodedText.Encode(error.Message)}\"{detail}{job}}}"));
    }

    private async Task DrainAsync()
    {
        // Read and flush small batches so bursts don't repeat open/close on every line.
        var batch = new List<string>(64);
        while (await lines.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < batch.Capacity && lines.Reader.TryRead(out var line))
                batch.Add(line);

            var missed = Interlocked.Exchange(ref dropped, 0);
            var written = 0;
            try
            {
                Directory.CreateDirectory(root);
                while (written < batch.Count)
                {
                    if (File.Exists(path) && new FileInfo(path).Length >= RotationBytes)
                        File.Move(path, path + ".previous", overwrite: true);

                    await using var file = new FileStream(path, FileMode.Append, FileAccess.Write,
                        FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
                    await using var writer = new StreamWriter(file, new UTF8Encoding(false), leaveOpen: true);
                    var length = file.Length;
                    if (missed > 0)
                    {
                        await writer.WriteLineAsync(FormattableString.Invariant(
                            $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"diagnostics.dropped\",\"lines\":{missed}}}"))
                            .ConfigureAwait(false);
                    }

                    var end = written;
                    do
                    {
                        await writer.WriteLineAsync(batch[end]).ConfigureAwait(false);
                        length += Encoding.UTF8.GetByteCount(batch[end]) + writer.NewLine.Length;
                        end++;
                    } while (end < batch.Count && length < RotationBytes);

                    await writer.FlushAsync().ConfigureAwait(false);
                    written = end;
                    missed = 0;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Interlocked.Add(ref dropped, missed + batch.Count - written);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lines.Writer.TryComplete();
        try { await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }
}
