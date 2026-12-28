using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

public sealed record ForgeControlBinding(
    uint Map,
    int Hold,
    int KeyCount,
    int ActionCount,
    IReadOnlyList<bool> Modifiers,
    IReadOnlyList<uint> Keys,
    IReadOnlyList<uint> Contexts,
    IReadOnlyList<uint> Actions);

public sealed record ForgeControlSnapshot(string ReconciledAt, IReadOnlyList<ForgeControlBinding> Bindings);

/// <summary>
/// Lossless headerless Bond CompactBinary v2 AST reader and rebinding editor for
/// Save/ControlsComponent.gs. Every unedited field and unknown byte is preserved verbatim.
/// </summary>
public static class ForgeControlProfile
{
    public static ForgeControlSnapshot Read(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Read(Parse(source));
    }

    private static ForgeControlSnapshot Read(Node root)
    {
        var timestamp = root.Field(10, 10).Field(0, 9).Raw;
        var prefix = 0;
        ulong length = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (prefix >= timestamp.Length || shift >= 63) throw Invalid();
            var part = timestamp[prefix++];
            length |= (ulong)(part & 127) << shift;
            if (part < 128) break;
        }
        if (length != (ulong)(timestamp.Length - prefix)) throw Invalid();

        string reconciledAt;
        try { reconciledAt = new UTF8Encoding(false, true).GetString(timestamp, prefix, (int)length); }
        catch (DecoderFallbackException) { throw Invalid(); }

        if (!root.Fields.Any(field => field.Id == 29))
            throw new CoreFailure("CONTROLS_NOT_FOUND", "The ControlsComponent has no saved input mapping.");
        var list = root.Field(29, 11);
        if (list.Element != 10 || list.Items.Count is < 1 or > 928) throw Invalid();

        static uint U32(Node node) => node.Number <= uint.MaxValue ? (uint)node.Number : throw Invalid();
        static int I32(Node node) { var v = U32(node); return (int)(v >> 1) ^ -(int)(v & 1); }
        static IReadOnlyList<uint> Values(Node node, int type) =>
            node.Element == type ? Array.AsReadOnly(node.Items.Select(U32).ToArray()) : throw Invalid();

        var bindings = new List<ForgeControlBinding>(list.Items.Count);
        foreach (var entry in list.Items)
        {
            var modifiers = entry.Field(4, 11);
            if (modifiers.Element != 2 || modifiers.Items.Any(item => item.Number > 1)) throw Invalid();
            if (I32(entry.Field(2, 16)) != entry.Field(5, 11).Items.Count ||
                modifiers.Items.Count != entry.Field(5, 11).Items.Count ||
                I32(entry.Field(3, 16)) != entry.Field(7, 11).Items.Count ||
                entry.Field(6, 11).Items.Count != entry.Field(7, 11).Items.Count ||
                modifiers.Items.Count is < 1 or > 3 || entry.Field(7, 11).Items.Count is < 1 or > 5)
                throw Invalid();
            bindings.Add(new(
                U32(entry.Field(0, 5)),
                I32(entry.Field(1, 16)),
                I32(entry.Field(2, 16)),
                I32(entry.Field(3, 16)),
                Array.AsReadOnly(modifiers.Items.Select(item => item.Number != 0).ToArray()),
                Values(entry.Field(5, 11), 5),
                Values(entry.Field(6, 11), 5),
                Values(entry.Field(7, 11), 5)));
        }

        return new(reconciledAt, bindings.AsReadOnly());
    }

    /// <summary>
    /// Explicit recovery of an earlier erroneous V reload write back to R.
    /// Kept separate from normal rebinding so CallForHelpKey never mutates reload.
    /// </summary>
    public static byte[] RepairPreviousReloadWrite(byte[] source, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);
        var root = Parse(source);
        var entries = root.Field(29, 11).Items.Where(entry =>
            entry.Field(0, 5).Number == NameHash("Gameplay") &&
            entry.Field(7, 11).Items.Any(value => value.Number == NameHash("reload"))).ToArray();
        if (entries.Length != 1) throw Invalid();

        var entry = entries[0];
        var keys = entry.Field(5, 11);
        if (entry.Field(2, 16).Number != 2 || entry.Field(3, 16).Number != 2 ||
            keys.Element != 5 || keys.Items.Count != 1 ||
            entry.Field(7, 11).Items.Count != 1 || entry.Field(6, 11).Items.Count != 1 ||
            entry.Field(4, 11).Items.Count != 1 || entry.Field(4, 11).Items[0].Number != 0) throw Invalid();

        if (keys.Items[0].Number == NameHash("r")) return (byte[])source.Clone();
        if (keys.Items[0].Number != NameHash("v"))
            throw new InvalidDataException("Reload binding is no longer the V written by an earlier version; restore not performed.");
        if (root.Field(29, 11).Items.Any(other => other != entry &&
            other.Field(0, 5).Number == NameHash("Gameplay") &&
            other.Field(5, 11).Items.Any(value => value.Number == NameHash("r"))))
            throw new InvalidDataException("R is bound to another action; restore not performed.");

        keys.Items[0].Replacement = VarUInt(NameHash("r"));
        return EncodeWithTimestamp(root, Read(root), now);
    }

    public static uint NameHash(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var bytes = Encoding.UTF8.GetBytes(name);
        uint hash = 0;
        static uint Rotate(uint n, int bits) => (n << bits) | (n >> (32 - bits));
        unchecked
        {
            var index = 0;
            for (; index + 4 <= bytes.Length; index += 4)
            {
                var word = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index));
                hash ^= Rotate(word * 0xcc9e2d51, 15) * 0x1b873593;
                hash = Rotate(hash, 13) * 5 + 0xe6546b64;
            }
            uint tail = 0;
            for (var i = index; i < bytes.Length; i++) tail |= (uint)bytes[i] << (8 * (i - index));
            if (index != bytes.Length) hash ^= Rotate(tail * 0xcc9e2d51, 15) * 0x1b873593;
            hash ^= (uint)bytes.Length;
            hash ^= hash >> 16;
            hash *= 0x85ebca6b;
            hash ^= hash >> 13;
            hash *= 0xc2b2ae35;
            return hash ^ (hash >> 16);
        }
    }

    private static readonly uint Gameplay = NameHash("Gameplay"), Vehicle = NameHash("Vehicle");
    private static readonly uint Squad = NameHash("regroup"), Scan = NameHash("spartan_tracking");
    private static readonly uint Reload = NameHash("reload"), AnyContext = NameHash("None");
    private static readonly Dictionary<uint, string> KeyNames = NativeNames(
        "escape f1 f2 f3 f4 f5 f6 f7 f8 f9 f10 f11 f12 print_screen scroll_lock pause backquote 1 2 3 4 5 6 7 8 9 0 dash equal backspace tab q w e r t y u i o p left_bracket right_bracket backslash caps_lock a s d f g h j k l semicolon apostrophe return left_shift z x c v b n m comma period forwardslash right_shift left_control left_windows left_alt space right_alt right_windows menu right_control up_arrow down_arrow left_arrow right_arrow insert home page_up delete end page_down pad_num_lock pad_divide pad_multiply pad_0 pad_1 pad_2 pad_3 pad_4 pad_5 pad_6 pad_7 pad_8 pad_9 pad_subtract pad_add pad_enter pad_decimal jpn_hwfw extra_1 extra_2 MouseButtonLeft MouseButtonRight MouseButtonMiddle MouseButtonX1 MouseButtonX2 MouseButtonWheelUp MouseButtonWheelDown");
    private static readonly Dictionary<uint, string> ActionNames = NativeNames(
        "jump switch_weapon context_primary melee_attack equipment throw_grenade fire_primary crouch scope_zoom groundpound switch_grenade_prev switch_grenade_next fire_secondary fire_tertiary vehicle_trick_primary vehicle_trick_secondary vehicle_vtol_lift vehicle_vtol_drop spartan_tracking context_secondary navpoint_signal start back lean_left lean_right night_vision accept cancel machinima_lower_weapon_toggle machinima_camera_enable_toggle machinima_camera_control_toggle machinima_camera_debug_toggle machinima_spartan_camera_toggle lift_editor drop_editor push_to_talk cinematic_skip fireteam regroup activate_minimap loadout_menu sprint skip_killcam mantis_fire_primary mantis_fire_secondary mantis_melee_attack mantis_crouch changeZoomLevel reload interact zoom_in zoom_out chat_global chat_team equip_grenade_0 equip_grenade_1 equip_grenade_2 equip_grenade_3 none move_forward move_back strafe_left strafe_right yaw_left yaw_right pitch_up pitch_down");

    private static Dictionary<uint, string> NativeNames(string names) =>
        names.Split(' ').ToDictionary(NameHash);

    private static bool HasAction(Node row, uint action) =>
        row.Field(7, 11).Items.Any(value => value.Number == action);
    private static List<Node> Keys(Node row) => row.Field(5, 11).Items;
    private static List<Node> Modifiers(Node row) => row.Field(4, 11).Items;
    private static Node? FindBinding(Node[] rows, uint action)
    {
        Node? first = null;
        foreach (var row in rows)
        {
            var index = row.Field(7, 11).Items.FindIndex(item => item.Number == action);
            if (index < 0) continue;
            if (row.Field(6, 11).Items[index].Number == AnyContext) return row;
            first ??= row;
        }
        return first;
    }

    private static string? DisplayKey(Node? row) => row is null ? null :
        string.Join("+", Keys(row).Select(key =>
            KeyNames.TryGetValue((uint)key.Number, out var name) ? name : throw Invalid()));

    private static Node[] Rows(Node bindings, uint map) =>
        bindings.Items.Where(row => row.Field(0, 5).Number == map).ToArray();

    // Forge's campaign scan registration supplies this binding only while the
    // physical key is unused by Gameplay. A persisted walking row takes precedence.
    private static Node? ScanFallback(Node bindings, Node[] gameplay)
    {
        if (gameplay.Any(row => HasAction(row, Scan))) return null;

        var source = Rows(bindings, Vehicle).Where(row => HasAction(row, Scan)).ToArray();
        if (source.Length != 1 || Keys(source[0]).Count != 1 ||
            source[0].Field(7, 11).Items.Count != 1 ||
            source[0].Field(6, 11).Items[0].Number != AnyContext)
            return null;

        var key = Keys(source[0])[0].Number;
        return gameplay.Any(row => Keys(row).Any(item => item.Number == key)) ? null : source[0];
    }

    internal static ForgeControlState ReadState(byte[] source, string revision)
    {
        var root = Parse(source);
        _ = Read(root);
        var bindings = root.Field(29, 11);
        var gameplay = Rows(bindings, Gameplay);
        return new(revision, DisplayKey(FindBinding(gameplay, Squad)),
            DisplayKey(FindBinding(gameplay, Scan) ?? ScanFallback(bindings, gameplay)));
    }

    internal static (byte[] Bytes, ForgeControlConflict[] Conflicts) Rebind(
        byte[] source, ForgeControlEdit edit, DateTimeOffset now)
    {
        var root = Parse(source);
        var snapshot = Read(root);
        var bindings = root.Field(29, 11);
        var gameplay = Rows(bindings, Gameplay);
        var squad = FindBinding(gameplay, Squad);
        var scan = FindBinding(gameplay, Scan);
        var squadKey = edit.SquadCommandKey ?? DisplayKey(squad);
        var scanKey = edit.SpartanScanKey ?? DisplayKey(scan ?? ScanFallback(bindings, gameplay));
        if (squadKey is not null && squadKey == scanKey)
            throw new CoreFailure("CONTROLS_DUPLICATE", "Both Gameplay actions would use the same keyboard binding.");

        var edits = new List<(Node? Row, uint Action, string Key)>(2);
        if (edit.SquadCommandKey is { } requestedSquad && requestedSquad != DisplayKey(squad))
            edits.Add((squad, Squad, requestedSquad));
        if (edit.SpartanScanKey is { } requestedScan && requestedScan != DisplayKey(scan))
            edits.Add((scan, Scan, requestedScan));
        if (edits.Count == 0)
            return (source, []);

        var replaced = new HashSet<Node>();
        var conflicts = new List<ForgeControlConflict>();
        foreach (var (target, _, key) in edits)
        {
            var hash = NameHash(key);
            foreach (var row in gameplay)
            {
                if (!ConflictsWithKey(row, hash) || (ReferenceEquals(row, target) &&
                    row.Field(7, 11).Items.Count == 1))
                    continue;

                var changedActions = edits.Where(item => ReferenceEquals(item.Row, row))
                    .Select(item => item.Action).ToArray();
                var remaining = row.Field(7, 11).Items.Where(item => !changedActions.Contains((uint)item.Number)).ToArray();
                if (remaining.Length == 0) continue;
                if (remaining.Any(item => item.Number == Reload))
                    throw new CoreFailure("CONTROLS_RELOAD_CONFLICT", "Requested key belongs to the Gameplay reload action.");

                foreach (var item in remaining)
                {
                    if (!ActionNames.TryGetValue((uint)item.Number, out var name))
                        throw Invalid();
                    conflicts.Add(new(key, name));
                }
                replaced.Add(row);
            }
        }

        if (conflicts.Count > 0 && !edit.Overwrite)
            return (source, conflicts.Distinct().ToArray());

        foreach (var grouping in edits.GroupBy(item => item.Row))
        {
            var row = grouping.Key;
            if (row is not null && grouping.Count() == 1 && row.Field(7, 11).Items.Count == 1 &&
                !replaced.Contains(row))
            {
                SetKey(row, NameHash(grouping.Single().Key));
                continue;
            }

            foreach (var (_, action, key) in grouping)
            {
                var actions = row?.Field(7, 11).Items;
                var index = actions?.FindIndex(item => item.Number == action) ?? -1;
                var context = row is null ? AnyContext : (uint)row.Field(6, 11).Items[index].Number;
                var hold = row is null ? 1UL : row.Field(1, 16).Number; // ZigZag(-1), native no hold delay.
                bindings.Items.Add(NewBinding(hold, NameHash(key), context, action));
                bindings.StructureChanged = true;

                if (row is not null && !replaced.Contains(row))
                {
                    actions!.RemoveAt(index);
                    row.Field(6, 11).Items.RemoveAt(index);
                    row.Field(6, 11).StructureChanged = true;
                    row.Field(7, 11).StructureChanged = true;
                    row.Field(3, 16).Replacement = VarUInt((ulong)actions.Count * 2);
                }
            }
            if (row is not null && row.Field(7, 11).Items.Count == 0)
            {
                bindings.Items.Remove(row);
                bindings.StructureChanged = true;
            }
        }

        foreach (var row in replaced)
        {
            bindings.Items.Remove(row);
            bindings.StructureChanged = true;
        }
        if (bindings.Items.Count > 928) throw Invalid();
        return (EncodeWithTimestamp(root, snapshot, now), []);
    }

    // Native conflict comparison treats modifier prefixes separately from the
    // last key of a chord (InputKeyboard RVA 0x871890).
    private static bool ConflictsWithKey(Node row, uint hash)
    {
        var keys = Keys(row);
        var modifiers = Modifiers(row);
        var count = keys.Count == 1 ? 1 : keys.Count - 1;
        for (var i = 0; i < count; i++)
            if (keys[i].Number == hash && modifiers[i].Number == 0)
                return true;
        return false;
    }

    private static void SetKey(Node row, uint key)
    {
        row.Field(2, 16).Replacement = [2];
        row.Field(4, 11).Replacement = [0x42, 0];
        row.Field(5, 11).Replacement = [0x45, .. VarUInt(key)];
    }

    private static Node NewBinding(ulong hold, uint key, uint context, uint action)
    {
        byte[] body = [
            0x05, .. VarUInt(Gameplay),
            0x30, .. VarUInt(hold),
            0x50, 2,
            0x70, 2,
            0x8b, 0x42, 0,
            0xab, 0x45, .. VarUInt(key),
            0xcb, 6, 0x45, .. VarUInt(context),
            0xcb, 7, 0x45, .. VarUInt(action),
            0
        ];
        return new Reader([.. VarUInt((ulong)body.Length), .. body]).Read(10);
    }

    private static byte[] EncodeWithTimestamp(Node root, ForgeControlSnapshot original, DateTimeOffset now)
    {
        if (DateTimeOffset.TryParse(original.ReconciledAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var previous)
            && now.ToUnixTimeMilliseconds() <= previous.ToUnixTimeMilliseconds())
            now = previous.AddMilliseconds(1);
        var date = Encoding.UTF8.GetBytes(now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        root.Field(10, 10).Field(0, 9).Replacement = [.. VarUInt((ulong)date.Length), .. date];
        return root.Encode();
    }

    internal static Node Parse(byte[] source)
    {
        if (source.Length is < 8 or > 1024 * 1024) throw Invalid();
        var reader = new Reader(source);
        var root = reader.Read(10);
        if (reader.Position != source.Length) throw Invalid();
        return root;
    }

    private static InvalidDataException Invalid() =>
        new("Forge ControlsComponent configuration unsupported or corrupt; file not modified.");

    private static byte[] VarUInt(ulong value)
    {
        var bytes = new List<byte>(10);
        do
        {
            var part = (byte)(value & 127);
            value >>= 7;
            bytes.Add((byte)(part | (value == 0 ? 0 : 128)));
        }
        while (value != 0);
        return bytes.ToArray();
    }

    internal sealed class Node
    {
        internal int Type, Element;
        internal ulong Number;
        internal byte[] Raw = [], Prefix = [], Suffix = [];
        internal byte[]? Replacement;
        internal bool StructureChanged;
        internal List<(int Id, byte[] Header, Node Value)> Fields = [];
        internal List<Node> Items = [];

        internal Node Field(int id, int type)
        {
            var fields = Fields.Where(field => field.Id == id && field.Value.Type == type).ToArray();
            return fields.Length == 1 ? fields[0].Value : throw Invalid();
        }

        private bool Changed => StructureChanged || Replacement is not null ||
            Fields.Any(entry => entry.Value.Changed) || Items.Any(item => item.Changed);

        internal byte[] Encode()
        {
            if (Replacement is not null) return Replacement;
            if (!Changed) return Raw;
            using var buffer = new MemoryStream();
            if (Type == 10)
            {
                foreach (var field in Fields) { buffer.Write(field.Header); buffer.Write(field.Value.Encode()); }
                buffer.Write(Suffix);
                var body = buffer.ToArray();
                return [.. VarUInt((ulong)body.Length), .. body];
            }
            if (StructureChanged && Type is 11 or 12)
            {
                buffer.WriteByte((byte)Element);
                buffer.Write(VarUInt((ulong)Items.Count));
            }
            else buffer.Write(Prefix);
            foreach (var item in Items) buffer.Write(item.Encode());
            return buffer.ToArray();
        }
    }

    private sealed class Reader(byte[] data)
    {
        internal int Position;
        private int nodes;

        private byte[] Take(int count)
        {
            if (count < 0 || count > data.Length - Position) throw Invalid();
            var result = data.AsSpan(Position, count).ToArray();
            Position += count;
            return result;
        }

        private ulong UInt()
        {
            ulong value = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                var part = Take(1)[0];
                if (shift == 63 && part > 1) throw Invalid();
                value |= (ulong)(part & 127) << shift;
                if (part < 128) return value;
            }
            throw Invalid();
        }

        internal Node Read(int type, int depth = 0)
        {
            if (++nodes > 30000 || depth > 32) throw Invalid();
            var start = Position;
            var node = new Node { Type = type };
            switch (type)
            {
                case 10:
                    var size = UInt();
                    if (size > (ulong)(data.Length - Position)) throw Invalid();
                    var end = Position + (int)size;
                    while (true)
                    {
                        var fieldStart = Position;
                        var header = Take(1)[0];
                        var fieldType = header & 31;
                        var id = header >> 5;
                        if (fieldType is 0 or 1) { node.Suffix = [header]; break; }
                        if (id == 6) id = Take(1)[0];
                        else if (id == 7) id = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
                        var rawHeader = data.AsSpan(fieldStart, Position - fieldStart).ToArray();
                        node.Fields.Add((id, rawHeader, Read(fieldType, depth + 1)));
                        if (Position >= end) throw Invalid();
                    }
                    if (Position != end) throw Invalid();
                    break;
                case 11: case 12:
                    var container = Take(1)[0];
                    node.Element = container & 31;
                    var count = container >> 5 == 0 ? UInt() : (ulong)((container >> 5) - 1);
                    if (count > 4096) throw Invalid();
                    node.Prefix = data.AsSpan(start, Position - start).ToArray();
                    for (ulong i = 0; i < count; i++) node.Items.Add(Read(node.Element, depth + 1));
                    break;
                case 13:
                    var key = Take(1)[0];
                    var value = Take(1)[0];
                    var pairs = UInt();
                    if (pairs > 4096) throw Invalid();
                    for (ulong i = 0; i < pairs; i++) { Read(key, depth + 1); Read(value, depth + 1); }
                    break;
                case 2: case 3: case 14: node.Number = Take(1)[0]; break;
                case 4: case 5: case 6: case 15: case 16: case 17: node.Number = UInt(); break;
                case 7: Take(4); break;
                case 8: Take(8); break;
                case 9: case 18:
                    var length = UInt();
                    if (length > 1024 * 1024) throw Invalid();
                    Take(checked((int)length * (type == 18 ? 2 : 1)));
                    break;
                default: throw Invalid();
            }
            node.Raw = data.AsSpan(start, Position - start).ToArray();
            return node;
        }
    }
}
