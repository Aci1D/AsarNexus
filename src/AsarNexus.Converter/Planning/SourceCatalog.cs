using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Planning;

public sealed record AppxManifestIdentity(string RootNamespace, string Name, string Version, string? ProcessorArchitecture);
public sealed record IndexedFile(string Path, string Kind, string Mode, long Bytes, long Ticks, string Sha256, int Items);
public sealed record SourceIndex(string Fingerprint, IndexedFile[] Files, long Assets, string DatabasePath);

public sealed class SourceCatalog
{
    public const string AppxNamespace = "http://schemas.microsoft.com/appx/2010/manifest";
    public const string ExpectedPackageName = "Halo5-Guardians";
    public const string ExpectedPackageVersion = "1.1.31695.21";
    public const string ExpectedArchitecture = "x64";

    public static string Ownership(string path)
    {
        var value = path.ToLowerInvariant();
        if (value.Contains("multiplayer") || value.Contains("/levels/multi") || value.Contains("/multiplayer/")) return "multiplayer";
        if (value.Contains("singleplayer") || value.Contains("/campaignworld") || value.Contains("/cinematics/") ||
            value.StartsWith("__cms__/campaign/") || value.StartsWith("bink/")) return "campaign";
        return "base";
    }

    /// <summary>
    /// Computes the authoritative in-memory SourceIndex and byte-identical SourceFingerprint
    /// without creating the retired fourth archive/converter/catalog.sqlite database.
    /// </summary>
    public SourceIndex Build(ConverterInput input, Action<ConversionProgress> report, string job, CancellationToken ct)
    {
        var source = ResolveSource(input.SourceRoot ?? throw new CoreFailure("CONVERSION_SOURCE_REQUIRED", "Conversion source directory not set."), ct);
        var root = Paths.Absolute(input.CacheRoot ?? throw new CoreFailure("CACHE_PATH_MISSING", "Conversion cache directory not set."));
        Paths.Separate(source, root);
        VerifySource(source);
        var files = Enumerate(source, ct).Order(StringComparer.Ordinal).ToArray();
        var generatedDbPath = Paths.Child(root, "archive/converter/generated/catalog.sqlite");
        var records = new IndexedFile[files.Length];
        var done = 0;
        var reported = 0;
        var reportGate = new Lock();

        try
        {
            Parallel.For(0, files.Length, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
                CancellationToken = ct
            }, index =>
            {
                ct.ThrowIfCancellationRequested();
                var relative = files[index];
                var path = Paths.Child(source, relative);
                var info = new FileInfo(path);
                var length = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                var kind = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".module" => "module",
                    ".pck" => "audio",
                    ".mapinfo" => "map",
                    _ => "loose"
                };
                int count;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    count = kind switch
                    {
                        "module" => ModuleFile.Read(stream).Items.Length,
                        "audio" => new AudioPackage(stream).Items.Length,
                        _ => 0
                    };
                }
                // Metadata alone cannot detect same-size payload damage. Fingerprints always cover complete source files.
                var hash = ContentStore.HashFile(path, ct);
                info.Refresh();
                if (info.Length != length || info.LastWriteTimeUtc.Ticks != ticks)
                    throw new CoreFailure("CONVERSION_SOURCE_CHANGED", "Source file changed during indexing: " + relative);
                var mode = Ownership(relative);
                records[index] = new(relative, kind, mode, length, ticks, hash, count);
                var completed = Interlocked.Increment(ref done);
                lock (reportGate)
                {
                    if (completed > reported) reported = completed;
                    report(new(job, "index", reported, files.Length, relative, 0));
                }
            });
        }
        catch (AggregateException ex)
        {
            var flat = ex.Flatten();
            if (ct.IsCancellationRequested && flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault() is { } canceled)
                ExceptionDispatchInfo.Capture(canceled).Throw();
            var first = flat.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException) ?? flat.InnerExceptions.FirstOrDefault();
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            throw;
        }

        long assets = 0;
        for (var i = 0; i < records.Length; i++) assets += records[i].Items;
        var list = records.ToList();
        var fingerprint = ContentStore.Hash(JsonSerializer.SerializeToUtf8Bytes(list, ConverterJsonContext.Default.ListIndexedFile));
        return new(fingerprint, records, assets, generatedDbPath);
    }

    public static AppxManifestIdentity ParseManifest(ReadOnlySpan<byte> data)
    {
        var elements = Utf8XmlReader.ParseElements(data, 1024 * 1024);
        var root = elements[0];
        if (root.Depth != 0 || root.LocalName != "Package")
            throw new FormatException("AppxManifest root is not Package.");

        Utf8XmlElement? identity = null;
        for (var i = 1; i < elements.Count; i++)
        {
            var element = elements[i];
            if (element.Depth != 1 || element.LocalName != "Identity") continue;
            if (identity is not null) throw new FormatException("AppxManifest contains multiple Identity elements.");
            identity = element;
        }
        if (identity is null) throw new FormatException("AppxManifest is missing Identity.");

        var name = identity.GetAttribute("Name") ?? string.Empty;
        var version = identity.GetAttribute("Version") ?? string.Empty;
        var architecture = identity.GetAttribute("ProcessorArchitecture");
        return new(root.NamespaceUri, name, version, architecture);
    }

    public static void VerifySource(string source)
    {
        try
        {
            var data = ContentStore.Read(source, "AppxManifest.xml", 1024 * 1024);
            var manifest = ParseManifest(data);
            if (manifest.RootNamespace != AppxNamespace ||
                manifest.Name != ExpectedPackageName ||
                manifest.Version != ExpectedPackageVersion ||
                manifest.ProcessorArchitecture != ExpectedArchitecture)
                throw new CoreFailure("CONVERSION_SOURCE_UNSUPPORTED", "Source package is not a complete Guardians 1.1.31695.21 x64 export.");
        }
        catch (FormatException e)
        {
            throw new CoreFailure("CONVERSION_SOURCE_UNSUPPORTED", "Source package identity XML invalid.", e);
        }
        catch (DecoderFallbackException e)
        {
            throw new CoreFailure("CONVERSION_SOURCE_UNSUPPORTED", "Source package identity XML invalid.", e);
        }
    }

    public static string ResolveSource(string selected, CancellationToken ct = default)
    {
        selected = Paths.Absolute(selected);
        if (!Directory.Exists(selected)) throw new CoreFailure("CONVERSION_SOURCE_REQUIRED", "Source directory does not exist.");
        if (File.Exists(Paths.Child(selected, "AppxManifest.xml"))) { VerifySource(selected); return selected; }
        var matches = new List<string>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((selected, 0));
        var seen = 0;
        while (pending.TryDequeue(out var entry))
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > 4096) throw new CoreFailure("CONVERSION_SOURCE_LIMIT", "Source directory candidate count exceeds 4096.");
            if (entry.Depth == 2) continue;
            foreach (var child in Directory.EnumerateDirectories(entry.Path).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(Paths.Child(child, "AppxManifest.xml")))
                {
                    try { VerifySource(child); matches.Add(child); }
                    catch (CoreFailure error) when (error.Code == "CONVERSION_SOURCE_UNSUPPORTED") { }
                }
                else pending.Enqueue((child, entry.Depth + 1));
            }
        }
        return matches.Count switch
        {
            1 => matches[0],
            > 1 => throw new CoreFailure("CONVERSION_SOURCE_AMBIGUOUS", "Selected directory contains more than one Guardians source package."),
            _ => throw new CoreFailure("CONVERSION_SOURCE_UNSUPPORTED", "No Halo 5 game files found; no directory containing AppxManifest.xml.")
        };
    }

    private static IEnumerable<string> Enumerate(string root, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var seen = 0;
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > 100000) throw new CoreFailure("CONVERSION_SOURCE_LIMIT", "Source directory count exceeds 100000.");
            foreach (var child in Directory.EnumerateDirectories(directory)) pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is ".module" or ".pck" or ".mapinfo" or ".bk2" or ".bin" &&
                    (extension != ".bin" || file.Contains("__cms__", StringComparison.OrdinalIgnoreCase)))
                    yield return Path.GetRelativePath(root, file).Replace('\\', '/');
            }
        }
    }
}
