using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record SourceAudioFieldEdit(int Offset, string Before, string After);
public sealed record SourceAudioPreservedMedia(uint Id, int Bytes, string Sha256, string Kind);
public sealed record SourceAudioBankRecipe(uint Id, string InputSha256, string OutputSha256, int InputBytes, int OutputBytes,
    int HircObjects, SourceAudioFieldEdit[] Edits, SourceAudioPreservedMedia[]? PreservedMedia);
public sealed record SourceAudioBanksData(int Format, uint SourceVersion, uint NativeVersion, SourceAudioBankRecipe[] Recipes);

// Small bank field mappings are compiled into the converter. Media bytes are
// always retained from the source bank; no converted bank payload is stored.
public static class SourceAudioBanks
{
    private sealed record Chunk(int Offset, int Bytes);
    private sealed record BankContents((byte Type, uint Id)[] Objects, Chunk? Index, Chunk? Data);

    private static readonly Lazy<Dictionary<string, SourceAudioBankRecipe>> BuiltIn = new(() =>
    {
        using var stream = ConverterResources.OpenDecompressed(ConverterResources.AudioBanks);
        var data = JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.SourceAudioBanksData)
            ?? throw Invalid("Built-in audio compatibility parameters are empty.");
        if (data.Format != 2 || data.SourceVersion != 118 || data.NativeVersion != 112 || data.Recipes.Length != 263)
            throw Invalid("Built-in audio compatibility version is invalid.");
        return data.Recipes.Select(bank =>
        {
            var offset = 0;
            return bank with { Edits = bank.Edits.Select(edit => edit with { Offset = offset = checked(offset + edit.Offset) }).ToArray() };
        }).ToDictionary(x => x.InputSha256, StringComparer.Ordinal);
    });

    public static byte[] Convert(byte[] source) => ConvertDetailed(source).Bytes;

    public static (byte[] Bytes, int Media, int PreservedXma, int PreservedConvolution) ConvertDetailed(byte[] source)
    {
        if (source.Length < 20) throw Invalid("Source audio bank is truncated.");
        var id = U32(source, 12); var original = Inspect(source, 118, id);
        if (!BuiltIn.Value.TryGetValue(ContentStore.Hash(source), out var bank) || bank.Id != id ||
            bank.InputBytes != source.Length || bank.OutputBytes is < 20 or > 64 * 1024 * 1024 ||
            bank.HircObjects != original.Objects.Length)
            throw new CoreFailure("CONVERSION_AUDIO_BANK_UNSUPPORTED", "Source audio bank does not match the built-in compatibility version: " + id);
        using var output = new MemoryStream(bank.OutputBytes); var cursor = 0;
        foreach (var edit in bank.Edits)
        {
            var before = System.Convert.FromHexString(edit.Before); var after = System.Convert.FromHexString(edit.After);
            if (before.Length > 5 || after.Length > 8 || edit.Offset < cursor || edit.Offset > source.Length - before.Length ||
                !source.AsSpan(edit.Offset, before.Length).SequenceEqual(before))
                throw Invalid("Audio bank fields do not match the built-in layout.");
            output.Write(source.AsSpan(cursor, edit.Offset - cursor)); output.Write(after); cursor = edit.Offset + before.Length;
        }
        output.Write(source.AsSpan(cursor)); var result = output.ToArray();
        if (result.Length != bank.OutputBytes || ContentStore.Hash(result) != bank.OutputSha256)
            throw Invalid("Audio bank field conversion result does not match.");
        var converted = Inspect(result, 112, id);
        if (!original.Objects.SequenceEqual(converted.Objects)) throw Invalid("Audio bank object identities were changed.");
        var preserved = (bank.PreservedMedia ?? []).ToDictionary(x => x.Id); var found = 0; var media = 0; var xma = 0;
        if (converted.Index is { } index)
        {
            if (converted.Data is not { } data || index.Bytes % 12 != 0) throw Invalid("Resident media index is invalid.");
            for (var at = index.Offset; at < index.Offset + index.Bytes; at += 12)
            {
                var mediaId = U32(result, at); var offset = U32(result, at + 4); var size = U32(result, at + 8);
                if (offset > data.Bytes || size > data.Bytes - offset) throw Invalid("Resident media extends past the bank data.");
                var payload = result.AsSpan(checked(data.Offset + (int)offset), checked((int)size));
                if (preserved.TryGetValue(mediaId, out var opaque))
                {
                    if (opaque.Kind != "WwiseConvolutionReverb" || opaque.Bytes != payload.Length || payload.Length < 12 ||
                        payload.StartsWith("RIFF"u8) || ContentStore.Hash(payload) != opaque.Sha256)
                        throw Invalid("Resident reverb data does not match.");
                    found++;
                }
                else { media++; if (ConvertResidentMedia(payload)) xma++; }
            }
        }
        if (found != preserved.Count) throw Invalid("Bank lacks the declared resident reverb data.");
        return (result, media, xma, found);
    }

    private static bool ConvertResidentMedia(Span<byte> bytes)
    {
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw Invalid("Resident media lacks a RIFF/WAVE header.");
        for (var at = 12; at <= bytes.Length - 8;)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(at + 4)..]); var start = at + 8;
            if (size > bytes.Length - start) throw Invalid("Resident media format chunk is out of bounds.");
            if (bytes.Slice(at, 4).SequenceEqual("fmt "u8))
            {
                if (size < 24) throw Invalid("Resident media format chunk is truncated.");
                var format = bytes.Slice(start, (int)size); var codec = BinaryPrimitives.ReadUInt16LittleEndian(format);
                if (codec == 0x166) return true;
                if (codec is not (0xffff or 0xfffe or 2)) throw Invalid("Resident media codec is invalid.");
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
                var configuration = BinaryPrimitives.ReadUInt32LittleEndian(format[20..]); var mask = configuration >> 12;
                if ((configuration & 255) != channels || ((configuration >> 8) & 15) != 1 ||
                    BitOperations.PopCount(mask) != channels) throw Invalid("Resident media channel description is invalid.");
                BinaryPrimitives.WriteUInt32LittleEndian(format[20..], mask); return false;
            }
            at = checked(start + (int)size + ((int)size & 1));
        }
        throw Invalid("Resident media lacks a format chunk.");
    }

    private static BankContents Inspect(byte[] bytes, uint version, uint id)
    {
        if (bytes.Length < 20 || !bytes.AsSpan().StartsWith("BKHD"u8) || U32(bytes, 8) != version || U32(bytes, 12) != id)
            throw Invalid("Bank version or identity is invalid.");
        var objects = new List<(byte Type, uint Id)>(); var names = new HashSet<uint>(); Chunk? index = null, data = null;
        for (var at = 0; at < bytes.Length;)
        {
            if (at > bytes.Length - 8) throw Invalid("Bank chunk header is truncated.");
            var kind = U32(bytes, at); var size = U32(bytes, at + 4); var start = at + 8;
            if (size > bytes.Length - start || !names.Add(kind)) throw Invalid("Bank chunk is out of bounds or duplicated.");
            var count = checked((int)size);
            if (bytes.AsSpan(at, 4).SequenceEqual("DIDX"u8)) index = new(start, count);
            if (bytes.AsSpan(at, 4).SequenceEqual("DATA"u8)) data = new(start, count);
            if (bytes.AsSpan(at, 4).SequenceEqual("HIRC"u8))
            {
                if (count < 4) throw Invalid("Bank object table is truncated.");
                var number = U32(bytes, start); var position = start + 4;
                if (number > count / 9) throw Invalid("Bank object count is invalid.");
                for (var i = 0; i < number; i++)
                {
                    if (position > start + count - 9) throw Invalid("Bank object header is truncated.");
                    var length = U32(bytes, position + 1);
                    if (length < 4 || length > start + count - position - 5) throw Invalid("Bank object data is out of bounds.");
                    objects.Add((bytes[position], U32(bytes, position + 5))); position = checked(position + 5 + (int)length);
                }
                if (position != start + count) throw Invalid("Bank object table has trailing data.");
            }
            at = start + count;
        }
        return new(objects.ToArray(), index, data);
    }

    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static CoreFailure Invalid(string message) => new("CONVERSION_AUDIO_BANK_INVALID", message);
}
