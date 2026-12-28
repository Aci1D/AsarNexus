using System.Globalization;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Diagnostics;

namespace AsarNexus.Launcher.Client;

public enum DiagnosticLogSource { Launcher, ForgeAgent, RoomHost, ConversionWorker }

public sealed record DiagnosticLogEntry(DateTimeOffset? TimestampUtc, DiagnosticLogSource Source, string? Stream, string Text, bool IsError, bool IsWarning)
{
    public string TimestampText => TimestampUtc?.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "—";

    public string SourceLabel => Source == DiagnosticLogSource.ConversionWorker ? "Worker" : Source.ToString();

    public string DisplaySource => Stream is null ? SourceLabel : $"{SourceLabel} [{Stream}]";
}

internal sealed class DiagnosticLogReader(string root, int capacity)
{
    private readonly SourceFile[] files =
    [
        new(root, RollingDiagnosticLog.LauncherFile, DiagnosticLogSource.Launcher),
        new(root, RollingDiagnosticLog.ProbeFile(DaemonRole.Agent), DiagnosticLogSource.ForgeAgent),
        new(root, RollingDiagnosticLog.ProbeFile(DaemonRole.Host), DiagnosticLogSource.RoomHost),
        new(root, RollingDiagnosticLog.WorkerFile, DiagnosticLogSource.ConversionWorker),
    ];
    private DiagnosticLogEntry[] merged = [];

    internal DiagnosticLogEntry[] ReadRecent(bool force)
    {
        var changed = false;
        foreach (var file in files)
        {
            try
            {
                var previous = ReadStamp(file.Previous);
                var current = ReadStamp(file.Current);
                if (!force && file.Stamps == (previous, current))
                    continue;

                var recent = new List<DiagnosticLogEntry>();
                if (previous is not null)
                    ReadTail(file.Previous, file.Source, recent);
                if (current is not null)
                    ReadTail(file.Current, file.Source, recent);

                // The same handle can survive a rename. Publish a pair from one rotation only.
                if (previous != ReadStamp(file.Previous))
                    continue;
                file.Stamps = (previous, current);
                file.Entries = recent.ToArray();
                changed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the last readable view if the writer is rotating the files.
            }
        }

        if (changed)
        {
            merged = files.SelectMany(file => file.Entries)
                .OrderBy(entry => entry.TimestampUtc)
                .TakeLast(capacity)
                .ToArray();
        }
        return merged;
    }

    private void ReadTail(string path, DiagnosticLogSource source, List<DiagnosticLogEntry> entries)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> block = stackalloc byte[4096];
        var offset = file.Length;
        var lineCount = 0;
        long start = 0;
        while (offset > 0 && lineCount <= capacity)
        {
            var bytes = (int)Math.Min(offset, block.Length);
            offset -= bytes;
            file.Position = offset;
            file.ReadExactly(block[..bytes]);
            for (var index = bytes - 1; index >= 0; index--)
            {
                // Only newline-terminated records are visible while an append is in progress.
                if (block[index] == (byte)'\n' && ++lineCount > capacity)
                {
                    start = offset + index + 1;
                    break;
                }
            }
        }

        file.Position = start;
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        for (var index = 0; index < Math.Min(capacity, lineCount) && reader.ReadLine() is { } line; index++)
            entries.Add(Parse(line, source));
    }

    private static DiagnosticLogEntry Parse(string line, DiagnosticLogSource source)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var time = DateTimeOffset.TryParse(ReadString(root, "utc"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : (DateTimeOffset?)null;
            var name = ReadString(root, "event");
            if (name == "console" && ReadString(root, "text") is { } text)
            {
                var stream = ReadString(root, "stream");
                return new(time, source, stream, text, IsError: stream == "stderr", IsWarning: false);
            }

            var error = name is "error" or "agent.native-lobby-error" or "agent.native-rejoin-error"
                || !string.IsNullOrEmpty(ReadString(root, "errCode"))
                || string.Equals(ReadString(root, "disp"), "Rejected", StringComparison.OrdinalIgnoreCase);
            return new(time, source, null, line, error, IsWarning: name == "diagnostics.dropped" || time is null);
        }
        catch (JsonException)
        {
            return new(null, source, null, line, IsError: false, IsWarning: true);
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static FileStamp? ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
    }

    private readonly record struct FileStamp(long Length, DateTime Modified, DateTime Created);

    private sealed class SourceFile(string root, string name, DiagnosticLogSource source)
    {
        internal readonly string Current = Path.Combine(root, name);
        internal readonly string Previous = Path.Combine(root, name + ".previous");
        internal readonly DiagnosticLogSource Source = source;
        internal (FileStamp? Previous, FileStamp? Current) Stamps;
        internal DiagnosticLogEntry[] Entries = [];
    }
}
