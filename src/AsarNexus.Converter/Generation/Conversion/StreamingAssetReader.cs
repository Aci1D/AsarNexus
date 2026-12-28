using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

/// <summary>Recreates converted payloads from immutable source inputs, retaining only one tag dependency group.</summary>
internal sealed class StreamingAssetReader : IDisposable
{
    private const int StreamBufferBytes = 256 * 1024;
    private readonly string sourceRoot;
    private readonly IReadOnlyDictionary<(string File, int Item), EffectiveTag> tags;
    private readonly StructuralConverter converter;
    private readonly ChiefAnimationCompatibility? chief;
    private readonly IReadOnlySet<AssetReference> clones;
    private readonly Dictionary<(string File, int Item), EffectiveTag> owners = [];
    private readonly Dictionary<int, byte[]?> payloads = [];
    private (string File, int Item)? current;
    private string? metadataFile;
    private string? metadataPath;
    private FileMetadata? cachedMetadata;
    private FileStream? openStream;
    private ConvertedAssetBatch? cachedBatch;
    private Dictionary<int, ConvertedAsset> expectedAssets = [];
    internal int ReconstructedGroups { get; private set; }

    public StreamingAssetReader(ConversionAuditRequest request, EffectivePlan plan, CancellationToken cancellation = default)
    {
        sourceRoot = request.Inputs.SourceRoot;
        tags = plan.Tags.ToDictionary(x => (x.File, x.Item));
        var schemas = InputFiles.Read(request.Inputs.CacheRoot,
            InputFiles.PathFor("native-schemas", plan.SchemaId), 4 * 1024 * 1024, ConverterJsonContext.Default.NativeSchemaSnapshot, plan.SchemaId);
        converter = new(schemas);
        chief = ChiefAnimationCompatibility.Load(request.Inputs.CacheRoot, plan, cancellation);
        clones = plan.SourceDependencies.Where(x => x.CloneIdentity is not null).Select(x => x.Requested).ToHashSet();
    }

    internal StreamingAssetReader(string sourceRoot, IReadOnlyDictionary<(string File, int Item), EffectiveTag> tags,
        StructuralConverter converter, ChiefAnimationCompatibility? chief, IReadOnlySet<AssetReference> clones)
    {
        this.sourceRoot = sourceRoot;
        this.tags = tags;
        this.converter = converter;
        this.chief = chief;
        this.clones = clones;
    }

    public byte[] Read(ConvertedAssetBatch batch, ConvertedAsset asset, CancellationToken cancellation, bool consume = false)
    {
        cancellation.ThrowIfCancellationRequested();
        EnsureOpen(batch.SourceFile, cancellation);
        var metadata = cachedMetadata!;
        var stream = openStream!;
        if (!ReferenceEquals(cachedBatch, batch))
        {
            expectedAssets = batch.Assets.ToDictionary(x => x.Item);
            cachedBatch = batch;
            payloads.Clear();
            current = null;
        }
        if (metadata.Digest != batch.SourceDigest || !expectedAssets.TryGetValue(asset.Item, out var declared) || declared != asset)
            throw InputFiles.Damaged();
        var key = (batch.SourceFile, asset.Item);
        if (!owners.TryGetValue(key, out var tag))
        {
            var index = asset.Item;
            var visited = new HashSet<int>();
            while (metadata.Entry(index).Parent != -1)
            {
                if (!visited.Add(index)) throw InputFiles.Damaged();
                index = metadata.Entry(index).Parent;
            }
            tag = tags[(batch.SourceFile, index)];
            owners[key] = tag;
        }
        if (current != (tag.File, tag.Item) || !payloads.ContainsKey(asset.Item))
        {
            payloads.Clear();
            current = null;
            ConvertedAssets.ConvertTag(tag, metadata, stream, converter, chief, clones,
                (entry, children, bytes, method) =>
                {
                    var expected = expectedAssets[entry.Index];
                    if (!expected.Entry.AsSpan().SequenceEqual(entry.Raw) || !expected.Resources.SequenceEqual(children) ||
                        expected.Method != method || expected.Length != (bytes?.Length ?? 0) ||
                        expected.Sha256 != (bytes is null ? null : InputFiles.Hash(bytes))) throw InputFiles.Damaged();
                    payloads.Add(entry.Index, bytes);
                }, cancellation);
            current = (tag.File, tag.Item);
            ReconstructedGroups++;
        }
        if (!payloads.TryGetValue(asset.Item, out var result) || result is null) throw InputFiles.Damaged();
        // Module assembly visits a group once and owns the returned buffer. Release it
        // immediately instead of retaining it and allocating a second large copy.
        if (consume) { payloads.Remove(asset.Item); return result; }
        // Consumers may repoint or patch their copy without changing the cached conversion.
        return (byte[])result.Clone();
    }

    internal void VerifyActiveSource()
    {
        if (metadataPath is null || cachedMetadata is null) return;
        VerifySourceUnchanged(metadataPath, cachedMetadata, "The source changed during streaming conversion.");
    }

    public void Dispose()
    {
        CloseOpenStream();
        payloads.Clear();
        owners.Clear();
        expectedAssets.Clear();
        cachedBatch = null;
        current = null;
    }

    private void EnsureOpen(string sourceFile, CancellationToken cancellation)
    {
        if (metadataFile == sourceFile && openStream is not null && cachedMetadata is not null) return;
        if (metadataPath is not null && cachedMetadata is not null)
        {
            try { VerifySourceUnchanged(metadataPath, cachedMetadata, "The source changed during streaming conversion."); }
            finally { CloseOpenStream(); }
        }
        else CloseOpenStream();

        var path = SafePaths.Child(sourceRoot, sourceFile);
        var metadata = FileMetadata.Read(path, "Module", cancellation);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferBytes, FileOptions.RandomAccess);
        try
        {
            VerifySourceUnchanged(path, metadata, "The streaming source changed after indexing.");
            if (stream.Length != metadata.FileLength)
                throw new CacheException("DUMP_CHANGED", "The streaming source changed after indexing.");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        openStream = stream;
        cachedMetadata = metadata;
        metadataFile = sourceFile;
        metadataPath = path;
    }

    private void CloseOpenStream()
    {
        openStream?.Dispose();
        openStream = null;
        metadataFile = null;
        metadataPath = null;
        cachedMetadata = null;
        payloads.Clear();
        owners.Clear();
        current = null;
    }

    private static void VerifySourceUnchanged(string path, FileMetadata metadata, string message)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != metadata.FileLength || info.LastWriteTimeUtc.Ticks != metadata.Ticks)
            throw new CacheException("DUMP_CHANGED", message);
    }
}
