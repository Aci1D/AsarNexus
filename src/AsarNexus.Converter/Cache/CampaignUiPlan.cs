using System.Buffers.Binary;
using System.Text;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed record UiAssetProof(uint TagId, ulong AssetId, ulong Checksum);
public sealed record UiPointer(int Offset, int Target, int LengthOffset);
public sealed record UiReference(int Block, int Offset, int NameLength, bool Optional, UiAssetProof Asset);
public sealed record UiHost(uint Role, UiAssetProof Asset, int RootBytes, byte[] Expected,
    byte[][] Blocks, UiPointer[] Pointers, UiReference[] References);
public sealed record UiPicture(UiAssetProof Asset, string Name);
public sealed record UiSelectionGraph(UiAssetProof Host, byte[] Context, byte[] Nodes, byte[][] Routes, int NameLength, UiAssetProof Screen);
public sealed record CampaignMenuData(string ArtworkModule, UiPicture[] Pictures, UiHost[] Hosts, UiSelectionGraph[]? SelectionGraphs = null);
public sealed record CampaignUiData(UiAssetProof[] Retained, UiAssetProof[] Versions);

// Converter-side H5MN / H5UI binary validators. Launch-time UI patching lives in Probe.Core/Platform/CampaignInputs.cs.
public static class CampaignUiPlan
{
    private static readonly uint[] SelectionResourceIds = [0x0038341b, 0x0038341c, 0xca1d47a8, 0x3870d181];

    public static CampaignMenuData ReadMenu(byte[] bytes, string package)
    {
        var r = new Reader(bytes, "H5MN", package);
        var module = r.Text(260);
        if (!module.StartsWith("deploy/pc/levels/", StringComparison.Ordinal) || !module.EndsWith(".module", StringComparison.Ordinal) || module.Contains(".."))
            throw Invalid($"Menu module path invalid: {module}.");
        var pictures = new UiPicture[r.Count(5, 9)];
        if (pictures.Length is not (5 or 9))
            throw Invalid($"Menu resource set incomplete; expected 5 or 9 pictures, got {pictures.Length}.");
        for (var i = 0; i < pictures.Length; i++) pictures[i] = new(r.Proof(), r.Text(260));
        if (pictures.Select(x => x.Asset.TagId).Distinct().Count() != pictures.Length)
            throw Invalid("Menu picture tag identities are duplicated.");
        var hosts = new UiHost[r.Count(8, 8)];
        for (var i = 0; i < hosts.Length; i++)
        {
            var role = r.U32();
            var identity = r.Proof();
            var rootBytes = r.Count(48, 4096);
            if (role != i) throw Invalid($"Menu component order invalid at index {i}; got role {role}.");
            var expected = r.Blob(4 * 1024 * 1024);
            var blocks = new byte[r.Count(0, 32)][];
            for (var j = 0; j < blocks.Length; j++) blocks[j] = r.Blob(4 * 1024 * 1024);
            if (i == 5 ? blocks.Length != 0 : blocks.Length == 0 || blocks[0].Length != rootBytes)
                throw Invalid($"Menu root layout mismatch at picture {i}.");
            var pointers = new UiPointer[r.Count(0, 32)];
            for (var j = 0; j < pointers.Length; j++)
            {
                var offset = r.I32();
                var target = r.I32();
                var length = r.I32();
                if (offset < 16 || offset > rootBytes - 28 || target < -1 || target >= blocks.Length || (length != -1 && length != offset + 24))
                    throw Invalid($"Menu pointer out of range at picture {i}; offset {offset}, target {target}, length {length}.");
                pointers[j] = new(offset, target, length);
            }
            var refs = new UiReference[r.Count(0, 128)];
            for (var j = 0; j < refs.Length; j++)
            {
                var block = r.I32();
                var offset = r.I32();
                var length = r.I32();
                var optional = r.I32();
                var asset = r.Proof();
                if (block < 0 || block >= blocks.Length || offset < 0 || offset > blocks[block].Length - 32 || length is < 0 or >= 2048 || optional is < 0 or > 1)
                    throw Invalid($"Menu reference out of range at picture {i}; block {block}, offset {offset}, length {length}.");
                refs[j] = new(block, offset, length, optional == 1, asset);
            }
            hosts[i] = new(role, identity, rootBytes, expected, blocks, pointers, refs);
        }
        UiSelectionGraph[]? graphs = null;
        if (pictures.Length == 9)
        {
            if (!SelectionResourceIds.All(id => pictures.Any(p => p.Asset.TagId == id)))
                throw Invalid("Role selection resources are incomplete.");
            graphs = new UiSelectionGraph[r.Count(2, 2)];
            for (var i = 0; i < graphs.Length; i++)
            {
                var host = r.Proof();
                var context = r.Blob(36);
                var nodes = r.Blob(312);
                var routes = new byte[r.Count(2, 2)][];
                for (var j = 0; j < routes.Length; j++) routes[j] = r.Blob(108);
                var length = r.Count(1, 2047);
                var screen = r.Proof();
                if (host.TagId != (i == 0 ? 0x5da21966u : 0x357f0fecu) || context.Length != 36 || nodes.Length != 312 ||
                    routes.Any(x => x.Length != 108) || screen != pictures.Single(p => p.Asset.TagId == 0x0038341b).Asset)
                    throw Invalid($"Role selection menu graph mismatch; host tag {host.TagId:x8}, context length {context.Length}, nodes {nodes.Length}.");
                graphs[i] = new(host, context, nodes, routes, length, screen);
            }
        }
        r.End();
        return new(module, pictures, hosts, graphs);
    }

    public static CampaignUiData ReadResidency(byte[] bytes, string package)
    {
        var r = new Reader(bytes, "H5UI", package);
        var retained = new UiAssetProof[r.Count(1, 4096)];
        for (var i = 0; i < retained.Length; i++) retained[i] = r.Proof();
        if (retained.Select(x => x.TagId).Distinct().Count() != retained.Length)
            throw Invalid("UI residency asset identities are duplicated.");
        var ids = retained.Select(x => x.TagId).ToHashSet();
        var versions = new UiAssetProof[r.Count(0, 8192)];
        for (var i = 0; i < versions.Length; i++)
        {
            versions[i] = r.Proof();
            if (!ids.Contains(versions[i].TagId))
                throw Invalid($"String version tag {versions[i].TagId:x8} is not a declared residency identity.");
        }
        if (versions.Distinct().Count() != versions.Length)
            throw Invalid("String version entries are duplicated.");
        r.End();
        return new(retained, versions);
    }

    private static CoreFailure Invalid(string message) => new("CAMPAIGN_UI_CONFIG_INVALID", message);

    private sealed class Reader
    {
        private readonly byte[] data;
        private int at;

        public Reader(byte[] bytes, string magic, string package)
        {
            data = bytes;
            if (bytes.Length > 16 * 1024 * 1024 || !Take(4).SequenceEqual(Encoding.ASCII.GetBytes(magic)) || U32() != 1)
                throw Invalid($"UI configuration format mismatch; expected magic {magic}, version 1, length at most 16777216, got length {bytes.Length}.");
            if (Text(256) != package)
                throw new CoreFailure("CAMPAIGN_CONFIG_PACKAGE_MISMATCH", $"UI configuration Forge identity mismatch; expected package {package}.");
        }

        private ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || at > data.Length - size)
                throw Invalid($"UI configuration truncated or out of range; offset {at}, size {size}, length {data.Length}.");
            var result = data.AsSpan(at, size);
            at += size;
            return result;
        }

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public int Count(int min, int max)
        {
            var n = U32();
            if (n < min || n > max) throw Invalid($"UI configuration count out of range; expected {min} to {max}, got {n}.");
            return (int)n;
        }
        public UiAssetProof Proof()
        {
            var result = new UiAssetProof(U32(), U64(), U64());
            if (result.TagId == uint.MaxValue || result.AssetId == 0)
                throw Invalid($"UI asset identity invalid; tag {result.TagId:x8}, asset {result.AssetId:x16}.");
            return result;
        }
        public byte[] Blob(int max) => Take(Count(0, max)).ToArray();
        public string Text(int max)
        {
            try
            {
                var text = new UTF8Encoding(false, true).GetString(Take(Count(1, max)));
                if (text.Contains('\0')) throw Invalid("UI configuration text contains a NUL terminator.");
                return text;
            }
            catch (DecoderFallbackException e)
            {
                throw new CoreFailure("CAMPAIGN_UI_CONFIG_INVALID", "UI configuration text is not valid UTF-8.", e);
            }
        }
        public void End()
        {
            if (at != data.Length)
                throw Invalid($"UI configuration has unrecognized trailing data; offset {at}, length {data.Length}.");
        }
    }
}
