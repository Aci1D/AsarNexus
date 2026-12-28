using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record ScorchGradientProof(string Rules, string Module, string Sha256, string SourceTagSha256, string SourceResourceSha256);

// Keep Forge's decal, shader and bitmap identity. Only rebuild the dedicated
// campaign scorch texture from Guardians; the normal module loader owns it.
public static class ScorchGradientCache
{
    public const string Rules = "campaign-scorch-gradient-1";
    private const string Name = "fx/bitmaps/gradient/grad_assault_carbine_scorch";
    private const uint TagId = 0x6baf;

    public static (SnapshotFile File, ScorchGradientProof Proof) Prepare(string sourceRoot, string cacheRoot,
        BaseSnapshot basis, SnapshotManifest manifest, NativeSchemaSnapshot schemas, CancellationToken ct = default)
    {
        Paths.Separate(cacheRoot, sourceRoot);
        var converter = new StructuralConverter(schemas);
        var choices = Directory.EnumerateFiles(Path.Combine(sourceRoot, "deploy/x1/levels"), "globals-rtx-*.module")
            .Select(path => (Path: path, Table: FileMetadata.Read(path, "Module", ct)))
            .SelectMany(x => Enumerable.Range(0, x.Table.ItemCount).Select(x.Table.Entry)
                .Where(e => e.Parent == -1 && e.Group == "bitm" && e.TagId == "00006baf" && e.StoredSize > 0 &&
                    DependencyNames.Canonical(e.Name) == Name)
                .Select(e => (x.Path, x.Table, Entry: e)))
            .OrderBy(x => EffectivePlanBuilder.Rank(x.Path.Replace('\\', '/'), x.Entry.Index)).ToArray();
        if (choices.Length == 0) throw Invalid("Source files lack the Storm Rifle scorch gradient.");
        var source = choices[^1];
        using var stream = File.OpenRead(source.Path);
        var payload = ModulePayloadReader.Read(stream, source.Table, source.Entry, ct);
        var document = new TagDocument(payload.Bytes);
        if (source.Entry.ResourceCount != 1) throw Invalid("Scorch gradient resource count is abnormal.");
        var child = source.Table.Entry(source.Table.Resource(source.Entry.ResourceIndex));
        if (child.Parent != source.Entry.Index || child.ResourceCount != 0 || child.StoredSize == 0)
            throw Invalid("Scorch gradient is not a complete single-layer texture.");
        var image = document.Structures.Single(x => x.FieldBlock == 0 && x.FieldOffset == 240);
        var resource = ModulePayloadReader.ReadResource(stream, source.Table, child, ct);
        var bitmap = BitmapConverter.Convert(document.Block(image.Target), new(resource.Bytes, true), [], TextureAddresses.BuiltIn, ct);
        if (bitmap.Descriptor != new BitmapDescriptor(128, 128, 1, 0, 11, 1, 14) ||
            converter.Convert("bitm/resource", new(bitmap.Resource, true)).Method != "NativeLayout")
            throw Invalid("Scorch gradient shape or PC layout does not match.");
        var tag = converter.Convert("bitm", document).Bytes;
        var native = (basis.InstalledModules ?? []).Where(x => x.OriginalPath.StartsWith("deploy/pc/", StringComparison.Ordinal))
            .SelectMany(x => ModuleFile.ReadTables(ContentStore.Read(cacheRoot, x.TablesPath, 128 * 1024 * 1024), x.Bytes).Items)
            .Where(x => x.Parent == -1 && x.Identity.Group == "bitm" && x.Identity.TagId == TagId &&
                DependencyNames.Canonical(x.Name) == Name).ToArray();
        if (native.Length == 0 || native.Select(x => x.Identity).Distinct().Count() != 1)
            throw Invalid("Forge scorch gradient identity is missing or conflicting.");
        var control = native[0];
        var globals = manifest.Maps.SelectMany(x => ModuleRoutes.Decode(x.TargetModules ?? throw Invalid("Map has no native module list.")))
            .Where(x => x.StartsWith("deploy/pc/levels/globals-rtx-", StringComparison.Ordinal)).Distinct().ToArray();
        var patch = globals.Select(x => EffectivePlanBuilder.Rank(x, 0).Patch).DefaultIfEmpty(12719).Max() + 1;
        var original = $"deploy/pc/levels/globals-rtx-{patch}-1.module";
        var key = ContentStore.Hash(JsonSerializer.SerializeToUtf8Bytes(
            new ScorchGradientKey(Rules, payload.Sha256, resource.Sha256, control.Identity, control.Name, original, schemas.Profile, ModuleAssembly.Rules),
            ConverterJsonContext.Default.ScorchGradientKey));
        var relative = "campaign/modules/" + key.ToLowerInvariant() + "/" + Path.GetFileName(original);
        var rootRow = (byte[])source.Entry.Raw.Clone(); var childRow = (byte[])child.Raw.Clone();
        void W(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
        W(rootRow, 0, 0); W(rootRow, 4, -1); W(rootRow, 8, 1); W(rootRow, 12, 0);
        W(rootRow, 44, unchecked((int)control.Identity.TagId));
        BinaryPrimitives.WriteUInt64LittleEndian(rootRow.AsSpan(48), control.Identity.AssetId);
        var names = Encoding.UTF8.GetBytes(control.Name + '\0' + child.Name + '\0');
        W(childRow, 0, Encoding.UTF8.GetByteCount(control.Name) + 1); W(childRow, 4, 0); W(childRow, 8, 0); W(childRow, 12, 1);
        var header = new byte[56]; "mohd"u8.CopyTo(header); Convert.FromHexString(key).AsSpan(0, 8).CopyTo(header.AsSpan(8));
        var output = ModuleWriter.Write(Paths.Child(cacheRoot, relative), new(header,
            [new(rootRow, () => new(tag, RehashAsset: true)), new(childRow, () => new(bitmap.Resource, RehashAsset: true))], names, [1], 1), ct);
        return (new(original, relative, output.Bytes, output.Sha256, "Module", "campaign"),
            new(Rules, original, output.Sha256, payload.Sha256, resource.Sha256));
    }

    public static SnapshotManifest Attach(SnapshotManifest manifest, SnapshotFile file)
    {
        if (file.Kind != "Module" || file.Owner != "campaign" || !file.OriginalPath.StartsWith("deploy/pc/levels/globals-rtx-", StringComparison.Ordinal) ||
            manifest.Files.Any(x => x.OriginalPath == file.OriginalPath)) throw Invalid("Scorch gradient supplement module conflicts with an existing file.");
        var suffix = Path.GetFileName(file.OriginalPath)[12..^7];
        var maps = manifest.Maps.Select(map =>
        {
            var parts = Encoding.ASCII.GetString(map.TargetModules ?? throw Invalid("Map has no module list.")).TrimEnd('\0').Split('\0').ToList();
            if (parts.Count < 5 || parts[1] != @"?%(Platform)\levels\globals-rtx-") throw Invalid("Map PC global module prefix does not match.");
            var insert = parts.FindIndex(4, x => x.StartsWith("<2>", StringComparison.Ordinal) || x.StartsWith("<3>", StringComparison.Ordinal));
            if (insert < 0) throw Invalid("Map has no mission module.");
            parts.Insert(insert, "<1>" + suffix);
            var target = Encoding.ASCII.GetBytes(string.Join('\0', parts) + '\0');
            if (ModuleRoutes.Decode(target).Count(x => x == file.OriginalPath) != 1) throw Invalid("Scorch gradient module is not wired into the map.");
            return map with { TargetModules = target };
        }).ToArray();
        return manifest with { Files = manifest.Files.Append(file).ToArray(), Maps = maps };
    }

    private static CoreFailure Invalid(string message) => new("CAMPAIGN_SCORCH_GRADIENT_INVALID", message);
}
