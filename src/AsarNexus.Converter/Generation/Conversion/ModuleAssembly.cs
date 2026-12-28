// Adapted source-generation algorithm; inputs are collected from the selected games.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record ModuleAssemblyRequest(ShaderPreparationRequest Shaders, string ShaderManifestId);
public sealed record AssembledModule(string OriginalPath, string RelativePath, string InputId, ModuleWriteResult Verified, string[] Scenarios, bool SharedBanks = false);
public sealed record AssembledCampaign(int Format, string Rules, string EffectivePlanId, string AssetsId, string ShadersId, string PackageFullName, AssembledModule[] Modules, UnresolvedDependency[] Unresolved)
{
    public NativeStringSelection[] SharedStrings { get; init; } = [];
}
public sealed record ModuleAssemblyResult(string State, string? ManifestId = null, int Modules = 0, int Reused = 0, long Bytes = 0, string? Code = null, string? Message = null, string? Details = null);

public static class ModuleAssembly
{
    public const string Rules = "campaign-module-assembly-7-grouped-zlib6";

    // Older recipes differ in payload storage order or zlib effort, not decoded layouts.
    public static bool IsCompatibleSnapshotRule(string rules) => rules is Rules or "campaign-module-assembly-6-zlib6" or "campaign-module-assembly-5";

    public static ModuleAssemblyResult Run(ModuleAssemblyRequest request, IProgress<IndexProgress> progress, CancellationToken cancellation)
    {
        var count = 0; var reused = 0; long total = 0; string? current = null; string? failedFile = null;
        try
        {
            var input = request.Shaders.Conversion.Inputs; var source = SourceDiscovery.Describe(input.SourceRoot); var cache = CacheFolders.Open(input.CacheRoot, source.Root, input.ForgeRoot);
            using var lease = new FileStream(SafePaths.Child(cache.Root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var catalog = new CatalogSnapshot(cache, source); var sourcePlan = BuildPlanStore.ReadVerified(cache, catalog, input.PlanId);
            var planId = request.Shaders.Conversion.EffectivePlanId;
            var plan = InputFiles.Read(cache.Root, InputFiles.PathFor("effective-plans", planId), 128L * 1024 * 1024, ConverterJsonContext.Default.EffectivePlan, planId);
            var assets = InputFiles.Read(cache.Root, InputFiles.PathFor("asset-manifests", request.Shaders.AssetsId), 8 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetManifest, request.Shaders.AssetsId);
            var shaders = InputFiles.Read(cache.Root, InputFiles.PathFor("shader-manifests", request.ShaderManifestId), 32 * 1024 * 1024, ConverterJsonContext.Default.ShaderManifest, request.ShaderManifestId);
            if (plan.Rules != EffectivePlanBuilder.Rules || plan.SourcePlanId != input.PlanId || plan.InputFingerprint != catalog.Fingerprint ||
                assets.Format != 1 || assets.Rules != ConvertedAssets.Rules || assets.EffectivePlanId != planId ||
                shaders.Format != 1 || shaders.Rules != ShaderPreparation.Rules || shaders.EffectivePlanId != planId || shaders.AssetsId != request.Shaders.AssetsId || shaders.NativeModulesId != plan.NativeManifestId) throw InputFiles.Damaged();
            var native = InputFiles.Read(cache.Root, InputFiles.PathFor("native-manifests", plan.NativeManifestId), 1024 * 1024, ConverterJsonContext.Default.NativeModuleManifest, plan.NativeManifestId);
            if (native.PackageFullName != input.PackageFullName || native.Rules != NativeModuleCache.Rules) throw InputFiles.Damaged();
            var schemas = InputFiles.Read(cache.Root, InputFiles.PathFor("native-schemas", plan.SchemaId), 4 * 1024 * 1024, ConverterJsonContext.Default.NativeSchemaSnapshot, plan.SchemaId);
            var converter = new StructuralConverter(schemas);
            var chief = ChiefAnimationCompatibility.Load(cache.Root, plan, cancellation);
            var sharedStrings = NativeSharedStrings.Load(cache.Root, native, plan.Tags, converter, cancellation);
            var batches = assets.BatchIds.Select(id => InputFiles.Read(cache.Root, InputFiles.PathFor("asset-batches", id), 32 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetBatch, id)).ToDictionary(x => x.SourceFile);
            Dictionary<(string File, int Item), int> blockCounts = [];
            foreach (var batch in batches.Values)
            {
                cancellation.ThrowIfCancellationRequested();
                var counts = AssetBlockCounts.TryRead(cache.Root, batch.Key);
                if (counts is null) continue;
                foreach (var (item, blocks) in counts)
                    blockCounts[(batch.SourceFile, item)] = blocks;
            }
            var converted = batches.Values.SelectMany(b => b.Assets.Select(a => (Batch: b, Asset: a))).ToDictionary(x => (x.Batch.SourceFile, x.Asset.Item));
            var shaderTags = shaders.Definitions.ToDictionary(x => (x.File, x.Item)); var tags = plan.Tags.ToDictionary(x => (x.File, x.Item));
            var resolutions = plan.SourceDependencies.ToDictionary(x => x.Requested); var files = catalog.Files.ToDictionary(x => x.Path);
            var clones = plan.SourceDependencies.Where(x => x.CloneIdentity is not null)
                .ToDictionary(x => x.Requested, x => x.CloneIdentity!);
            var clonedRequested = clones.Keys.ToHashSet();
            var cloneTags = PhysicalClones(plan.Tags, clones);
            string CloneRow((string File, int Item) key, byte[] entry, string name)
            {
                if (!cloneTags.TryGetValue(key, out var clone)) return name;
                if (U(entry, 44) != Hex(clone.Source.TagId) || BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(48)) != Hex64(clone.Source.AssetId))
                    throw Invalid("A cloned material shader entry does not carry its source identity.");
                WI(entry, 44, unchecked((int)Hex(clone.Clone.TagId)));
                BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(48), Hex64(clone.Clone.AssetId));
                return MaterialShaderIdentities.Name(name);
            }
            var scopes = sourcePlan.Bundle.Scenarios.ToDictionary(s => s, s => plan.RootModules.Where(f => Belongs(f, s)).ToHashSet(StringComparer.Ordinal));
            var extras = scopes.ToDictionary(x => x.Key, x => Extras(plan, x.Value, tags, resolutions, clones));

            ModuleWritePayload? Asset(string file, ConvertedAsset asset, StreamingAssetReader streaming)
            {
                if (asset.Length == 0) return null;
                byte[] bytes;
                if (shaderTags.TryGetValue((file, asset.Item), out var shader))
                {
                    if (asset.Sha256 != shader.SourceSha256) throw InputFiles.Damaged();
                    bytes = ShaderPreparation.ReadPayload(cache.Root, shader.OutputSha256);
                }
                else bytes = ConvertedAssets.Read(cache.Root, batches[file], asset, cancellation, streaming, consume: true);
                return new(MaterialShaderIdentities.Repoint(bytes, clones));
            }
            (Func<ModuleWritePayload?> Payload, int ExpectedBlocks) AssetWriter(string file, ConvertedAsset asset, byte[] row, StreamingAssetReader streaming)
            {
                if (sharedStrings.TryReplace(row, asset.Name, out var nativeBytes))
                    return (() => new(nativeBytes), AssetBlockCounts.CountBlocks(nativeBytes));
                if (asset.Length == 0) return (static () => null, 0);
                var expectedBlocks = blockCounts.TryGetValue((file, asset.Item), out var expected) ? expected : -1;
                return (() => Asset(file, asset, streaming), expectedBlocks);
            }

            var orderedFiles = plan.RootModules.Order(StringComparer.Ordinal).ToArray();
            var totalModules = orderedFiles.Length + 1;
            var outputs = new AssembledModule[totalModules];
            var moduleReuse = new ModuleReuseStore(cache.Root, rebuild: input.Rebuild);
            var progressGate = new Lock();
            var lastProgress = Stopwatch.StartNew(); string? lastStage = null;
            void ReportStageProgress(string stage, string file)
            {
                lock (progressGate)
                    progress.Report(new(stage, Volatile.Read(ref count), totalModules, file, Volatile.Read(ref reused)));
            }
            void ReportModuleProgress(string file, ModuleWriteProgress value)
            {
                lock (progressGate)
                {
                    if (lastStage == value.Stage && lastProgress.ElapsedMilliseconds < 500 && value.Completed != value.Total) return;
                    lastStage = value.Stage; lastProgress.Restart();
                    progress.Report(ModuleProgress(file, value, Volatile.Read(ref count), totalModules, Volatile.Read(ref reused)));
                }
            }

            var moduleWorkers = Math.Clamp(Environment.ProcessorCount / 4, 2, 8);
            var baseCompressionWorkers = Math.Clamp(Math.Min(Environment.ProcessorCount, 24) / Math.Max(1, moduleWorkers), 2, 6);
            var activeWriters = 0;
            var remainingModules = orderedFiles.Length;
            int ResolveModuleCompressionWorkers()
            {
                var active = Math.Max(1, Volatile.Read(ref activeWriters));
                var remaining = Volatile.Read(ref remainingModules);
                var cap = remaining <= moduleWorkers ? Math.Min(Environment.ProcessorCount, 16) : 6;
                return Math.Clamp(Math.Min(Environment.ProcessorCount, 24) / active, 2, Math.Max(2, cap));
            }

            AssembledModule Publish(string original, string[] scenarios, ModuleWriteLayout layout, int workers,
                Func<int>? workerProvider = null, bool shared = false)
            {
                var key = InputFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(
                    new ModuleAssemblyKey(Rules, planId, request.Shaders.AssetsId, request.ShaderManifestId, original,
                        layout.Header, layout.Entries.Select(x => x.Raw).ToArray(), layout.Strings, layout.Resources, layout.ResourceBoundary),
                    ConverterJsonContext.Default.ModuleAssemblyKey));
                var relative = "campaign/modules/" + key.ToLowerInvariant() + "/" + Path.GetFileName(original);
                var (result, wasReused) = moduleReuse.GetOrWrite(key, original, relative, scenarios, shared,
                    () =>
                    {
                        Interlocked.Increment(ref activeWriters);
                        try
                        {
                            return ModuleWriter.WriteWithWorkers(SafePaths.Child(cache.Root, relative), layout, workers,
                                cancellation, value => ReportModuleProgress(original, value), verifyReadback: false,
                                compressionWorkerProvider: workerProvider);
                        }
                        finally { Interlocked.Decrement(ref activeWriters); }
                    },
                    cancellation, value => ReportModuleProgress(original, value));
                if (wasReused) Interlocked.Increment(ref reused);
                return result;
            }

            AssembledModule AssembleRootModule(string file, StreamingAssetReader streaming)
            {
                var path = SafePaths.Child(source.Root, file); var metadata = FileMetadata.Read(path, "Module", cancellation);
                if (metadata.Digest != files[file].Digest || metadata.FileLength != files[file].Length) throw new CacheException("DUMP_CHANGED", "A mission module changed after indexing.");
                var scenarios = scopes.Where(x => x.Value.Contains(file)).Select(x => x.Key).ToArray(); if (scenarios.Length != 1) throw Invalid("A mission module has an ambiguous campaign scope.");
                var platform = file.Contains("/x1/", StringComparison.Ordinal) ? "pc" : "any";
                var append = Path.GetFileName(file) == Path.GetFileName(scenarios[0]) + "-rtx-1.module" ? extras[scenarios[0]].Where(x => Platform(x.File) == platform).ToArray() : [];
                var originalEntries = Enumerable.Range(0, metadata.ItemCount).Select(metadata.Entry).ToArray();
                var moduleHeader = metadata.Header;
                var manifestClones = plan.Tags.Where(x => scopes[scenarios[0]].Contains(x.File)).Concat(extras[scenarios[0]])
                    .Where(x => cloneTags.ContainsKey((x.File, x.Item)))
                    .Select(x => cloneTags[(x.File, x.Item)])
                    .Select(x => (Hex(x.Source.TagId), Hex(x.Clone.TagId))).Distinct().ToArray();
                var boundary = checked((int)U(metadata.Header, 24)); var shift = append.Length;
                if (boundary > metadata.ItemCount) throw Invalid("The source resource boundary is invalid.");
                int Translate(int index) => index >= boundary ? checked(index + shift) : index;
                Dictionary<(string File, int Item), ConvertedAsset> additions = [];
                foreach (var tag in append)
                {
                    Queue<int> pending = new([tag.Item]);
                    while (pending.TryDequeue(out var index))
                    {
                        var key = (tag.File, index); if (additions.ContainsKey(key)) throw Invalid("Appended dependencies share a resource unexpectedly.");
                        if (!converted.TryGetValue(key, out var value)) throw Invalid("A required dependency has no converted resource payload.");
                        additions.Add(key, value.Asset); foreach (var child in value.Asset.Resources) pending.Enqueue(child);
                    }
                }
                var roots = additions.Where(x => I(x.Value.Entry, 4) == -1).ToArray(); var resources = additions.Where(x => I(x.Value.Entry, 4) != -1).ToArray();
                if (roots.Length != shift) throw Invalid("Dependency root counts changed during module assembly.");
                var mapping = roots.Select((x, i) => (x.Key, Index: boundary + i)).Concat(resources.Select((x, i) => (x.Key, Index: metadata.ItemCount + shift + i))).ToDictionary(x => x.Key, x => x.Index);
                var rows = originalEntries.Take(boundary).Select(x => (byte[])x.Raw.Clone()).Concat(roots.Select(x => (byte[])x.Value.Entry.Clone()))
                    .Concat(originalEntries.Skip(boundary).Select(x => (byte[])x.Raw.Clone())).Concat(resources.Select(x => (byte[])x.Value.Entry.Clone())).ToArray();
                var resourceTable = Enumerable.Range(0, metadata.ResourceCount).Select(i => Translate(metadata.Resource(i))).ToList();
                using var strings = new MemoryStream(); var oldTables = metadata.Tables;
                strings.Write(oldTables.AsSpan(metadata.HeaderSize + metadata.ItemCount * 88, checked((int)U(metadata.Header, 28))));
                Dictionary<int, (Func<ModuleWritePayload?> Payload, int ExpectedBlocks)> work = [];
                foreach (var entry in originalEntries)
                {
                    var index = Translate(entry.Index); if (entry.Parent >= 0) WI(rows[index], 4, Translate(entry.Parent));
                    if (cloneTags.ContainsKey((file, entry.Index)))
                    {
                        var name = CloneRow((file, entry.Index), rows[index], entry.Name);
                        WI(rows[index], 0, checked((int)strings.Position)); strings.Write(Encoding.UTF8.GetBytes(name)); strings.WriteByte(0);
                    }
                    if (converted.TryGetValue((file, entry.Index), out var asset))
                    {
                        if (!asset.Asset.Entry.AsSpan().SequenceEqual(entry.Raw)) throw InputFiles.Damaged();
                        work.Add(index, AssetWriter(file, asset.Asset, rows[index], streaming));
                    }
                    else if (entry.StoredSize > 0)
                    {
                        if (entry.Parent != -1 || entry.TagId != "ffffffff" || entry.Name != "loadmanifest" || entry.Flags != 5 || entry.BlockCount != 0) throw Invalid("A stored mission entry was omitted from conversion.");
                        if (manifestClones.Length > 0)
                        {
                            if (entry.StoredSize > ModulePayloadReader.MaximumTagBytes) throw Invalid("The load manifest exceeds its size limit.");
                            byte[] sourceManifest;
                            using (var manifestStream = File.OpenRead(path))
                                sourceManifest = ModulePayloadReader.Read(manifestStream, metadata, entry, cancellation).Bytes;
                            var listed = MaterialShaderIdentities.Manifest(sourceManifest, manifestClones);
                            var compressed = MaterialShaderIdentities.Compress(listed);
                            if (compressed.Length >= listed.Length) compressed = listed;
                            WI(rows[index], 32, compressed.Length);
                            WI(rows[index], 36, listed.Length);
                            WI(moduleHeader, 20, listed.Length / 4);
                            BinaryPrimitives.WriteUInt64LittleEndian(rows[index].AsSpan(56), ModuleChecksum.Hash(listed));
                            work.Add(index, (() => new(listed, compressed), 0));
                            continue;
                        }
                        work.Add(index, (() =>
                        {
                            using var manifestStream = File.OpenRead(path);
                            var logical = ModulePayloadReader.Read(manifestStream, metadata, entry, cancellation).Bytes;
                            if (entry.StoredSize > ModulePayloadReader.MaximumTagBytes) throw Invalid("The load manifest exceeds its size limit.");
                            manifestStream.Position = metadata.TableBytes + entry.DataOffset; var stored = new byte[(int)entry.StoredSize]; manifestStream.ReadExactly(stored); return new(logical, stored);
                        }, 0));
                    }
                }
                foreach (var added in roots.Concat(resources))
                {
                    var entry = rows[mapping[added.Key]]; var priorParent = I(added.Value.Entry, 4);
                    WI(entry, 0, checked((int)strings.Position)); WI(entry, 4, priorParent == -1 ? -1 : mapping[(added.Key.File, priorParent)]);
                    WI(entry, 8, added.Value.Resources.Length); WI(entry, 12, resourceTable.Count);
                    var name = CloneRow(added.Key, entry, added.Value.Name);
                    strings.Write(Encoding.UTF8.GetBytes(name)); strings.WriteByte(0);
                    resourceTable.AddRange(added.Value.Resources.Select(x => mapping[(added.Key.File, x)]));
                    work.Add(mapping[added.Key], AssetWriter(added.Key.File, added.Value, entry, streaming));
                }
                var writeEntries = new ModuleWriteEntry[rows.Length];
                for (var i = 0; i < rows.Length; i++)
                    writeEntries[i] = work.TryGetValue(i, out var item)
                        ? new(rows[i], item.Payload, item.ExpectedBlocks)
                        : new(rows[i], static () => null, 0);
                var layout = new ModuleWriteLayout(moduleHeader, writeEntries, strings.ToArray(), resourceTable.ToArray(), boundary + shift);
                return Publish(file.Replace("/x1/", "/pc/", StringComparison.Ordinal), scenarios, layout,
                    baseCompressionWorkers, ResolveModuleCompressionWorkers);
            }

            // Longest-Processing-Time-First (LPT): launch largest modules at t=0, fill tail gaps with tiny modules.
            var dispatchOrder = Enumerable.Range(0, orderedFiles.Length)
                .OrderByDescending(i => files[orderedFiles[i]].Length)
                .ThenBy(i => i)
                .ToArray();

            using (var workerStreaming = new ThreadLocal<StreamingAssetReader>(
                () => new StreamingAssetReader(source.Root, tags, converter, chief, clonedRequested),
                trackAllValues: true))
            {
                try
                {
                    try
                    {
                        Parallel.ForEach(dispatchOrder,
                            new ParallelOptions { MaxDegreeOfParallelism = moduleWorkers, CancellationToken = cancellation },
                            fileIndex =>
                            {
                                var file = orderedFiles[fileIndex];
                                try
                                {
                                    cancellation.ThrowIfCancellationRequested();
                                    Volatile.Write(ref current, file);
                                    ReportStageProgress("Writing verified campaign modules", file);
                                    var streaming = workerStreaming.Value!;
                                    var output = AssembleRootModule(file, streaming);
                                    streaming.VerifyActiveSource();
                                    outputs[fileIndex] = output;
                                    Interlocked.Increment(ref count);
                                    Interlocked.Add(ref total, output.Verified.Bytes);
                                    Interlocked.Decrement(ref remainingModules);
                                    ReportStageProgress("Writing verified campaign modules", file);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    Interlocked.CompareExchange(ref failedFile, file, null);
                                    throw;
                                }
                            });
                    }
                    catch (AggregateException error)
                    {
                        var flattened = error.Flatten();
                        if (flattened.InnerExceptions.All(x => x is OperationCanceledException))
                            throw flattened.InnerExceptions[0];
                        var first = flattened.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException)
                            ?? flattened.InnerExceptions[0];
                        ExceptionDispatchInfo.Capture(first).Throw();
                    }
                }
                finally
                {
                    foreach (var reader in workerStreaming.Values) reader.Dispose();
                }
            }

            var sharedIndex = orderedFiles.Length;
            Volatile.Write(ref current, "Shared campaign shaders");
            ReportStageProgress("Writing shared campaign shaders", "Shared campaign shaders");
            var bankCount = shaders.Banks.Length; List<ModuleWriteEntry> bankEntries = []; using var bankStrings = new MemoryStream();
            var nativeTables = native.Modules.ToDictionary(x => x.Path, x => FileMetadata.Read(SafePaths.Child(cache.Root, x.RelativePath), "Module", cancellation));
            foreach (var resource in new[] { false, true })
            for (var i = 0; i < bankCount; i++)
            {
                var bank = shaders.Banks[i]; var table = nativeTables[bank.NativeModule]; var control = table.Entry(resource ? bank.NativeResource : bank.NativeTag); var raw = (byte[])control.Raw.Clone();
                WI(raw, 0, checked((int)bankStrings.Position)); WI(raw, 4, resource ? i : -1); WI(raw, 8, resource ? 0 : 1); WI(raw, 12, resource ? bankCount : i);
                bankStrings.Write(Encoding.UTF8.GetBytes(control.Name)); bankStrings.WriteByte(0); var hash = resource ? bank.ResourceSha256 : bank.TagSha256;
                bankEntries.Add(new(raw, () => new(ShaderPreparation.ReadPayload(cache.Root, hash), RehashAsset: true)));
            }
            var header = new byte[56]; "mohd"u8.CopyTo(header); BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(request.ShaderManifestId)));
            var patch = native.Modules.Where(x => x.Path.Contains("/pc/", StringComparison.Ordinal)).Select(x => EffectivePlanBuilder.Rank(x.Path, 0).Patch).Max() + 1;
            var sharedPath = $"deploy/pc/levels/globals-rtx-{patch}-1.module";
            if (native.Modules.Any(x => x.Path == sharedPath)) throw Invalid("The shared shader layer collides with an installed module.");
            var shared = Publish(sharedPath, sourcePlan.Bundle.Scenarios,
                new(header, bankEntries.ToArray(), bankStrings.ToArray(), Enumerable.Range(bankCount, bankCount).ToArray(), bankCount),
                Math.Clamp(Environment.ProcessorCount, 1, 16), shared: true);
            outputs[sharedIndex] = shared;
            Interlocked.Increment(ref count);
            Interlocked.Add(ref total, shared.Verified.Bytes);
            ReportStageProgress("Writing verified campaign modules", sharedPath);
            var manifest = new AssembledCampaign(1, Rules, planId, request.Shaders.AssetsId, request.ShaderManifestId, input.PackageFullName, outputs, plan.Unresolved)
                { SharedStrings = sharedStrings.Selections };
            cancellation.ThrowIfCancellationRequested(); var id = InputFiles.Save(cache.Root, "game-manifests", manifest, ConverterJsonContext.Default.AssembledCampaign);
            var finalCount = Volatile.Read(ref count); var finalReused = Volatile.Read(ref reused); var finalTotal = Volatile.Read(ref total);
            CacheLog.Write(cache.Root, $"Assembled game modules {id}: {finalCount} modules, {finalTotal} bytes, every payload and native integrity block verified. Audio and runtime preparation remain required.");
            return new("Assembled", id, finalCount, finalReused, finalTotal, Message: "Game modules built and verified. Audio and runtime preparation are still required.");
        }
        catch (OperationCanceledException) { return new("Paused", Modules: Volatile.Read(ref count), Reused: Volatile.Read(ref reused), Bytes: Volatile.Read(ref total), Message: "Module assembly paused. Completed modules were kept."); }
        catch (Exception e) { return new("Failed", Modules: Volatile.Read(ref count), Reused: Volatile.Read(ref reused), Bytes: Volatile.Read(ref total), Code: e is ICodedConverterError known ? known.Code : "MODULE_ASSEMBLY_FAILED", Message: e.Message, Details: (Volatile.Read(ref failedFile) ?? Volatile.Read(ref current)) + Environment.NewLine + e); }
    }

    internal static IndexProgress ModuleProgress(string file, ModuleWriteProgress value, int completedModules, int totalModules, int reused)
    {
        var unit = value.Stage.EndsWith("(MiB)", StringComparison.Ordinal) ? 1024L * 1024 : 1;
        return new(value.Stage, checked((int)((value.Completed + unit - 1) / unit)),
            checked((int)((value.Total + unit - 1) / unit)), file, reused, completedModules, totalModules);
    }

    public static Dictionary<(string File, int Item), (AssetReference Source, AssetReference Clone)> PhysicalClones(
        IEnumerable<EffectiveTag> tags, IReadOnlyDictionary<AssetReference, AssetReference> clones) =>
        tags.Where(x => clones.ContainsKey(x.Identity))
            .ToDictionary(x => (x.File, x.Item), x => (Source: x.Identity, Clone: clones[x.Identity]));

    public static EffectiveTag[] Extras(EffectivePlan plan, HashSet<string> files,
        Dictionary<(string File, int Item), EffectiveTag> tags,
        Dictionary<AssetReference, EffectiveDependency> resolutions,
        IReadOnlyDictionary<AssetReference, AssetReference> clones)
    {
        AssetReference OutputIdentity(EffectiveTag tag) =>
            clones.TryGetValue(tag.Identity, out var clone) ? clone : tag.Identity;
        var roots = plan.Tags.Where(x => files.Contains(x.File)).ToArray();
        var existing = roots.Select(x => (OutputIdentity(x).Group, OutputIdentity(x).TagId)).ToHashSet();
        Queue<EffectiveTag> pending = new(roots); HashSet<(string File, int Item)> seen = []; List<EffectiveTag> extras = [];
        while (pending.TryDequeue(out var tag))
        {
            if (!seen.Add((tag.File, tag.Item))) continue;
            if (!existing.Contains((OutputIdentity(tag).Group, OutputIdentity(tag).TagId))) extras.Add(tag);
            foreach (var dependency in tag.Metadata.Dependencies)
                if (resolutions.TryGetValue(dependency.Identity, out var found)) pending.Enqueue(tags[(found.File, found.Item)]);
        }
        return extras.GroupBy(x => (Platform(x.File), OutputIdentity(x).Group, OutputIdentity(x).TagId)).Select(group =>
        {
            if (group.Select(x => OutputIdentity(x).AssetId).Distinct().Count() > 1)
                throw Invalid("Two appended dependencies use conflicting converted asset identities for the same tag ID.");
            return group.OrderBy(x => EffectivePlanBuilder.Rank(x.File, x.Item)).Last();
        }).OrderBy(x => OutputIdentity(x).Group, StringComparer.Ordinal).ThenBy(x => OutputIdentity(x).TagId, StringComparer.Ordinal).ToArray();
    }

    private static bool Belongs(string file, string scenario) => file.StartsWith("deploy/any/" + scenario + "-rtx-", StringComparison.Ordinal) || file.StartsWith("deploy/x1/" + scenario + "-rtx-", StringComparison.Ordinal);
    private static string Platform(string file) => file.Contains("/x1/", StringComparison.Ordinal) ? "pc" : "any";
    private static uint U(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static uint Hex(string value) => uint.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static ulong Hex64(string value) => ulong.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static int I(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
    private static void WI(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
    private static CacheException Invalid(string message) => new("MODULE_ASSEMBLY_UNSUPPORTED", message);
}
