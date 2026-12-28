using System.Buffers.Binary;
using AsarNexus.Converter.Generation.Content;

namespace AsarNexus.Converter.Generation.Conversion;

// Legacy pitch events can be posted without a sbnk TagDependency.
public static class DialogueAudioDependencies
{
    public static uint[] Events(TagDocument sound)
    {
        var root = sound.Block(0);
        if (root.Length < 132) throw Invalid("Sound root is truncated.");
        HashSet<uint> events = [];
        for (var at = 20; at <= 32; at += 4) Add(U(root, at));
        var count = U(root, 128);
        var links = sound.Structures.Where(s => s.FieldBlock == 0 && s.FieldOffset == 112 && s.Target >= 0).ToArray();
        if (count != 0)
        {
            if (links.Length != 1 || count > int.MaxValue / 100 || sound.Blocks[links[0].Target].Size != count * 100L)
                throw Invalid("Sound pitch ranges do not match their native stride.");
            var pitches = sound.Block(links[0].Target);
            for (var i = 0; i < count; ++i) Add(U(pitches, checked((int)i * 100)));
        }
        return events.Order().ToArray();
        void Add(uint id) { if (id is not (0 or uint.MaxValue)) events.Add(id); }
    }

    public static uint[] BankEvents(Stream stream, long offset, long bytes, uint bank)
    {
        if (offset < 0 || bytes < 20 || bytes > 1024L * 1024 * 1024 || offset > stream.Length - bytes)
            throw Invalid("Bank extent is invalid.");
        Span<byte> header = stackalloc byte[20];
        stream.Position = offset;
        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("BKHD"u8) || U(header, 8) is not (112 or 118) || U(header, 12) != bank)
            throw Invalid("Bank identity or version differs from its package directory.");
        HashSet<uint> events = [];
        var hirc = false;
        for (long at = 0; at < bytes;)
        {
            if (at > bytes - 8) throw Invalid("Bank chunk header is truncated.");
            stream.Position = offset + at;
            stream.ReadExactly(header[..8]);
            var size = U(header, 4);
            if (size > bytes - at - 8) throw Invalid("Bank chunk exceeds its extent.");
            if (header[..4].SequenceEqual("HIRC"u8))
            {
                if (hirc || size < 4 || size > 64 * 1024 * 1024) throw Invalid("Duplicate, oversized or truncated HIRC.");
                hirc = true;
                var data = new byte[size];
                stream.ReadExactly(data);
                var count = U(data, 0);
                var cursor = 4;
                if (count > (size - 4) / 9) throw Invalid("Invalid HIRC count.");
                for (var i = 0; i < count; ++i)
                {
                    if (cursor > data.Length - 9) throw Invalid("HIRC object is truncated.");
                    var length = U(data, cursor + 1);
                    if (length < 4 || length > data.Length - cursor - 5) throw Invalid("HIRC object exceeds its chunk.");
                    if (data[cursor] == 4 && !events.Add(U(data, cursor + 5))) throw Invalid("Duplicate Event identity in a bank.");
                    cursor = checked(cursor + 5 + (int)length);
                }
                if (cursor != data.Length) throw Invalid("HIRC has trailing data.");
            }
            at += 8L + size;
        }
        return events.Order().ToArray();
    }

    private static uint U(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static CacheException Invalid(string message) => new("AUDIO_DIALOGUE_DEPENDENCY_INVALID", message);
}
