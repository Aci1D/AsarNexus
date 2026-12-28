using AsarNexus.Contracts.Wire;

namespace AsarNexus.Probe.Core.Saves;

internal static class CheckpointCampaignVariant
{
    private const int SnapshotCapacity = 0x3A4924;
    private const int OptionsOffset = 0x170;
    private const int OptionsSize = 167936;

    // LocalDS 0xE2C200 / 0xE30210 use the first segment for the initial load.
    internal static byte[] Extract(ReadOnlySpan<byte> checkpoint)
    {
        if (checkpoint.Length <= 0x90004 || checkpoint.Length > 2 * SnapshotCapacity)
            throw new InvalidDataException("Invalid LocalDS checkpoint size.");

        var bits = new OptionsReader(checkpoint.Slice(OptionsOffset, OptionsSize));
        bits.Skip(209); // fixed fields before ModuleStack in 0x12D2240
        bits.Skip(bits.FrameLength() * 8);
        var zoneBytes = 0;
        while (bits.Byte() != 0)
            if (++zoneBytes == 128)
                throw new InvalidDataException("Unterminated initial zone set.");

        bits.Skip(32);
        if (bits.Bit()) bits.Skip(1536);
        bits.Skip(1 + 1 + 2 + 1 + 32 + 32 + 1);
        if (!bits.Bit()) throw new InvalidDataException("Missing checkpoint game variant.");

        var start = bits;
        var bodySize = bits.FrameLength();
        var end = bits.Position + bodySize * 8;
        var frame = new byte[(end - start.Position) / 8];
        for (var i = 0; i < frame.Length; i++) frame[i] = start.Byte();

        // GameVariantContainer has nullable struct branches. Preserve nested bytes,
        // including arcade scripts which exceed the lobby codec's collection limits.
        var campaign = false;
        while (bits.Position < end)
        {
            var field = bits.Byte();
            if (field == 0 && bits.Position == end && campaign) return frame;
            if ((field & 31) != BondType.List || field >> 5 > 4)
                break;
            var list = bits.Byte();
            if ((list & 31) != BondType.Struct) break;
            var count = list >> 5 == 0 ? bits.Byte() : (list >> 5) - 1;
            if (count == 0) continue;
            if (count != 1 || field >> 5 != 3 || campaign) break;
            var branchSize = bits.FrameLength();
            if (bits.Position + branchSize * 8 >= end) break;
            bits.Skip((branchSize - 1) * 8);
            if (bits.Byte() != 0) break;
            campaign = true;
        }
        throw new InvalidDataException("Invalid checkpoint Campaign branch.");
    }

    private ref struct OptionsReader(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> data = input;
        internal int Position { get; private set; }
        internal void Skip(int count)
        {
            if (count < 0 || count > data.Length * 8 - Position)
                throw new InvalidDataException("Checkpoint options exceed the snapshot header.");
            Position += count;
        }

        internal bool Bit()
        {
            var at = Position;
            Skip(1);
            return (data[at / 8] & (0x80 >> (at % 8))) != 0;
        }

        internal byte Byte()
        {
            var at = Position;
            Skip(8);
            var shift = at % 8;
            var index = at / 8;
            return shift == 0 ? data[index] :
                (byte)((data[index] << shift) | (data[index + 1] >> (8 - shift)));
        }

        internal int FrameLength()
        {
            var value = 0;
            // The entire native options buffer fits in three Compact v2 length bytes.
            for (var shift = 0; shift <= 14; shift += 7)
            {
                var next = Byte();
                value |= (next & 127) << shift;
                if (next >= 128) continue;
                if (value == 0 || value > (data.Length * 8 - Position) / 8) break;
                return value;
            }
            throw new InvalidDataException("Invalid checkpoint Bond frame length.");
        }
    }
}
