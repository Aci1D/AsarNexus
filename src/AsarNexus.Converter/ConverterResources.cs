using System.IO.Compression;
using System.Reflection;

namespace AsarNexus.Converter;

public sealed record ConverterResourceDescriptor(string LogicalName, string FileName, bool IsGzip);

public sealed record ConverterResourceCheck(string LogicalName, string FileName, int RawBytes, int DecompressedBytes);

public static class ConverterResources
{
    public const string AudioSourceGaps = "AsarNexus.Converter.Resources.audio-source-gaps.json.gz";
    public const string LayoutProfiles = "AsarNexus.Converter.Resources.layout-profiles.json.gz";
    public const string Bundles = "AsarNexus.Converter.Resources.Bundles.json.gz";
    public const string DisplayUiRecipe = "AsarNexus.Converter.Resources.display-ui-recipe.json.gz";
    public const string MaterialLayouts = "AsarNexus.MaterialLayouts";
    public const string AudioBanks = "AsarNexus.AudioBanks";
    public const string TextureAddresses = "AsarNexus.TextureAddresses";
    public const string ScorchGradient = "AsarNexus.ScorchGradient";

    private static readonly Assembly ResourceAssembly = typeof(ConverterResources).Assembly;

    private static readonly ConverterResourceDescriptor[] Descriptors =
    [
        new(AudioSourceGaps, "audio-source-gaps.json.gz", IsGzip: true),
        new(LayoutProfiles, "layout-profiles.json.gz", IsGzip: true),
        new(Bundles, "Bundles.json.gz", IsGzip: true),
        new(DisplayUiRecipe, "display-ui-recipe.json.gz", IsGzip: true),
        new(MaterialLayouts, "material-layouts.json", IsGzip: false),
        new(AudioBanks, "audio-banks.json.gz", IsGzip: true),
        new(TextureAddresses, "texture-addresses.bin.gz", IsGzip: true),
        new(ScorchGradient, "scorch-gradient.module.gz", IsGzip: true),
    ];

    public static IReadOnlyList<ConverterResourceDescriptor> All => Descriptors;

    public static ConverterResourceDescriptor? TryDescribe(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (var descriptor in Descriptors)
        {
            if (string.Equals(descriptor.LogicalName, name, StringComparison.Ordinal) ||
                string.Equals(descriptor.FileName, name, StringComparison.Ordinal))
            {
                return descriptor;
            }
        }

        return null;
    }

    public static string ResolveLogicalName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return TryDescribe(name)?.LogicalName ?? name;
    }

    public static Stream Open(string name)
    {
        var logicalName = ResolveLogicalName(name);
        return ResourceAssembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException(
                $"Embedded converter resource '{name}' (logical name '{logicalName}') is missing.");
    }

    public static Stream OpenDecompressed(string name)
    {
        var descriptor = TryDescribe(name);
        var raw = Open(name);
        if (descriptor?.IsGzip == true ||
            (descriptor is null && name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
        {
            return new GZipStream(raw, CompressionMode.Decompress, leaveOpen: false);
        }

        return raw;
    }

    public static byte[] ReadAllBytes(string name)
    {
        using var stream = Open(name);
        return ReadStreamFully(stream);
    }

    public static byte[] ReadAllDecompressedBytes(string name)
    {
        using var stream = OpenDecompressed(name);
        return ReadStreamFully(stream);
    }

    public static IReadOnlyList<ConverterResourceCheck> VerifyAllPresent()
    {
        var results = new ConverterResourceCheck[Descriptors.Length];
        for (var i = 0; i < Descriptors.Length; i++)
        {
            var descriptor = Descriptors[i];
            var rawBytes = ReadAllBytes(descriptor.LogicalName);
            if (rawBytes.Length == 0)
            {
                throw new InvalidDataException(
                    $"Embedded converter resource '{descriptor.LogicalName}' is empty.");
            }

            int decompressedLength;
            if (descriptor.IsGzip)
            {
                using var memory = new MemoryStream(rawBytes, writable: false);
                using var gzip = new GZipStream(memory, CompressionMode.Decompress, leaveOpen: false);
                decompressedLength = CountStreamBytes(gzip);
                if (decompressedLength <= 0)
                {
                    throw new InvalidDataException(
                        $"Embedded gzip converter resource '{descriptor.LogicalName}' decompressed to 0 bytes.");
                }
            }
            else
            {
                decompressedLength = rawBytes.Length;
            }

            results[i] = new ConverterResourceCheck(
                descriptor.LogicalName,
                descriptor.FileName,
                rawBytes.Length,
                decompressedLength);
        }

        return results;
    }

    private static byte[] ReadStreamFully(Stream stream)
    {
        if (stream.CanSeek)
        {
            var length = checked((int)stream.Length);
            var buffer = new byte[length];
            stream.ReadExactly(buffer);
            return buffer;
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static int CountStreamBytes(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[4096];
        var total = 0;
        while (true)
        {
            var read = stream.Read(buffer);
            if (read == 0)
            {
                return total;
            }

            total = checked(total + read);
        }
    }
}
