using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Planning;

namespace AsarNexus.Converter.Generation.Conversion;

/// <summary>
/// Converted materials keep the Xbox layout of their compiled constant block, while Forge's material shader of the same
/// tag ID declares its parameters in another order for its PC programs. Forge's own materials still need that global, so
/// the Xbox material shader is converted under a new identity and every converted tag is repointed to it.
/// </summary>
public static class MaterialShaderIdentities
{
    public const string Kind = "XboxMaterialShader";
    private const uint ListMarker = 0x9b555ad2;

    public static AssetReference Assign(AssetReference source, Func<uint, bool> tagTaken, Func<ulong, bool> assetTaken)
    {
        for (var attempt = 0; attempt < 1024; attempt++)
        {
            // Identity changes require a new effective plan, generation proof and playable cache version.
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"asarnexus/xbox-material-shader/{source.Group}/{source.TagId}/{source.AssetId}/{attempt}"));
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(hash);
            var asset = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(4)) << 32 | tag;
            if (tag != uint.MaxValue && tag != 0 && !tagTaken(tag) && !assetTaken(asset))
                return new(source.Group, tag.ToString("x8"), asset.ToString("x16"));
        }
        throw new CacheException("MATERIAL_SHADER_IDENTITY", "No free identity was found for a converted material shader.");
    }

    public static string Name(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/')))
            throw Invalid("A material shader name has no group extension.");
        return name[..dot] + "{x1}" + name[dot..];
    }

    /// <summary>Rewrites the dependency rows and tag reference fields that name a cloned identity. Other bytes are untouched.</summary>
    public static byte[] Repoint(byte[] bytes, IReadOnlyDictionary<AssetReference, AssetReference> clones)
    {
        if (clones.Count == 0 || !bytes.AsSpan().StartsWith("ucsh"u8)) return bytes;
        var document = new TagDocument(bytes, resource: true);
        byte[]? output = null;
        void Write(int at, int tagAt, int assetAt, AssetReference clone)
        {
            output ??= (byte[])bytes.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(at + tagAt), uint.Parse(clone.TagId, System.Globalization.NumberStyles.HexNumber));
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(at + assetAt), ulong.Parse(clone.AssetId, System.Globalization.NumberStyles.HexNumber));
        }
        for (var i = 0; i < BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28)); i++)
        {
            var at = 80 + i * 24;
            if (clones.TryGetValue(Identity(bytes, at, 16, 8), out var clone)) Write(at, 16, 8, clone);
        }
        foreach (var reference in document.References)
        {
            var at = document.BlockOffset(reference.FieldBlock) + reference.FieldOffset;
            var group = bytes.AsSpan(at + 24, 4).ToArray();
            Array.Reverse(group);
            var identity = new AssetReference(Encoding.ASCII.GetString(group), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 12)).ToString("x8"),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at + 16)).ToString("x16"));
            if (clones.TryGetValue(identity, out var clone)) Write(at, 12, 16, clone);
        }
        int stringsAt = 80;
        int[] strides = [24, 16, 32, 20, 16, 8];
        for (var i = 0; i < strides.Length; i++)
            stringsAt = checked(stringsAt + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28 + i * 4)) * strides[i]);
        var listAt = checked(stringsAt + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(52)));
        var listEnd = checked(listAt + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(56)));
        if (listEnd > document.HeaderSize) throw Invalid("A tag's dependency ID list lies outside its header.");
        var tagIds = clones.Where(x => x.Key.Group == x.Value.Group).GroupBy(x => uint.Parse(x.Key.TagId, System.Globalization.NumberStyles.HexNumber))
            .ToDictionary(x => x.Key, x => x.Select(y => uint.Parse(y.Value.TagId, System.Globalization.NumberStyles.HexNumber)).Distinct().Single());
        for (var at = listAt; at + 8 <= listEnd;)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4)) != ListMarker) { at += 8; continue; }
            var start = at;
            while (at + 8 <= listEnd && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4)) == ListMarker) at += 8;
            var ids = Enumerable.Range(0, (at - start) / 8).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(start + i * 8))).ToArray();
            if (!ids.Any(tagIds.ContainsKey)) continue;
            if (output is null || ids.Where(tagIds.ContainsKey).Any(x => !clones.Keys.Any(k => uint.Parse(k.TagId, System.Globalization.NumberStyles.HexNumber) == x && document.Metadata.Dependencies.Any(d => d.Identity == k))))
                throw Invalid("A tag lists a cloned material shader ID without a matching dependency row.");
            var sorted = ids.SequenceEqual(ids.Order());
            var replaced = ids.Select(x => tagIds.GetValueOrDefault(x, x)).ToArray();
            if (!replaced.SequenceEqual(ids)) output ??= (byte[])bytes.Clone();
            if (sorted) Array.Sort(replaced);
            for (var i = 0; i < replaced.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(start + i * 8), replaced[i]);
        }
        if (output is null) return bytes;
        var check = new TagDocument(output, resource: true);
        if (check.Metadata.Dependencies.Any(x => clones.ContainsKey(x.Identity)))
            throw Invalid("A cloned material shader reference remained after repointing.");
        return output;
    }

    /// <summary>Adds each clone's tag ID to a mission load manifest right after the ID it replaces, so the clone loads with the mission.</summary>
    public static byte[] Manifest(byte[] logical, IReadOnlyCollection<(uint Source, uint Clone)> clones)
    {
        if (logical.Length % 4 != 0) throw Invalid("A load manifest is not a list of tag IDs.");
        if (clones.Select(x => x.Clone).Distinct().Count() != clones.Count ||
            clones.Any(x => x.Clone is 0 or uint.MaxValue || x.Source == x.Clone))
            throw Invalid("A load manifest has duplicate or invalid cloned identities.");
        var ids = new List<uint>(logical.Length / 4 + clones.Count);
        for (var at = 0; at < logical.Length; at += 4) ids.Add(BinaryPrimitives.ReadUInt32LittleEndian(logical.AsSpan(at)));
        if (clones.Any(x => ids.Contains(x.Clone))) throw Invalid("A load manifest already lists a cloned material shader ID.");
        foreach (var (source, clone) in clones)
        {
            var found = ids.IndexOf(source);
            if (found < 0) ids.Add(clone); else ids.Insert(found + 1, clone);
        }
        var output = new byte[ids.Count * 4];
        for (var i = 0; i < ids.Count; i++) BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4), ids[i]);
        return output;
    }

    public static byte[] Compress(byte[] logical)
    {
        using var stored = new MemoryStream();
        using (var zlib = new ZLibStream(stored, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(logical);
        return stored.ToArray();
    }

    private static AssetReference Identity(byte[] bytes, int at, int tagAt, int assetAt)
    {
        var group = bytes.AsSpan(at, 4).ToArray();
        Array.Reverse(group);
        return new(Encoding.ASCII.GetString(group), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + tagAt)).ToString("x8"), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at + assetAt)).ToString("x16"));
    }

    private static CacheException Invalid(string message) => new("MATERIAL_SHADER_IDENTITY", message);
}
