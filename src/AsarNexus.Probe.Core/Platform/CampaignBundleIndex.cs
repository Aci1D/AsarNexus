using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Transport;

namespace AsarNexus.Probe.Core.Platform;

internal sealed record BundleAsset(string OriginalPath, string CachePath, long Bytes, string Sha256);
internal sealed record BundleInput(string Kind, string CachePath, long Bytes);
internal sealed record BundleRoute(uint MapId, string Scenario, int Mission, int Sublevel, uint NextMapId,
    uint ScenarioTagId, byte[] SourceModules, byte[] TargetModules);
internal sealed record PreparedCampaignBundle(int Format, string SnapshotId, string PackageFullName,
    BundleAsset[] Assets, BundleRoute[] Routes, BundleInput[] Inputs)
{
    internal BundleInput Input(string kind) => Inputs.Single(entry => entry.Kind == kind);
}

internal static partial class CampaignBundleIndex
{
    private const int ManifestLimit = 16 * 1024 * 1024;
    private const int BundleFormat = 4;

    internal static (PreparedCampaignBundle Bundle, CampaignBundleStatus Status) LoadOrMaterializeBundle(
        string cacheRoot, CancellationToken cancellationToken = default) =>
        ReadBundle(cacheRoot, publish: true, cancellationToken);

    internal static CampaignBundleStatus InspectBundle(string cacheRoot, CancellationToken cancellationToken) =>
        ReadBundle(cacheRoot, publish: false, cancellationToken).Status;

    private static (PreparedCampaignBundle Bundle, CampaignBundleStatus Status) ReadBundle(
        string cacheRoot, bool publish, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var root = Path.GetFullPath(cacheRoot);
        var snapshotId = ReadSnapshotId(root);
        var preparedDirectory = $"runtime/inputs/v2-prepared/{snapshotId}/v{BundleFormat}";
        var indexRelative = $"{preparedDirectory}/bundle.json";
        var indexPath = Child(root, indexRelative);
        cancellationToken.ThrowIfCancellationRequested();
        var cached = true;
        PreparedCampaignBundle bundle;
        try
        {
            bundle = Parse(ReadBytes(indexPath, ManifestLimit), BundleJsonContext.Default.PreparedCampaignBundle);
        }
        catch (FileNotFoundException)
        {
            cached = false;
            bundle = Prepare();
        }
        catch (DirectoryNotFoundException) when (!Directory.Exists(Path.GetDirectoryName(indexPath)))
        {
            cached = false;
            bundle = Prepare();
        }
        if (cached)
        {
            if (bundle.Format != BundleFormat || bundle.SnapshotId != snapshotId || bundle.Routes is not { Length: 19 } ||
                bundle.Inputs is not { Length: 6 } || bundle.Assets is not { Length: > 0 })
                throw Failure("CACHE_INDEX_INVALID", "The prepared bundle does not match the active cache.");
            foreach (var asset in bundle.Assets) _ = Child(root, asset.CachePath);
            foreach (var input in bundle.Inputs) _ = Child(root, input.CachePath);
            VerifyLengths(root, bundle.Assets.Select(x => (x.CachePath, x.Bytes))
                .Concat(bundle.Inputs.Select(x => (x.CachePath, x.Bytes))), cancellationToken);
            if (ReadSnapshotId(root) != snapshotId)
                throw Failure("CACHE_SELECTION_CHANGED", "The active cache changed during verification.");
        }
        return (bundle, new(true, root, snapshotId, bundle.PackageFullName, bundle.Routes.Length, !cached && publish,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds));

        PreparedCampaignBundle Prepare()
        {
            var prepared = PrepareBundle(root, snapshotId, preparedDirectory, publish, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadSnapshotId(root) != snapshotId)
                throw Failure("CACHE_SELECTION_CHANGED", "The active cache changed while preparing the bundle.");
            if (publish)
                Publish(root, indexRelative,
                    JsonSerializer.SerializeToUtf8Bytes(prepared, BundleJsonContext.Default.PreparedCampaignBundle));
            return prepared;
        }
    }

    private static string ReadSnapshotId(string root)
    {
        using var pointer = JsonDocument.Parse(ReadBytes(Path.Combine(root, "playable.json"), 4096));
        return Digest(pointer.RootElement.GetProperty("Id").GetString());
    }

    private static PreparedCampaignBundle PrepareBundle(string root, string snapshotId, string preparedDirectory,
        bool publish, CancellationToken cancellationToken)
    {
        var manifest = Parse(ReadHashed(root, $"runtime/inputs/playable-manifests/{snapshotId}.json", snapshotId),
            BundleJsonContext.Default.SourceCampaignManifest);
        if (manifest.Format != 2 || !manifest.Complete || manifest.Language != "English(US)" ||
            manifest.Mode != "campaign" || manifest.Rules != "asar-conversion-2" ||
            string.IsNullOrWhiteSpace(manifest.PackageFullName))
            throw Failure("CACHE_FORMAT_UNSUPPORTED", "Expected a complete English(US) campaign snapshot with asar-conversion-2 rules.");
        var baseId = Digest(manifest.BaseSnapshotId);
        var shared = Parse(ReadHashed(root, $"base/manifests/{baseId}.json", baseId), BundleJsonContext.Default.SourceBaseSnapshot);
        if (shared.Format != 1 || shared.Provider != "installed-forge" || shared.PackageFullName != manifest.PackageFullName)
            throw Failure("CACHE_BASE_MISMATCH", "The shared snapshot does not match the campaign package.");
        string package = manifest.PackageFullName;

        var assets = new Dictionary<string, BundleAsset>(StringComparer.OrdinalIgnoreCase);
        var cachePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (files, owner) in new[] { (manifest.Files, "campaign"), (shared.Files, "base") })
        {
            foreach (var entry in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = Child(root, entry.OriginalPath);
                if (entry.Owner != owner || !entry.CachePath.StartsWith(owner + "/", StringComparison.Ordinal) ||
                    entry.CachePath.StartsWith(owner + "/manifests/", StringComparison.Ordinal) || entry.Bytes <= 0)
                    throw Failure("CACHE_MAPPING_INVALID", $"Invalid {owner} file mapping: {entry.CachePath}.");
                VerifyLength(Child(root, entry.CachePath), entry.Bytes);
                if (!assets.TryAdd(entry.OriginalPath, new(entry.OriginalPath, entry.CachePath, entry.Bytes, Digest(entry.Sha256))) ||
                    !cachePaths.Add(entry.CachePath))
                    throw Failure("CACHE_MAPPING_INVALID", $"Duplicate campaign mapping: {entry.OriginalPath}.");
            }
        }
        if (assets.Count == 0) throw Failure("CACHE_MAPPING_INVALID", "The bundle contains no assets.");
        var routes = PrepareRoutes(root, manifest.Maps, assets, shared.InstalledModules ?? [], cancellationToken);
        if (manifest.Configurations.Length != 5 ||
            !manifest.Configurations.Select(x => x.Kind).ToHashSet(StringComparer.Ordinal)
                .SetEquals(["menu", "ui", "movie", "completion", "display"]))
            throw Failure("CACHE_CONFIG_INCOMPLETE", "The campaign snapshot requires five input kinds.");

        var inputs = new List<BundleInput>(6);
        foreach (var config in manifest.Configurations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!config.CachePath.StartsWith("runtime/inputs/", StringComparison.Ordinal))
                throw Failure("CACHE_MAPPING_INVALID", "A runtime input path is outside runtime/inputs.");
            var bytes = ReadHashed(root, config.CachePath, config.Sha256);
            if (bytes.Length != config.Bytes) throw Failure("CACHE_SIZE_CHANGED", config.CachePath);
            switch (config.Kind)
            {
                case "menu":
                    AddPrepared("menu", "menu-coop-ui.bin", CampaignInputs.PrepareMenu(bytes, package));
                    break;
                case "display":
                    var (normal, high) = CampaignInputs.PrepareDisplay(bytes, package);
                    AddPrepared("display-60", "display-60.bin", normal);
                    AddPrepared("display-hfr", "display-hfr.bin", high);
                    break;
                default:
                    ReadOnlySpan<byte> magic = config.Kind switch
                    {
                        "ui" => "H5UI"u8, "movie" => "H5MV"u8, _ => "H5CP"u8
                    };
                    VerifyConfigurationHeader(bytes, magic, package, config.Kind == "movie");
                    inputs.Add(new(config.Kind, config.CachePath, config.Bytes));
                    break;
            }
        }
        if (assets.Count > 1024)
            throw Failure("CACHE_MAPPING_INVALID", "The bundle exceeds the native 1024-asset registry.");
        return new(BundleFormat, snapshotId, package, [.. assets.Values], routes, [.. inputs]);

        void AddPrepared(string kind, string name, byte[] bytes)
        {
            var relative = $"{preparedDirectory}/{name}";
            if (publish) Publish(root, relative, bytes);
            inputs.Add(new(kind, relative, bytes.Length));
        }
    }

    private static BundleRoute[] PrepareRoutes(string root, SourceRoute[] source, Dictionary<string, BundleAsset> assets,
        SourceInstalledModule[] installedModules, CancellationToken cancellationToken)
    {
        var maps = source.OrderBy(route => route.Mission).ThenBy(route => route.Sublevel).ToArray();
        if (maps.Length != 19 || maps.Any(map => !map.Available || map.Mission is < 0 or >= 15 || map.Sublevel is < 0 or > 2) ||
            maps.Select(map => map.MapId).Distinct().Count() != 19 || maps.Select(map => map.Scenario).Distinct().Count() != 19 ||
            maps.Select(map => (map.Mission, map.Sublevel)).Distinct().Count() != 19 ||
            maps.Select(map => map.Mission).Distinct().Count() != 15 || maps.Any(map => map.MapId is <= 3 or uint.MaxValue))
            throw Failure("CAMPAIGN_ROUTES_INCOMPLETE", "The bundle requires 19 routes across 15 missions.");
        var installed = installedModules.Select(module => module.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scanned = new Dictionary<string, Dictionary<string, (uint Tag, ulong Asset)>>(StringComparer.OrdinalIgnoreCase);
        var routes = new BundleRoute[maps.Length];
        for (var i = 0; i < maps.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var route = maps[i];
            _ = Child(root, route.Scenario);
            if (route.Scenario.Length >= 260 || route.Scenario.Any(c => c > 127) ||
                !(route.Scenario.StartsWith("levels/campaignworld", StringComparison.Ordinal) ||
                  route.Scenario.StartsWith("levels/cinematics/cin_", StringComparison.Ordinal)))
                throw Failure("CAMPAIGN_ROUTE_INVALID", $"Invalid scenario name: {route.Scenario}.");
            if (route.NextMapId != (i + 1 == maps.Length ? uint.MaxValue : maps[i + 1].MapId))
                throw Failure("CAMPAIGN_TRANSITION_INVALID", $"The route from {route.Scenario} breaks campaign order.");
            if (route.ModulePaths is not { Length: > 0 } || route.SourceModules is not { Length: > 0 and <= 4096 })
                throw Failure("CAMPAIGN_MODULE_ROUTES_MISMATCH", route.Scenario);
            _ = ReadModuleList(route.SourceModules);
            var target = route.TargetModules ?? EncodeModuleList(route.ModulePaths);
            var targetModules = ReadModuleList(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (route.ModulePaths.Any(path => !targetModules.Contains(path)) ||
                targetModules.Any(path => !assets.ContainsKey(path) && !installed.Contains(path)))
                throw Failure("CAMPAIGN_MODULE_ROUTES_MISMATCH", route.Scenario);

            (uint Tag, ulong Asset)? identity = null;
            foreach (var path in route.ModulePaths)
            {
                if (!assets.TryGetValue(path, out var module))
                    throw Failure("CAMPAIGN_MODULE_UNRESOLVED", path);
                if (!scanned.TryGetValue(module.CachePath, out var scenarios))
                {
                    scenarios = ScanScenarioTags(Child(root, module.CachePath));
                    scanned.Add(module.CachePath, scenarios);
                }
                if (!scenarios.TryGetValue(route.Scenario + ".scenario", out var found)) continue;
                if (identity.HasValue && found != identity.Value)
                    throw Failure("CAMPAIGN_SCENARIO_IDENTITY", $"Conflicting IDs for {route.Scenario}.");
                identity = found;
            }
            if (identity is null || identity.Value.Tag == uint.MaxValue)
                throw Failure("CAMPAIGN_SCENARIO_IDENTITY", $"No unique scenario tag for {route.Scenario}.");

            if (!route.MetadataPath.StartsWith("campaign/metadata/", StringComparison.Ordinal))
                throw Failure("CAMPAIGN_METADATA_MAPPING_MISMATCH", route.MetadataPath);
            var metadataKey = $"__cms__/rtx/{route.Scenario}.mapinfo";
            var hash = Digest(route.MetadataSha256);
            if (assets.TryGetValue(metadataKey, out var registered))
            {
                if (registered.CachePath != route.MetadataPath || registered.Sha256 != hash)
                    throw Failure("CAMPAIGN_METADATA_MAPPING_MISMATCH", metadataKey);
            }
            else
            {
                var bytes = ReadHashed(root, route.MetadataPath, hash);
                assets.Add(metadataKey, new(metadataKey, route.MetadataPath, bytes.Length, hash));
            }
            routes[i] = new(route.MapId, route.Scenario, route.Mission, route.Sublevel, route.NextMapId,
                identity.Value.Tag, route.SourceModules, target);
        }
        return routes;
    }

    private static Dictionary<string, (uint Tag, ulong Asset)> ScanScenarioTags(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[56];
        file.ReadExactly(header);
        var entries = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        var strings = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
        var tableBytes = (long)entries * 88 + strings;
        if (!header[..4].SequenceEqual("mohd"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != 27 ||
            entries < 0 || strings < 0 || tableBytes > 128 * 1024 * 1024 || tableBytes > file.Length - 56)
            throw Failure("CAMPAIGN_MODULE_REVISION", $"Invalid mohd v27 directory: {path}.");
        var data = GC.AllocateUninitializedArray<byte>((int)tableBytes);
        file.ReadExactly(data);
        var names = data.AsSpan(entries * 88);
        var result = new Dictionary<string, (uint Tag, ulong Asset)>(StringComparer.Ordinal);
        for (var i = 0; i < entries; i++)
        {
            var row = data.AsSpan(i * 88, 88);
            if (BinaryPrimitives.ReadInt32LittleEndian(row[4..]) != -1 || !row.Slice(64, 4).SequenceEqual("rncs"u8))
                continue;
            var offset = BinaryPrimitives.ReadInt32LittleEndian(row);
            var end = (uint)offset < (uint)strings ? names[offset..].IndexOf((byte)0) : -1;
            if (end <= 0 || end > 32768) throw Failure("CAMPAIGN_SCENARIO_IDENTITY", $"Invalid scenario name in {path}.");
            var name = Encoding.UTF8.GetString(names.Slice(offset, end)).Replace('\\', '/');
            var id = (BinaryPrimitives.ReadUInt32LittleEndian(row[44..]), BinaryPrimitives.ReadUInt64LittleEndian(row[48..]));
            if (!result.TryAdd(name, id) && result[name] != id)
                throw Failure("CAMPAIGN_SCENARIO_IDENTITY", $"Conflicting directory entries for {name}.");
        }
        return result;
    }

    private static string[] ReadModuleList(byte[] packed)
    {
        if (packed.Length is 0 or > 4096 || packed[^1] != 0 || packed.Any(value => value > 127))
            throw Failure("CAMPAIGN_MODULE_ROUTES_MISMATCH", $"Invalid engine module dictionary header ({packed.Length} bytes, last={packed.LastOrDefault()}).");
        var prefixes = new List<string>();
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in Encoding.ASCII.GetString(packed.AsSpan(..^1)).Split('\0'))
        {
            if (token.StartsWith('?') && token.Length > 1 && modules.Count == 0 && prefixes.Count < 64)
            {
                prefixes.Add(token[1..]);
                continue;
            }
            var end = token.IndexOf('>');
            if (!token.StartsWith('<') || end < 2 || end + 1 == token.Length ||
                !int.TryParse(token.AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                (uint)index >= (uint)prefixes.Count || token.AsSpan(end + 1).IndexOfAny("./\\") >= 0)
                throw InvalidModuleList();
            var path = "deploy/" + (prefixes[index] + token[(end + 1)..]).Replace("%(Platform)", "pc", StringComparison.Ordinal)
                .Replace('\\', '/') + ".module";
            if (!IsModuleRoute(path) || !modules.Add(path)) throw InvalidModuleList();
        }
        return modules.Count > 0 ? [.. modules] : throw InvalidModuleList();
    }

    internal static byte[] EncodeModuleList(IEnumerable<string> paths)
    {
        var prefixes = new List<string>();
        var names = new List<string>();
        foreach (var path in paths)
        {
            if (!IsModuleRoute(path)) throw InvalidModuleList();
            var stem = path[7..^7].Replace('/', '\\');
            var revision = stem.LastIndexOf("-rtx-", StringComparison.Ordinal);
            var split = revision >= 0 ? revision + 5 : stem.LastIndexOf('\\') + 1;
            var prefix = stem[..split];
            var index = prefixes.IndexOf(prefix);
            if (index < 0)
            {
                index = prefixes.Count;
                prefixes.Add(prefix);
            }
            names.Add($"<{index.ToString(CultureInfo.InvariantCulture)}>{stem[split..]}");
        }
        var bytes = Encoding.ASCII.GetBytes(string.Join('\0', prefixes.Select(x => "?" + x).Concat(names)) + '\0');
        _ = ReadModuleList(bytes);
        return bytes;
    }

    private static bool IsModuleRoute(string path) =>
        (path.StartsWith("deploy/any/levels/", StringComparison.Ordinal) ||
         path.StartsWith("deploy/pc/levels/", StringComparison.Ordinal)) &&
        path.EndsWith(".module", StringComparison.Ordinal) &&
        !path.Contains(':') && !path.Contains('%') && path.Split('/').All(x => x.Length > 0 && x[^1] is not ('.' or ' '));

    private static ForgeOperationException InvalidModuleList() =>
        Failure("CAMPAIGN_MODULE_ROUTES_MISMATCH", "Invalid engine module dictionary.");

    private static void VerifyConfigurationHeader(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> magic, string package, bool movie)
    {
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual(magic))
        {
            var version = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
            if ((version == 1 || movie && version is 2 or 3) && length > 0 && length <= bytes.Length - 12 &&
                bytes.Slice(12, length).SequenceEqual(Encoding.UTF8.GetBytes(package))) return;
        }
        throw Failure("CAMPAIGN_CONFIG_PACKAGE_MISMATCH", "A cache input has an invalid header or Forge package identity.");
    }

    internal static string Child(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains(':'))
            throw Failure("CAMPAIGN_FILE_OUTSIDE_CACHE", "Invalid relative asset path.");
        var clean = relative.Replace('\\', '/');
        foreach (var part in clean.AsSpan().Split('/'))
        {
            var segment = clean.AsSpan(part);
            if (segment.IsEmpty || segment[^1] is '.' or ' ' || segment.Contains('\0'))
                throw Failure("CAMPAIGN_FILE_OUTSIDE_CACHE", $"Invalid asset path: {relative}.");
        }
        return Path.Combine(root, clean.Replace('/', Path.DirectorySeparatorChar));
    }

    internal static byte[] ReadBytes(string name, int limit)
    {
        using var file = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 || file.Length > limit)
            throw Failure("CACHE_FORMAT_INVALID", $"Unexpected length for {name}.");
        var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        file.ReadExactly(bytes);
        return bytes;
    }

    private static string Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit)
        ? value.ToLowerInvariant() : throw Failure("CACHE_FORMAT_INVALID", "Expected a 64-character snapshot digest.");

    private static byte[] ReadHashed(string root, string relative, string expected)
    {
        var bytes = ReadBytes(Child(root, relative), ManifestLimit);
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actual.Equals(Digest(expected), StringComparison.OrdinalIgnoreCase))
            throw Failure("CACHE_HASH_MISMATCH", relative);
        return bytes;
    }

    private static T Parse<T>(byte[] data, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class =>
        JsonSerializer.Deserialize(data, type) ?? throw Failure("CACHE_FORMAT_INVALID", "Missing manifest data.");

    private static void VerifyLength(string path, long length)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileAttributesExW(path, 0, out var data) || (data.Attributes & 0x10) != 0)
                throw Failure("CACHE_PAYLOAD_MISSING", path);
            if ((data.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (RandomAccess.GetLength(handle) != length) throw Failure("CACHE_SIZE_CHANGED", path);
            }
            else if (((ulong)data.SizeHigh << 32 | data.SizeLow) != (ulong)length)
                throw Failure("CACHE_SIZE_CHANGED", path);
            return;
        }
        var file = new FileInfo(path);
        if (!file.Exists) throw Failure("CACHE_PAYLOAD_MISSING", path);
        if (file.Length != length) throw Failure("CACHE_SIZE_CHANGED", path);
    }

    private static void VerifyLengths(string root, IEnumerable<(string CachePath, long Bytes)> inputs, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (var input in inputs)
            {
                ct.ThrowIfCancellationRequested();
                VerifyLength(Child(root, input.CachePath), input.Bytes);
            }
            return;
        }

        foreach (var group in inputs.GroupBy(input => Path.GetDirectoryName(input.CachePath), StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Count() < 6 || group.Key is null)
            {
                foreach (var input in group) VerifyLength(Child(root, input.CachePath), input.Bytes);
                continue;
            }
            VerifyDirectoryLengths(Child(root, group.Key), group, ct);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyDirectoryLengths(string directory, IEnumerable<(string CachePath, long Bytes)> inputs, CancellationToken ct)
    {
        var expected = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inputs)
        {
            var name = Path.GetFileName(item.CachePath);
            if (!expected.TryAdd(name, item.Bytes) && expected[name] != item.Bytes)
                throw Failure("CACHE_INDEX_INVALID", item.CachePath);
        }
        var search = FindFirstFileExW(Path.Combine(directory, "*"), 1, out var found, 0, 0, 0);
        if (search == -1) throw Failure("CACHE_PAYLOAD_MISSING", directory);
        try
        {
            do
            {
                ct.ThrowIfCancellationRequested();
                var name = found.Name();
                if (!expected.TryGetValue(name, out var bytes)) continue;
                if ((found.Data.Attributes & 0x410) != 0)
                    VerifyLength(Path.Combine(directory, name), bytes);
                else if (((ulong)found.Data.SizeHigh << 32 | found.Data.SizeLow) != (ulong)bytes)
                    throw Failure("CACHE_SIZE_CHANGED", Path.Combine(directory, name));
                expected.Remove(name);
            } while (expected.Count != 0 && FindNextFileW(search, out found));
            if (expected.Count != 0)
                throw Failure("CACHE_PAYLOAD_MISSING", Path.Combine(directory, expected.Keys.First()));
        }
        finally { _ = FindClose(search); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeData
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, SizeHigh, SizeLow;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileAttributesExW(string path, int level, out FileAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FindData
    {
        internal FileAttributeData Data;
        private uint tag, reserved;
        private fixed char fileName[260];
        private fixed char alternateName[14];

        internal string Name()
        {
            fixed (char* name = fileName) return new string(name);
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileExW(string path, int informationLevel, out FindData data, int search,
        nint filter, uint flags);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFileW(nint search, out FindData data);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint search);

    private static void Publish(string root, string relative, byte[] bytes)
    {
        if (OperatingSystem.IsWindows())
        {
            using var cache = new AppContainerSecurity.VerifiedCacheRoot(root);
            cache.PublishPreparedFile(relative, bytes);
            return;
        }
        var path = Child(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteAtomically(path, bytes);
    }

    internal static void WriteAtomically(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    private static ForgeOperationException Failure(string code, string message) => new(code, message);
}

internal sealed record SourceFile(string OriginalPath, string CachePath, long Bytes, string Sha256, string Owner);
internal sealed record SourceRoute(uint MapId, string Scenario, int Mission, int Sublevel, uint NextMapId,
    string MetadataPath, string MetadataSha256, string[] ModulePaths, bool Available,
    byte[]? SourceModules = null, byte[]? TargetModules = null);
internal sealed record SourceConfiguration(string Kind, string CachePath, long Bytes, string Sha256);
internal sealed record SourceCampaignManifest(int Format, string Mode, string Language, string Rules, string PackageFullName,
    string BaseSnapshotId, SourceFile[] Files, SourceRoute[] Maps, SourceConfiguration[] Configurations, bool Complete);
internal sealed record SourceInstalledModule(string OriginalPath);
internal sealed record SourceBaseSnapshot(int Format, string PackageFullName, string Provider, SourceFile[] Files,
    SourceInstalledModule[]? InstalledModules = null);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PreparedCampaignBundle))]
[JsonSerializable(typeof(SourceCampaignManifest))]
[JsonSerializable(typeof(SourceBaseSnapshot))]
internal sealed partial class BundleJsonContext : JsonSerializerContext;
