using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

/// <summary>
/// Offline transactional editor for Save/ControlsComponent.gs inside solo Forge WGS.
/// Updates only gamedata, the 56-byte metadata header (timestamps + length), and the matching
/// containers.index entry (timestamp + total size), preserving all cloud ETag and sync flags.
/// Campaign containers and co-op TMS slots 5..9 never enter the write set.
/// </summary>
public sealed class ForgeControlStore
{
    public const string ControlsContainerName = "Save/ControlsComponent.gs";
    private readonly IGameProcessGate game;
    private readonly string? lockDirectory;
    private sealed record Container(string Profile, string Index, byte[] IndexBytes, int Tail, string Directory, byte Version);

    /// <summary>Optional fault-injection hook invoked right before replacing each target file.</summary>
    internal Action<string>? BeforeCommitForTest { get; set; }

    /// <summary>
    /// Test-only switch to simulate abrupt process crash mid-commit, leaving transaction.json
    /// in Prepared so startup recovery via RecoverPending or Repair can be verified deterministically.
    /// </summary>
    internal bool SkipInlineRollbackForTest { get; set; }

    public ForgeControlStore(IGameProcessGate? gameProcessGate = null, string? lockDirectory = null)
    {
        game = gameProcessGate ?? new Win32ForgeProcessGate();
        this.lockDirectory = string.IsNullOrWhiteSpace(lockDirectory) ? null : Paths.Absolute(lockDirectory);
    }

    public static ForgeControlSnapshot ReadProfile(string wgsRoot)
    {
        var root = WgsLocator.ResolveSavePath(wgsRoot);
        var (_, blobPath, _) = LocateControlsContainer(root);
        return ForgeControlProfile.Read(File.ReadAllBytes(blobPath));
    }

    public static bool HasPendingTransaction(string backupRoot)
    {
        var root = Paths.Absolute(backupRoot);
        if (!Directory.Exists(root)) return false;
        foreach (var path in Directory.EnumerateFiles(root, "transaction.json", SearchOption.AllDirectories))
            if (ReadJournal(path).State == "Prepared") return true;
        return false;
    }

    public ForgeControlState ReadControls(string wgsRoot, string backupRoot)
    {
        var root = WgsLocator.ResolveSavePath(wgsRoot);
        var backup = Paths.Absolute(backupRoot);
        Paths.Separate(root, backup);
        using var lease = AcquireLock(backup);
        if (HasPendingTransaction(backup))
        {
            game.EnsureForgeClosed();
            RecoverUnlocked(root, backup);
        }

        var (container, blob, metadata) = LocateControlsContainer(root);
        var descriptor = Path.Combine(container.Directory, "container." + container.Version);
        var descriptorBytes = File.ReadAllBytes(descriptor);
        var bytes = File.ReadAllBytes(blob);
        ValidateLengths(container, bytes, File.ReadAllBytes(metadata));
        if (!File.ReadAllBytes(container.Index).AsSpan().SequenceEqual(container.IndexBytes) ||
            !File.ReadAllBytes(descriptor).AsSpan().SequenceEqual(descriptorBytes) ||
            !File.ReadAllBytes(blob).AsSpan().SequenceEqual(bytes))
            throw new CoreFailure("SAVE_CHANGED", "Forge controls changed during read.");

        return ForgeControlProfile.ReadState(bytes, Revision(container, descriptorBytes, bytes)) with
        {
            ForgeRunning = game.IsForgeRunning(),
        };
    }

    public ForgeControlWriteSummary Apply(string wgsRoot, string backupRoot, ForgeControlEdit edit, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if ((edit.SquadCommandKey is not null && !ForgeControlValidation.IsSupportedKey(edit.SquadCommandKey)) ||
            (edit.SpartanScanKey is not null && !ForgeControlValidation.IsSupportedKey(edit.SpartanScanKey)))
            throw new CoreFailure("CONTROLS_KEY_INVALID", "Only single letters and digits can be assigned.");
        return ApplyCore(wgsRoot, backupRoot, edit, nowUtc ?? DateTimeOffset.UtcNow);
    }

    // Explicit legacy recovery only. Ordinary rebinding never changes Reload.
    public ForgeControlWriteSummary Repair(string wgsRoot, string backupRoot, DateTimeOffset? nowUtc = null) =>
        ApplyCore(wgsRoot, backupRoot, null, nowUtc ?? DateTimeOffset.UtcNow);

    public int RecoverPending(string wgsRoot, string backupRoot)
    {
        var root = WgsLocator.ResolveSavePath(wgsRoot);
        var backup = Paths.Absolute(backupRoot);
        Paths.Separate(root, backup);
        if (!Directory.Exists(backup)) return 0;

        using var lease = AcquireLock(backup);
        game.EnsureForgeClosed();
        return RecoverUnlocked(root, backup);
    }

    private ForgeControlWriteSummary ApplyCore(string wgsRoot, string backupRoot, ForgeControlEdit? edit, DateTimeOffset now)
    {
        game.EnsureForgeClosed();

        var root = WgsLocator.ResolveSavePath(wgsRoot);
        var backup = Paths.Absolute(backupRoot);
        Paths.Separate(root, backup);

        using var lease = AcquireLock(backup);
        game.EnsureForgeClosed();

        if (HasPendingTransaction(backup))
            RecoverUnlocked(root, backup);

        var (container, blob, metadata) = LocateControlsContainer(root);
        var descriptor = Path.Combine(container.Directory, "container." + container.Version);
        var descriptorBytes = File.ReadAllBytes(descriptor);
        var original = File.ReadAllBytes(blob);
        var meta = File.ReadAllBytes(metadata);
        ValidateLengths(container, original, meta);

        var before = Hash(original);
        var revision = Revision(container, descriptorBytes, original);
        var conflicts = Array.Empty<ForgeControlConflict>();
        byte[] updated;
        if (edit is null)
        {
            updated = ForgeControlProfile.RepairPreviousReloadWrite(original, now);
        }
        else
        {
            if (!string.Equals(edit.Revision, revision, StringComparison.Ordinal))
                throw new CoreFailure("SAVE_CHANGED", "Forge controls changed after the last read.");
            (updated, conflicts) = ForgeControlProfile.Rebind(original, edit, now);
        }

        if (original.AsSpan().SequenceEqual(updated))
            return new(container.Profile, blob, string.Empty, false, before, before,
                ForgeControlProfile.ReadState(original, revision), conflicts);

        // Preserve bytes 16..47 in metadata and all cloud ETag / sync bits in containers.index.
        var updatedMeta = (byte[])meta.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(updatedMeta.AsSpan(0), now.ToFileTime());
        BinaryPrimitives.WriteInt64LittleEndian(updatedMeta.AsSpan(8), now.ToFileTime());
        BinaryPrimitives.WriteUInt64LittleEndian(updatedMeta.AsSpan(48), (ulong)updated.Length);

        var updatedIndex = (byte[])container.IndexBytes.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(updatedIndex.AsSpan(container.Tail + 21), now.ToFileTime());
        BinaryPrimitives.WriteUInt64LittleEndian(updatedIndex.AsSpan(container.Tail + 37), (ulong)(updated.Length + meta.Length));

        var txDir = Path.Combine(backup, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(txDir);

        var updates = new[]
        {
            (Path: blob, Before: original, After: updated),
            (Path: metadata, Before: meta, After: updatedMeta),
            (Path: container.Index, Before: container.IndexBytes, After: updatedIndex),
        };

        var records = new List<ControlPendingFile>(updates.Length);
        for (var i = 0; i < updates.Length; i++)
        {
            var file = updates[i];
            var copy = Path.Combine(txDir, i + ".bin");
            WriteNew(copy, file.Before);
            records.Add(new(file.Path, copy, Hash(file.Before), Hash(file.After)));
        }

        File.Copy(descriptor, Path.Combine(txDir, "container.bin"));
        var journalPath = Path.Combine(txDir, "transaction.json");
        var preparedJournal = new ControlTransactionJournal("Prepared", records.ToArray());
        Paths.AtomicJson(journalPath, preparedJournal, SavesJsonContext.Default.ControlTransactionJournal);

        ForgeControlState state;
        try
        {
            game.EnsureForgeClosed();
            if (!File.ReadAllBytes(descriptor).AsSpan().SequenceEqual(descriptorBytes))
                throw new CoreFailure("SAVE_CHANGED", "WGS container changed before the edit.");

            // Publish gamedata and metadata before publishing containers.index.
            foreach (var file in updates)
            {
                game.EnsureForgeClosed();
                if (!File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(file.Before))
                    throw new CoreFailure("SAVE_CHANGED", "Forge settings changed during the edit.");
                BeforeCommitForTest?.Invoke(file.Path);
                Replace(file.Path, file.After);
                if (!File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(file.After))
                    throw new IOException("Forge control configuration verification failed after write.");
            }

            game.EnsureForgeClosed();
            var readback = File.ReadAllBytes(blob);
            state = ForgeControlProfile.ReadState(readback, Revision(container, descriptorBytes, readback));
            Paths.AtomicJson(journalPath, new ControlTransactionJournal("Committed", records.ToArray()), SavesJsonContext.Default.ControlTransactionJournal);
        }
        catch
        {
            if (SkipInlineRollbackForTest) throw;
            Rollback(journalPath, preparedJournal);
            Directory.Delete(txDir, recursive: true);
            throw;
        }

        Directory.Delete(txDir, recursive: true);
        return new(container.Profile, blob, string.Empty, true, Hash(updated), before, state);
    }

    private int RecoverUnlocked(string root, string backupRoot)
    {
        if (!Directory.Exists(backupRoot)) return 0;
        var recovered = 0;
        foreach (var path in Directory.EnumerateFiles(backupRoot, "transaction.json", SearchOption.AllDirectories).ToArray())
        {
            var journal = ReadJournal(path);
            var txDir = Path.GetDirectoryName(path)!;
            if (journal.State == "Prepared")
            {
                if (journal.Files.Length != 3 || journal.Files.Any(file =>
                    !Paths.Contains(root, Paths.Absolute(file.Path)) ||
                    !Paths.Contains(txDir, Paths.Absolute(file.Backup))))
                    throw Invalid();
                Rollback(path, journal);
                Directory.Delete(txDir, recursive: true);
                recovered++;
            }
            else if (journal.State is "Committed" or "RolledBack") Directory.Delete(txDir, recursive: true);
            else throw Invalid();
        }
        foreach (var dir in Directory.EnumerateDirectories(backupRoot).ToArray())
        {
            var name = Path.GetFileName(dir);
            if (Guid.TryParseExact(name, "N", out _) && !File.Exists(Path.Combine(dir, "transaction.json")))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        return recovered;
    }

    private void Rollback(string journalPath, ControlTransactionJournal journal)
    {
        game.EnsureForgeClosed();
        foreach (var file in journal.Files)
        {
            var before = File.ReadAllBytes(file.Backup);
            var current = Hash(File.ReadAllBytes(file.Path));
            if (Hash(before) != file.Before || (current != file.Before && current != file.After))
                throw new IOException("Forge settings were modified by another program; automatic rollback not possible. Original backup: " + Path.GetDirectoryName(journalPath));
            if (current != file.Before) Replace(file.Path, before);
        }
        Paths.AtomicJson(journalPath, journal with { State = "RolledBack" }, SavesJsonContext.Default.ControlTransactionJournal);
    }

    private FileStream AcquireLock(string backupRoot)
    {
        var lockRoot = lockDirectory ?? backupRoot;
        Directory.CreateDirectory(lockRoot);
        Directory.CreateDirectory(backupRoot);
        try { return new(Paths.Child(lockRoot, "save.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new CoreFailure("SAVE_BUSY", "Another save or control operation holds the archive lock.", error); }
    }

    private static ControlTransactionJournal ReadJournal(string path)
    {
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), SavesJsonContext.Default.ControlTransactionJournal) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    private static (Container Container, string BlobPath, string MetadataPath) LocateControlsContainer(string root)
    {
        var containers = Directory.EnumerateDirectories(root)
            .Where(path => WgsLocator.IsProfileDirectoryName(Path.GetFileName(path)))
            .SelectMany(ReadIndex)
            .ToArray();
        if (containers.Length == 0)
            throw new CoreFailure("CONTROLS_NOT_FOUND", "The WGS root has no ControlsComponent container.");
        if (containers.Length != 1)
            throw new CoreFailure("CONTROLS_AMBIGUOUS", "The WGS root has multiple ControlsComponent containers.");

        var container = containers[0];
        var descriptor = Path.Combine(container.Directory, "container." + container.Version);
        var descriptorBytes = File.ReadAllBytes(descriptor);
        if (descriptorBytes.Length is < 8 or > 65536 || U32(descriptorBytes, 0) != 4) throw Invalid();

        var count = U32(descriptorBytes, 4);
        if (count != 2 || descriptorBytes.Length != 8 + count * 160) throw Invalid();

        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var offset = 8 + i * 160;
            var name = Encoding.Unicode.GetString(descriptorBytes, offset, 128).TrimEnd('\0');
            var cloud = new Guid(descriptorBytes.AsSpan(offset + 128, 16));
            var local = new Guid(descriptorBytes.AsSpan(offset + 144, 16));
            // Refuse unresolved cloud/local sync conflicts rather than picking a side.
            if (cloud != local || !blobs.TryAdd(name, Path.Combine(container.Directory, local.ToString("N").ToUpperInvariant())))
                throw Invalid();
        }
        if (!blobs.TryGetValue("gamedata", out var blob) || !blobs.TryGetValue("metadata", out var metadata)) throw Invalid();
        return (container, blob, metadata);
    }

    private static IEnumerable<Container> ReadIndex(string profile)
    {
        var path = Path.Combine(profile, "containers.index");
        if (!File.Exists(path)) return [];
        var data = File.ReadAllBytes(path);
        if (data.Length is < 32 or > 1024 * 1024) throw Invalid();

        var offset = 0;
        uint Integer() { var value = U32(data, offset); offset = checked(offset + 4); return value; }
        string Text()
        {
            var length = Integer();
            if (length > 32768 || length * 2 > data.Length - offset) throw Invalid();
            var value = Encoding.Unicode.GetString(data, offset, (int)length * 2);
            offset += (int)length * 2;
            return value;
        }

        if (Integer() != 14) throw Invalid();
        var count = Integer();
        if (count > 4096) throw Invalid();
        _ = Integer(); _ = Text(); offset = checked(offset + 8);
        _ = Integer(); _ = Text(); offset = checked(offset + 8);

        var found = new List<Container>();
        for (var i = 0; i < count; i++)
        {
            var name = Text(); _ = Text(); _ = Text();
            if (offset + 45 > data.Length) throw Invalid();
            if (name == ControlsContainerName)
            {
                if (U32(data, offset + 1) != 1)
                    throw new CoreFailure("SAVE_BUSY", "WGS control configuration has a sync in progress.");
                var id = new Guid(data.AsSpan(offset + 5, 16)).ToString("N").ToUpperInvariant();
                found.Add(new(Path.GetFileName(profile), path, data, offset, Path.Combine(profile, id), data[offset]));
            }
            offset += 45;
        }
        if (offset != data.Length) throw Invalid();
        return found;
    }

    private static void ValidateLengths(Container container, byte[] data, byte[] meta)
    {
        if (meta.Length != 56 || U64(meta, 48) != (ulong)data.Length ||
            U64(container.IndexBytes, container.Tail + 37) != (ulong)(data.Length + meta.Length))
            throw Invalid();
    }

    private static string Revision(Container container, byte[] descriptor, byte[] data) =>
        $"{container.Profile}:{Hash(descriptor)}:{Hash(data)}";

    private static uint U32(byte[] data, int offset) =>
        offset >= 0 && offset <= data.Length - 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) : throw Invalid();

    private static ulong U64(byte[] data, int offset) =>
        offset >= 0 && offset <= data.Length - 8 ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset)) : throw Invalid();

    private static InvalidDataException Invalid() =>
        new("Forge WGS control configuration index or metadata format unsupported; settings not modified.");

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static void WriteNew(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(true);
    }

    private static void Replace(string path, byte[] bytes)
    {
        var temporary = path + ".asarnexus-" + Guid.NewGuid().ToString("N");
        try { WriteNew(temporary, bytes); File.Move(temporary, path, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
