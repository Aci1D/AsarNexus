// Adapted source-generation algorithm; inputs are collected from the selected games.
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record ConvertedAsset(int Item, string Name, byte[] Entry, int[] Resources, long Offset, int Length, string? Sha256, string Method);
public sealed record ConvertedAssetBatch(string Rules, string Key, string SourceFile, string SourceDigest, string PackId, long PackBytes, ConvertedAsset[] Assets);
public sealed record ConvertedAssetManifest(int Format, string Rules, string EffectivePlanId, string[] BatchIds, int Tags, int Resources, long Bytes);
public sealed record AssetConversionResult(string State, string? ManifestId = null, int Tags = 0, int Resources = 0, string? Code = null, string? Message = null, string? Details = null);

/// <summary>Converts campaign resources into verified packs or a metadata-only index for streaming assembly.</summary>
public static class ConvertedAssets
{
    public const string Rules = "asar-campaign-assets-material-3";
    internal static ReadOnlySpan<byte> Header => "H5CA\x01\0\0\0"u8;

    public static AssetConversionResult Run(ConversionAuditRequest request, IProgress<IndexProgress> progress, CancellationToken cancellation, bool streamAssets = false)
    {
        string? current = null; var doneTags = 0; var doneResources = 0;
        try
        {
            var input = request.Inputs; var source = SourceDiscovery.Describe(input.SourceRoot); var cache = CacheFolders.Open(input.CacheRoot, source.Root, input.ForgeRoot);
            using var lease = new FileStream(SafePaths.Child(cache.Root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var catalog = new CatalogSnapshot(cache, source); BuildPlanStore.ReadVerified(cache, catalog, input.PlanId);
            var plan = InputFiles.Read(cache.Root, InputFiles.PathFor("effective-plans", request.EffectivePlanId), 128L * 1024 * 1024, ConverterJsonContext.Default.EffectivePlan, request.EffectivePlanId);
            if (plan.SourcePlanId != input.PlanId || plan.InputFingerprint != catalog.Fingerprint || plan.Rules != EffectivePlanBuilder.Rules) throw InputFiles.Damaged();
            var schemas = InputFiles.Read(cache.Root, InputFiles.PathFor("native-schemas", plan.SchemaId), 4 * 1024 * 1024, ConverterJsonContext.Default.NativeSchemaSnapshot, plan.SchemaId);
            var converter = new StructuralConverter(schemas); var files = catalog.Files.ToDictionary(x => x.Path);
            var chiefAnimation = ChiefAnimationCompatibility.Load(cache.Root, plan, cancellation);
            var clonedShaders = plan.SourceDependencies.Where(x => x.CloneIdentity is not null).Select(x => x.Requested).ToHashSet();
            var groups = plan.Tags.GroupBy(x => x.File).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
            Directory.CreateDirectory(SafePaths.Child(cache.Root, "archive/converter/generated/work"));
            Directory.CreateDirectory(SafePaths.Child(cache.Root, "archive/converter/generated/asset-batches"));
            Directory.CreateDirectory(SafePaths.Child(cache.Root, "archive/converter/generated/" + AssetBlockCounts.Folder));

            var batchIds = new string[groups.Length];
            var batchTagCounts = new int[groups.Length];
            var batchResourceCounts = new int[groups.Length];
            var batchBytes = new long[groups.Length];
            var reportedTags = 0;
            var progressGate = new Lock();
            long lastReportTick = 0;

            void ReportProgress(int completedTags, string label, bool force)
            {
                var now = Environment.TickCount64;
                if (!force && completedTags != plan.Tags.Length && now - Volatile.Read(ref lastReportTick) < 50)
                    return;
                lock (progressGate)
                {
                    if (!force && completedTags != plan.Tags.Length && now - lastReportTick < 50)
                        return;
                    lastReportTick = now;
                    var currentDone = Math.Max(reportedTags, Math.Min(completedTags, plan.Tags.Length));
                    reportedTags = currentDone;
                    progress.Report(new("Converting campaign assets", currentDone, plan.Tags.Length, label));
                }
            }

            try
            {
                Parallel.For(0, groups.Length, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 12),
                    CancellationToken = cancellation
                }, fileIndex =>
                {
                    var group = groups[fileIndex];
                    var activeLabel = group.Key;
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var path = SafePaths.Child(source.Root, group.Key);
                        var metadata = FileMetadata.Read(path, "Module", cancellation);
                        if (metadata.Digest != files[group.Key].Digest || metadata.FileLength != files[group.Key].Length)
                            throw new CacheException("DUMP_CHANGED", "A source module changed after indexing.");
                        var key = InputFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(
                            new ConvertedAssetBatchKey(Rules, request.EffectivePlanId, group.Key, metadata.Digest, streamAssets),
                            ConverterJsonContext.Default.ConvertedAssetBatchKey));
                        if (chiefAnimation is not null && group.Any(ChiefAnimationCompatibility.AppliesTo))
                            key = InputFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(
                                new ChiefAnimationAssetKey(key, ChiefAnimationCompatibility.Rules),
                                ConverterJsonContext.Default.ChiefAnimationAssetKey));
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var writer = new ConvertedAssetWriter(cache.Root, streamAssets);
                        foreach (var tag in group.OrderBy(x => x.Item))
                        {
                            activeLabel = group.Key + " / item " + tag.Item;
                            ConvertTag(tag, metadata, stream, converter, chiefAnimation, clonedShaders, writer.Add, cancellation);
                            var totalDone = Interlocked.Increment(ref doneTags);
                            ReportProgress(totalDone, activeLabel, force: false);
                        }
                        activeLabel = group.Key;
                        var after = new FileInfo(path);
                        if (after.Length != metadata.FileLength || after.LastWriteTimeUtc.Ticks != metadata.Ticks)
                            throw new CacheException("DUMP_CHANGED", "The source changed during conversion. Let extraction finish before resuming.");
                        var batch = writer.Complete(key, group.Key, metadata.Digest, cancellation);
                        AssetBlockCounts.Write(cache.Root, key, writer.BlockCounts);
                        var moduleTagCount = batch.Assets.Count(x => BinaryPrimitives.ReadInt32LittleEndian(x.Entry.AsSpan(4)) == -1);
                        var moduleResourceCount = batch.Assets.Count(x => BinaryPrimitives.ReadInt32LittleEndian(x.Entry.AsSpan(4)) != -1);
                        batchTagCounts[fileIndex] = moduleTagCount;
                        batchResourceCounts[fileIndex] = moduleResourceCount;
                        batchBytes[fileIndex] = batch.PackBytes;
                        Interlocked.Add(ref doneResources, moduleResourceCount);
                        batchIds[fileIndex] = InputFiles.Save(cache.Root, "asset-batches", batch, ConverterJsonContext.Default.ConvertedAssetBatch);
                        ReportProgress(Volatile.Read(ref doneTags), group.Key, force: true);
                    }
                    catch
                    {
                        Volatile.Write(ref current, activeLabel);
                        throw;
                    }
                });
            }
            catch (AggregateException ex)
            {
                var flat = ex.Flatten();
                if (cancellation.IsCancellationRequested && flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault() is { } canceled)
                    ExceptionDispatchInfo.Capture(canceled).Throw();
                var first = flat.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException) ?? flat.InnerExceptions.FirstOrDefault();
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }

            var tags = 0; var resources = 0; long bytes = 0;
            for (var i = 0; i < groups.Length; i++)
            {
                tags += batchTagCounts[i];
                resources += batchResourceCounts[i];
                bytes += batchBytes[i];
            }
            var manifest = new ConvertedAssetManifest(1, Rules, request.EffectivePlanId, batchIds, tags, resources, bytes);
            var id = InputFiles.Save(cache.Root, "asset-manifests", manifest, ConverterJsonContext.Default.ConvertedAssetManifest);
            CacheLog.Write(cache.Root, $"Converted campaign assets {id}: {tags} tags, {resources} resources, {bytes} bytes. Shader program conversion and module assembly remain required.");
            return new("Converted", id, tags, resources, Message: "Campaign tags and resources verified. Shader programs and game modules still need preparation.");
        }
        catch (OperationCanceledException) { return new("Paused", Tags: Volatile.Read(ref doneTags), Resources: Volatile.Read(ref doneResources), Message: "Asset conversion cancelled."); }
        catch (Exception e) { return new("Failed", Tags: Volatile.Read(ref doneTags), Resources: Volatile.Read(ref doneResources), Code: e is ICodedConverterError known ? known.Code : "ASSET_CONVERSION_FAILED", Message: e.Message, Details: Volatile.Read(ref current) + Environment.NewLine + e); }
    }

    internal static void ConvertTag(EffectiveTag tag, FileMetadata metadata, Stream stream, StructuralConverter converter,
        ChiefAnimationCompatibility? chiefAnimation, IReadOnlySet<AssetReference> clonedShaders,
        Action<ModuleEntry, int[], byte[]?, string> emit, CancellationToken cancellation)
    {
        var emitted = new HashSet<int>();
        cancellation.ThrowIfCancellationRequested();
        var entry = metadata.Entry(tag.Item); var payload = ModulePayloadReader.Read(stream, metadata, entry, cancellation);
        if (payload.Sha256 != tag.Sha256) throw new CacheException("DUMP_CHANGED", "A source tag changed after selecting campaign layers.");
        var compatibleChief = chiefAnimation is not null && ChiefAnimationCompatibility.AppliesTo(tag);
        var tagBytes = payload.Bytes;
        if (compatibleChief)
        {
            if (entry.ResourceCount != 1) throw new CacheException("CHIEF_ANIMATION_COMPATIBILITY", "Chief's campaign graph has an unsupported local resource layout.");
            var localResource = metadata.Entry(metadata.Resource(entry.ResourceIndex));
            if (localResource.Parent != entry.Index || localResource.ResourceCount != 0)
                throw new CacheException("CHIEF_ANIMATION_COMPATIBILITY", "Chief's campaign animation resource has an unsupported owner or children.");
            tagBytes = chiefAnimation!.Replace(payload.Bytes, ModulePayloadReader.ReadResource(stream, metadata, localResource, cancellation).Bytes);
        }
        tagBytes = PrepareMaterial(tag.Identity.Group, tagBytes, clonedShaders);
        var document = new TagDocument(tagBytes); var converted = converter.Convert(tag.Identity.Group, document);
        int[] Children(ModuleEntry value) => Enumerable.Range(value.ResourceIndex, value.ResourceCount).Select(metadata.Resource).ToArray();
        void Add(ModuleEntry value, byte[]? data, string method)
        {
            if (!emitted.Add(value.Index)) throw new CacheException("RESOURCE_GRAPH_DUPLICATE", "A resource is claimed more than once in the selected campaign graph.");
            if (data is null && (value.StoredSize != 0 || value.LogicalSize != 0)) throw new CacheException("RESOURCE_STRIPPED_INVALID", "An empty resource still declares stored or logical bytes.");
            emit(value, Children(value), data, method);
        }
        Add(entry, converted.Bytes, compatibleChief ? "NativeChiefAnimationGraph" : converted.Method);
        if (tag.Identity.Group == "bitm" && document.Metadata.Schema == BitmapConverter.SourceTagSchema)
        {
            var children = Children(entry);
            var imageRef = document.Structures.Single(x => x.FieldBlock == 0 && x.FieldOffset == 240);
            var images = imageRef.Target < 0 ? [] : document.Block(imageRef.Target).ToArray();
            if (images.Length != children.Length * 40) throw new CacheException("BITMAP_IMAGES", "The bitmap image count differs from its resource graph.");
            for (var j = 0; j < children.Length; j++)
            {
                var child = metadata.Entry(children[j]); if (child.Parent != entry.Index) throw Parent();
                var chunks = Children(child);
                if (child.StoredSize == 0)
                {
                    Add(child, null, "StrippedLayerResource");
                    foreach (var chunk in chunks.Select(metadata.Entry))
                    {
                        if (chunk.Parent != child.Index || chunk.ResourceCount != 0 || chunk.StoredSize != 0 || chunk.LogicalSize != 0)
                            throw new CacheException("BITMAP_STRIPPED_CHUNKS", "A stripped texture has a stored or unsupported streamed chunk.");
                        Add(chunk, null, "StrippedLayerResource");
                    }
                    continue;
                }
                var chunkEntries = chunks.Select(metadata.Entry).ToArray();
                if (chunkEntries.Any(x => x.Parent != child.Index || x.ResourceCount != 0)) throw Parent();
                var chunkBytes = chunkEntries.Select(x => ModulePayloadReader.ReadResource(stream, metadata, x, cancellation).Bytes).ToArray();
                var resource = new TagDocument(ModulePayloadReader.ReadResource(stream, metadata, child, cancellation).Bytes, resource: true);
                var bitmap = BitmapConverter.Convert(images.AsSpan(j * 40, 40), resource, chunkBytes, TextureAddresses.BuiltIn, cancellation);
                var check = converter.Convert("bitm/resource", new TagDocument(bitmap.Resource, resource: true));
                if (check.Method != "NativeLayout") throw new CacheException("BITMAP_NATIVE_LAYOUT", "The converted texture resource doesn't match Forge's native layout.");
                Add(child, bitmap.Resource, "UntiledBitmapResource");
                for (var k = 0; k < chunks.Length; k++) Add(chunkEntries[k], bitmap.Chunks[k], "UntiledBitmapMip");
            }
        }
        else
        {
            Queue<(int Index, int Parent)> pending = new(Children(entry).Select(x => (x, entry.Index)));
            while (pending.TryDequeue(out var next))
            {
                cancellation.ThrowIfCancellationRequested(); var child = metadata.Entry(next.Index);
                if (child.Parent != next.Parent) throw Parent();
                byte[]? data = child.StoredSize == 0 ? null : ModulePayloadReader.ReadResource(stream, metadata, child, cancellation).Bytes;
                var method = data is null ? "StrippedLayerResource" : "RawResource";
                if (data is not null && data.AsSpan().StartsWith("ucsh"u8))
                {
                    var value = converter.Convert(tag.Identity.Group + "/resource", new TagDocument(data, resource: true)); data = value.Bytes; method = value.Method;
                }
                Add(child, data, method);
                foreach (var item in Children(child)) pending.Enqueue((item, child.Index));
            }
        }
    }

    public static byte[] Read(string root, ConvertedAssetBatch batch, ConvertedAsset asset, CancellationToken cancellation = default) =>
        Read(root, batch, asset, cancellation, null);

    internal static byte[] Read(string root, ConvertedAssetBatch batch, ConvertedAsset asset, CancellationToken cancellation, StreamingAssetReader? streaming, bool consume = false)
    {
        if (batch.Rules != Rules || asset.Length <= 0) throw InputFiles.Damaged();
        if (asset.Offset == -1) return (streaming ?? throw InputFiles.Damaged()).Read(batch, asset, cancellation, consume);
        using var stream = File.OpenRead(SafePaths.Child(root, InputFiles.PathFor("asset-packs", batch.PackId, ".pack")));
        if (!batch.Assets.Contains(asset)) throw InputFiles.Damaged();
        CheckHeader(stream);
        return ReadRecord(stream, batch.PackBytes, asset, cancellation);
    }

    public static byte[] PrepareMaterial(string group, byte[] bytes, IReadOnlySet<AssetReference> clonedShaders)
    {
        if (group != "mat ") return bytes;
        var document = new TagDocument(bytes);
        if (document.Metadata.Dependencies.Any(x => x.Identity.Group == "mats" && clonedShaders.Contains(x.Identity))) return bytes;
        return MaterialLayoutConversion.Repair(new TagFile(bytes)).Bytes;
    }

    internal static void Verify(string root, ConvertedAssetBatch batch, CancellationToken cancellation)
    {
        using var stream = File.OpenRead(SafePaths.Child(root, InputFiles.PathFor("asset-packs", batch.PackId, ".pack")));
        VerifyStream(stream, batch, cancellation);
    }

    internal static void VerifyStream(FileStream stream, ConvertedAssetBatch batch, CancellationToken cancellation)
    {
        if (stream.Length != batch.PackBytes) throw InputFiles.Damaged();
        CheckHeader(stream);
        using var packHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        stream.Position = 0; Span<byte> prefix = stackalloc byte[8]; stream.ReadExactly(prefix); packHash.AppendData(prefix);
        var buffer = new byte[256 * 1024]; long cursor = Header.Length;
        Span<byte> row = stackalloc byte[36];
        foreach (var asset in batch.Assets)
        {
            cancellation.ThrowIfCancellationRequested();
            if (asset.Length == 0)
            {
                if (asset.Offset != 0 || asset.Sha256 is not null) throw InputFiles.Damaged();
                continue;
            }
            if (asset.Length < 0 || asset.Length > ModulePayloadReader.MaximumResourceBytes ||
                asset.Offset != cursor + 36 || asset.Offset > stream.Length - asset.Length || asset.Sha256 is null)
                throw InputFiles.Damaged();
            stream.ReadExactly(row); packHash.AppendData(row);
            if (BinaryPrimitives.ReadInt32LittleEndian(row) != asset.Length ||
                System.Convert.ToHexString(row[4..]) != asset.Sha256) throw InputFiles.Damaged();
            using var payloadHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (var left = asset.Length; left > 0;)
            {
                cancellation.ThrowIfCancellationRequested();
                var take = Math.Min(left, buffer.Length);
                stream.ReadExactly(buffer.AsSpan(0, take));
                packHash.AppendData(buffer, 0, take); payloadHash.AppendData(buffer, 0, take);
                left -= take;
            }
            if (System.Convert.ToHexString(payloadHash.GetHashAndReset()) != asset.Sha256) throw InputFiles.Damaged();
            cursor = asset.Offset + asset.Length;
        }
        if (cursor != stream.Length || System.Convert.ToHexString(packHash.GetHashAndReset()) != batch.PackId)
            throw InputFiles.Damaged();
    }

    private static byte[] ReadRecord(FileStream stream, long length, ConvertedAsset asset, CancellationToken cancellation)
    {
        if (stream.Length != length || asset.Length <= 0 || asset.Length > ModulePayloadReader.MaximumResourceBytes || asset.Offset < 44 || asset.Offset > length - asset.Length || asset.Sha256 is null) throw InputFiles.Damaged();
        stream.Position = asset.Offset - 36; Span<byte> record = stackalloc byte[36]; stream.ReadExactly(record);
        if (BinaryPrimitives.ReadInt32LittleEndian(record) != asset.Length || System.Convert.ToHexString(record[4..]) != asset.Sha256) throw InputFiles.Damaged();
        var bytes = new byte[asset.Length];
        for (var at = 0; at < bytes.Length;)
        { cancellation.ThrowIfCancellationRequested(); var take = Math.Min(256 * 1024, bytes.Length - at); stream.ReadExactly(bytes.AsSpan(at, take)); at += take; }
        if (InputFiles.Hash(bytes) != asset.Sha256) throw InputFiles.Damaged(); return bytes;
    }

    private static void CheckHeader(FileStream stream)
    { stream.Position = 0; Span<byte> header = stackalloc byte[8]; stream.ReadExactly(header); if (!header.SequenceEqual(Header)) throw InputFiles.Damaged(); }

    private static CacheException Parent() => new("RESOURCE_PARENT", "A resource belongs to a different tag or has an unsupported child graph.");
}

internal sealed class ConvertedAssetWriter : IDisposable
{
    private readonly string root, temporary;
    private readonly FileStream? stream;
    private long logicalBytes;
    private readonly List<ConvertedAsset> assets = [];
    private readonly List<(int Item, int BlockCount)> blockCounts = [];
    public int TagCount { get; private set; }
    public IReadOnlyList<(int Item, int BlockCount)> BlockCounts => blockCounts;

    public ConvertedAssetWriter(string root, bool metadataOnly = false)
    {
        this.root = root; temporary = "";
        if (metadataOnly) return;
        Directory.CreateDirectory(SafePaths.Child(root, "archive/converter/generated/work"));
        temporary = SafePaths.Child(root, "archive/converter/generated/work/" + Guid.NewGuid().ToString("N") + ".tmp");
        stream = new(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); stream.Write(ConvertedAssets.Header);
    }

    public void Add(ModuleEntry entry, int[] resources, byte[]? bytes, string method)
    {
        if (entry.Parent == -1) TagCount++;
        if (bytes is null) { assets.Add(new(entry.Index, entry.Name, entry.Raw, resources, 0, 0, null, method)); return; }
        if (bytes.Length > 0) blockCounts.Add((entry.Index, AssetBlockCounts.CountBlocks(bytes)));
        Span<byte> header = stackalloc byte[36]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length); SHA256.HashData(bytes, header[4..]); stream?.Write(header);
        assets.Add(new(entry.Index, entry.Name, entry.Raw, resources, stream?.Position ?? -1, bytes.Length, Convert.ToHexString(header[4..]), method)); stream?.Write(bytes); logicalBytes += bytes.Length;
    }

    public ConvertedAssetBatch Complete(string key, string source, string digest, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (stream is null)
        {
            var rows = assets.ToArray();
            var identity = InputFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(rows, ConverterJsonContext.Default.ConvertedAssetArray));
            return new(ConvertedAssets.Rules, key, source, digest, identity, logicalBytes, rows);
        }
        stream.Flush(true); var length = stream.Length; stream.Position = 0; var id = InputFiles.Digest(stream, cancellation);
        var batch = new ConvertedAssetBatch(ConvertedAssets.Rules, key, source, digest, id, length, assets.ToArray());
        ConvertedAssets.VerifyStream(stream, batch, cancellation); stream.Dispose();
        var destination = SafePaths.Child(root, InputFiles.PathFor("asset-packs", id, ".pack")); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        cancellation.ThrowIfCancellationRequested();
        if (!CacheFileReuse.MatchesDigest(destination, length, id, cancellation))
        {
            try
            {
                File.Move(temporary, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!CacheFileReuse.MatchesDigest(destination, length, id, cancellation))
                    throw;
            }
        }
        return batch;
    }

    public void Dispose()
    {
        stream?.Dispose();
        if (File.Exists(temporary))
        {
            try { File.Delete(temporary); } catch { }
        }
    }
}
