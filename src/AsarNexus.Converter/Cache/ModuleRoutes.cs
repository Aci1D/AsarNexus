using System.Globalization;
using System.Text;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

// Data compatibility for the prefix dictionary in the existing map route blob.
public static class ModuleRoutes
{
    public static byte[] Encode(IEnumerable<string> paths)
    {
        var prefixes = new List<string>();
        var tokens = new List<string>();
        foreach (var path in paths)
        {
            Paths.Relative(path);
            if ((!path.StartsWith("deploy/any/levels/", StringComparison.Ordinal) && !path.StartsWith("deploy/pc/levels/", StringComparison.Ordinal)) ||
                !path.EndsWith(".module", StringComparison.Ordinal)) throw Invalid();
            var stem = path[7..^7].Replace('/', '\\');
            var revision = stem.LastIndexOf("-rtx-", StringComparison.Ordinal);
            var split = revision >= 0 ? revision + 5 : stem.LastIndexOf('\\') + 1;
            var prefix = stem[..split];
            var suffix = stem[split..];
            var index = prefixes.IndexOf(prefix);
            if (index < 0) { index = prefixes.Count; prefixes.Add(prefix); }
            tokens.Add("<" + index.ToString(CultureInfo.InvariantCulture) + ">" + suffix);
        }
        var encoded = Encoding.UTF8.GetBytes(string.Join('\0', prefixes.Select(x => "?" + x).Concat(tokens)) + '\0');
        _ = Decode(encoded);
        return encoded;
    }

    public static string[] Decode(byte[] bytes)
    {
        if (bytes.Length is 0 or > 65536 || bytes[^1] != 0) throw Invalid();
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException e) { throw new CoreFailure("CACHE_MODULE_ROUTES_INVALID", "Module route data is not valid UTF-8.", e); }
        var prefixes = new List<string>();
        var modules = new List<string>();
        foreach (var token in text[..^1].Split('\0'))
        {
            if (token.StartsWith('?'))
            {
                if (modules.Count != 0 || prefixes.Count >= 64 || token.Length <= 1) throw Invalid();
                prefixes.Add(token[1..]);
                continue;
            }
            var close = token.IndexOf('>');
            if (!token.StartsWith('<') || close < 2 ||
                !int.TryParse(token.AsSpan(1, close - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index >= prefixes.Count || token.Length <= close + 1) throw Invalid();
            var suffix = token[(close + 1)..];
            if (suffix.Contains('.') || suffix.Contains('/') || suffix.Contains('\\')) throw Invalid();
            var path = "deploy/" + (prefixes[index] + suffix).Replace("%(Platform)", "pc", StringComparison.Ordinal).Replace('\\', '/') + ".module";
            Paths.Relative(path);
            if (!path.StartsWith("deploy/any/levels/", StringComparison.Ordinal) && !path.StartsWith("deploy/pc/levels/", StringComparison.Ordinal)) throw Invalid();
            if (!path.EndsWith(".module", StringComparison.Ordinal) || path.Contains('%') || modules.Count >= 1024) throw Invalid();
            modules.Add(path);
        }
        if (modules.Count == 0 || modules.Distinct(StringComparer.OrdinalIgnoreCase).Count() != modules.Count) throw Invalid();
        return modules.ToArray();
    }

    private static CoreFailure Invalid() => new("CACHE_MODULE_ROUTES_INVALID", "Module route dictionary is invalid or contains duplicate paths.");
}
