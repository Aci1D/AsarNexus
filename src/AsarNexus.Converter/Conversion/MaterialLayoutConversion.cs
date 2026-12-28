using System.Buffers.Binary;
using System.Text.Json;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record MaterialParameterLayout(uint Name, uint Kind, uint SourceIndex, uint TargetIndex,
    int SourceOffset, int SourceSize, int TargetOffset, int TargetSize);
public sealed record MaterialShaderLayout(string AssetId, string Name, MaterialParameterLayout[] Parameters);
public sealed record MaterialLayoutProfile(int Format, string Rules, string PackageFullName, uint ImageTimestamp,
    uint ImageBytes, MaterialShaderLayout[] Shaders);
public sealed record MaterialRepair(byte[] Bytes, bool Changed, string? Shader);

// Xbox baked constants cannot be paired with an existing PC shader solely
// because its asset identity matches. Parameters are matched by semantic name,
// then copied from their source ranges into the proven native layout.
public static class MaterialLayoutConversion
{
    public const string Rules = "asar-material-layout-1";
    public const string VerificationRules = "asar-material-bindings-2";

    private static readonly Lazy<MaterialLayoutProfile> BuiltIn = new(() =>
    {
        using var stream = ConverterResources.Open(ConverterResources.MaterialLayouts);
        var value = JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.MaterialLayoutProfile)
            ?? throw Invalid("Material layout is empty.");
        if (value.Format != 1 || value.Rules != Rules || value.ImageTimestamp != 1520325666 || value.ImageBytes != 122789888 ||
            value.PackageFullName != "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe" || value.Shaders.Length != 4)
            throw Invalid("Material layout does not match the Forge version.");
        foreach (var shader in value.Shaders) _ = Sizes(shader.Parameters);
        return value;
    });

    public static MaterialLayoutProfile Profile => BuiltIn.Value;

    public static (int Source, int Target) Sizes(MaterialParameterLayout[] parameters)
    {
        var source = 0; var target = 0; var names = new HashSet<uint>();
        foreach (var p in parameters)
        {
            if (!names.Add(p.Name)) throw Invalid("Duplicate material parameter name.");
            if (p.Kind == 0)
            {
                if (p.SourceOffset != p.TargetOffset || p.SourceOffset is < 0 or > 127 ||
                    p.SourceSize is < 0 or > 65535 || p.TargetSize is < 0 or > 65535) throw Invalid("Texture slot layout is unsupported.");
                if (p.SourceSize != 65535) source = Math.Max(source, checked((p.SourceSize + 1) * 16));
                if (p.TargetSize != 65535) target = Math.Max(target, checked((p.TargetSize + 1) * 16));
            }
            else
            {
                if (p.SourceSize != p.TargetSize || p.SourceSize is not (4 or 8 or 12 or 16) ||
                    p.SourceOffset < 0 || p.TargetOffset < 0 || p.SourceOffset % 4 != 0 || p.TargetOffset % 4 != 0)
                    throw Invalid("Constant parameter layout is unsupported.");
                source = Math.Max(source, checked(p.SourceOffset + p.SourceSize));
                target = Math.Max(target, checked(p.TargetOffset + p.TargetSize));
            }
        }
        source = checked((source + 15) / 16 * 16); target = checked((target + 15) / 16 * 16);
        if (source is <= 0 or > 65536 || target is <= 0 or > 65536 || source == target)
            throw Invalid("Material buffer layout cannot distinguish source from target.");
        return (source, target);
    }

    public static byte[] Repack(ReadOnlySpan<byte> original, MaterialParameterLayout[] parameters)
    {
        var size = Sizes(parameters);
        if (original.Length != size.Source) throw Invalid("Material source constant size does not match the evidence.");
        var output = new byte[size.Target]; var occupied = new bool[size.Target];
        foreach (var p in parameters)
        {
            if (p.Kind == 0 && p.SourceSize == 65535 && p.TargetSize == 65535) continue;
            if (p.Kind == 0 && (p.SourceSize == 65535 || p.TargetSize == 65535)) throw Invalid("Texture transform presence changed.");
            var from = p.Kind == 0 ? checked(p.SourceSize * 16) : p.SourceOffset;
            var to = p.Kind == 0 ? checked(p.TargetSize * 16) : p.TargetOffset;
            var width = p.Kind == 0 ? 16 : p.SourceSize;
            if (from > original.Length - width || to > output.Length - width) throw Invalid("Material parameter range is out of bounds.");
            for (var i = to; i < to + width; i++)
                if (occupied[i]) throw Invalid("Material parameter target ranges overlap."); else occupied[i] = true;
            original.Slice(from, width).CopyTo(output.AsSpan(to, width));
        }
        return output;
    }

    public static string? RequireTarget(TagFile document)
    {
        var result = Repair(document);
        if (result.Changed)
            throw new CoreFailure("CACHE_MATERIAL_LAYOUT_REQUIRED", "Cached material still uses the Xbox parameter layout.");
        return result.Shader;
    }

    public static int VerifyModuleTarget(Stream stream, ModuleFile module, CancellationToken ct,
        IReadOnlyCollection<ModuleFile>? scope = null, IReadOnlySet<AssetIdentity>? expectedClones = null)
    {
        if (module.Revision != 27)
            throw new CoreFailure("CAMPAIGN_MODULE_REVISION", "Material validation requires a PC module.");
        var cloneIds = (scope ?? [module]).SelectMany(x => x.Items)
            .Where(x => x.Parent == -1 && x.Identity.Group == "mats" && IsCloneName(x.Name)).ToArray();
        if (expectedClones is not null && cloneIds.Any(x => !expectedClones.Contains(x.Identity)))
            throw new CoreFailure("CACHE_MATERIAL_CLONE_IDENTITY", "Shader clone is not in the source generation proof.");
        if (cloneIds.Any(x => x.StoredBytes == 0 || x.Identity.TagId is 0 or uint.MaxValue ||
            (x.Identity.AssetId & uint.MaxValue) != x.Identity.TagId) ||
            cloneIds.GroupBy(x => x.Identity.TagId).Any(g => g.Select(x => (x.Identity, x.Name)).Distinct().Count() != 1) ||
            cloneIds.GroupBy(x => x.Identity.AssetId).Any(g => g.Select(x => x.Identity.TagId).Distinct().Count() != 1))
            throw new CoreFailure("CACHE_MATERIAL_CLONE_IDENTITY", "Xbox material shader clone AssetId low 32 bits must equal TagId.");
        var manifests = module.Items.Where(x => x.Parent == -1 && x.Name == "loadmanifest" && x.StoredBytes != 0).ToArray();
        var manifestIds = new HashSet<uint>();
        foreach (var manifest in manifests)
        {
            var logical = module.Decode(stream, manifest.Index, ct);
            if (logical.Length % 4 != 0) throw new CoreFailure("CACHE_MATERIAL_MANIFEST", "loadmanifest is not a TagId list.");
            var ids = Enumerable.Range(0, logical.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(logical.AsSpan(i * 4))).ToArray();
            if (BinaryPrimitives.ReadUInt32LittleEndian(module.Tables.AsSpan(20)) != ids.Length ||
                BinaryPrimitives.ReadUInt64LittleEndian(manifest.Descriptor.AsSpan(56)) != ModuleChecksum.Hash(logical) ||
                cloneIds.Any(x => ids.Count(id => id == x.Identity.TagId) > 1))
                throw new CoreFailure("CACHE_MATERIAL_MANIFEST", "loadmanifest count, hash or clone IDs are inconsistent.");
            manifestIds.UnionWith(ids);
        }
        foreach (var clone in module.Items.Where(x => x.Parent == -1 && x.Identity.Group == "mats" && IsCloneName(x.Name)))
            if (!manifestIds.Contains(clone.Identity.TagId))
                throw new CoreFailure("CACHE_MATERIAL_MANIFEST", $"loadmanifest is missing Xbox shader clone {clone.Identity.TagId:x8}.");
        var matched = 0;
        foreach (var item in module.Items.Where(x => x.Parent == -1 && x.Identity.Group == "mat " && x.StoredBytes != 0))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var document = new TagFile(module.Decode(stream, item.Index, ct));
                var shader = document.Dependencies.SingleOrDefault(x => x.Identity.Group == "mats");
                var clone = shader is null ? null : cloneIds.FirstOrDefault(x => x.Identity.TagId == shader.Identity.TagId || x.Identity.AssetId == shader.Identity.AssetId);
                if (shader is not null && expectedClones is not null &&
                    expectedClones.Any(x => x.TagId == shader.Identity.TagId || x.AssetId == shader.Identity.AssetId) && clone is null)
                    throw new CoreFailure("CACHE_MATERIAL_CLONE_REFERENCE", "Current scenario module list lacks the shader clone referenced by the material.");
                if (clone is not null)
                {
                    if (clone.Identity != shader!.Identity)
                        throw new CoreFailure("CACHE_MATERIAL_CLONE_REFERENCE", "Material clone TagId does not match AssetId.");
                    if (manifests.Length != 0 && !manifestIds.Contains(clone.Identity.TagId))
                        throw new CoreFailure("CACHE_MATERIAL_MANIFEST", "loadmanifest lacks the Xbox shader clone referenced by the material.");
                    RequireCloneReferences(document, shader.Identity);
                    var layout = Profile.Shaders.SingleOrDefault(x => x.Name == clone.Name.Replace("{x1}", "", StringComparison.Ordinal));
                    if (layout is not null && !Repair(document, layout).Changed)
                        throw new CoreFailure("CACHE_MATERIAL_CLONE_LAYOUT", "Xbox shader clone cannot bind to a rearranged PC material layout.");
                    ++matched;
                }
                else if (RequireTarget(document) is not null) ++matched;
            }
            catch (CoreFailure e) { throw new CoreFailure(e.Code, "Material layout conversion failed for " + item.Name + ".", e); }
        }
        return matched;
    }

    internal static bool IsCloneName(string name) =>
        name.EndsWith("{x1}.material_shader", StringComparison.Ordinal);

    private static void RequireCloneReferences(TagFile tag, AssetIdentity shader)
    {
        var bytes = tag.Bytes; var doc = new TagDocument(bytes);
        foreach (var reference in doc.References)
        {
            if (reference.Dependency < 0) continue;
            var row = 80 + reference.Dependency * 24;
            var field = doc.BlockOffset(reference.FieldBlock) + reference.FieldOffset;
            if (!bytes.AsSpan(row, 4).SequenceEqual("stam"u8) && !bytes.AsSpan(field + 24, 4).SequenceEqual("stam"u8)) continue;
            if (!bytes.AsSpan(row, 4).SequenceEqual(bytes.AsSpan(field + 24, 4)) ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(row + 16)) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(field + 12)) ||
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(row + 8)) != BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(field + 16)))
                throw new CoreFailure("CACHE_MATERIAL_CLONE_REFERENCE", "Shader dependency row does not match the TagReference field.");
        }
        int at = 80; int[] widths = [24, 16, 32, 20, 16, 8];
        for (var i = 0; i < widths.Length; i++) at = checked(at + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28 + i * 4)) * widths[i]);
        at = checked(at + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(52)));
        var end = checked(at + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(56)));
        if (end > doc.HeaderSize) throw new CoreFailure("CACHE_MATERIAL_CLONE_REFERENCE", "Shader dependency ID list is out of bounds.");
        var ids = new List<uint>();
        for (; at + 8 <= end; at += 8)
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4)) == 0x9b555ad2)
                ids.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)));
        if (ids.Count != 0 && (!ids.Contains(shader.TagId) || ids.Any(id => !tag.Dependencies.Any(x => x.Identity.TagId == id))))
            throw new CoreFailure("CACHE_MATERIAL_CLONE_REFERENCE", "Shader dependency ID list still contains old references or lacks clone references.");
    }

    public static MaterialRepair Repair(TagFile document)
    {
        var shaderRef = document.Dependencies.SingleOrDefault(x => x.Identity.Group == "mats");
        var shader = shaderRef is null ? null : Profile.Shaders.SingleOrDefault(x =>
            x.AssetId.Equals(shaderRef.Identity.AssetId.ToString("X16"), StringComparison.Ordinal));
        if (shader is null) return new(document.Bytes, false, null);
        return Repair(document, shader);
    }

    private static MaterialRepair Repair(TagFile document, MaterialShaderLayout shader)
    {
        var shaderRef = document.Dependencies.Single(x => x.Identity.Group == "mats");
        var roots = document.Structures.Where(x => x.Kind is 0 or 65536).ToArray();
        if (roots.Length != 1 || roots[0].Target < 0 || document.Sections[roots[0].Target].Size != 128)
            throw Invalid("Material root structure is unsupported.");
        var root = roots[0].Target; var rb = document.Block(root);
        if (BinaryPrimitives.ReadUInt64LittleEndian(rb[32..]) != shaderRef.Identity.AssetId || !rb.Slice(40, 4).SequenceEqual("stam"u8))
            throw Invalid("Material root does not match shader dependencies.");
        var compiledLink = Link(root, 76, 65537);
        if (compiledLink.Target < 0 || document.Sections[compiledLink.Target].Size != 200 || U32(rb, 92) != 1)
            throw Invalid("Material compiled data is unsupported.");
        var compiled = compiledLink.Target; var cb = document.Block(compiled);
        var constants = Link(compiled, 120, 1).Target;
        if (constants < 0 || document.Sections[constants].Section != 1 ||
            document.Sections[constants].Size != checked((int)U32(cb, 136) * 16)) throw Invalid("Material constant array is incomplete.");
        var sizes = Sizes(shader.Parameters); var sourceLayout = document.Sections[constants].Size == sizes.Source;
        if (!sourceLayout && document.Sections[constants].Size != sizes.Target) throw Invalid("Unknown baked material layout.");
        var output = document.Bytes;
        var textures = Link(compiled, 0, 1).Target; var textureCount = U32(cb, 16);
        if (textureCount > 128 || (textureCount == 0 ? textures >= 0 : textures < 0 || document.Sections[textures].Size != textureCount * 56))
            throw Invalid("Material texture binding array is incomplete.");
        for (var i = 0; i < textureCount; i++)
        {
            var at = document.BlockPosition(textures) + i * 56;
            var slot = U16(output, at + 42); var transform = U16(output, at + 44);
            var p = shader.Parameters.SingleOrDefault(x => x.Kind == 0 && x.SourceOffset == slot)
                ?? throw Invalid("Unknown material texture slot.");
            if (transform != (sourceLayout ? p.SourceSize : p.TargetSize)) throw Invalid("Texture transform and constant layouts are mixed.");
            if (sourceLayout) W16(output, at + 44, p.TargetSize);
        }
        var parameters = Link(root, 48, 1).Target; var parameterCount = U32(rb, 64);
        if (parameterCount > 256 || (parameterCount == 0 ? parameters >= 0 : parameters < 0 || document.Sections[parameters].Size != parameterCount * 232))
            throw Invalid("Material parameter override array is incomplete.");
        for (var i = 0; i < parameterCount; i++)
        {
            var at = document.BlockPosition(parameters) + i * 232;
            var name = U32(output, at); var kind = U32(output, at + 4);
            var p = shader.Parameters.SingleOrDefault(x => x.Name == name);
            if (p is null) continue;
            if (p.Kind != kind) throw Invalid($"Material parameter type does not match its definition: {name:X8}/{kind}.");
            if (U32(output, at + 8) != (sourceLayout ? p.SourceIndex : p.TargetIndex)) throw Invalid("Material parameter index and layout are mixed.");
            if (sourceLayout) W32(output, at + 8, p.TargetIndex);
        }
        if (!sourceLayout) return new(document.Bytes, false, shader.Name);
        var packed = Repack(document.Block(constants), shader.Parameters);
        W32(output, document.BlockPosition(compiled) + 136, (uint)(packed.Length / 16));
        output = ReplaceBlock(document, output, constants, packed);
        _ = new TagFile(output);
        return new(output, true, shader.Name);

        StructureLink Link(int owner, int offset, int kind) => document.Structures.SingleOrDefault(x =>
            x.Owner == owner && x.Offset == offset && x.Kind == kind) ?? throw Invalid("Material structure link is missing.");
    }

    private static byte[] ReplaceBlock(TagFile tag, byte[] original, int block, byte[] replacement)
    {
        var section = tag.Sections[block]; var delta = replacement.Length - section.Size;
        var start = tag.BlockPosition(block); var output = new byte[checked(original.Length + delta)];
        original.AsSpan(0, start).CopyTo(output); replacement.CopyTo(output, start);
        original.AsSpan(start + section.Size).CopyTo(output.AsSpan(start + replacement.Length));
        var counts = Enumerable.Range(0, 6).Select(i => (int)U32(original, 28 + i * 4)).ToArray();
        var sectionTable = checked(80 + counts[0] * 24);
        W32(output, sectionTable + block * 16, (uint)replacement.Length);
        for (var i = 0; i < tag.Sections.Length; i++)
        {
            var s = tag.Sections[i];
            if (s.Section == 1 && s.Offset >= section.Offset + (ulong)section.Size)
                BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(sectionTable + i * 16 + 8), checked((ulong)((long)s.Offset + delta)));
        }
        W32(output, 64, checked((uint)(tag.DataBytes + delta)));
        return output;
    }

    private static uint U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
    private static ushort U16(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b[o..]);
    private static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    private static void W16(byte[] b, int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), checked((ushort)v));
    private static CoreFailure Invalid(string detail) => new("CONVERSION_MATERIAL_LAYOUT_UNSUPPORTED", detail);
}
