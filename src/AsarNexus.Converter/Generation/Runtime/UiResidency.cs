// Adapted source-generation algorithm; inputs are collected from the selected games.
using System.Globalization;
using System.Text;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Runtime;

public sealed record UiResidencyResult(string State, string? ConfigId = null, int Assets = 0, int Versions = 0, string? Code = null, string? Message = null, string? Details = null);
public sealed record UiExistingModule(string OriginalPath, string RelativePath, long Bytes, string Sha256);
public sealed record UiResidencyRequest(MenuConfigurationRequest Menu, string ModulesId, UiExistingModule[]? ExistingModules = null);

public static class UiResidency
{
    private static readonly string[] InterfaceFontTagIds =
    {
        "0012d248", "07aef9e6", "6bce0e0d", "700a099c", "870aa66d", "9dd596ad", "c679030b", "de6b727b",
        "0012cfc9", "0012d13c", "0012d156", "08932130", "249bfc4e", "2d6f395d", "2ea96aab", "3419f543",
        "3d0eba73", "415ac217", "4265c709", "4c88b272", "5b58e1e8", "6959ef64", "6aabee2f", "7715028d",
        "774b2214", "8665ede3", "8f9c6a85", "93702766", "9fa79e30", "a03cfcb4", "a1799a53", "add5edf0",
        "b5d749ed", "c077b930", "c54d7314", "d07631d9", "d7cac5d1", "d91e401a", "e0ead531", "e468498f",
        "e484fc07", "e4f86e16", "e7914457", "ec7a0017"
    };

    private sealed record NativeTag(CachedNativeModule Module, FileMetadata Metadata, ModuleEntry Entry);
    private sealed record Version(string Id, string Asset, string Checksum);

    public static UiResidencyResult Run(UiResidencyRequest preparation, IProgress<IndexProgress> progress, CancellationToken cancellation)
    {
        try
        {
            var request = preparation.Menu; var input = request.Inputs; var source = SourceDiscovery.Describe(input.SourceRoot); var cache = CacheFolders.Open(input.CacheRoot, source.Root, input.ForgeRoot);
            using var lease = new FileStream(SafePaths.Child(cache.Root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var snapshot = new CatalogSnapshot(cache, source); BuildPlanStore.ReadVerified(cache, snapshot, input.PlanId);
            var menu = InputFiles.Read(cache.Root, InputFiles.PathFor("menu-source-manifests", request.SourcesId), 4 * 1024 * 1024, ConverterJsonContext.Default.MenuSourceManifest, request.SourcesId);
            var artwork = InputFiles.Read(cache.Root, InputFiles.PathFor("menu-artwork-manifests", request.ArtworkId), 1024 * 1024, ConverterJsonContext.Default.MenuArtworkManifest, request.ArtworkId);
            var native = InputFiles.Read(cache.Root, InputFiles.PathFor("native-manifests", menu.NativeManifestId), 1024 * 1024, ConverterJsonContext.Default.NativeModuleManifest, menu.NativeManifestId);
            if (menu.SourcePlanId != input.PlanId || menu.SourceFingerprint != snapshot.Fingerprint || menu.PackageFullName != input.PackageFullName || artwork.SourceFingerprint != snapshot.Fingerprint || native.PackageFullName != input.PackageFullName) throw InputFiles.Damaged();
            Dictionary<(string Group, string Id), NativeTag> latest = []; List<NativeTag> all = [];
            foreach (var module in native.Modules.OrderBy(x => EffectivePlanBuilder.Rank(x.Path, 0)))
            {
                cancellation.ThrowIfCancellationRequested(); progress.Report(new("Checking native pause menu assets", 0, 0, module.Path)); var path = SafePaths.Child(cache.Root, module.RelativePath); var metadata = FileMetadata.Read(path, "Module", cancellation);
                using var stream = File.OpenRead(path); if (metadata.Digest != module.TableDigest || metadata.FileLength != module.Length || InputFiles.Digest(stream, cancellation) != module.Sha256) throw InputFiles.Damaged();
                foreach (var entry in Enumerable.Range(0, metadata.ItemCount).Select(metadata.Entry).Where(x => x.StoredSize > 0 && x.TagId != "ffffffff")) { var tag = new NativeTag(module, metadata, entry); latest[(entry.Group, entry.TagId)] = tag; all.Add(tag); }
            }
            Queue<NativeTag> pending = []; Dictionary<(string Group, string Id), MenuTagProof> selected = [];
            NativeTag Find(string group, string id) => latest.TryGetValue((group, id), out var tag) ? tag : throw Invalid("A native menu resource is missing: " + group + "/" + id);
            byte[] Read(NativeTag tag) { using var stream = File.OpenRead(SafePaths.Child(cache.Root, tag.Module.RelativePath)); return ModulePayloadReader.Read(stream, tag.Metadata, tag.Entry, cancellation).Bytes; }
            foreach (var id in new[] { "5da21966", "357f0fec" }) pending.Enqueue(Find("ngst", id));
            foreach (var id in new[] { "0f87e6e4", "deb65c50", "8269fecc" }) pending.Enqueue(Find("retm", id));
            foreach (var item in menu.Tags.Where(x => x.Role != "MenuGraph" && x.Role is not ("SelectionLua" or "SelectionWpf"))) pending.Enqueue(Find(item.Native.Identity.Group, item.Native.Identity.TagId));
            foreach (var target in menu.Tags.SelectMany(x => x.Bindings).Where(x => x.Target is not null && x.Method != "CharacterSelectionModule").Select(x => x.Target!)) pending.Enqueue(Find(target.Identity.Group, target.Identity.TagId));
            var shared = TagMetadataReader.Read(Read(Find("wigl", "000038cb")));
            foreach (var reference in shared.Dependencies.Where(x => x.Identity.Group == "bitd")) pending.Enqueue(Find(reference.Identity.Group, reference.Identity.TagId));
            foreach (var id in InterfaceFontTagIds)
            {
                var matches = latest.Values.Where(x => x.Entry.TagId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                    (x.Entry.Group.Equals("fnts", StringComparison.OrdinalIgnoreCase) || x.Entry.Group.Equals("font", StringComparison.OrdinalIgnoreCase))).ToArray();
                if (matches.Length == 1) pending.Enqueue(matches[0]);
            }
            while (pending.TryDequeue(out var tag))
            {
                var entry = tag.Entry; var key = (entry.Group, entry.TagId); if (selected.ContainsKey(key)) continue; cancellation.ThrowIfCancellationRequested();
                var bytes = Read(tag); var metadata = TagMetadataReader.Read(bytes); var proof = new MenuTagProof(tag.Module.Path, entry.Index, entry.Name, new(entry.Group, entry.TagId, entry.AssetId), entry.Checksum, InputFiles.Hash(bytes)); selected.Add(key, proof);
                if (selected.Count > 4090) throw Invalid("The required native menu closure exceeds the supported size.");
                progress.Report(new("Preparing pause and campaign menu retention", selected.Count, 0, entry.Name));
                foreach (var dependency in metadata.Dependencies)
                {
                    var target = Find(dependency.Identity.Group, dependency.Identity.TagId);
                    if (target.Entry.AssetId != dependency.Identity.AssetId && (dependency.Name is null || DependencyNames.Canonical(dependency.Name) != DependencyNames.Canonical(target.Entry.Name))) throw Invalid("A native menu dependency has an incompatible identity: " + dependency.Name);
                    pending.Enqueue(target);
                }
            }
            var modified = menu.Tags.Select(x => x.Native.Identity.TagId).ToHashSet();
            var versions = all.Where(x => x.Entry.Group == "unic" && selected.ContainsKey((x.Entry.Group, x.Entry.TagId)) && !modified.Contains(x.Entry.TagId)).Select(x => new Version(x.Entry.TagId, x.Entry.AssetId, x.Entry.Checksum)).ToHashSet();
            var existing = preparation.ExistingModules;
            if (existing is null)
            {
                var modules = InputFiles.Read(cache.Root, InputFiles.PathFor("game-manifests", preparation.ModulesId), 4 * 1024 * 1024, ConverterJsonContext.Default.AssembledCampaign, preparation.ModulesId);
                if (!ModuleAssembly.IsCompatibleSnapshotRule(modules.Rules) || modules.PackageFullName != input.PackageFullName || modules.EffectivePlanId != artwork.EffectivePlanId) throw InputFiles.Damaged();
                existing = modules.Modules.Select(x => new UiExistingModule(x.OriginalPath, x.RelativePath, x.Verified.Bytes, x.Verified.Sha256)).ToArray();
            }
            foreach (var module in existing)
            {
                cancellation.ThrowIfCancellationRequested(); progress.Report(new("Checking mission localization versions", 0, 0, module.OriginalPath)); var path = SafePaths.Child(cache.Root, module.RelativePath);
                using var stream = File.OpenRead(path); if (stream.Length != module.Bytes || InputFiles.Digest(stream, cancellation) != module.Sha256) throw InputFiles.Damaged();
                var metadata = FileMetadata.Read(path, "Module", cancellation);
                foreach (var entry in Enumerable.Range(0, metadata.ItemCount).Select(metadata.Entry).Where(x => x.Group == "unic" && x.StoredSize > 0 && selected.ContainsKey((x.Group, x.TagId)) && !modified.Contains(x.TagId))) versions.Add(new(entry.TagId, entry.AssetId, entry.Checksum));
            }
            using var output = new MemoryStream(); using var writer = new BinaryWriter(output, Encoding.UTF8, true);
            void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes); }
            void Identity(string id, string asset, string checksum)
            {
                writer.Write(uint.Parse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                writer.Write(ulong.Parse(asset, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                writer.Write(ulong.Parse(checksum, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            writer.Write(0x49553548u); writer.Write(1); Text(input.PackageFullName); writer.Write(selected.Count + artwork.Tags.Length);
            foreach (var item in selected.Values.OrderBy(x => x.Identity.TagId, StringComparer.Ordinal)) Identity(item.Identity.TagId, item.Identity.AssetId, item.Checksum);
            foreach (var item in artwork.Tags) Identity(item.Identity.TagId, item.Identity.AssetId, item.Checksum);
            writer.Write(versions.Count); foreach (var item in versions.OrderBy(x => x.Id, StringComparer.Ordinal).ThenBy(x => x.Asset, StringComparer.Ordinal).ThenBy(x => x.Checksum, StringComparer.Ordinal)) Identity(item.Id, item.Asset, item.Checksum); writer.Flush();
            var data = output.ToArray(); var configId = InputFiles.Hash(data); InputFiles.Write(cache.Root, InputFiles.PathFor("ui-residency", configId, ".bin"), data);
            return new("Prepared", configId, selected.Count + artwork.Tags.Length, versions.Count, Message: "Native pause and campaign menu assets prepared for mission transitions.");
        }
        catch (OperationCanceledException) { return new("Paused", Message: "Menu retention preparation paused."); }
        catch (Exception error) { return new("Failed", Code: error is ICodedConverterError known ? known.Code : "CAMPAIGN_UI_RETENTION", Message: error.Message, Details: error.ToString()); }
    }

    private static CacheException Invalid(string message) => new("CAMPAIGN_UI_RETENTION", message);
}
