using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Content;

public sealed record AudioItem(string Kind, ulong Id, uint Language, long Offset, uint Length);

public sealed class AudioPackage
{
    public AudioItem[] Items { get; }
    public byte[] LanguageTable { get; }

    public AudioPackage(Stream source)
    {
        source.Position = 0;
        var header = new byte[28];
        source.ReadExactly(header);
        var h = new BinaryCursor(header);
        if (!header.AsSpan(0, 4).SequenceEqual("AKPK"u8) || h.U32(8) != 1)
            throw Invalid("Audio package format unsupported.");
        var size = h.U32(4) + 8L;
        var lengths = Enumerable.Range(0, 4).Select(i => h.U32(12 + 4 * i)).ToArray();
        if (size != 28 + lengths.Sum(x => (long)x) || size > source.Length || size > 128 * 1024 * 1024)
            throw Invalid("Audio table size invalid.");
        var bytes = new byte[(int)size];
        source.Position = 0;
        source.ReadExactly(bytes);
        var r = new BinaryCursor(bytes);
        LanguageTable = bytes.AsSpan(28, checked((int)lengths[0])).ToArray();
        var result = new List<AudioItem>();
        long cursor = 28 + lengths[0];
        string[] kinds = ["bank", "media", "external"];
        for (var table = 0; table < 3; table++)
        {
            var length = lengths[table + 1];
            if (length == 0) continue;
            var width = table == 2 ? 24 : 20;
            if (length < 4) throw Invalid("Audio entry table truncated.");
            var count = r.U32(cursor);
            if (4 + (long)count * width != length) throw Invalid("Audio entry count inconsistent with table length.");
            for (var i = 0; i < count; i++)
            {
                var at = cursor + 4 + (long)i * width;
                var id = table == 2 ? r.U64(at) : r.U32(at);
                var fields = at + (table == 2 ? 8 : 4);
                var block = r.U32(fields);
                var payloadSize = r.U32(fields + 4);
                var offsetU64 = (ulong)block * r.U32(fields + 8);
                if ((block == 0 && payloadSize != 0) || offsetU64 > (ulong)source.Length || payloadSize > (ulong)source.Length - offsetU64 ||
                    (payloadSize != 0 && offsetU64 < (ulong)size))
                    throw Invalid("Audio payload range invalid.");
                result.Add(new(kinds[table], id, r.U32(fields + 12), checked((long)offsetU64), payloadSize));
            }
            cursor += length;
        }
        if (result.Select(x => (x.Kind, x.Id, x.Language)).Distinct().Count() != result.Count)
            throw Invalid("Audio entry identity duplicated.");
        Items = result.ToArray();
    }

    private static CoreFailure Invalid(string detail) => new("AUDIO_PACKAGE_INVALID", detail);
}
