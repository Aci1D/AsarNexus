using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace AsarNexus.Converter.Storage;

public static partial class Paths
{
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])($|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedDeviceName();

    public static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
            throw new CoreFailure("PATH_INVALID", "A fully qualified absolute path is required.");
        if (LocalPathGuard.IsNetworkOrUncPrefix(path))
            throw new CoreFailure("LOCAL_PATH_REQUIRED", LocalPathGuard.NetworkPathRejectedMessage);
        var normalized = LocalPathGuard.Normalize(path);
        if (string.IsNullOrWhiteSpace(normalized) || !Path.IsPathFullyQualified(normalized))
            throw new CoreFailure("PATH_INVALID", "A fully qualified absolute path is required.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(".", normalized));
    }

    public static bool Contains(string parent, string path)
    {
        var trimmedParent = Path.TrimEndingDirectorySeparator(parent);
        var prefix = Path.EndsInDirectorySeparator(trimmedParent)
            ? trimmedParent
            : trimmedParent + Path.DirectorySeparatorChar;
        return path.Equals(trimmedParent, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static void Relative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.Length > 1000 || path.Split('/').Any(part =>
            part is "" or "." or ".." || part.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 || part.Any(char.IsControl) ||
            part.EndsWith(' ') || part.EndsWith('.') || ReservedDeviceName().IsMatch(part)))
            throw new CoreFailure("PATH_INVALID", "Relative path invalid: " + path);
    }

    public static string Child(string root, string relative)
    {
        Relative(relative);
        root = Absolute(root);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!Contains(root, path) || path.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new CoreFailure("PATH_ESCAPE", "Path escapes the target directory.");
        return path;
    }

    public static void Separate(string a, string b)
    {
        if (Contains(Absolute(a), Absolute(b)) || Contains(Absolute(b), Absolute(a)))
            throw new CoreFailure("PATH_OVERLAP", "Target directories must not overlap.");
    }

    public static string Id(string value)
    {
        if (!Guid.TryParseExact(value, "N", out _))
            throw new CoreFailure("IDENTITY_INVALID", "Identifier invalid.");
        return value;
    }

    public static void AtomicJson<T>(string path, T data, JsonTypeInfo<T> typeInfo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, data, typeInfo);
                output.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
