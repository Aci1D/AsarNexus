using System.Text.Json;

namespace AsarNexus.Launcher.Client;

/// <summary>
/// Thread-safe, NativeAOT source-generated local settings store with 300ms debounced
/// atomic temp+move persistence and safe fallback on missing or corrupt files.
/// </summary>
public sealed class SettingsStore : ISettingsStore
{
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(300);

    private readonly string filePath;
    private readonly TimeSpan debounceInterval;
    private readonly Lock sync = new();
    private readonly Lock fileWriteLock = new();
    private LauncherSettings current = LauncherSettings.CreateDefault();
    private CancellationTokenSource? debounceCts;
    private long settingsVersion;
    private long pendingWriteVersion = -1;
    private long lastWrittenVersion = -1;
    private int unsupportedFutureSchemaVersion;
    private bool disposed;

    public SettingsStore()
        : this(GetDefaultFilePath(), DefaultDebounceInterval)
    {
    }

    public SettingsStore(string filePath, TimeSpan? debounceInterval = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Settings file path is required.", nameof(filePath));

        this.filePath = filePath;
        this.debounceInterval = debounceInterval ?? DefaultDebounceInterval;
    }

    public string FilePath => filePath;

    public int? UnsupportedFutureSchemaVersion
    {
        get
        {
            var value = Volatile.Read(ref unsupportedFutureSchemaVersion);
            return value > 0 ? value : null;
        }
    }

    public LauncherSettings Current
    {
        get
        {
            lock (sync)
                return current;
        }
    }

    public event Action<LauncherSettings>? Changed;

    public static string GetDefaultFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = AppContext.BaseDirectory;
        return Path.Combine(localAppData, "AsarNexus", "launcher-settings.json");
    }

    public LauncherSettings Load()
    {
        (LauncherSettings? loaded, int? futureVersion) result;
        lock (fileWriteLock)
        {
            result = TryReadFromDisk(filePath);
        }

        var sanitized = (result.loaded ?? LauncherSettings.CreateDefault()).Sanitize();
        CancellationTokenSource? pendingDebounce;

        lock (sync)
        {
            Volatile.Write(ref unsupportedFutureSchemaVersion, result.futureVersion ?? 0);
            current = sanitized;
            settingsVersion++;
            pendingWriteVersion = -1;
            pendingDebounce = debounceCts;
            debounceCts = null;
        }

        CancelAndDispose(pendingDebounce);
        return sanitized;
    }

    public void Update(Func<LauncherSettings, LauncherSettings> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);

        LauncherSettings next;
        CancellationTokenSource? previousDebounce;
        CancellationToken debounceToken;

        lock (sync)
        {
            if (disposed)
                return;

            var updated = updater(current) ?? LauncherSettings.CreateDefault();
            next = updated.Sanitize();
            if (next == current)
                return;

            current = next;
            pendingWriteVersion = ++settingsVersion;

            previousDebounce = debounceCts;
            debounceCts = new CancellationTokenSource();
            debounceToken = debounceCts.Token;
        }

        CancelAndDispose(previousDebounce);
        _ = DebouncedSaveAsync(debounceToken);
        Changed?.Invoke(next);
    }

    public void SaveImmediate(LauncherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var sanitized = settings.Sanitize();
        CancellationTokenSource? previousDebounce;
        bool changed;
        long version;

        lock (sync)
        {
            changed = sanitized != current;
            current = sanitized;
            version = pendingWriteVersion = ++settingsVersion;
            previousDebounce = debounceCts;
            debounceCts = null;
        }

        CancelAndDispose(previousDebounce);
        WriteAtomic(filePath, sanitized, version);

        if (changed)
            Changed?.Invoke(sanitized);
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        LauncherSettings? snapshotToWrite = null;
        long version = 0;
        CancellationTokenSource? pendingDebounce;

        lock (sync)
        {
            pendingDebounce = debounceCts;
            debounceCts = null;
            // Only a successful file replacement makes the pending version clean.
            if (pendingWriteVersion > Volatile.Read(ref lastWrittenVersion))
            {
                snapshotToWrite = current;
                version = pendingWriteVersion;
            }
        }

        CancelAndDispose(pendingDebounce);

        if (snapshotToWrite is not null)
        {
            await Task.Run(() => WriteAtomic(filePath, snapshotToWrite, version), ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        LauncherSettings? snapshotToWrite = null;
        long version = 0;
        CancellationTokenSource? pendingDebounce;

        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            pendingDebounce = debounceCts;
            debounceCts = null;
            if (pendingWriteVersion > Volatile.Read(ref lastWrittenVersion))
            {
                snapshotToWrite = current;
                version = pendingWriteVersion;
            }
        }

        CancelAndDispose(pendingDebounce);

        if (snapshotToWrite is not null)
        {
            try { WriteAtomic(filePath, snapshotToWrite, version); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task DebouncedSaveAsync(CancellationToken ct)
    {
        try
        {
            if (debounceInterval > TimeSpan.Zero)
                await Task.Delay(debounceInterval, ct).ConfigureAwait(false);

            LauncherSettings snapshotToWrite;
            long version;
            lock (sync)
            {
                if (ct.IsCancellationRequested || pendingWriteVersion <= Volatile.Read(ref lastWrittenVersion))
                    return;
                snapshotToWrite = current;
                version = pendingWriteVersion;
            }

            WriteAtomic(filePath, snapshotToWrite, version);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer update or explicit FlushAsync.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort draft save; keep UI responsive if file is temporarily locked.
        }
    }

    private static (LauncherSettings? loaded, int? futureVersion) TryReadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path))
                return (null, null);
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                return (null, null);

            int? rawVersion = null;
            using (var doc = JsonDocument.Parse(bytes))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, null);

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.Number &&
                        prop.Value.TryGetInt32(out var parsedVersion))
                    {
                        rawVersion = parsedVersion;
                        break;
                    }
                }
            }

            if (rawVersion is > LauncherSettings.CurrentSchemaVersion)
                return (null, rawVersion);

            var loaded = JsonSerializer.Deserialize(bytes, LauncherSettingsJsonContext.Default.LauncherSettings);
            return (loaded, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return (null, null);
        }
    }

    internal void WriteAtomic(string path, LauncherSettings settings, long version)
    {
        lock (fileWriteLock)
        {
            if (Volatile.Read(ref unsupportedFutureSchemaVersion) > 0)
                return;
            if (version <= lastWrittenVersion)
                return;

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, LauncherSettingsJsonContext.Default.LauncherSettings);
            var tempPath = $"{path}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
                Volatile.Write(ref lastWrittenVersion, version);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }
}

/// <summary>
/// Zero-disk in-memory <see cref="ISettingsStore"/> for headless tests, AOT self-checks,
/// and design-time previews.
/// </summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private readonly Lock sync = new();
    private LauncherSettings current;

    public InMemorySettingsStore(LauncherSettings? initial = null)
    {
        current = (initial ?? LauncherSettings.CreateDefault()).Sanitize();
    }

    public LauncherSettings Current
    {
        get
        {
            lock (sync)
                return current;
        }
    }

    public event Action<LauncherSettings>? Changed;

    public LauncherSettings Load() => Current;

    public void Update(Func<LauncherSettings, LauncherSettings> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        LauncherSettings next;
        lock (sync)
        {
            next = (updater(current) ?? LauncherSettings.CreateDefault()).Sanitize();
            if (next == current)
                return;
            current = next;
        }
        Changed?.Invoke(next);
    }

    public void SaveImmediate(LauncherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var sanitized = settings.Sanitize();
        bool changed;
        lock (sync)
        {
            changed = sanitized != current;
            current = sanitized;
        }
        if (changed)
            Changed?.Invoke(sanitized);
    }

    public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void Dispose() { }
}
