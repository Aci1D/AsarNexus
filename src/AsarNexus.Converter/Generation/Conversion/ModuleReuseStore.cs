using System.Text.Json;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

// Keep small verified-output receipts after the disposable converter archive is
// removed. Reuse still reads every output byte; timestamps and names are not proof.
internal sealed class ModuleReuseStore
{
    private readonly string root;
    private readonly bool rebuild;

    public ModuleReuseStore(string root, bool rebuild = false)
    {
        this.root = root;
        this.rebuild = rebuild;
    }

    internal static string ReceiptPath(string key) => "conversion-checkpoints/module-outputs/" + ContentStore.Digest(key).ToLowerInvariant() + ".json";

    public (AssembledModule Module, bool Reused) GetOrWrite(string key, string original, string relative, string[] scenarios,
        bool shared, Func<ModuleWriteResult> generate, CancellationToken cancellation, Action<ModuleWriteProgress>? progress = null)
    {
        var destination = SafePaths.Child(root, relative);
        AssembledModule? reusable = null;
        if (!rebuild)
        {
            try
            {
                var receipt = ReceiptPath(key);
                if (File.Exists(SafePaths.Child(root, receipt)))
                {
                    var old = InputFiles.Read(root, receipt, 32768, ConverterJsonContext.Default.AssembledModule);
                    if (old.InputId == key && old.OriginalPath == original && old.RelativePath == relative && old.SharedBanks == shared &&
                        old.Scenarios is not null && old.Scenarios.SequenceEqual(scenarios) && old.Verified is not null &&
                        Matches(destination, old.Verified.Bytes, old.Verified.Sha256, cancellation, progress))
                        reusable = old;
                }
            }
            catch (Exception error) when (error is IOException or CacheException or JsonException or CoreFailure)
            { }
        }

        if (reusable is not null)
        {
            cancellation.ThrowIfCancellationRequested();
            Save(key, reusable);
            return (reusable, true);
        }

        cancellation.ThrowIfCancellationRequested();
        var result = new AssembledModule(original, relative, key, generate(), scenarios, shared);
        cancellation.ThrowIfCancellationRequested();
        Save(key, result);
        return (result, false);
    }

    private void Save(string key, AssembledModule value)
    {
        var path = Paths.Child(root, ReceiptPath(key));
        if (!CacheFileReuse.Matches(path, JsonSerializer.SerializeToUtf8Bytes(value, ConverterJsonContext.Default.AssembledModule)))
            Paths.AtomicJson(path, value, ConverterJsonContext.Default.AssembledModule);
    }

    private static bool Matches(string path, long bytes, string digest, CancellationToken cancellation, Action<ModuleWriteProgress>? progress)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        if (stream.Length != bytes) return false;
        var actual = InputFiles.Digest(stream, cancellation,
            (done, length) => progress?.Invoke(new("Checking existing module (MiB)", done, length)));
        cancellation.ThrowIfCancellationRequested();
        return string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase);
    }
}
