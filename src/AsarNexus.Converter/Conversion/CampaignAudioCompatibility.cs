using System.Buffers.Binary;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

// v112 bank container reader shared by the two reviewed, object-local adaptations.
// Unknown object bodies and all other chunks (including DIDX/DATA) remain opaque.
internal sealed class WwiseBank
{
    internal sealed record Object(byte Type, int Header, int Body, int Size);
    internal byte[] Bytes { get; }
    internal int Hirc { get; } = -1;
    internal int HircBytes { get; }
    internal Object[] Objects { get; } = [];
    internal uint Id => U(Bytes, 12);

    internal WwiseBank(byte[] bytes)
    {
        Bytes = bytes;
        if (bytes.Length < 16 || !bytes.AsSpan(0, 4).SequenceEqual("BKHD"u8) || U(bytes, 4) < 8 || U(bytes, 8) != 112)
            throw Invalid("Campaign audio must be a complete converted v112 bank.");
        for (var at = 0; at < bytes.Length;)
        {
            if (at > bytes.Length - 8) throw Invalid("A bank chunk header is truncated.");
            var size = U(bytes, at + 4);
            if (size > bytes.Length - at - 8) throw Invalid("A bank chunk is truncated.");
            if (at != 0 && bytes.AsSpan(at, 4).SequenceEqual("BKHD"u8)) throw Invalid("Duplicate bank header.");
            if (bytes.AsSpan(at, 4).SequenceEqual("HIRC"u8))
            {
                if (Hirc >= 0 || size < 4) throw Invalid("Duplicate or truncated HIRC chunk.");
                Hirc = at; HircBytes = (int)size;
            }
            at += 8 + (int)size;
        }
        if (Hirc < 0) return;
        var count = U(bytes, Hirc + 8); var cursor = Hirc + 12; var end = Hirc + 8 + HircBytes;
        if (count > (end - cursor) / 9) throw Invalid("HIRC object count exceeds its chunk.");
        List<Object> objects = [];
        for (var i = 0; i < count; i++)
        {
            if (cursor > end - 5) throw Invalid("HIRC object header is truncated.");
            var size = U(bytes, cursor + 1); var body = cursor + 5;
            if (size < 4 || size > end - body) throw Invalid("HIRC object body is truncated.");
            objects.Add(new(bytes[cursor], cursor, body, (int)size)); cursor = body + (int)size;
        }
        if (cursor != end) throw Invalid("HIRC objects do not fill their chunk.");
        Objects = objects.ToArray();
    }

    internal byte[] Rewrite(Dictionary<int, byte[]> replacements)
    {
        if (replacements.Count == 0) return Bytes;
        using var hirc = new MemoryStream(); using var writer = new BinaryWriter(hirc);
        writer.Write((uint)Objects.Length);
        foreach (var obj in Objects)
        {
            writer.Write(obj.Type);
            if (replacements.TryGetValue(obj.Header, out var body)) { writer.Write((uint)body.Length); writer.Write(body); }
            else { writer.Write((uint)obj.Size); writer.Write(Bytes.AsSpan(obj.Body, obj.Size)); }
        }
        using var output = new MemoryStream();
        output.Write(Bytes.AsSpan(0, Hirc + 4)); writer.Flush();
        Span<byte> size = stackalloc byte[4]; W(size, 0, checked((uint)hirc.Length)); output.Write(size);
        output.Write(hirc.GetBuffer().AsSpan(0, (int)hirc.Length));
        output.Write(Bytes.AsSpan(Hirc + 8 + HircBytes)); return output.ToArray();
    }

    internal static uint U(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    internal static void W(Span<byte> bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes[at..], value);
    internal static CoreFailure Invalid(string message) => new("AUDIO_COMPATIBILITY_INVALID", message);
}

public static class MeterParams
{
    public const string Rules = "asar-meter-params-1";
    private const uint Plugin = 0x00810003;

    public static (byte[] Bytes, int Rewritten) Apply(byte[] bytes)
    {
        var bank = new WwiseBank(bytes); Dictionary<int, byte[]> edits = [];
        foreach (var obj in bank.Objects)
        {
            var body = bytes.AsSpan(obj.Body, obj.Size);
            if (!IsMeter(obj.Type, body)) continue;
            var size = Check(body);
            if (size == 25) continue;
            if (body[33] != 0) throw WwiseBank.Invalid($"Meter {WwiseBank.U(body, 0):X8} uses unsupported downstream volume.");
            var target = new byte[body.Length - 1]; body[..33].CopyTo(target); body[34..].CopyTo(target.AsSpan(33));
            WwiseBank.W(target, 8, 25); edits.Add(obj.Header, target);
        }
        return (bank.Rewrite(edits), edits.Count);
    }

    public static int Verify(byte[] bytes)
    {
        var bank = new WwiseBank(bytes); var count = 0;
        foreach (var obj in bank.Objects)
        {
            var body = bytes.AsSpan(obj.Body, obj.Size);
            if (!IsMeter(obj.Type, body)) continue;
            if (Check(body) != 25) throw WwiseBank.Invalid($"Meter {WwiseBank.U(body, 0):X8} still has Xbox parameters.");
            count++;
        }
        return count;
    }

    private static bool IsMeter(byte type, ReadOnlySpan<byte> body)
    {
        if (type is not (0x12 or 0x13)) return false;
        if (body.Length < 12) throw WwiseBank.Invalid("Effect parameters are truncated.");
        return WwiseBank.U(body, 4) == Plugin;
    }

    private static uint Check(ReadOnlySpan<byte> body)
    {
        var size = WwiseBank.U(body, 8);
        if (size is not (25 or 26) || size > body.Length - 12) throw WwiseBank.Invalid("Unknown or truncated Meter parameter layout.");
        return size;
    }
}

public static class CinematicMix
{
    public const string Rules = "asar-cinematic-mix-1";
    private const uint SoundBus = 0x003BB771, DialogueBus = 0xE1C33241;
    private const int EntryBytes = 38;

    public static (byte[] Bytes, int Bound) Apply(byte[] bytes)
    {
        var bank = new WwiseBank(bytes); Dictionary<int, byte[]> edits = [];
        foreach (var obj in bank.Objects.Where(x => x.Type == 7))
        {
            var body = bytes.AsSpan(obj.Body, obj.Size); var target = Target(body);
            if (target is null || target.Value.Bound) continue;
            var (at, entry, _) = target.Value; var result = new byte[body.Length + EntryBytes];
            body[..(at + 2)].CopyTo(result); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at), 1);
            entry.CopyTo(result.AsSpan(at + 2)); body[(at + 2)..].CopyTo(result.AsSpan(at + 2 + EntryBytes));
            edits.Add(obj.Header, result);
        }
        return (bank.Rewrite(edits), edits.Count);
    }

    public static int Verify(byte[] bytes)
    {
        var bank = new WwiseBank(bytes); var count = 0;
        foreach (var obj in bank.Objects.Where(x => x.Type == 7))
        {
            var target = Target(bytes.AsSpan(obj.Body, obj.Size));
            if (target is null) continue;
            if (!target.Value.Bound) throw WwiseBank.Invalid("Cinematic actor-mixer is not bound to Forge's volume slider.");
            count++;
        }
        return count;
    }

    private static (int At, byte[] Entry, bool Bound)? Target(ReadOnlySpan<byte> body)
    {
        if (body.Length < 7) throw WwiseBank.Invalid("Actor-mixer header is truncated.");
        var busAt = 7 + (body[5] == 0 ? 0 : 1 + body[5] * 7);
        if (busAt > body.Length - 4) throw WwiseBank.Invalid("Actor-mixer effects are truncated.");
        var bus = WwiseBank.U(body, busAt); if (bus is not (SoundBus or DialogueBus)) return null;
        var properties = busAt + 9;
        if (properties >= body.Length) throw WwiseBank.Invalid("Cinematic property bundle is truncated.");
        var ranged = properties + 1 + body[properties] * 5;
        var at = ranged + 1 + 7 + 5;
        if (at > body.Length - 10 || body[ranged] != 0) throw WwiseBank.Invalid("Unknown cinematic property/state layout.");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(body[at..]);
        if (count > 1) throw WwiseBank.Invalid("Unknown cinematic RTPC list.");
        var tail = at + 2 + count * EntryBytes;
        if (tail > body.Length - 8 || WwiseBank.U(body, tail) != 0 ||
            WwiseBank.U(body, tail + 4) * 4L != body.Length - tail - 8)
            throw WwiseBank.Invalid("Cinematic RTPC/children layout is inconsistent.");
        var entry = Entry(bus == DialogueBus);
        if (count == 1 && !body.Slice(at + 2, EntryBytes).SequenceEqual(entry))
            throw WwiseBank.Invalid("Cinematic slider RTPC differs from the reviewed Forge curve.");
        return (at, entry, count == 1);
    }

    private static byte[] Entry(bool voice)
    {
        var bytes = new byte[EntryBytes]; WwiseBank.W(bytes, 0, voice ? 0x8381F2DE : 0x70EBAB46);
        bytes[5] = 1; WwiseBank.W(bytes, 7, voice ? 0x7F3D5A02u : 0x7F3D5A01u); bytes[11] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 2);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(18), -1); WwiseBank.W(bytes, 22, 4);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(26), 1); WwiseBank.W(bytes, 34, 4); return bytes;
    }
}

public sealed record CampaignAudioCounts(int Banks, int MeterEffects, int CinematicMixers);

public static class CampaignAudioCompatibility
{
    public static CampaignAudioCounts VerifyBank(byte[] bytes, uint expectedId)
    {
        if (new WwiseBank(bytes).Id != expectedId) throw WwiseBank.Invalid("Campaign bank identity differs from its package table.");
        return new(1, MeterParams.Verify(bytes), CinematicMix.Verify(bytes));
    }

    // This reads published AKPK tables and bank bytes, not conversion checkpoints or source files.
    public static CampaignAudioCounts VerifyPackage(Stream stream, CancellationToken ct = default)
    {
        var package = new AudioPackage(stream); var banks = 0; var meters = 0; var mixers = 0;
        var ranges = package.Items.Where(x => x.Length > 0).OrderBy(x => x.Offset).ToArray();
        for (var i = 1; i < ranges.Length; i++)
            if (ranges[i].Offset < ranges[i - 1].Offset + ranges[i - 1].Length) throw WwiseBank.Invalid("Campaign audio payloads overlap.");
        foreach (var item in package.Items.Where(x => x.Kind == "bank"))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Length is < 16 or > 64 * 1024 * 1024) throw WwiseBank.Invalid("Campaign bank size is unsupported.");
            var bytes = new byte[item.Length]; stream.Position = item.Offset; stream.ReadExactly(bytes);
            var result = VerifyBank(bytes, checked((uint)item.Id)); banks++; meters += result.MeterEffects; mixers += result.CinematicMixers;
        }
        return new(banks, meters, mixers);
    }
}
