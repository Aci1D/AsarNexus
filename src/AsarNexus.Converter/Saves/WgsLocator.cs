using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

public sealed record SaveDiscovery(SaveLocation[] Locations, string[] Errors);
public sealed record WgsTreeEntry(string Path, bool Directory, long Bytes, DateTime ModifiedUtc);

/// <summary>
/// Discovers and inspects real solo Halo 5: Forge WGS directories under SystemAppData/wgs
/// (resolving WpSystem junctions cleanly). Never synthesizes XUIDs and never touches co-op TMS slots 5..9.
/// </summary>
public static partial class WgsLocator
{
    public const string PackageFamily = "Microsoft.Halo5Forge_8wekyb3d8bbwe";
    public const int MaxEntries = 20000;
    public const long MaxBytes = 1024L * 1024 * 1024;
    private const long MaxIndexBytes = 1024 * 1024;

    [GeneratedRegex("^[0-9a-fA-F]{16}_[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileDirectoryRegex();

    public static bool IsProfileDirectoryName(string? name) =>
        !string.IsNullOrEmpty(name) && ProfileDirectoryRegex().IsMatch(name);

    public static string ResolveCurrentAccountId()
    {
        if (!OperatingSystem.IsWindows())
            throw new CoreFailure("ACCOUNT_UNAVAILABLE", "WGS save discovery is only supported on Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value
            ?? throw new CoreFailure("ACCOUNT_UNAVAILABLE", "Could not identify the current Windows account.");
    }

    public static SaveDiscovery Discover()
    {
        var account = ResolveCurrentAccountId();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>();
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Path.Combine(localAppData, "Packages", PackageFamily, "SystemAppData", "wgs"));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    candidates.Add(Path.Combine(drive.RootDirectory.FullName, "WpSystem", account, "AppData", "Local", "Packages", PackageFamily, "SystemAppData", "wgs"));
            }
            catch (IOException error) { errors.Add(drive.Name + ": " + error.Message); }
        }
        return DiscoverFromRoots(candidates, errors);
    }

    /// <summary>Explicit custom WGS root discovery overload for offline unit tests and CLI overrides.</summary>
    public static SaveDiscovery Discover(string customRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customRoot);
        return DiscoverFromRoots([customRoot]);
    }

    public static SaveDiscovery DiscoverFromRoots(IEnumerable<string> candidateRoots) =>
        DiscoverFromRoots(candidateRoots, []);

    private static SaveDiscovery DiscoverFromRoots(IEnumerable<string> candidateRoots, List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(candidateRoots);
        var found = new Dictionary<string, SaveLocation>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidateRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var location = Inspect(ResolveSavePath(candidate));
                found.TryAdd(location.Id, location);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors.Add(candidate + ": " + error.Message); }
        }
        return new(found.Values.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray(), errors.ToArray());
    }

    /// <summary>Resolves WpSystem or package junctions along the path to the canonical target directory.</summary>
    public static string ResolveSavePath(string candidate)
    {
        var path = Paths.Absolute(candidate);
        for (var cursor = path; cursor is not null && Path.GetDirectoryName(cursor) is not null; cursor = Path.GetDirectoryName(cursor))
        {
            if (!Directory.Exists(cursor)) continue;
            var info = new DirectoryInfo(cursor);
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (info.ResolveLinkTarget(returnFinalTarget: true)?.FullName is { Length: > 0 } target)
                return Paths.Absolute(Path.Combine(target, Path.GetRelativePath(cursor, path)));
        }
        return path;
    }

    public static SaveLocation Inspect(string root)
    {
        root = ResolveSavePath(root);
        var tree = Scan(root);
        var indexes = tree.Where(x => !x.Directory && x.Path.EndsWith("/containers.index", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (indexes.Length == 0 || indexes.Any(x => x.Path.Split('/').Length != 2 || !IsProfileDirectoryName(x.Path.Split('/')[0])))
            throw new CoreFailure("SAVE_INDEX_MISSING", "No valid WGS container index found.");

        var hasCampaign = false;
        foreach (var index in indexes)
        {
            if (index.Bytes > MaxIndexBytes) throw new CoreFailure("SAVE_INDEX_INVALID", "WGS index exceeds the size limit.");
            var bytes = File.ReadAllBytes(Paths.Child(root, index.Path));
            hasCampaign |= Encoding.Unicode.GetString(bytes).Contains("Auto/Campaign.gs", StringComparison.OrdinalIgnoreCase) ||
                Encoding.UTF8.GetString(bytes).Contains("Auto/Campaign.gs", StringComparison.OrdinalIgnoreCase);
        }

        var profiles = indexes.Select(x => x.Path.Split('/')[0]).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var files = tree.Where(x => !x.Directory).ToArray();
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        return new(id, root, profiles, hasCampaign, files.Length, files.Sum(x => x.Bytes));
    }

    public static WgsTreeEntry[] Scan(string root)
    {
        root = Paths.Absolute(root);
        var items = new List<WgsTreeEntry>();
        var pending = new Stack<string>();
        pending.Push(root);
        long bytes = 0;

        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new CoreFailure("PATH_ESCAPE", "Symbolic links or junctions inside the WGS tree are not supported.");

                var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                Paths.Relative(relative);

                var length = isDirectory ? 0 : new FileInfo(path).Length;
                bytes += length;
                if (bytes > MaxBytes || items.Count >= MaxEntries)
                    throw new CoreFailure("SAVE_LIMIT", "WGS exceeds the backup size or file count limit.");

                items.Add(new(relative, isDirectory, length, File.GetLastWriteTimeUtc(path)));
                if (isDirectory) pending.Push(path);
            }
        }
        return items.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
