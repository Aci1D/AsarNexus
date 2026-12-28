using System.Buffers.Binary;
using System.Text.Json;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Storage;

public sealed class IndexCatalog : IDisposable
{
    private const int ApplicationId = WinSqliteDatabase.CatalogAppId;
    private const int SchemaVersion = WinSqliteDatabase.CatalogUserVersion;
    private readonly WinSqliteDatabase db;

    public IndexCatalog(CacheLocation cache, SourceDescriptor source)
    {
        var path = SafePaths.Child(cache.Root, "archive/converter/generated/catalog.sqlite");
        CheckSidecars(cache.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        db = WinSqliteDatabase.OpenReadWrite(path);
        try
        {
            try { db.EnsureHeader(ApplicationId, SchemaVersion, "CACHE_DATABASE_UNSUPPORTED"); }
            catch (WinSqliteException ex) when (ex.Code == "CACHE_DATABASE_UNSUPPORTED")
            { throw new CacheException("CACHE_DATABASE_UNSUPPORTED", "The cache database format is not supported. Choose another cache or update the launcher.", ex); }

            db.Execute("""
                CREATE TABLE IF NOT EXISTS Meta(Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Files(
                  Path TEXT PRIMARY KEY, Kind TEXT NOT NULL, Length INTEGER NOT NULL, Ticks INTEGER NOT NULL,
                  Digest TEXT NOT NULL, MetadataBytes INTEGER NOT NULL, Revision INTEGER NOT NULL, Header BLOB NOT NULL, Epoch TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Entries(
                  File TEXT NOT NULL REFERENCES Files(Path) ON DELETE CASCADE, Item INTEGER NOT NULL,
                  Name TEXT NOT NULL, Parent INTEGER NOT NULL, ResourceStart INTEGER NOT NULL, ResourceCount INTEGER NOT NULL,
                  BlockStart INTEGER NOT NULL, BlockCount INTEGER NOT NULL, DataOffset INTEGER NOT NULL,
                  StoredSize INTEGER NOT NULL, LogicalSize INTEGER NOT NULL, Flags INTEGER NOT NULL,
                  TagGroup TEXT NOT NULL, TagId TEXT NOT NULL, AssetId TEXT NOT NULL, AssetChecksum TEXT NOT NULL,
                  PayloadState TEXT NOT NULL, Raw BLOB NOT NULL,
                  PRIMARY KEY(File,Item));
                CREATE INDEX IF NOT EXISTS AssetIdentity ON Entries(TagGroup,TagId,AssetId,AssetChecksum);
                CREATE TABLE IF NOT EXISTS Blocks(
                  File TEXT NOT NULL REFERENCES Files(Path) ON DELETE CASCADE, Item INTEGER NOT NULL,
                  StoredOffset INTEGER NOT NULL, StoredSize INTEGER NOT NULL, LogicalOffset INTEGER NOT NULL,
                  LogicalSize INTEGER NOT NULL, Flags INTEGER NOT NULL, Raw BLOB NOT NULL, PRIMARY KEY(File,Item));
                CREATE TABLE IF NOT EXISTS Resources(
                  File TEXT NOT NULL REFERENCES Files(Path) ON DELETE CASCADE, Item INTEGER NOT NULL, Target INTEGER NOT NULL, PRIMARY KEY(File,Item));
                CREATE TABLE IF NOT EXISTS AudioEntries(
                  File TEXT NOT NULL REFERENCES Files(Path) ON DELETE CASCADE, Kind TEXT NOT NULL, Id TEXT NOT NULL,
                  Language INTEGER NOT NULL, BlockSize INTEGER NOT NULL, Offset INTEGER NOT NULL, Length INTEGER NOT NULL,
                  PRIMARY KEY(File,Kind,Id,Language));
                """);
            var owner = Get("cache-id");
            if (owner is not null && owner != cache.Id)
                throw new CacheException("CACHE_ID_MISMATCH", "The index does not belong to this cache folder.");
            var identity = Get("source-identity");
            if (identity is not null && identity != source.Identity)
                throw new CacheException("CACHE_SOURCE_MISMATCH", "This cache belongs to another dump version. Choose a new cache folder.");
            Set("cache-id", cache.Id);
            Set("source-identity", source.Identity);
        }
        catch { db.Dispose(); throw; }
    }

    public static IndexSummary? ReadSummary(string root)
    {
        var path = SafePaths.Child(root, "archive/converter/generated/catalog.sqlite");
        if (!File.Exists(path)) return null;
        CheckSidecars(root);
        using var connection = WinSqliteDatabase.OpenReadOnly(path);
        try { connection.EnsureHeader(ApplicationId, SchemaVersion, "CACHE_DATABASE_UNSUPPORTED"); }
        catch (WinSqliteException ex) when (ex.Code == "CACHE_DATABASE_UNSUPPORTED")
        { throw new CacheException("CACHE_DATABASE_UNSUPPORTED", "This database is not a supported launcher index.", ex); }

        var json = connection.ExecuteScalarString("SELECT Value FROM Meta WHERE Key='summary';");
        return json is not null ? JsonSerializer.Deserialize(json, ConverterJsonContext.Default.IndexSummary) : null;
    }

    private static void CheckSidecars(string root)
    {
        foreach (var name in new[] { "archive/converter/generated/catalog.sqlite-wal", "archive/converter/generated/catalog.sqlite-shm", "archive/converter/generated/catalog.sqlite-journal" })
            SafePaths.Child(root, name);
    }

    public void SaveSummary(IndexSummary summary) =>
        Set("summary", JsonSerializer.Serialize(summary, ConverterJsonContext.Default.IndexSummary));

    public IndexSummary Summary(SourceDescriptor source, string state) => new(state, source.Root, source.PackageVersion,
        checked((int)db.ExecuteScalarInt64("SELECT count(*) FROM Files;")),
        checked((int)db.ExecuteScalarInt64("SELECT count(*) FROM Files WHERE Kind='Module';")),
        db.ExecuteScalarInt64("SELECT count(*) FROM Entries;"),
        db.ExecuteScalarInt64("SELECT count(*) FROM Blocks;"),
        db.ExecuteScalarInt64("SELECT count(*) FROM AudioEntries;"),
        db.ExecuteScalarInt64("SELECT coalesce(sum(Length),0) FROM Files;"),
        db.ExecuteScalarInt64("SELECT coalesce(sum(MetadataBytes),0) FROM Files;"),
        state == "Indexed" ? DateTimeOffset.UtcNow.ToString("O") : null,
        db.ExecuteScalarInt64("SELECT count(*) FROM Entries WHERE PayloadState='Unresolved';"));

    public bool Store(string path, FileMetadata metadata, string epoch, CancellationToken cancellation)
    {
        var same = false;
        using (var prior = db.Prepare("SELECT Kind,Length,Digest FROM Files WHERE Path=$p;"))
        {
            prior.BindText("$p", path);
            same = prior.Step() && prior.GetString(0) == metadata.Kind && prior.GetInt64(1) == metadata.FileLength && prior.GetString(2) == metadata.Digest;
        }
        if (same)
        {
            using var update = db.Prepare("UPDATE Files SET Epoch=$e,Ticks=$t WHERE Path=$p;");
            update.BindText("$e", epoch);
            update.BindInt64("$t", metadata.Ticks);
            update.BindText("$p", path);
            update.ExecuteNonQuery();
            return true;
        }

        using var tx = db.BeginTransaction();
        using (var remove = db.Prepare("DELETE FROM Files WHERE Path=$p;"))
        {
            remove.BindText("$p", path);
            remove.ExecuteNonQuery();
        }
        using (var file = db.Prepare("INSERT INTO Files VALUES($p,$k,$l,$t,$d,$m,$r,$h,$e);"))
        {
            file.BindText("$p", path);
            file.BindText("$k", metadata.Kind);
            file.BindInt64("$l", metadata.FileLength);
            file.BindInt64("$t", metadata.Ticks);
            file.BindText("$d", metadata.Digest);
            file.BindInt32("$m", metadata.TableBytes);
            file.BindInt32("$r", metadata.Revision);
            file.BindBlob("$h", metadata.Header);
            file.BindText("$e", epoch);
            file.ExecuteNonQuery();
        }

        if (metadata.Kind == "Module")
        {
            using var entries = db.Prepare("INSERT INTO Entries VALUES($f,$i,$n,$p,$rs,$rc,$bs,$bc,$o,$s,$l,$flags,$g,$t,$a,$c,$state,$raw);");
            for (var i = 0; i < metadata.ItemCount; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var e = metadata.Entry(i);
                var sectionSize = (long)BinaryPrimitives.ReadUInt32LittleEndian(e.Raw.AsSpan(68)) +
                    BinaryPrimitives.ReadUInt32LittleEndian(e.Raw.AsSpan(72)) + BinaryPrimitives.ReadUInt32LittleEndian(e.Raw.AsSpan(76));
                var logicalLimit = e.LogicalSize > 0 ? e.LogicalSize : sectionSize;
                var payloadState = "Unverified";
                for (var j = 0; j < e.BlockCount; j++)
                {
                    var block = metadata.Block(e.BlockIndex + j);
                    var physicalSize = block.Flags == 0 ? block.LogicalSize : block.StoredSize;
                    if (logicalLimit > 0 && (block.LogicalOffset > logicalLimit || block.LogicalSize > logicalLimit - block.LogicalOffset))
                        throw new CacheException("METADATA_INVALID", $"Entry {i} contains an out-of-range logical block.");
                    if (e.DataOffset < 0 || block.StoredOffset > metadata.FileLength - metadata.TableBytes - e.DataOffset ||
                        physicalSize > metadata.FileLength - metadata.TableBytes - e.DataOffset - block.StoredOffset)
                    {
                        if (e.StoredSize != 0 || e.LogicalSize != 0)
                            throw new CacheException("METADATA_INVALID", $"Entry {i} points outside the module payload area.");
                        payloadState = "Unresolved";
                    }
                }
                entries.BindText(1, path);
                entries.BindInt32(2, i);
                entries.BindText(3, e.Name);
                entries.BindInt32(4, e.Parent);
                entries.BindInt32(5, e.ResourceIndex);
                entries.BindInt32(6, e.ResourceCount);
                entries.BindInt32(7, e.BlockIndex);
                entries.BindInt32(8, e.BlockCount);
                entries.BindInt64(9, e.DataOffset);
                entries.BindInt64(10, e.StoredSize);
                entries.BindInt64(11, e.LogicalSize);
                entries.BindInt32(12, e.Flags);
                entries.BindText(13, e.Group);
                entries.BindText(14, e.TagId);
                entries.BindText(15, e.AssetId);
                entries.BindText(16, e.Checksum);
                entries.BindText(17, payloadState);
                entries.BindBlob(18, e.Raw);
                entries.ExecuteNonQuery();
            }

            using var blocks = db.Prepare("INSERT INTO Blocks VALUES($f,$i,$o,$s,$lo,$ls,$flags,$r);");
            for (var i = 0; i < metadata.BlockCount; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var b = metadata.Block(i);
                blocks.BindText(1, path);
                blocks.BindInt32(2, i);
                blocks.BindInt64(3, b.StoredOffset);
                blocks.BindInt64(4, b.StoredSize);
                blocks.BindInt64(5, b.LogicalOffset);
                blocks.BindInt64(6, b.LogicalSize);
                blocks.BindInt32(7, b.Flags);
                blocks.BindBlob(8, b.Raw);
                blocks.ExecuteNonQuery();
            }

            using var resources = db.Prepare("INSERT INTO Resources VALUES($f,$i,$t);");
            for (var i = 0; i < metadata.ResourceCount; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                resources.BindText(1, path);
                resources.BindInt32(2, i);
                resources.BindInt32(3, metadata.Resource(i));
                resources.ExecuteNonQuery();
            }
        }
        else if (metadata.Kind == "Audio")
        {
            using var audio = db.Prepare("INSERT INTO AudioEntries VALUES($f,$k,$id,$l,$b,$o,$s);");
            foreach (var entry in metadata.AudioEntries())
            {
                cancellation.ThrowIfCancellationRequested();
                audio.BindText(1, path);
                audio.BindText(2, entry.Kind);
                audio.BindText(3, entry.Id);
                audio.BindInt64(4, entry.Language);
                audio.BindInt64(5, entry.BlockSize);
                audio.BindInt64(6, entry.Offset);
                audio.BindInt64(7, entry.Length);
                audio.ExecuteNonQuery();
            }
        }

        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return false;
    }

    public void RemoveAbsent(string epoch)
    {
        using var stmt = db.Prepare("DELETE FROM Files WHERE Epoch<>$e;");
        stmt.BindText("$e", epoch);
        stmt.ExecuteNonQuery();
    }

    private string? Get(string key)
    {
        using var stmt = db.Prepare("SELECT Value FROM Meta WHERE Key=$k;");
        stmt.BindText("$k", key);
        return stmt.Step() ? stmt.GetStringOrNull(0) : null;
    }

    private void Set(string key, string value)
    {
        using var stmt = db.Prepare("INSERT INTO Meta VALUES($k,$v) ON CONFLICT(Key) DO UPDATE SET Value=$v;");
        stmt.BindText("$k", key);
        stmt.BindText("$v", value);
        stmt.ExecuteNonQuery();
    }

    public void Dispose() => db.Dispose();
}
