using System.Buffers.Binary;
using System.Text;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed record CampaignMovie(string OriginalPath, string CachePath, long Bytes, string Sha256);

// Every format binds movies to declared, read-only snapshot resources. Legacy v1/v2
// also stored the cache's absolute root; that field is compatibility metadata only so
// a verified snapshot remains relocatable across drives and machines.
public static class CampaignMoviePlan
{
    public static readonly string[] SourcePaths =
    [
        "bink/Intro_60.bk2",
        "bink/cin_010_halsey_60.bk2",
        "bink/cin_180_trials_60.bk2",
        "bink/cin_190_endgame_60.bk2",
        "bink/cin_195_legendary_60.bk2",
        "bink/halo_5_credits_60.bk2",
    ];

    public static CampaignMovie Read(byte[] data, string cacheRoot, string package, IEnumerable<CacheResource> resources)
        => ReadMany(data, cacheRoot, package, resources).Single();

    public static CampaignMovie[] ReadMany(byte[] data, string cacheRoot, string package, IEnumerable<CacheResource> resources)
    {
        if (data.Length is < 16 or > 16384)
            throw Invalid($"Movie configuration size invalid; expected 16 to 16384 bytes, got {data.Length}.");
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
        try
        {
            if (reader.ReadUInt32() != 0x564d3548) throw Invalid("Movie configuration magic invalid; expected 0x564d3548.");
            var format = reader.ReadUInt32();
            if (format is not (1 or 2 or 3) || Text(512) != package)
                throw Invalid($"Movie configuration format or Forge identity mismatch; format {format}, expected package {package}.");
            if (format <= 2)
                _ = Paths.Absolute(Text(32768));
            var count = format == 1 ? 1 : reader.ReadInt32();
            if (count is < 1 or > 64) throw Invalid($"Movie count invalid; expected 1 to 64, got {count}.");
            var declared = resources.ToArray();
            var result = new List<CampaignMovie>();
            var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; ++i)
            {
                var original = format == 1 ? "bink/cin_010_halsey_60.bk2" : Text(1000);
                Paths.Relative(original);
                var path = Text(1000);
                Paths.Relative(path);
                if (!SourcePaths.Contains(original, StringComparer.Ordinal) || !path.StartsWith("campaign/movies/", StringComparison.Ordinal) ||
                    !originals.Add(original) || !cached.Add(path))
                    throw Invalid($"Movie path invalid or duplicate: {original} -> {path}.");
                var bytes = reader.ReadInt64();
                if (bytes < 44 || reader.ReadInt32() != 32)
                    throw Invalid($"Movie entry length or digest size invalid: {original}; length {bytes}.");
                var digest = reader.ReadBytes(32);
                if (digest.Length != 32) throw Invalid($"Movie configuration digest truncated: {original}.");
                var hash = Convert.ToHexString(digest);
                var matches = declared.Where(x => x.CachePath == path).ToArray();
                if (matches.Length != 1 || matches[0].OriginalPath != original || matches[0].Bytes != bytes || matches[0].Sha256 != hash)
                    throw Invalid($"Movie configuration does not match the snapshot resource declaration: {path}.");
                result.Add(new(original, path, bytes, hash));
            }
            if (stream.Position != stream.Length)
                throw Invalid($"Movie configuration has trailing data; position {stream.Position}, length {stream.Length}.");
            if (format >= 2 && !declared.Where(x => SourcePaths.Contains(x.OriginalPath, StringComparer.Ordinal)).Select(x => x.OriginalPath).ToHashSet().SetEquals(originals))
                throw Invalid("Movie configuration does not cover all campaign movies declared by the snapshot.");
            return result.ToArray();
        }
        catch (Exception error) when (error is EndOfStreamException or DecoderFallbackException)
        {
            throw new CoreFailure("CAMPAIGN_MOVIE_CONFIG_INVALID", "Movie configuration truncated or contains invalid UTF-8 text.", error);
        }

        string Text(int limit)
        {
            var count = reader.ReadInt32();
            if (count is <= 0 || count > limit || count > stream.Length - stream.Position)
                throw Invalid($"Movie configuration text length out of bounds; limit {limit}, got {count}.");
            var text = new UTF8Encoding(false, true).GetString(reader.ReadBytes(count));
            if (text.Any(char.IsControl)) throw Invalid("Movie configuration text contains control characters.");
            return text;
        }
    }

    public static byte[] Write(string cacheRoot, string package, IEnumerable<CacheResource> resources)
    {
        var movies = resources.Where(x => SourcePaths.Contains(x.OriginalPath, StringComparer.Ordinal))
            .OrderBy(x => x.OriginalPath, StringComparer.Ordinal).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        writer.Write(0x564d3548u);
        writer.Write(3u);
        Text(package);
        writer.Write(movies.Length);
        foreach (var movie in movies)
        {
            Text(movie.OriginalPath);
            Text(movie.CachePath);
            writer.Write(movie.Bytes);
            writer.Write(32);
            writer.Write(Convert.FromHexString(ContentStore.Digest(movie.Sha256)));
        }
        var data = stream.ToArray();
        _ = ReadMany(data, cacheRoot, package, resources);
        return data;

        void Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }

    public static void ValidateHeader(ReadOnlySpan<byte> header, long bytes)
    {
        if (header.Length < 44 || BinaryPrimitives.ReadUInt32LittleEndian(header) is not (0x6932424b or 0x6732424b) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L != bytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) == 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) is 0 or > 8192 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[24..]) is 0 or > 8192 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[28..]) == 0 || BinaryPrimitives.ReadUInt32LittleEndian(header[32..]) == 0)
            throw new CoreFailure("CAMPAIGN_MOVIE_HEADER_INVALID", $"Campaign movie is not a supported Bink 2 file, or its length, frame count, size or frame rate is invalid; file length {bytes}, header length {header.Length}.");
    }

    public static void ValidateContainer(Stream stream)
    {
        if (!stream.CanSeek) throw Invalid("Movie validation requires a seekable stream.");
        stream.Position = 0;
        var header = new byte[44];
        try
        {
            stream.ReadExactly(header);
            ValidateHeader(header, stream.Length);
            var frames = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            var tracks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40));
            var largest = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            if (frames > 1000000 || tracks > 256 || largest == 0 || largest > stream.Length)
                throw Invalid($"Movie frame count or track count out of bounds; frames {frames}, tracks {tracks}, largest frame {largest}.");
            var start = 44L + (header[3] == (byte)'i' ? 4 : 0) + 12L * tracks;
            var tableBytes = checked((int)(frames + 1) * 4);
            var end = start + tableBytes;
            if (end > stream.Length)
                throw Invalid($"Movie frame index table truncated; table ends at {end}, stream length {stream.Length}.");
            stream.Position = start;
            var table = new byte[tableBytes];
            stream.ReadExactly(table);
            var previous = BinaryPrimitives.ReadUInt32LittleEndian(table) & ~1u;
            if (previous < end || previous >= stream.Length)
                throw Invalid($"Movie first frame offset out of range: {previous}; stream length {stream.Length}.");
            for (var i = 1; i <= frames; ++i)
            {
                var next = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 4)) & ~1u;
                if (next <= previous || next > stream.Length || next - previous > largest)
                    throw Invalid($"Movie frame index {i} invalid; offset {next}, previous {previous}, stream length {stream.Length}.");
                previous = next;
            }
            if (previous != stream.Length)
                throw Invalid($"Movie last frame offset does not match file length; expected {stream.Length}, got {previous}.");
        }
        catch (EndOfStreamException error)
        {
            throw new CoreFailure("CAMPAIGN_MOVIE_CONFIG_INVALID", "Movie container truncated.", error);
        }
    }

    private static CoreFailure Invalid(string message) => new("CAMPAIGN_MOVIE_CONFIG_INVALID", message);
}
