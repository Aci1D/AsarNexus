using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AsarNexus.Contracts.Control;

namespace AsarNexus.NexusProbe;

internal sealed class ProbeTraceLog : IAsyncDisposable
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly string root;
    private readonly string path;
    private readonly Channel<string> lines;
    private readonly Task drain;
    private int dropped;

    internal ProbeTraceLog(DaemonRole role)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        root = string.IsNullOrWhiteSpace(local)
            ? Path.Combine(AppContext.BaseDirectory, "diagnostics")
            : Path.Combine(local, "AsarNexus", "diagnostics");
        path = Path.Combine(root, $"nexusprobe-{PipeNames.RoleArgument(role)}.jsonl");
        lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        }, _ => Interlocked.Increment(ref dropped));
        drain = DrainAsync();
    }

    internal void WriteRawLine(string line) => lines.Writer.TryWrite(line);

    internal IDisposable CaptureConsole() => new ConsoleCapture(this);

    private async Task DrainAsync()
    {
        await foreach (var line in lines.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var missed = 0;
            try
            {
                Directory.CreateDirectory(root);
                if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes)
                    File.Move(path, path + ".previous", overwrite: true);

                missed = Interlocked.Exchange(ref dropped, 0);
                var text = missed == 0 ? line : FormattableString.Invariant(
                    $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"diagnostics.dropped\",\"lines\":{missed}}}{Environment.NewLine}{line}");
                await using var file = new FileStream(path, FileMode.Append, FileAccess.Write,
                    FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
                await file.WriteAsync(Encoding.UTF8.GetBytes(text + Environment.NewLine)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Interlocked.Add(ref dropped, missed + 1);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lines.Writer.TryComplete();
        try { await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private sealed class ConsoleCapture : IDisposable
    {
        private readonly TextWriter originalOut = Console.Out;
        private readonly TextWriter originalError = Console.Error;
        private readonly LineWriter stdout;
        private readonly LineWriter stderr;

        internal ConsoleCapture(ProbeTraceLog log)
        {
            stdout = new LineWriter(originalOut, log, "stdout");
            stderr = new LineWriter(originalError, log, "stderr");
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }

        public void Dispose()
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            stdout.Finish();
            stderr.Finish();
        }
    }

    private sealed class LineWriter(TextWriter original, ProbeTraceLog log, string stream) : TextWriter(original.FormatProvider)
    {
        private readonly StringBuilder pending = new();
        private bool nextLfIsPaired;
        private bool finished;

        public override Encoding Encoding => original.Encoding;

        public override void Write(char value)
        {
            original.Write(value);
            Span<char> one = stackalloc char[] { value };
            Capture(one);
        }

        public override void Write(string? value)
        {
            original.Write(value);
            Capture(value.AsSpan());
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            original.Write(buffer);
            Capture(buffer);
        }

        public override void Flush() => original.Flush();

        private void Capture(ReadOnlySpan<char> buffer)
        {
            lock (pending)
            {
                if (finished)
                    return;
                foreach (var ch in buffer)
                {
                    if (ch is '\r' or '\n')
                    {
                        if (ch == '\r' || !nextLfIsPaired)
                            Emit();
                        nextLfIsPaired = ch == '\r';
                    }
                    else
                    {
                        nextLfIsPaired = false;
                        pending.Append(ch);
                    }
                }
            }
        }

        internal void Finish()
        {
            lock (pending)
            {
                if (pending.Length > 0)
                    Emit();
                finished = true;
            }
        }

        private void Emit()
        {
            log.WriteRawLine(FormattableString.Invariant(
                $"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\",\"event\":\"console\",\"stream\":\"{stream}\",\"text\":\"{JsonEncodedText.Encode(pending.ToString())}\"}}"));
            pending.Clear();
        }
    }
}
