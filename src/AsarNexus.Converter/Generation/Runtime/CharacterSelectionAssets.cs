using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Generation.Content;

namespace AsarNexus.Converter.Generation.Runtime;

public static class CharacterSelectionAssets
{
    // Rewrite both the on-disk dependency table and the relocated tag field.
    // Matching a GID alone is insufficient across Xbox and PC asset identities.
    public static void Bind(TagDocument tag, MenuBinding[] bindings, string[] moduleBitmaps)
    {
        foreach (var reference in tag.References)
        {
            var binding = bindings.Single(x => x.Block == reference.FieldBlock && x.Offset == reference.FieldOffset);
            var target = binding.Target?.Identity;
            if (target is null && binding.Source.Group == "bitm" && moduleBitmaps.Contains(binding.Source.TagId)) target = binding.Source;
            if (target is null || target.Group != binding.Source.Group || target.TagId != binding.Source.TagId)
                throw Invalid("A character selection dependency has no verified platform binding: " + binding.Name);
            var asset = ulong.Parse(target.AssetId, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            BinaryPrimitives.WriteUInt64LittleEndian(tag.Bytes.AsSpan(80 + reference.Dependency * 24 + 8), asset);
            BinaryPrimitives.WriteUInt64LittleEndian(tag.Bytes.AsSpan(tag.BlockOffset(reference.FieldBlock) + reference.FieldOffset + 16), asset);
        }
        _ = new TagDocument(tag.Bytes);
    }

    public static UiSelectionGraph Graph(MenuTagSource source, byte[] payload, UiAssetProof screen)
    {
        var tag = new TagDocument(payload);
        var screenRef = tag.References.Single(r => r.Dependency >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(tag.Block(r.FieldBlock)[(r.FieldOffset + 12)..]) == screen.TagId);
        var nodes = tag.Block(screenRef.FieldBlock).ToArray();
        var owner = tag.Structures.Single(s => s.Target == screenRef.FieldBlock && s.Kind == 1);
        var context = tag.Block(owner.FieldBlock).Slice(owner.FieldOffset - 8, 36).ToArray();
        var routes = tag.Structures.Where(s => s.FieldBlock == screenRef.FieldBlock && s.Kind == 1 && s.Target >= 0).OrderBy(s => s.FieldOffset).Select(s => tag.Block(s.Target).ToArray()).ToArray();
        if (tag.Blocks[0].Size != 72 || nodes.Length != 312 || screenRef.FieldOffset != 196 || routes.Length != 2 || routes.Any(x => x.Length != 108) ||
            BinaryPrimitives.ReadUInt32LittleEndian(context) != 0x94ca9f21 || BinaryPrimitives.ReadInt32LittleEndian(context.AsSpan(24)) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(nodes) != 0xe95f4e95 || BinaryPrimitives.ReadUInt32LittleEndian(nodes.AsSpan(156)) != 0x94ca9f21 ||
            BinaryPrimitives.ReadUInt32LittleEndian(routes[0]) != 0x22aefc9f || BinaryPrimitives.ReadUInt32LittleEndian(routes[1]) != 0x3ca73653)
            throw Invalid("The original character selection graph differs from the verified route.");
        var identity = source.Native;
        var dependency = tag.Metadata.Dependencies.Single(x => x.Identity.TagId == screen.TagId.ToString("x8"));
        return new(
            new(uint.Parse(identity.Identity.TagId, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ulong.Parse(identity.Identity.AssetId, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ulong.Parse(identity.Checksum, NumberStyles.HexNumber, CultureInfo.InvariantCulture)),
            context, nodes, routes, Encoding.UTF8.GetByteCount(dependency.Name ?? ""), screen);
    }

    private static CacheException Invalid(string text) => new("CHARACTER_SELECTION_ASSETS", text);
}
