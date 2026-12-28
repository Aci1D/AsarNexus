namespace AsarNexus.Converter.Storage;

/// <summary>An exception carrying a stable machine-readable error code.</summary>
public interface ICodedConverterError
{
    string Code { get; }
}

public sealed class CoreFailure(string code, string message, Exception? inner = null)
    : IOException(message, inner), ICodedConverterError
{
    public string Code { get; } = code;
}

public sealed class RecordedException(string details) : Exception(details);

/// <summary>Pure local directory path checks rejecting UNC and network prefixes.</summary>
public static class LocalPathGuard
{
    public const string NetworkPathRejectedMessage =
        "LOCAL_PATH_REQUIRED: Network/UNC paths are not supported; select a local drive directory.";

    public static bool IsNetworkOrUncPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var candidate = path.Trim();
        if (candidate.Length >= 2 && candidate[0] == '"' && candidate[^1] == '"')
            candidate = candidate[1..^1].Trim();

        return candidate.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal);
    }

    public static string? Normalize(string? raw)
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
}
