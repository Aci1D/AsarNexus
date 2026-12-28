using System.Buffers.Binary;
using System.Numerics;
using AsarNexus.Converter.Storage;
using Current = AsarNexus.Converter.Conversion;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record AudioConversion(byte[] Bytes, int Media, int PreservedXma, int PreservedConvolution = 0, int MeterEffects = 0, int CinematicMixers = 0);

public sealed class AudioConverter
{
    public const string Rules = "embedded-audio-dialogue-3";

    public AudioConversion Bank(byte[] source, uint expectedId)
    {
        if (source.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12)) != expectedId)
            throw new CacheException("AUDIO_BANK_IDENTITY", "Source bank identity differs from its directory.");
        var result = Current.SourceAudioBanks.ConvertDetailed(source);
        // Keep the reviewed base conversion's identity and digest guard intact.
        var mix = Current.CinematicMix.Apply(result.Bytes);
        var meter = Current.MeterParams.Apply(mix.Bytes);
        var verified = Current.CampaignAudioCompatibility.VerifyBank(meter.Bytes, expectedId);
        return new(meter.Bytes, result.Media, result.PreservedXma, result.PreservedConvolution, verified.MeterEffects, verified.CinematicMixers);
    }

    public static AudioConversion Wem(byte[] source)
    {
        var bytes = ConvertMedia(source, preserveXma: true, out var xma);
        return new(bytes, 1, xma ? 1 : 0);
    }

    public static byte[] ConvertMedia(ReadOnlySpan<byte> source) => ConvertMedia(source, preserveXma: false, out _);

    public static byte[] ConvertMedia(ReadOnlySpan<byte> source, bool preserveXma, out bool preservedXma)
    {
        preservedXma = false;
        if (source.Length < 12 || !source[..4].SequenceEqual("RIFF"u8) || !source.Slice(8, 4).SequenceEqual("WAVE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..]) + 8L != source.Length)
            throw Unsupported("Audio is not complete RIFF/WAVE media.");
        var output = source.ToArray();
        var offset = 12;
        var found = false;
        while (offset < output.Length)
        {
            if (offset > output.Length - 8) throw Unsupported("Audio chunk is truncated.");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(offset + 4));
            if (length > output.Length - offset - 8) throw Unsupported("Audio chunk extends past the file.");
            if (output.AsSpan(offset, 4).SequenceEqual("fmt "u8))
            {
                if (found || length < 24) throw Unsupported("Audio format chunk is duplicated or truncated.");
                found = true;
                var format = output.AsSpan(offset + 8, (int)length);
                var codec = BinaryPrimitives.ReadUInt16LittleEndian(format);
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
                if (codec == 0x166)
                {
                    if (!preserveXma) throw Unsupported("XMA media has not been verified for PC playback.");
                    preservedXma = true;
                }
                else
                {
                    if (codec is not (0xffff or 0xfffe or 2)) throw Unsupported("Unsupported WEM codec.");
                    var configuration = BinaryPrimitives.ReadUInt32LittleEndian(format[20..]);
                    var mask = configuration >> 12;
                    if ((configuration & 255) != channels || ((configuration >> 8) & 15) != 1 ||
                        BitOperations.PopCount(mask) != channels)
                        throw Unsupported("Xbox audio channel description is inconsistent.");
                    BinaryPrimitives.WriteUInt32LittleEndian(format[20..], mask);
                }
            }
            var end = checked(offset + 8 + (int)length);
            // Wwise's source WEMs can omit padding after the final data chunk.
            // Interior chunks still require their RIFF alignment byte.
            offset = end == output.Length ? end : checked(end + ((int)length & 1));
        }
        if (!found || offset != output.Length) throw Unsupported("Audio format chunk is missing or trailing alignment is wrong.");
        return output;
    }

    private static CoreFailure Unsupported(string detail) => new("CONVERSION_AUDIO_UNSUPPORTED", detail);
}
