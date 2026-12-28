using System.Buffers.Binary;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public static class CampaignDialoguePlan
{
    public const string OriginalPath = "sound/win/h5solo-dialogue.bin";

    // Version, count and exact PCK digest followed by sorted Bank IDs. It is
    // mapped through the same verified file handle path as other resources.
    public static byte[] Write(uint[] banks, string packageSha256)
    {
        if (banks.Length > 128 || banks.Any(x => x is 0 or uint.MaxValue) || !banks.SequenceEqual(banks.Distinct().Order()))
            throw Invalid();
        var bytes = new byte[44 + banks.Length * 4];
        "H5DA"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)banks.Length);
        Convert.FromHexString(ContentStore.Digest(packageSha256)).CopyTo(bytes, 12);
        for (var i = 0; i < banks.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44 + i * 4), banks[i]);
        return bytes;
    }

    public static uint[] Read(byte[] bytes, string packageSha256)
    {
        if (bytes.Length < 44 || !bytes.AsSpan(0, 4).SequenceEqual("H5DA"u8) || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != 1 ||
            !bytes.AsSpan(12, 32).SequenceEqual(Convert.FromHexString(ContentStore.Digest(packageSha256))))
            throw Invalid();
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8));
        if (count > 128 || bytes.Length != 44 + count * 4) throw Invalid();
        var banks = Enumerable.Range(0, (int)count).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(44 + i * 4))).ToArray();
        if (!Write(banks, packageSha256).AsSpan().SequenceEqual(bytes)) throw Invalid();
        return banks;
    }

    private static CoreFailure Invalid() => new("CAMPAIGN_DIALOGUE_PLAN_INVALID", "Campaign dialogue dependencies do not match the audio package.");
}
