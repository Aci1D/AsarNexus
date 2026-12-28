using System.Buffers.Binary;
using System.Text;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

// Only numeric GPU addresses are embedded, never pixels. Delta encoding keeps
// the entire supported address set small; original texture bytes stay in Mount.
public static class SourceTextureAddresses
{
    private static readonly Lazy<Dictionary<string, SourceTextureProfile>> BuiltIn = new(Read);
    public static int Count => BuiltIn.Value.Count;

    public static string BitmapKey(ReadOnlySpan<byte> image, TagFile resource) =>
        $"{U16(image, 0)}-{U16(image, 2)}-{U16(image, 4)}-{U16(image, 6)}-{U16(image, 8)}-{image[16] + 1}-{resource.Block(0)[32]}";

    public static SourceTextureProfile For(byte[] imageTag, byte[] resourceBytes, int imageIndex)
    {
        var tag = new TagFile(imageTag); var resource = new TagFile(resourceBytes);
        var images = tag.Structures.Single(x => x.Owner == 0 && x.Offset == 240).Target;
        if (images < 0 || imageIndex < 0 || imageIndex >= tag.Block(images).Length / 40)
            throw Invalid("Texture image index is invalid.");
        return ForKey(BitmapKey(tag.Block(images).Slice(imageIndex * 40, 40), resource));
    }

    public static SourceTextureProfile ForKey(string key) => BuiltIn.Value.TryGetValue(key, out var profile) ? profile :
        throw new CoreFailure("CONVERSION_TEXTURE_SHAPE_UNSUPPORTED", "Source texture shape is outside the built-in compatibility range: " + key);

    private static Dictionary<string, SourceTextureProfile> Read()
    {
        using var decompressed = ConverterResources.OpenDecompressed(ConverterResources.TextureAddresses);
        using var reader = new BinaryReader(decompressed, Encoding.UTF8);
        if (!reader.ReadBytes(5).AsSpan().SequenceEqual("ASTX\x01"u8) || reader.ReadInt32() != 776)
            throw Invalid("Built-in texture address version is invalid.");
        var profiles = new Dictionary<string, SourceTextureProfile>(StringComparer.Ordinal); long totalTiles = 0;
        for (var i = 0; i < 776; i++)
        {
            var length = reader.ReadUInt16(); if (length is 0 or > 128) throw Invalid("Texture shape name is invalid.");
            var name = reader.ReadBytes(length); if (name.Length != length) throw Invalid("Texture shape name is truncated.");
            var key = Encoding.UTF8.GetString(name); var elements = reader.ReadInt64(); var end = reader.ReadInt64(); var levels = reader.ReadByte();
            if (levels is 0 or > 32 || elements <= 0 || end is <= 0 or > 512 * 1024 * 1024) throw Invalid("Texture address size is invalid.");
            var mips = new SourceTextureMip[levels]; long covered = 0;
            for (var level = 0; level < levels; level++)
            {
                var width = reader.ReadInt32(); var height = reader.ReadInt32(); var slices = reader.ReadInt32(); var origin = reader.ReadUInt64();
                if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || slices is <= 0 or > 128) throw Invalid("Texture mip dimensions are invalid.");
                var x = Axis(reader); var y = Axis(reader); var z = Axis(reader); var count = reader.ReadInt32();
                var expected = (((long)width + 7) / 8) * (((long)height + 7) / 8) * slices;
                if (count != 0 && count != expected || count < 0 || (totalTiles += count) > 8_000_000)
                    throw Invalid("Texture tile address count is invalid.");
                var tiles = new ulong[count]; long previous = 0;
                for (var tile = 0; tile < count; tile++)
                {
                    var encoded = Varint(reader); var delta = (long)(encoded >> 1) ^ -((long)encoded & 1);
                    previous = checked(previous + delta);
                    if (previous < 0 || previous >= end) throw Invalid("Texture tile address is out of bounds.");
                    tiles[tile] = (ulong)previous;
                }
                mips[level] = new(width, height, slices, origin, x, y, z, tiles); covered += (long)width * height * slices;
            }
            if (covered != elements || !profiles.TryAdd(key, new(key, mips, elements, end, true)))
                throw Invalid("Texture address coverage is incomplete or shapes are duplicated.");
        }
        if (decompressed.ReadByte() != -1) throw Invalid("Texture addresses have trailing data.");
        return profiles;
    }

    private static ulong[] Axis(BinaryReader reader)
    {
        var count = reader.ReadByte(); if (count > 16) throw Invalid("Texture coordinate bit count is invalid.");
        var terms = new ulong[count]; for (var i = 0; i < count; i++) terms[i] = reader.ReadUInt64(); return terms;
    }

    private static ulong Varint(BinaryReader reader)
    {
        ulong value = 0;
        for (var bit = 0; bit < 63; bit += 7)
        {
            var next = reader.ReadByte(); value |= (ulong)(next & 127) << bit;
            if ((next & 128) == 0) return value;
        }
        throw Invalid("Texture address encoding exceeds its limit.");
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
    private static CoreFailure Invalid(string message) => new("CONVERSION_TEXTURE_COMPATIBILITY_INVALID", message);
}
