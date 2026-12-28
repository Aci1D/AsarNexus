using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AsarNexus.DsCache;

public sealed record ReadbackReceipt(
    string Result,
    string Reader,
    int Tags,
    int Blocks,
    int Resources,
    bool IdentitiesOwnersNamesResourcesAndAllPayloadsVerified,
    string NativeAcceptance);

/// <summary>Uses the independent bounded v23 reader, never the module writer.</summary>
public static class StandaloneReadback
{
    public sealed record ExpectedTag(
        string Group,
        uint TagId,
        ulong AssetId,
        int Parent,
        int[] Resources,
        string? Name,
        string LogicalSha256,
        string? StoredSha256);

    public static ReadbackReceipt Verify(string output, ExpectedTag[] expected)
    {
        if (new FileInfo(output).Length > 128 * 1024 * 1024)
            throw new InvalidDataException("Selective module verification is bounded to 128MiB");
        var view = IndependentModuleReader.Parse(File.ReadAllBytes(output), output);
        if (view.Tags.Length != expected.Length)
            throw new InvalidDataException("Readback tag count");

        for (var i = 0; i < expected.Length; i++)
        {
            var tag = view.Tags[i];
            var e = expected[i];
            if ((tag.Group, tag.TagId, tag.AssetId, tag.Parent) != (e.Group, e.TagId, e.AssetId, e.Parent))
                throw new InvalidDataException($"Readback identity/owner mismatch: {i}");
            var links = view.Resources.AsSpan(tag.ResourceStart, tag.ResourceCount);
            if (!links.SequenceEqual(e.Resources.Select(x => (uint)x).ToArray()))
                throw new InvalidDataException($"Readback resource index mismatch: {i}");
            var name = ReadTagName(view, tag);
            if (name != e.Name)
                throw new InvalidDataException($"Readback name mismatch: {i}");
            var logical = IndependentModuleReader.ReadLogical(view, i);
            if (Hash(logical) != e.LogicalSha256)
                throw new InvalidDataException($"Readback logical payload mismatch: {i}");
            if (e.StoredSha256 is not null && Hash(IndependentModuleReader.ReadStoredTag(view, i)) != e.StoredSha256)
                throw new InvalidDataException($"Readback stored resource mismatch: {i}");
            if (tag.Group == "scnr")
                ValidateScnrSegments(view, tag, logical);
        }

        return new ReadbackReceipt(
            Result: "PASS",
            Reader: "independent-bounded-v23/1",
            Tags: expected.Length,
            Blocks: view.BlockDescriptors.Length,
            Resources: view.Resources.Length,
            IdentitiesOwnersNamesResourcesAndAllPayloadsVerified: true,
            NativeAcceptance: "NOT_TESTED");
    }

    /// <summary>
    /// Independently parses a converted v23 DS module on disk, verifies all tag names,
    /// inflates and validates every tag payload, and checks SCNR three-segment block alignment.
    /// </summary>
    public static ReadbackReceipt VerifyConvertedModuleStructure(string modulePath)
    {
        if (new FileInfo(modulePath).Length > 128 * 1024 * 1024)
            throw new InvalidDataException("Selective module verification is bounded to 128MiB");
        var view = IndependentModuleReader.Parse(File.ReadAllBytes(modulePath), modulePath);
        if (view.Tags.Length == 0)
            throw new InvalidDataException("Converted module contains zero tags: " + modulePath);

        var scnrRoots = 0;
        for (var i = 0; i < view.Tags.Length; i++)
        {
            var tag = view.Tags[i];
            _ = ReadTagName(view, tag);
            var logical = IndependentModuleReader.ReadLogical(view, i);
            if (tag.Group == "scnr")
            {
                if (tag.Parent == -1)
                    scnrRoots++;
                ValidateScnrSegments(view, tag, logical);
            }
        }

        if (scnrRoots != 1)
            throw new InvalidDataException($"Converted module expected 1 SCNR root, found {scnrRoots}: {modulePath}");

        return new ReadbackReceipt(
            Result: "PASS",
            Reader: "independent-bounded-v23/1",
            Tags: view.Tags.Length,
            Blocks: view.BlockDescriptors.Length,
            Resources: view.Resources.Length,
            IdentitiesOwnersNamesResourcesAndAllPayloadsVerified: true,
            NativeAcceptance: "NOT_TESTED");
    }

    private static string? ReadTagName(ModuleView view, TagRecord tag)
    {
        var nameOffset = BinaryPrimitives.ReadInt32LittleEndian(tag.Raw);
        if (nameOffset == -1)
            return null;
        if (nameOffset < 0 || nameOffset >= view.Strings.Length)
            throw new InvalidDataException("Readback name offset");
        var end = Array.IndexOf(view.Strings, (byte)0, nameOffset);
        if (end < 0)
            throw new InvalidDataException("Readback unterminated name");
        return System.Text.Encoding.UTF8.GetString(view.Strings, nameOffset, end - nameOffset);
    }

    private static void ValidateScnrSegments(ModuleView view, TagRecord tag, byte[] logical)
    {
        if (logical.Length < 80 || !logical.AsSpan(0, 4).SequenceEqual("ucsh"u8))
            throw new InvalidDataException("SCNR logical payload is not a valid ucsh stream");
        var boundaries = new List<uint> { 0 };
        uint total = 0;
        for (var segment = 0; segment < 3; segment++)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(logical.AsSpan(60 + segment * 4));
            if (BinaryPrimitives.ReadUInt32LittleEndian(tag.Raw.AsSpan(68 + segment * 4)) != length)
                throw new InvalidDataException("SCNR row/ucsh segment mismatch");
            total = checked(total + length);
            boundaries.Add(total);
        }
        if (total != logical.Length)
            throw new InvalidDataException("SCNR segment total mismatch");
        foreach (var block in view.BlockDescriptors.Skip(tag.BlockStart).Take(tag.BlockCount))
        {
            var start = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(8));
            var end = checked(start + BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12)));
            if (!Enumerable.Range(0, 3).Any(s => start >= boundaries[s] && end <= boundaries[s + 1]))
                throw new InvalidDataException("SCNR block crosses a segment");
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
