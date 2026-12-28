using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace AsarNexus.Probe.Core.Platform;

// Cached H5MN/H5DS inputs and the live title page share the native byte contracts.
internal static partial class CampaignInputs
{
    private const string SettingsAction = "Anubis.NodeGraph.DirectLinkSpartanHubSettingsAudioVideo()";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] PrepareMenu(byte[] source, string package)
    {
        var reader = new InputReader(source);
        reader.Header("H5MN"u8, package);
        reader.Blob(260);
        if (reader.Int() != 9) throw Invalid("The campaign menu requires all nine pictures.");
        for (var i = 0; i < 9; i++)
        {
            reader.Take(20);
            reader.Blob(260);
        }
        if (reader.Int() != 8) throw Invalid("The campaign menu must contain eight hosts.");
        var edits = new List<BlockEdit>(5);
        for (var role = 0; role < 8; role++)
        {
            if (reader.Int() != role) throw Invalid("The campaign menu host order is invalid.");
            reader.Take(20);
            var rootBytes = reader.Count(48, 4096);
            reader.Blob(4 * 1024 * 1024);
            var blocks = new ReadOnlyMemory<byte>[reader.Count(0, 32)];
            var locations = new int[blocks.Length];
            for (var i = 0; i < blocks.Length; i++)
            {
                locations[i] = reader.Position;
                var bytes = reader.Blob(4 * 1024 * 1024);
                blocks[i] = source.AsMemory(locations[i] + 4, bytes.Length);
            }
            if (role == 5 ? blocks.Length != 0 : blocks.Length == 0 || blocks[0].Length != rootBytes)
                throw Invalid("The campaign menu host root is invalid.");
            var pointers = new Dictionary<int, int>();
            var pointerCount = reader.Count(0, 32);
            for (var i = 0; i < pointerCount; i++)
            {
                var offset = reader.Int();
                var target = reader.Int();
                var length = reader.Int();
                if (offset < 16 || offset > rootBytes - 28 || target < -1 || target >= blocks.Length ||
                    (length != -1 && length != offset + 24) || !pointers.TryAdd(offset, target))
                    throw Invalid("A campaign menu host pointer is out of bounds.");
            }
            reader.Take(36 * reader.Count(0, 128));

            int Target(int offset) => pointers.TryGetValue(offset, out var target) && target > 0
                ? target : throw Invalid($"Menu role {role} lacks the expected pointer at {offset}.");
            void Replace(int index, byte[] bytes) => edits.Add(new(locations[index], blocks[index].Length + 4, bytes));

            switch (role)
            {
                case 0:
                    ValidateSoloScript(blocks[Target(20)].Span);
                    break;
                case 1:
                case 3:
                    var text = Target(160);
                    var original = blocks[text].Span;
                    Replace(text, PatchSettings(original, role == 1));
                    break;
                case 4:
                    if (rootBytes != 168) throw Invalid("The menu localization root is unsupported.");
                    var records = Target(16);
                    var strings = Target(72);
                    if (records == strings) throw Invalid("Menu localization blocks overlap.");
                    var localized = AddBorderless(blocks[0].Span, blocks[records].Span, blocks[strings].Span);
                    Replace(0, localized.Root);
                    Replace(records, localized.Records);
                    Replace(strings, localized.Text);
                    break;
            }
        }

        if (reader.Int() != 2) throw Invalid("The campaign menu requires both selection graphs.");
        for (var i = 0; i < 2; i++)
        {
            reader.Take(20);
            if (reader.Blob(36).Length != 36 || reader.Blob(312).Length != 312 ||
                reader.Int() != 2 || reader.Blob(108).Length != 108 || reader.Blob(108).Length != 108)
                throw Invalid("The campaign menu selection graph is invalid.");
            reader.Count(1, 2047);
            reader.Take(20);
        }
        reader.End();

        using var menu = new MemoryStream(source.Length);
        using var writer = new BinaryWriter(menu);
        var read = 0;
        foreach (var edit in edits.OrderBy(x => x.Offset))
        {
            writer.Write(source.AsSpan(read, edit.Offset - read));
            writer.Write(edit.Bytes.Length);
            writer.Write(edit.Bytes);
            read = edit.Offset + edit.Length;
        }
        writer.Write(source.AsSpan(read));
        return menu.ToArray();
    }

    private readonly record struct BlockEdit(int Offset, int Length, byte[] Bytes);

    private static (byte[] Root, byte[] Records, byte[] Text) AddBorderless(
        ReadOnlySpan<byte> root, ReadOnlySpan<byte> records, ReadOnlySpan<byte> text)
    {
        if (records.Length % 72 != 0) throw Invalid("The menu string map is not a 72-byte record table.");
        var id = BorderlessId();
        var position = 0;
        for (var offset = 0; offset < records.Length; offset += 72)
        {
            var existing = BinaryPrimitives.ReadUInt32LittleEndian(records[offset..]);
            if (existing == id) throw Invalid("The menu already has an asar_borderless string.");
            if (existing < id) position = offset + 72;
        }
        byte[] newRecords = new byte[records.Length + 72];
        records[..position].CopyTo(newRecords);
        records[position..].CopyTo(newRecords.AsSpan(position + 72));
        var row = newRecords.AsSpan(position, 72);
        BinaryPrimitives.WriteUInt32LittleEndian(row, id);
        using var newText = new MemoryStream();
        newText.Write(text);
        string[] labels = ["Borderless", "ボーダーレス", "Randlos", "Sans bordure", "Sin bordes", "Sin bordes",
            "Senza bordi", "테두리 없음", "無邊框", "无边框", "Sem bordas", "Bez ramek", "Без рамки",
            "Uden kant", "Reunaton", "Randloos", "Uten kant"];
        for (var i = 0; i < labels.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(row[(4 + i * 4)..], (int)newText.Length);
            newText.Write(StrictUtf8.GetBytes(labels[i] + '\0'));
        }
        var newRoot = root.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(newRoot.AsSpan(32), newRecords.Length / 72);
        return (newRoot, newRecords, newText.ToArray());
    }

    private static uint BorderlessId()
    {
        ReadOnlySpan<byte> text = "asar_borderless"u8;
        static uint Mix(uint word) => unchecked(BitOperations.RotateLeft(word * 0xcc9e2d51u, 15) * 0x1b873593u);
        uint hash = 0;
        var offset = 0;
        unchecked
        {
            for (; offset + 4 <= text.Length; offset += 4)
                hash = BitOperations.RotateLeft(hash ^ Mix(BinaryPrimitives.ReadUInt32LittleEndian(text[offset..])), 13) * 5 + 0xe6546b64;
            uint tail = 0;
            for (var i = 0; offset + i < text.Length; i++) tail |= (uint)text[offset + i] << (8 * i);
            hash ^= Mix(tail) ^ (uint)text.Length;
            hash = (hash ^ (hash >> 16)) * 0x85ebca6b;
            hash = (hash ^ (hash >> 13)) * 0xc2b2ae35;
            return hash ^ (hash >> 16);
        }
    }

    private static void ValidateSoloScript(ReadOnlySpan<byte> script)
    {
        foreach (var symbol in new[] { "Anubis", "Lobby", "RequestGotoLobbyActivity", "Hui",
                     "Import", "eLobbyMenuActivity", "k_OfflineCampaign" })
        {
            var serialized = new byte[8 + symbol.Length + 1];
            BinaryPrimitives.WriteUInt64BigEndian(serialized, (ulong)symbol.Length + 1);
            Encoding.ASCII.GetBytes(symbol, serialized.AsSpan(8));
            if (script.IndexOf(serialized) < 0) throw Invalid($"Main menu Lua lacks {symbol}.");
        }
    }

    private static byte[] PatchSettings(ReadOnlySpan<byte> source, bool main)
    {
        CheckMarkup(source, 4 * 1024 * 1024, "CAMPAIGN_UI_CONFIG_INVALID");
        var anchor = FindUnique(source, "DoLuaAction"u8, "LuaLine"u8, main ? "OnYButtonPress()"u8 : "OnBackButtonPress()"u8);
        if (anchor.Start < 0 || source[anchor.End - 2] != (byte)'/' ||
            source.IndexOf(Encoding.UTF8.GetBytes(SettingsAction)) >= 0)
            throw Invalid("A menu settings action is missing, duplicated, or already patched.");
        var tag = source[anchor.Start..anchor.End];
        if (!Attribute(tag, "HaloConditional.FilterKeys"u8).SequenceEqual(main ? "Y"u8 : "Back"u8))
            throw Invalid("The menu settings anchor has an unexpected button.");
        var nameEnd = tag.IndexOfAny(" \t\r\n"u8);
        var action = Encoding.UTF8.GetBytes($" LuaLine=\"{SettingsAction}\" HaloConditional.FilterKeys=\"Start\" />");
        var added = new byte[nameEnd + action.Length];
        tag[..nameEnd].CopyTo(added);
        action.CopyTo(added.AsSpan(nameEnd));
        return Insert(source, anchor.End, added, 4 * 1024 * 1024, "CAMPAIGN_UI_CONFIG_INVALID");
    }

    internal static byte[] PatchTitleContinueXaml(ReadOnlySpan<byte> source)
    {
        const string code = "CAMPAIGN_TITLE_SOURCE_INVALID";
        CheckMarkup(source, 65536, code);
        var action = FindUnique(source, "DoLuaAction"u8, "LuaLine"u8, "CheckIsOnline()"u8);
        var loaded = FindUnique(source, "EventTrigger"u8, "RoutedEvent"u8, "FrameworkElement.Loaded"u8);
        if (action.Start < 0 || loaded.Start < 0 || source[action.End - 2] != (byte)'/' || source[loaded.End - 2] == (byte)'/')
            throw new ForgeOperationException(code, "The original title page is missing its unique Continue and Loaded anchors.");
        var close = CloseTrigger(source, loaded.End);
        if (close < 0 || (action.Start >= loaded.End && action.Start < close))
            throw new ForgeOperationException(code, "The title Loaded trigger is invalid or already contains Continue.");
        return Insert(source, loaded.End, source[action.Start..action.End], 65536, code);
    }

    private static int CloseTrigger(ReadOnlySpan<byte> source, int start)
    {
        var nested = 0;
        var offset = start;
        while (NextTag(source, ref offset) is { Start: >= 0 } tag)
        {
            var bytes = source[tag.Start..tag.End];
            if (!LocalName(bytes).SequenceEqual("EventTrigger"u8)) continue;
            if (bytes[1] == (byte)'/')
            {
                if (nested-- == 0) return tag.Start;
            }
            else if (bytes[^2] != (byte)'/') ++nested;
        }
        return -1;
    }

    private static (int Start, int End) FindUnique(ReadOnlySpan<byte> source, ReadOnlySpan<byte> element,
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var found = (Start: -1, End: -1);
        var offset = 0;
        while (NextTag(source, ref offset) is { Start: >= 0 } tag)
        {
            var bytes = source[tag.Start..tag.End];
            if (bytes[1] == (byte)'/' || !LocalName(bytes).SequenceEqual(element) ||
                !Attribute(bytes, key).SequenceEqual(value))
                continue;
            if (found.Start >= 0) return (-1, -1);
            found = tag;
        }
        return found;
    }

    private static (int Start, int End) NextTag(ReadOnlySpan<byte> source, ref int offset)
    {
        while (source[offset..].IndexOf((byte)'<') is var delta && delta >= 0)
        {
            var start = offset + delta;
            var tail = source[start..];
            var skipped = tail.StartsWith("<!--"u8) ? "-->"u8 : tail.StartsWith("<![CDATA["u8) ? "]]>"u8
                : tail.StartsWith("<?"u8) ? "?>"u8 : default;
            if (!skipped.IsEmpty)
            {
                var ending = tail.IndexOf(skipped);
                if (ending < 0) break;
                offset = start + ending + skipped.Length;
                continue;
            }
            byte quote = 0;
            for (offset = start + 1; offset < source.Length; offset++)
            {
                var current = source[offset];
                if (quote != 0)
                {
                    if (quote == current) quote = 0;
                }
                else if (current is (byte)'"' or (byte)'\'') quote = current;
                else if (current == (byte)'>') return (start, ++offset);
            }
            break;
        }
        return (-1, -1);
    }

    private static ReadOnlySpan<byte> LocalName(ReadOnlySpan<byte> tag)
    {
        var name = tag[(tag[1] == (byte)'/' ? 2 : 1)..];
        name = name[..name.IndexOfAny(" \t\r\n/>"u8)];
        var colon = name.IndexOf((byte)':');
        return name[(colon + 1)..];
    }

    private static ReadOnlySpan<byte> Attribute(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> key)
    {
        var first = tag.IndexOfAny(" \t\r\n/>"u8);
        var rest = tag[first..];
        while (true)
        {
            rest = TrimLeadingSpace(rest);
            if (rest.IsEmpty || rest[0] is (byte)'/' or (byte)'>') return default;
            var split = rest.IndexOfAny(" \t\r\n="u8);
            if (split <= 0) return default;
            var name = rest[..split];
            rest = TrimLeadingSpace(rest[split..]);
            if (rest.IsEmpty || rest[0] != (byte)'=') return default;
            rest = TrimLeadingSpace(rest[1..]);
            if (rest.IsEmpty || rest[0] is not ((byte)'"' or (byte)'\'')) return default;
            var length = rest[1..].IndexOf(rest[0]);
            if (length < 0) return default;
            if (key.SequenceEqual(name[(name.IndexOf((byte)':') + 1)..])) return rest.Slice(1, length);
            rest = rest[(length + 2)..];
        }
    }

    private static ReadOnlySpan<byte> TrimLeadingSpace(ReadOnlySpan<byte> text)
    {
        var i = 0;
        while (i < text.Length && text[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        return text[i..];
    }

    private static void CheckMarkup(ReadOnlySpan<byte> source, int limit, string code)
    {
        if (source.Length <= 1 || source.Length > limit || source[^1] != 0 ||
            source[..^1].Contains((byte)0) || source.IndexOf("<!DOCTYPE"u8) >= 0)
            throw new ForgeOperationException(code, "Invalid UTF-8 markup size, terminator, or prologue.");
        try { StrictUtf8.GetCharCount(source[..^1]); }
        catch (DecoderFallbackException error) { throw new ForgeOperationException(code, "Invalid UTF-8 markup.", error); }
    }

    private static byte[] Insert(ReadOnlySpan<byte> source, int at, ReadOnlySpan<byte> insertion, int limit, string code)
    {
        if (source.Length + insertion.Length > limit) throw new ForgeOperationException(code, "The prepared input is too large.");
        var result = new byte[source.Length + insertion.Length];
        source[..at].CopyTo(result);
        insertion.CopyTo(result.AsSpan(at));
        source[at..].CopyTo(result.AsSpan(at + insertion.Length));
        return result;
    }

    private static ForgeOperationException Invalid(string message) => new("CAMPAIGN_UI_CONFIG_INVALID", message);

    private ref struct InputReader
    {
        private readonly ReadOnlySpan<byte> source;

        internal InputReader(ReadOnlySpan<byte> source) => this.source = source;

        internal int Position { get; private set; }

        internal ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > source.Length - Position) throw Invalid("The cache input is truncated.");
            var bytes = source.Slice(Position, size);
            Position += size;
            return bytes;
        }

        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal int Count(int min, int max)
        {
            var count = Int();
            return count >= min && count <= max ? count : throw Invalid("A cache input record count is invalid.");
        }
        internal ReadOnlySpan<byte> Blob(int limit) => Take(Count(0, limit));

        internal void Header(ReadOnlySpan<byte> magic, string package)
        {
            if (!Take(4).SequenceEqual(magic) || Int() != 1 || !Blob(512).SequenceEqual(StrictUtf8.GetBytes(package)))
                throw Invalid("A cache input has the wrong format or package.");
        }
        internal void End()
        {
            if (Position != source.Length) throw Invalid("The cache input has trailing bytes.");
        }
    }
}
