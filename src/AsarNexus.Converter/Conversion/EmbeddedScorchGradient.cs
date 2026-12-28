using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public static class EmbeddedScorchGradient
{
    internal const string ModuleSha256 = "85CCE154CE7E5CFDB03EC14518C915683B4D289A07DD6ECBD7A7A7A3A3685C64";
    private const int ModuleBytes = 16336;
    private static readonly Lazy<byte[]> Payload = new(Read);

    private static byte[] Read()
    {
        using var decompressed = ConverterResources.OpenDecompressed(ConverterResources.ScorchGradient);
        var bytes = new byte[ModuleBytes];
        decompressed.ReadExactly(bytes);
        if (decompressed.ReadByte() != -1 || ContentStore.Hash(bytes) != ModuleSha256)
            throw Invalid("Embedded scorch gradient module hash verification failed.");
        using var stream = new MemoryStream(bytes, false);
        var module = ModuleFile.Read(stream);
        if (module.Revision != 27 || module.Items.Length != 2 ||
            module.Items[0].Identity != new AssetIdentity("bitm", 0x6baf, 13971975917830605747ul) ||
            module.Items[0].Children is not [1] || module.Items[1].Parent != 0)
            throw Invalid("Embedded scorch gradient module identity is invalid.");
        return bytes;
    }

    internal static SnapshotFile Stage(string root, string original)
    {
        var relative = ContentStore.Write(root, "campaign/modules", Payload.Value, ".module");
        return new(original, relative, ModuleBytes, ModuleSha256, "Module", "campaign");
    }

    internal static (SnapshotFile File, ScorchGradientProof Proof) Prepare(string root, SnapshotManifest manifest)
    {
        var patch = manifest.Maps.SelectMany(x => ModuleRoutes.Decode(x.TargetModules ?? throw Invalid("Map has no module list.")))
            .Where(x => x.StartsWith("deploy/pc/levels/globals-rtx-", StringComparison.Ordinal))
            .Select(x => EffectivePlanBuilder.Rank(x, 0).Patch).DefaultIfEmpty(12719).Max() + 1;
        var file = Stage(root, $"deploy/pc/levels/globals-rtx-{patch}-1.module");
        return (file, new(ScorchGradientCache.Rules, file.OriginalPath, ModuleSha256,
            "1492C7859EE106E479B1B1C15603B4378E097DFD37EAAB6E01BF9DC724B43FBA",
            "1BAD306B5AB3B6871D6A0BBF6C74EB48E05C04ADA2B7DE44E8442DC9C8D46FDB"));
    }

    private static CoreFailure Invalid(string message) => new("CAMPAIGN_SCORCH_GRADIENT_INVALID", message);
}
