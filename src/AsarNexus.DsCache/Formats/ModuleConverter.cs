using System.Buffers.Binary;

namespace AsarNexus.DsCache.Formats;

/// <summary>Parsed <c>mohd</c> container header for the two revisions LocalDS cares about.</summary>
public sealed record ModuleHeader(
    int Version,
    int HeaderBytes,
    int BlockBytes,
    int CountTags,
    int StringBytes,
    int CountResources,
    int CountBlocks,
    long TableBytes)
{
    public const int TagRecordBytes = 88;
    public const int ResourceIndexBytes = 4;
    public const int SupportedV23 = 23;
    public const int SupportedV27 = 27;

    public static int HeaderBytesFor(int version) => version switch
    {
        SupportedV23 => 48,
        SupportedV27 => 56,
        _ => throw new InvalidDataException($"unsupported module revision {version}"),
    };

    public static int BlockBytesFor(int version) => version switch
    {
        SupportedV23 => 20,
        SupportedV27 => 32,
        _ => throw new InvalidDataException($"unsupported module revision {version}"),
    };

    /// <summary>Where the 20-byte block descriptor sits inside a block record.</summary>
    public static int BlockDescriptorOffset(int version) => version == SupportedV27 ? 8 : 0;
}

public sealed record ModuleConversionReceipt(
    string Source,
    string Target,
    string Action,
    int SourceVersion,
    int TargetVersion,
    long Bytes,
    long SourceBytes,
    long TableBytes,
    int CountTags,
    int CountBlocks,
    string Sha256);

/// <summary>
/// Container-only re-encode between module revisions. Tag payloads are copied
/// byte for byte: the payload offsets in tag records are relative to the end of
/// the table region, so shrinking the tables needs no fixups.
/// </summary>
public static class ModuleConverter
{
    private const int CopyChunk = 4 * 1024 * 1024;

    public static ModuleHeader ReadHeader(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadHeader(stream);
    }

    public static ModuleHeader ReadHeader(Stream stream)
    {
        var raw = new byte[56];
        var read = stream.ReadAtLeast(raw, 56, throwOnEndOfStream: false);
        if (read < 48 || raw[0] != (byte)'m' || raw[1] != (byte)'o' || raw[2] != (byte)'h' || raw[3] != (byte)'d')
        {
            throw new InvalidDataException("not a mohd container");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4));
        var headerBytes = ModuleHeader.HeaderBytesFor(version);
        if (read < headerBytes)
        {
            throw new InvalidDataException("truncated mohd header");
        }
        var blockBytes = ModuleHeader.BlockBytesFor(version);

        var countTags = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(16));
        var stringBytes = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(28));
        var countResources = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(32));
        var countBlocks = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(36));

        if (countTags < 0 || stringBytes < 0 || countResources < 0 || countBlocks < 0)
        {
            throw new InvalidDataException("negative module table count");
        }

        long tableBytes;
        try
        {
            tableBytes = checked((long)headerBytes
                + (long)countTags * ModuleHeader.TagRecordBytes
                + stringBytes
                + (long)countResources * ModuleHeader.ResourceIndexBytes
                + (long)countBlocks * blockBytes);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("module table size overflow", ex);
        }

        if (tableBytes > 256L * 1024 * 1024 || (stream.CanSeek && tableBytes > stream.Length))
        {
            throw new InvalidDataException("module table exceeds bounds");
        }

        return new ModuleHeader(version, headerBytes, blockBytes, countTags, stringBytes, countResources, countBlocks, tableBytes);
    }

    public static ModuleConversionReceipt ConvertToV23(string source, string target)
    {
        using var input = File.OpenRead(source);
        var header = ReadHeader(input);
        var fileBytes = input.Length;
        input.Position = 0;

        var directory = Path.GetDirectoryName(Path.GetFullPath(target));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (header.Version == ModuleHeader.SupportedV23)
        {
            using var copy = File.Create(target);
            input.CopyTo(copy, CopyChunk);
            return new ModuleConversionReceipt(source, target, "copied-verbatim", 23, 23,
                fileBytes, fileBytes, header.TableBytes, header.CountTags, header.CountBlocks, HashFile(target));
        }

        var outHeader = new byte[48];
        input.ReadExactly(outHeader, 0, 48);
        BinaryPrimitives.WriteInt32LittleEndian(outHeader.AsSpan(4), ModuleHeader.SupportedV23);
        input.Position = header.HeaderBytes;

        using (var output = File.Create(target))
        {
            output.Write(outHeader);

            CopyExactly(input, output, (long)header.CountTags * ModuleHeader.TagRecordBytes);
            CopyExactly(input, output, header.StringBytes);
            CopyExactly(input, output, (long)header.CountResources * ModuleHeader.ResourceIndexBytes);

            var blockRecord = new byte[header.BlockBytes];
            const int descriptorOffset = 8; // revision 27 keeps the 20-byte descriptor at +8
            for (var i = 0; i < header.CountBlocks; i++)
            {
                input.ReadExactly(blockRecord, 0, header.BlockBytes);
                output.Write(blockRecord, descriptorOffset, 20);
            }

            CopyExactly(input, output, fileBytes - header.TableBytes);
        }

        var written = new FileInfo(target).Length;
        var expectedTable = 48L
                            + (long)header.CountTags * ModuleHeader.TagRecordBytes
                            + header.StringBytes
                            + (long)header.CountResources * ModuleHeader.ResourceIndexBytes
                            + (long)header.CountBlocks * 20;
        var expected = expectedTable + (fileBytes - header.TableBytes);
        if (written != expected)
        {
            throw new InvalidDataException($"{target}: wrote {written} bytes, expected {expected}");
        }

        return new ModuleConversionReceipt(source, target, "re-encoded-27-to-23", 27, 23,
            written, fileBytes, header.TableBytes, header.CountTags, header.CountBlocks, HashFile(target));
    }

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static void CopyExactly(Stream input, Stream output, long count)
    {
        var buffer = new byte[CopyChunk];
        var remaining = count;
        while (remaining > 0)
        {
            var want = (int)Math.Min(CopyChunk, remaining);
            var read = input.Read(buffer, 0, want);
            if (read <= 0)
            {
                throw new InvalidDataException($"unexpected end of file with {remaining} bytes left");
            }

            output.Write(buffer, 0, read);
            remaining -= read;
        }
    }
}
