using System.Text;

namespace AsarNexus.Converter.Storage;

internal sealed record Utf8XmlAttribute(string Prefix, string LocalName, string Value);

internal sealed record Utf8XmlElement(
    string Prefix,
    string LocalName,
    string NamespaceUri,
    int Depth,
    IReadOnlyList<Utf8XmlAttribute> Attributes,
    IReadOnlyDictionary<string, string> Namespaces)
{
    public string? GetAttribute(string localName, string? namespaceUri = null)
    {
        for (var i = 0; i < Attributes.Count; i++)
        {
            var attr = Attributes[i];
            if (attr.LocalName != localName) continue;
            if (namespaceUri is null)
            {
                if (attr.Prefix.Length == 0) return attr.Value;
                continue;
            }
            if (attr.Prefix.Length > 0 &&
                Namespaces.TryGetValue(attr.Prefix, out var resolved) &&
                resolved == namespaceUri)
                return attr.Value;
        }
        return null;
    }
}

/// <summary>
/// Minimal zero-dependency UTF-8 span XML reader with namespace tracking, balanced tag validation,
/// and strict DTD prohibition for NativeAOT trim cleanliness.
/// </summary>
internal static class Utf8XmlReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static List<Utf8XmlElement> ParseElements(ReadOnlySpan<byte> utf8Bytes, int maxBytes = 1024 * 1024)
    {
        if (utf8Bytes.IsEmpty || utf8Bytes.Length > maxBytes)
            throw new FormatException("XML document is empty or exceeds size limit.");
        if (utf8Bytes.IndexOf((byte)0) >= 0)
            throw new FormatException("XML document contains an embedded NUL byte.");
        if (utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF)
            utf8Bytes = utf8Bytes[3..];

        // Validate UTF-8 strictly once up front.
        _ = StrictUtf8.GetCharCount(utf8Bytes);

        var elements = new List<Utf8XmlElement>();
        var stack = new Stack<(string FullName, Dictionary<string, string> Namespaces)>();
        var rootSeen = false;
        var i = 0;
        var len = utf8Bytes.Length;

        while (i < len)
        {
            var lt = utf8Bytes[i..].IndexOf((byte)'<');
            if (lt < 0)
            {
                if (stack.Count == 0 && !IsAllWhitespace(utf8Bytes[i..]))
                    throw new FormatException("Unexpected trailing text outside root XML element.");
                break;
            }

            if (stack.Count == 0 && !IsAllWhitespace(utf8Bytes.Slice(i, lt)))
                throw new FormatException("Unexpected text outside root XML element.");

            i += lt;
            if (i + 1 >= len) throw new FormatException("Truncated XML tag.");

            var next = utf8Bytes[i + 1];
            if (next == (byte)'?')
            {
                var end = utf8Bytes[(i + 2)..].IndexOf("?>"u8);
                if (end < 0) throw new FormatException("Unterminated XML processing instruction.");
                i += 2 + end + 2;
                continue;
            }

            if (next == (byte)'!')
            {
                if (utf8Bytes[i..].StartsWith("<!--"u8))
                {
                    var end = utf8Bytes[(i + 4)..].IndexOf("-->"u8);
                    if (end < 0) throw new FormatException("Unterminated XML comment.");
                    if (utf8Bytes.Slice(i + 4, end).IndexOf("--"u8) >= 0)
                        throw new FormatException("XML comment contains '--'.");
                    i += 4 + end + 3;
                    continue;
                }
                if (utf8Bytes[i..].StartsWith("<![CDATA["u8))
                {
                    if (stack.Count == 0) throw new FormatException("CDATA outside root element.");
                    var end = utf8Bytes[(i + 9)..].IndexOf("]]>"u8);
                    if (end < 0) throw new FormatException("Unterminated CDATA section.");
                    i += 9 + end + 3;
                    continue;
                }
                // DTDs (<!DOCTYPE, <!ENTITY, etc.) are unconditionally prohibited.
                throw new FormatException("XML DTD declarations are prohibited.");
            }

            if (next == (byte)'/')
            {
                i += 2;
                var nameStart = i;
                while (i < len && !IsWhitespace(utf8Bytes[i]) && utf8Bytes[i] != (byte)'>') i++;
                var closeName = StrictUtf8.GetString(utf8Bytes.Slice(nameStart, i - nameStart));
                while (i < len && IsWhitespace(utf8Bytes[i])) i++;
                if (i >= len || utf8Bytes[i] != (byte)'>')
                    throw new FormatException("Malformed XML closing tag.");
                i++;
                if (stack.Count == 0)
                    throw new FormatException($"Unexpected closing tag </{closeName}>.");
                var open = stack.Pop();
                if (!string.Equals(open.FullName, closeName, StringComparison.Ordinal))
                    throw new FormatException($"Mismatched closing tag </{closeName}> for <{open.FullName}>.");
                continue;
            }

            // Start tag
            if (stack.Count == 0 && rootSeen)
                throw new FormatException("XML document has multiple root elements.");
            rootSeen = true;

            i++; // skip '<'
            var tagNameStart = i;
            while (i < len && !IsWhitespace(utf8Bytes[i]) && utf8Bytes[i] != (byte)'>' && utf8Bytes[i] != (byte)'/') i++;
            if (i == tagNameStart) throw new FormatException("Empty XML tag name.");
            var fullTagName = StrictUtf8.GetString(utf8Bytes.Slice(tagNameStart, i - tagNameStart));
            ValidateName(fullTagName);

            var namespaces = stack.Count > 0
                ? new Dictionary<string, string>(stack.Peek().Namespaces, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var attributes = new List<Utf8XmlAttribute>();
            var seenAttrNames = new HashSet<string>(StringComparer.Ordinal);
            var selfClosing = false;

            while (true)
            {
                while (i < len && IsWhitespace(utf8Bytes[i])) i++;
                if (i >= len) throw new FormatException("Unterminated XML start tag.");
                if (utf8Bytes[i] == (byte)'>')
                {
                    i++;
                    break;
                }
                if (utf8Bytes[i] == (byte)'/')
                {
                    if (i + 1 >= len || utf8Bytes[i + 1] != (byte)'>')
                        throw new FormatException("Malformed self-closing XML tag.");
                    selfClosing = true;
                    i += 2;
                    break;
                }

                var attrStart = i;
                while (i < len && !IsWhitespace(utf8Bytes[i]) && utf8Bytes[i] != (byte)'=' && utf8Bytes[i] != (byte)'>' && utf8Bytes[i] != (byte)'/') i++;
                if (i == attrStart) throw new FormatException("Empty XML attribute name.");
                var fullAttrName = StrictUtf8.GetString(utf8Bytes.Slice(attrStart, i - attrStart));
                ValidateName(fullAttrName);
                if (!seenAttrNames.Add(fullAttrName))
                    throw new FormatException($"Duplicate XML attribute '{fullAttrName}'.");

                while (i < len && IsWhitespace(utf8Bytes[i])) i++;
                if (i >= len || utf8Bytes[i] != (byte)'=') throw new FormatException("Expected '=' after XML attribute name.");
                i++;
                while (i < len && IsWhitespace(utf8Bytes[i])) i++;
                if (i >= len || (utf8Bytes[i] != (byte)'"' && utf8Bytes[i] != (byte)'\''))
                    throw new FormatException("Expected quoted XML attribute value.");
                var quote = utf8Bytes[i++];
                var valStart = i;
                var valEndRel = utf8Bytes[i..].IndexOf(quote);
                if (valEndRel < 0) throw new FormatException("Unterminated XML attribute value.");
                var rawVal = utf8Bytes.Slice(valStart, valEndRel);
                if (rawVal.IndexOf((byte)'<') >= 0)
                    throw new FormatException("Unescaped '<' in XML attribute value.");
                var value = DecodeEntities(StrictUtf8.GetString(rawVal));
                i += valEndRel + 1;

                if (fullAttrName == "xmlns")
                {
                    namespaces[""] = value;
                }
                else if (fullAttrName.StartsWith("xmlns:", StringComparison.Ordinal))
                {
                    namespaces[fullAttrName["xmlns:".Length..]] = value;
                }
                else
                {
                    SplitQualifiedName(fullAttrName, out var aPrefix, out var aLocal);
                    attributes.Add(new(aPrefix, aLocal, value));
                }
            }

            SplitQualifiedName(fullTagName, out var prefix, out var local);
            var nsUri = namespaces.TryGetValue(prefix, out var mapped) ? mapped : string.Empty;
            var depth = stack.Count;
            elements.Add(new(prefix, local, nsUri, depth, attributes, namespaces));

            if (!selfClosing)
                stack.Push((fullTagName, namespaces));
        }

        if (!rootSeen || stack.Count != 0)
            throw new FormatException("XML document is empty or has unclosed tags.");
        return elements;
    }

    public static void ValidateWellFormed(ReadOnlySpan<byte> utf8Bytes, int maxBytes = 4 * 1024 * 1024) =>
        _ = ParseElements(utf8Bytes, maxBytes);

    private static void SplitQualifiedName(string fullName, out string prefix, out string localName)
    {
        var colon = fullName.IndexOf(':');
        if (colon < 0)
        {
            prefix = string.Empty;
            localName = fullName;
            return;
        }
        prefix = fullName[..colon];
        localName = fullName[(colon + 1)..];
        if (prefix.Length == 0 || localName.Length == 0 || localName.Contains(':'))
            throw new FormatException($"Invalid qualified XML name '{fullName}'.");
    }

    private static void ValidateName(string name)
    {
        if (name.Length == 0 || name.IndexOfAny(['<', '>', '"', '\'', '&', '=']) >= 0)
            throw new FormatException($"Invalid XML name '{name}'.");
    }

    private static string DecodeEntities(string value)
    {
        if (!value.Contains('&')) return value;
        return value
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    private static bool IsWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static bool IsAllWhitespace(ReadOnlySpan<byte> span)
    {
        for (var j = 0; j < span.Length; j++)
            if (!IsWhitespace(span[j])) return false;
        return true;
    }
}
