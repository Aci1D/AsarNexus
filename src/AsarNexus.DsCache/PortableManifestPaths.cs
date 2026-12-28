using System.Text.RegularExpressions;

namespace AsarNexus.DsCache;

/// <summary>
/// Deterministic anchored path resolution and serialization for DsCache manifests and CLI arguments.
/// Never reads Environment.CurrentDirectory via single-argument Path.GetFullPath on relative inputs.
/// </summary>
public static class PortableManifestPaths
{
    public const string NetworkPathRejectedMessage =
        "LOCAL_PATH_REQUIRED: Network/UNC paths are not supported; select a local drive directory.";

    public static string LauncherAnchorRoot => ResolveLauncherAnchorRoot(AppContext.BaseDirectory);

    public static bool IsNetworkOrUncPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var candidate = path.Trim();
        if (candidate.Length >= 2 && candidate[0] == '"' && candidate[^1] == '"')
            candidate = candidate[1..^1].Trim();

        return candidate.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal);
    }

    public static string? NormalizeLocalPath(string? raw)
    {
        if (raw is not null && raw.IndexOf('\0') >= 0)
            throw new ArgumentException("Path contains a NUL character.", nameof(raw));

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
            if (text.Length == 0)
                return null;
        }

        if (text.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException(NetworkPathRejectedMessage, nameof(raw));

        if (text.Length == 3 && char.IsLetter(text[0]) && text[1] == ':' && (text[2] == '\\' || text[2] == '/'))
            return $"{text[0]}:\\";

        if (text is "/" or "\\")
            return text;

        var trimmed = text.TrimEnd('/', '\\');
        return trimmed.Length == 0 ? text : trimmed;
    }

    internal static string ResolveLauncherAnchorRoot(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Path.IsPathFullyQualified(baseDirectory))
            throw new InvalidDataException("Launcher anchor base directory must be fully qualified.");

        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(".", baseDirectory));
        var segments = dir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                     s.Equals("artifacts", StringComparison.OrdinalIgnoreCase)))
        {
            var cursor = new DirectoryInfo(dir);
            for (var i = 0; i < 8 && cursor is not null; i++, cursor = cursor.Parent)
            {
                if (File.Exists(Path.Combine(cursor.FullName, "AsarNexus.slnx")))
                    return Path.TrimEndingDirectorySeparator(cursor.FullName);
            }
        }

        return dir;
    }

    public static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
            throw new InvalidDataException("Expected a fully qualified path.");
        if (IsNetworkOrUncPrefix(path))
            throw new InvalidDataException(NetworkPathRejectedMessage);

        var normalized = NormalizeLocalPath(path);
        if (string.IsNullOrWhiteSpace(normalized) || !Path.IsPathFullyQualified(normalized))
            throw new InvalidDataException("Expected a fully qualified path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(".", normalized));
    }

    public static bool Contains(string parent, string path)
    {
        var cleanParent = Path.TrimEndingDirectorySeparator(Absolute(parent));
        var cleanPath = Path.TrimEndingDirectorySeparator(Absolute(path));
        var prefix = Path.EndsInDirectorySeparator(cleanParent) ? cleanParent : cleanParent + Path.DirectorySeparatorChar;
        return cleanPath.Equals(cleanParent, StringComparison.OrdinalIgnoreCase) ||
               cleanPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveCliPath(string path, string? anchor = null) =>
        ResolveAnchored(path, anchor ?? LauncherAnchorRoot, allowParentTraversal: true);

    public static string ResolveManifestPath(string stored, string manifestDirectory, bool allowParentTraversal = true) =>
        ResolveAnchored(stored, manifestDirectory, allowParentTraversal);

    public static string ToManifestRelative(string targetPath, string manifestDirectory) =>
        ToPortableRelative(targetPath, manifestDirectory);

    public static string ToPortableRelative(string target, string anchor)
    {
        var anchorRoot = Absolute(anchor);
        var resolvedTarget = ResolveAnchored(target, anchorRoot, allowParentTraversal: true);
        var anchorVolume = Path.GetPathRoot(anchorRoot);
        var targetVolume = Path.GetPathRoot(resolvedTarget);
        if (!string.Equals(anchorVolume, targetVolume, StringComparison.OrdinalIgnoreCase))
            return resolvedTarget;

        var relative = Path.GetRelativePath(anchorRoot, resolvedTarget).Replace('\\', '/');
        if (relative == ".")
            return ".";
        if (!relative.StartsWith("./", StringComparison.Ordinal) &&
            !relative.StartsWith("../", StringComparison.Ordinal) &&
            relative != "..")
            relative = "./" + relative;
        return relative;
    }

    public static string ResolveAnchored(string stored, string anchor, bool allowParentTraversal = true)
    {
        if (string.IsNullOrWhiteSpace(stored) || stored.IndexOf('\0') >= 0 || stored.Length > 1000)
            throw new InvalidDataException("Invalid path.");
        if (IsNetworkOrUncPrefix(stored))
            throw new InvalidDataException(NetworkPathRejectedMessage);

        var normalized = NormalizeLocalPath(stored);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidDataException("Invalid path.");

        var anchorRoot = Absolute(anchor);
        if (Path.IsPathFullyQualified(normalized))
        {
            var absoluteResolved = Absolute(normalized);
            if (!allowParentTraversal && !Contains(anchorRoot, absoluteResolved))
                throw new InvalidDataException("Absolute path escaped declared directory: " + stored);
            return absoluteResolved;
        }

        if (Path.IsPathRooted(normalized) || normalized.Contains(':'))
            throw new InvalidDataException("Noncanonical rooted or drive-relative path: " + stored);

        var trimmed = normalized.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            throw new InvalidDataException("Invalid relative path: " + stored);

        var parts = trimmed.Split(['/', '\\']);
        var anchorRootPart = Path.GetPathRoot(anchorRoot) ?? string.Empty;
        var anchorTail = anchorRoot[anchorRootPart.Length..];
        var anchorDepth = string.IsNullOrEmpty(anchorTail)
            ? 0
            : anchorTail.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
        var absDepth = anchorDepth;
        var relDepth = 0;

        foreach (var part in parts)
        {
            if (part.Length == 0 || part.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 || part.Any(char.IsControl))
                throw new InvalidDataException("Invalid relative path segment: " + stored);
            if (part == ".")
                continue;
            if (part == "..")
            {
                relDepth--;
                absDepth--;
                if (!allowParentTraversal && relDepth < 0)
                    throw new InvalidDataException("Relative route escaped declared directory: " + stored);
                if (absDepth < 0)
                    throw new InvalidDataException("Relative route escaped volume root: " + stored);
                continue;
            }
            if (part.EndsWith(' ') || part.EndsWith('.') ||
                Regex.IsMatch(part, "^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])($|\\.)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Reserved or malformed path segment: " + stored);
            relDepth++;
            absDepth++;
        }

        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed.Replace('/', Path.DirectorySeparatorChar), anchorRoot));
        if (!allowParentTraversal && !Contains(anchorRoot, resolved))
            throw new InvalidDataException("Relative route escaped declared directory: " + stored);
        return resolved;
    }
}
