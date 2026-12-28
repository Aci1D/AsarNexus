using System.Buffers.Binary;

namespace AsarNexus.Probe.Core.Platform;

internal static partial class CampaignInputs
{
    internal sealed record DisplayScript(ulong AssetId, ulong Checksum, byte[] Before, byte[] After);

    internal static (byte[] Standard, byte[] HighFrameRate) PrepareDisplay(byte[] source, string package)
    {
        var original = ReadDisplay(source, package);
        var script = original.After;
        const int choiceOffset = 10856, constantOffset = 0x5c5e;
        var originalChoices = Convert.FromHexString(
            "680001054C00000632005C07040402061E560605680001064C00000732005D08040402071E560706680001073200C4081E560807680001083200C5091E56090880080104");
        var newChoices = Convert.FromHexString(
            "68000105320108061E56060568000106320143071E560706680001073201BA081E560807680001083200C4091E560908680001093200C50A1E560A093200C50A800A0104");
        ReadOnlySpan<byte> nativeName = [4, 0, 0, 0, 0, 0, 0, 0, 13, .. "IsFullscreen\0"u8];
        if (script.Length < 0xc000 || !script.AsSpan(choiceOffset, originalChoices.Length).SequenceEqual(originalChoices) ||
            BinaryPrimitives.ReadUInt32BigEndian(script.AsSpan(0x4328)) != 443 ||
            !script.AsSpan(0x4f2c, nativeName.Length).SequenceEqual(nativeName) ||
            !script.AsSpan(0x9333, nativeName.Length).SequenceEqual(nativeName))
            throw DisplaySourceChanged();
        foreach (var (offset, before, after) in ScreenEdits)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(script.AsSpan(offset)) != before)
                throw DisplaySourceChanged();
            BinaryPrimitives.WriteUInt32BigEndian(script.AsSpan(offset), after);
        }
        newChoices.CopyTo(script.AsSpan(choiceOffset));
        "AsarDispMode\0"u8.CopyTo(script.AsSpan(0x4f2c + 9));
        "AsarDispMode\0"u8.CopyTo(script.AsSpan(0x9333 + 9));
        ReadOnlySpan<byte> label = [4, 0, 0, 0, 0, 0, 0, 0, 16, .. "asar_borderless\0"u8];
        var padding = (4 - label.Length % 4) % 4;
        BinaryPrimitives.WriteUInt32BigEndian(script.AsSpan(0x4328), 444u + (uint)padding);
        var high = new byte[script.Length + label.Length + padding];
        if (high.Length > 65536) throw DisplaySourceChanged();
        script.AsSpan(0, constantOffset).CopyTo(high);
        label.CopyTo(high.AsSpan(constantOffset));
        script.AsSpan(constantOffset).CopyTo(high.AsSpan(constantOffset + label.Length + padding));
        var standard = (byte[])high.Clone();
        for (var at = choiceOffset + 24; at < choiceOffset + 64; at += 4)
            BinaryPrimitives.WriteUInt32BigEndian(standard.AsSpan(at), 0x38ffff00);
        BinaryPrimitives.WriteUInt32BigEndian(standard.AsSpan(choiceOffset + 64), 0x80040104);
        return (WriteDisplay(standard), WriteDisplay(high));

        byte[] WriteDisplay(byte[] patched)
        {
            // Retain the source identity, original script, and header of the published H5DS.
            var prefix = source.Length - original.After.Length - 4;
            var result = new byte[prefix + 4 + patched.Length];
            source.AsSpan(0, prefix).CopyTo(result);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(prefix), patched.Length);
            patched.CopyTo(result.AsSpan(prefix + 4));
            return result;
        }
    }

    internal static DisplayScript ReadDisplay(ReadOnlySpan<byte> source, string package)
    {
        var reader = new InputReader(source);
        reader.Header("H5DS"u8, package);
        var tag = reader.Int();
        var ids = reader.Take(16);
        var asset = BinaryPrimitives.ReadUInt64LittleEndian(ids);
        var checksum = BinaryPrimitives.ReadUInt64LittleEndian(ids[8..]);
        var before = reader.Blob(65536).ToArray();
        var after = reader.Blob(65536).ToArray();
        reader.End();
        if (tag != 0x003d87f1 || asset == 0 || before.Length == 0 || after.Length == 0)
            throw DisplaySourceChanged();
        return new(asset, checksum, before, after);
    }

    private static ForgeOperationException DisplaySourceChanged() =>
        new("CAMPAIGN_DISPLAY_SOURCE_CHANGED", "The Forge display script does not match the native patch recipe.");

    private static readonly (int Offset, uint Before, uint After)[] ScreenEdits =
    [
        (0x2f7c, 0xb6002504u, 0x68060004u),
        (0x2f80, 0x98002614u, 0x68000105u),
        (0x2f84, 0x92088204u, 0x4c000006u),
        (0x2f88, 0x98000000u, 0x32004c07u),
        (0x2f8c, 0x98000000u, 0x04040206u),
        (0x2f90, 0x92088304u, 0x1e560605u),
        (0x2f94, 0x98000000u, 0x68000106u),
        (0x2f98, 0x98000000u, 0x4c000007u),
        (0x2f9c, 0x1e660403u, 0x32004b08u),
        (0x2fa0, 0x68040004u, 0x04040207u),
        (0x2fa4, 0x68000105u, 0x1e560706u),
        (0x2fa8, 0x4c000006u, 0x68000107u),
        (0x2fac, 0x32004c07u, 0x4c000008u),
        (0x2fb0, 0x04040206u, 0x3201bb09u),
        (0x2fb4, 0x1e560605u, 0x04040208u),
        (0x2fb8, 0x68000106u, 0x1e560807u),
        (0x2fbc, 0x4c000007u, 0x80060104u),
        (0x2fc0, 0x32004b08u, 0x38ffff00u),
        (0x2fc4, 0x04040207u, 0x38ffff00u),
        (0x2fc8, 0x1e560706u, 0x38ffff00u),
        (0x2fcc, 0x80040104u, 0x38ffff00u),
        (0x37f0, 0x92068303u, 0x92068305u),
        (0x37fc, 0x0807ac00u, 0x38ffff00u),
        (0x3800, 0x39000700u, 0x38ffff00u),
        (0x3818, 0x4c4a0004u, 0x0e0a0004u),
        (0x9044, 0x4c3c0004u, 0x0e000004u),
        (0x9048, 0x08000401u, 0x38ffff00u),
        (0x904c, 0x39000000u, 0x38ffff00u),
        (0x9050, 0x1a000104u, 0x38ffff00u),
        (0x9054, 0x1a020004u, 0x38ffff00u),
        (0x42c4, 0xb600bc03u, 0x38ffff00u),
        (0x42c8, 0x9800bd14u, 0x38ffff00u),
        (0x42cc, 0xb6002504u, 0x38ffff00u),
        (0x42d0, 0x98002614u, 0x38ffff00u),
        (0x42d4, 0x92088204u, 0x38ffff00u),
        (0x42d8, 0x98000000u, 0x38ffff00u),
        (0x42dc, 0x98000000u, 0x38ffff00u),
        (0x42e0, 0x32008305u, 0x38ffff00u),
        (0x42e4, 0x3200c106u, 0x38ffff00u),
        (0x42e8, 0x04080103u, 0x38ffff00u),
    ];
}
