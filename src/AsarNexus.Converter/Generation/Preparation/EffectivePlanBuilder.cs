using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Preparation;

public sealed record ConversionRequest(InputRequest Inputs, string NativeManifestId, string SchemaId);
public sealed record EffectiveTag(string File, int Item, string Name, AssetReference Identity, string Checksum, bool Root,
    string Sha256, int Bytes, TagMetadata Metadata, int[] Resources);
public sealed record NativeDependency(AssetReference Requested, string? Name, string File, int Item, AssetReference NativeIdentity, string Kind);
public sealed record EffectiveDependency(AssetReference Requested, string? Name, string File, int Item, string Kind,
    AssetReference? CloneIdentity = null);
public sealed record UnresolvedDependency(AssetReference Identity, string? Name, string Reason);
public sealed record EffectivePlan(int Format, string Rules, string SourcePlanId, string InputFingerprint, string NativeManifestId, string SchemaId,
    string Language, string[] RootModules, EffectiveTag[] Tags, EffectiveDependency[] SourceDependencies, NativeDependency[] NativeDependencies, UnresolvedDependency[] Unresolved);
public sealed record EffectivePlanResult(string State, string? ManifestId = null, int Tags = 0, int NativeDependencies = 0, int SourcePlatformMatches = 0,
    UnresolvedDependency[]? Unresolved = null, string? Code = null, string? Message = null, string? Details = null);

public static partial class EffectivePlanBuilder
{
    public const string Rules = "campaign-effective-layers-4";
    private sealed record NativeTag(string File, ModuleEntry Entry);

    [GeneratedRegex(@"-rtx-(\d+)-", RegexOptions.CultureInvariant)]
    private static partial Regex PatchNumberPattern();

    public static EffectivePlanResult Run(ConversionRequest request, IProgress<IndexProgress> progress, CancellationToken cancellation)
    {
        var input = request.Inputs;
        string? current = null;
        try
        {
            var source = SourceDiscovery.Describe(input.SourceRoot);
            var cache = CacheFolders.Open(input.CacheRoot, source.Root, input.ForgeRoot);
            using var lease = new FileStream(SafePaths.Child(cache.Root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var catalog = new CatalogSnapshot(cache, source);
            var plan = BuildPlanStore.ReadVerified(cache, catalog, input.PlanId);
            var forge = ForgeReportStore.Read(cache, input.PackageFullName, input.PlanId) ?? throw new CacheException("FORGE_DATA_REQUIRED", "Prepare Forge data before resolving campaign layers.");
            var native = InputFiles.Read(cache.Root, InputFiles.PathFor("native-manifests", request.NativeManifestId), 1024 * 1024, ConverterJsonContext.Default.NativeModuleManifest, request.NativeManifestId);
            var schemas = InputFiles.Read(cache.Root, InputFiles.PathFor("native-schemas", request.SchemaId), 4 * 1024 * 1024, ConverterJsonContext.Default.NativeSchemaSnapshot, request.SchemaId);
            if (native.Format != 1 || native.Rules != NativeModuleCache.Rules || native.PackageFullName != input.PackageFullName || native.CatalogId != forge.CatalogId ||
                schemas.Format != 1 || schemas.Profile != ForgeSchemaRegistry.Profile || schemas.PackageFullName != input.PackageFullName)
                throw InputFiles.Damaged();
            var saved = InputCacheStore.ReadSummary(cache, input.PlanId, input.PackageFullName, forge.CatalogId) ?? throw new CacheException("INPUTS_REQUIRED", "Prepare source inputs before resolving campaign layers.");
            var inputManifest = InputCacheStore.ReadManifest(cache.Root, saved);
            var packs = inputManifest.Batches.Select(x => InputCacheStore.ReadBatch(cache.Root, x)).ToArray();
            var records = packs.SelectMany(b => b.Records.Select(r => (Batch: b, Record: r))).ToDictionary(x => x.Record.Sha256);
            var planned = plan.Tags.ToDictionary(x => (x.File, x.Item));
            progress.Report(new("Reading source identities", 0, 0));
            var all = catalog.AllTags();
            var exact = all.ToLookup(x => x.Identity);
            var byId = all.ToLookup(x => (x.Identity.Group, x.Identity.TagId));
            List<NativeTag> nativeTags = [];
            foreach (var module in native.Modules)
            {
                cancellation.ThrowIfCancellationRequested();
                current = module.Path;
                var metadata = FileMetadata.Read(SafePaths.Child(cache.Root, module.RelativePath), "Module", cancellation);
                if (metadata.FileLength != module.Length || metadata.Digest != module.TableDigest) throw InputFiles.Damaged();
                var tables = metadata.Tables;
                if (ModuleChecksum.Metadata(tables) != BinaryPrimitives.ReadUInt64LittleEndian(tables.AsSpan(48)))
                    throw new CacheException("NATIVE_METADATA_CHECKSUM", "A native module's checksum does not match its tables.");
                for (var i = 0; i < metadata.ItemCount; i++)
                {
                    var entry = metadata.Entry(i);
                    if (entry.StoredSize > 0 && entry.TagId != "ffffffff") nativeTags.Add(new(module.Path, entry));
                }
            }
            var nativeById = nativeTags.ToLookup(x => (x.Entry.Group, x.Entry.TagId));
            var metadataCache = new Dictionary<string, FileMetadata>(StringComparer.Ordinal);
            FileMetadata Module(string path)
            {
                if (metadataCache.TryGetValue(path, out var found)) return found;
                var expected = catalog.Files.Single(x => x.Path == path);
                var loaded = FileMetadata.Read(SafePaths.Child(source.Root, path), "Module", cancellation);
                if (expected.Digest != loaded.Digest || expected.Length != loaded.FileLength)
                    throw new CacheException("DUMP_CHANGED", "A source module changed after indexing. Reindex the dump and resume.");
                if (metadataCache.Count >= 16) metadataCache.Clear();
                metadataCache.Add(path, loaded);
                return loaded;
            }

            Dictionary<(string File, int Item), EffectiveTag> selected = [];
            Dictionary<AssetReference, HashSet<string>> names = [];
            Dictionary<AssetReference, int> processedNames = [];
            Dictionary<AssetReference, EffectiveDependency> resolved = [];
            Dictionary<AssetReference, NativeDependency> available = [];
            Dictionary<AssetReference, UnresolvedDependency> missing = [];
            Queue<AssetReference> pending = [];
            var rootFiles = plan.RootModules.ToHashSet(StringComparer.Ordinal);

            void Add(CatalogTag tag, bool root)
            {
                if (selected.ContainsKey((tag.File, tag.Item))) return;
                cancellation.ThrowIfCancellationRequested();
                current = tag.File + " / item " + tag.Item;
                var module = Module(tag.File);
                var entry = module.Entry(tag.Item);
                byte[] bytes;
                string hash;
                if (planned.TryGetValue((tag.File, tag.Item), out var existing) && records.TryGetValue(existing.PayloadSha256, out var record))
                {
                    bytes = InputPack.Read(cache.Root, record.Batch, record.Record, cancellation);
                    hash = existing.PayloadSha256;
                }
                else
                {
                    using var stream = File.OpenRead(SafePaths.Child(source.Root, tag.File));
                    var payload = ModulePayloadReader.Read(stream, module, entry, cancellation);
                    bytes = payload.Bytes;
                    hash = payload.Sha256;
                }
                var meta = TagMetadataReader.Read(bytes);
                selected.Add((tag.File, tag.Item), new(tag.File, tag.Item, tag.Name, tag.Identity, tag.Checksum, root, hash, bytes.Length, meta,
                    Enumerable.Range(entry.ResourceIndex, entry.ResourceCount).Select(module.Resource).ToArray()));
                foreach (var dep in meta.Dependencies)
                {
                    var name = dep.Name is null ? null : DependencyNames.Canonical(dep.Name);
                    if (!names.TryGetValue(dep.Identity, out var known)) names.Add(dep.Identity, known = new(StringComparer.Ordinal));
                    if (name is not null) known.Add(name);
                    pending.Enqueue(dep.Identity);
                }
                progress.Report(new("Resolving campaign layers", selected.Count, 0, current));
            }

            foreach (var root in all.Where(x => rootFiles.Contains(x.File)).OrderBy(x => x.File, StringComparer.Ordinal).ThenBy(x => x.Item))
                Add(root, true);

            while (pending.TryDequeue(out var identity))
            {
                cancellation.ThrowIfCancellationRequested();
                var aliases = names[identity];
                if (processedNames.TryGetValue(identity, out var count) && count == aliases.Count) continue;
                processedNames[identity] = aliases.Count;
                resolved.Remove(identity);
                available.Remove(identity);
                missing.Remove(identity);
                var name = aliases.Count == 1 ? aliases.Single() : null;
                var nativeChoices = nativeById[(identity.Group, identity.TagId)].Where(x => x.Entry.AssetId == identity.AssetId ||
                    (name is not null && DependencyNames.IsGenerated(x.Entry.Name) && DependencyNames.Canonical(x.Entry.Name) == name)).ToArray();
                var sourceChoices = exact[identity].ToArray();
                var global = !sourceChoices.Any(x => rootFiles.Contains(x.File)) && nativeChoices.Length > 0;
                var xboxShader = nativeChoices.Length > 0 && identity.Group == "mats" && sourceChoices.Length > 0;
                if (global && !xboxShader)
                {
                    var chosen = nativeChoices.OrderBy(x => Rank(x.File, x.Entry.Index)).Last();
                    available.Add(identity, new(identity, name, chosen.File, chosen.Entry.Index,
                        new(chosen.Entry.Group, chosen.Entry.TagId, chosen.Entry.AssetId), chosen.Entry.AssetId == identity.AssetId ? "ExactIdentity" : "GeneratedPlatformIdentity"));
                    continue;
                }
                var kind = xboxShader ? MaterialShaderIdentities.Kind : "ExactIdentity";
                if (sourceChoices.Length == 0 && name is not null)
                {
                    sourceChoices = byId[(identity.Group, identity.TagId)].Where(x => DependencyNames.IsGenerated(x.Name) && DependencyNames.Canonical(x.Name) == name).ToArray();
                    kind = "GeneratedPlatformIdentity";
                }
                if (sourceChoices.Length == 0)
                {
                    missing.Add(identity, new(identity, name, aliases.Count > 1 ? "Conflicting dependency names prevent a generated platform match." : "No stored source or compatible native identity was found."));
                    continue;
                }
                var preferred = sourceChoices.Where(x => rootFiles.Contains(x.File) || ForgePaths.IsGlobal(x.File.Replace("/x1/", "/pc/", StringComparison.Ordinal))).ToArray();
                var selectedTag = (preferred.Length > 0 ? preferred : sourceChoices).OrderBy(x => Rank(x.File, x.Item)).Last();
                resolved.Add(identity, new(identity, name, selectedTag.File, selectedTag.Item, kind));
                Add(selectedTag, rootFiles.Contains(selectedTag.File));
            }

            var tagIds = all.Select(x => x.Identity.TagId).Concat(nativeTags.Select(x => x.Entry.TagId)).Select(Hex32).ToHashSet();
            var assetIds = all.Select(x => x.Identity.AssetId).Concat(nativeTags.Select(x => x.Entry.AssetId)).Select(Hex64).ToHashSet();
            foreach (var shader in resolved.Values.Where(x => x.Kind == MaterialShaderIdentities.Kind)
                .OrderBy(x => x.Requested.TagId, StringComparer.Ordinal).ThenBy(x => x.Requested.AssetId, StringComparer.Ordinal).ToArray())
            {
                var clone = MaterialShaderIdentities.Assign(shader.Requested, tagIds.Contains, assetIds.Contains);
                tagIds.Add(Hex32(clone.TagId));
                assetIds.Add(Hex64(clone.AssetId));
                resolved[shader.Requested] = shader with { CloneIdentity = clone };
            }

            var effective = new EffectivePlan(1, Rules, input.PlanId, plan.InputFingerprint, request.NativeManifestId, request.SchemaId, plan.Language,
                plan.RootModules, selected.Values.OrderBy(x => x.File, StringComparer.Ordinal).ThenBy(x => x.Item).ToArray(),
                resolved.Values.OrderBy(x => x.Requested.Group, StringComparer.Ordinal).ThenBy(x => x.Requested.TagId, StringComparer.Ordinal).ThenBy(x => x.Requested.AssetId, StringComparer.Ordinal).ToArray(),
                available.Values.OrderBy(x => x.Requested.Group, StringComparer.Ordinal).ThenBy(x => x.Requested.TagId, StringComparer.Ordinal).ThenBy(x => x.Requested.AssetId, StringComparer.Ordinal).ToArray(),
                missing.Values.OrderBy(x => x.Identity.Group, StringComparer.Ordinal).ThenBy(x => x.Identity.TagId, StringComparer.Ordinal).ThenBy(x => x.Identity.AssetId, StringComparer.Ordinal).ToArray());
            cancellation.ThrowIfCancellationRequested();
            var id = InputFiles.Save(cache.Root, "effective-plans", effective, ConverterJsonContext.Default.EffectivePlan);
            CacheLog.Write(cache.Root, $"Effective source plan {id}: {selected.Count} physical tags, {available.Count} native dependencies, {missing.Count} unresolved. Conversion and runtime validation pending.");
            return new("Planned", id, selected.Count, available.Count, resolved.Values.Count(x => x.Kind == "GeneratedPlatformIdentity"), effective.Unresolved,
                Message: "Effective campaign layers saved. Platform identities still require native loader validation; no asset IDs were rewritten.");
        }
        catch (OperationCanceledException) { return new("Paused", Message: "Layer selection paused. Completed source inputs were kept."); }
        catch (Exception e)
        {
            var code = e is ICodedConverterError known ? known.Code : e is WinSqliteException sqlite ? sqlite.Code : "EFFECTIVE_PLAN_FAILED";
            return new("Failed", Code: code, Message: e.Message, Details: $"Tag: {current}\n{e}");
        }
    }

    private static uint Hex32(string value) => uint.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static ulong Hex64(string value) => ulong.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    public static (int Patch, bool Platform, int Item, string Path) Rank(string path, int item)
    {
        var match = PatchNumberPattern().Match(Path.GetFileName(path));
        var patch = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return (patch, path.Contains("/x1/", StringComparison.Ordinal) || path.Contains("/pc/", StringComparison.Ordinal), item, path);
    }
}
