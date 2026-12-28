using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Forge;

public sealed record SavedForgeSummary(string CacheId, ForgeSummary Summary);

internal sealed class ForgeCatalog : IDisposable
{
    private readonly WinSqliteDatabase db;

    public ForgeCatalog(CacheLocation cache)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            SafePaths.Child(cache.Root, "archive/converter/generated/forge.sqlite" + suffix);
        var path = SafePaths.Child(cache.Root, "archive/converter/generated/forge.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        db = WinSqliteDatabase.OpenReadWrite(path);
        try
        {
            try { db.EnsureHeader(WinSqliteDatabase.ForgeAppId, WinSqliteDatabase.ForgeUserVersion, "CACHE_DATABASE_UNSUPPORTED"); }
            catch (WinSqliteException ex) when (ex.Code == "CACHE_DATABASE_UNSUPPORTED")
            { throw new CacheException("CACHE_DATABASE_UNSUPPORTED", "The Forge catalog format is not supported. Choose another cache or update the launcher.", ex); }

            db.Execute("""
                CREATE TABLE IF NOT EXISTS Owner(Id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Modules(Package TEXT, Path TEXT, Digest TEXT, Length INTEGER, Tables BLOB NOT NULL, PRIMARY KEY(Package,Path,Digest,Length));
                CREATE TABLE IF NOT EXISTS Entries(Package TEXT, Path TEXT, Digest TEXT, Length INTEGER, Item INTEGER, Name TEXT, TagGroup TEXT, TagId TEXT, AssetId TEXT, Checksum TEXT, StoredSize INTEGER, PRIMARY KEY(Package,Path,Digest,Length,Item));
                CREATE INDEX IF NOT EXISTS NativeIdentity ON Entries(Package,TagGroup,TagId,AssetId);
                """);
            var owner = db.ExecuteScalarString("SELECT Id FROM Owner;");
            if (owner is null)
            {
                using var insertOwner = db.Prepare("INSERT INTO Owner VALUES($id);");
                insertOwner.BindText("$id", cache.Id);
                insertOwner.ExecuteNonQuery();
            }
            else if (owner != cache.Id)
            {
                throw new CacheException("FORGE_CATALOG_OWNER", "This Forge catalog belongs to another cache.");
            }
        }
        catch { db.Dispose(); throw; }
    }

    public bool Checkpoint(string package, string path, FileMetadata metadata, CancellationToken cancellation)
    {
        byte[]? saved = null;
        using (var query = db.Prepare("SELECT Tables FROM Modules WHERE Package=$p AND Path=$f AND Digest=$d AND Length=$l;"))
        {
            query.BindText("$p", package);
            query.BindText("$f", path);
            query.BindText("$d", metadata.Digest);
            query.BindInt64("$l", metadata.FileLength);
            if (query.Step()) saved = query.GetBlobOrNull(0);
        }
        if (saved is not null)
        {
            if (Convert.ToHexString(SHA256.HashData(saved)) != metadata.Digest)
                throw new CacheException("FORGE_CATALOG_DAMAGED", "Saved Forge tables were modified. Choose a new cache and keep this one for diagnosis.");
            return true;
        }

        // Two distinct prepared statements inside one transaction so no leftover $bytes binding can leak.
        using var transaction = db.BeginTransaction();
        using (var insertModule = db.Prepare("INSERT INTO Modules VALUES($p,$f,$d,$l,$bytes);"))
        {
            insertModule.BindText("$p", package);
            insertModule.BindText("$f", path);
            insertModule.BindText("$d", metadata.Digest);
            insertModule.BindInt64("$l", metadata.FileLength);
            insertModule.BindBlob("$bytes", metadata.Tables);
            insertModule.ExecuteNonQuery();
        }
        using (var insertEntry = db.Prepare("INSERT INTO Entries VALUES($p,$f,$d,$l,$i,$n,$g,$t,$a,$s,$z);"))
        {
            for (var i = 0; i < metadata.ItemCount; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var entry = metadata.Entry(i);
                insertEntry.BindText(1, package);
                insertEntry.BindText(2, path);
                insertEntry.BindText(3, metadata.Digest);
                insertEntry.BindInt64(4, metadata.FileLength);
                insertEntry.BindInt32(5, i);
                insertEntry.BindText(6, entry.Name);
                insertEntry.BindText(7, entry.Group);
                insertEntry.BindText(8, entry.TagId);
                insertEntry.BindText(9, entry.AssetId);
                insertEntry.BindText(10, entry.Checksum);
                insertEntry.BindInt64(11, entry.StoredSize);
                insertEntry.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return false;
    }

    public void Dispose() => db.Dispose();
}

public static class ForgeReportStore
{
    internal static ForgeSummary Publish(CacheLocation cache, ForgeReport report, int reused, CancellationToken cancellation)
    {
        Directory.CreateDirectory(SafePaths.Child(cache.Root, "forge"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(report, ConverterJsonContext.Default.ForgeReport);
        var id = Convert.ToHexString(SHA256.HashData(bytes));
        var relative = "forge/" + id.ToLowerInvariant() + ".json";
        Write(cache.Root, relative, bytes);
        cancellation.ThrowIfCancellationRequested();
        var matches = report.MissingReferences.Count(x => x.Candidates.Length > 0);
        var summary = new ForgeSummary(id, relative, report.PackageFullName, report.PlanId, report.CatalogId, report.Modules.Length,
            report.Modules.Sum(x => x.Tags), report.Modules.Sum(x => (long)x.TableBytes), report.MissingReferences.Length, matches,
            report.MissingReferences.Length - matches, reused, report.Probe, report.ReaderMode,
            report.MissingReferences.Count(x => x.Candidates.Length == 0 && x.DifferentAssetIds?.Length > 0));
        Write(cache.Root, "forge-summary.json",
            JsonSerializer.SerializeToUtf8Bytes(new SavedForgeSummary(cache.Id, summary), ConverterJsonContext.Default.SavedForgeSummary));
        return summary;
    }

    public static ForgeSummary? Read(CacheLocation cache, string package, string planId)
    {
        var path = SafePaths.Child(cache.Root, "forge-summary.json");
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 16384) throw new InvalidDataException("Forge summary is too large.");
        var saved = JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.SavedForgeSummary);
        var summary = saved?.Summary;
        if (saved?.CacheId != cache.Id || summary is null || summary.PackageFullName != package || summary.PlanId != planId) return null;
        if (summary.ReportId.Length != 64 || summary.ReportId.Any(x => !Uri.IsHexDigit(x)) || summary.RelativePath != "forge/" + summary.ReportId.ToLowerInvariant() + ".json")
            throw new InvalidDataException("Forge report path is invalid.");
        using var report = File.OpenRead(SafePaths.Child(cache.Root, summary.RelativePath));
        if (report.Length > 128L * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(report)) != summary.ReportId)
            throw new CacheException("FORGE_REPORT_DAMAGED", "The saved Forge report was changed. Prepare Forge data again.");
        report.Position = 0;
        var content = JsonSerializer.Deserialize(report, ConverterJsonContext.Default.ForgeReport);
        if (content is null || content.Format != 1 || (content.Rules != ForgePreparation.Rules && content.Rules != "forge-global-candidates-1") || content.CacheId != cache.Id ||
            content.PlanId != planId || content.PackageFullName != package || content.CatalogId != summary.CatalogId)
            throw new CacheException("FORGE_REPORT_DAMAGED", "The saved Forge report does not match this plan and package. Prepare Forge data again.");
        var matches = content.MissingReferences.Count(x => x.Candidates.Length > 0);
        return summary with
        {
            Modules = content.Modules.Length,
            Tags = content.Modules.Sum(x => x.Tags),
            TableBytes = content.Modules.Sum(x => (long)x.TableBytes),
            MissingIdentities = content.MissingReferences.Length,
            NativeMatches = matches,
            Unmatched = content.MissingReferences.Length - matches,
            Probe = content.Probe,
            ReaderMode = content.ReaderMode,
            DifferentAssetIds = content.MissingReferences.Count(x => x.Candidates.Length == 0 && x.DifferentAssetIds?.Length > 0)
        };
    }

    private static void Write(string root, string relative, byte[] bytes)
    {
        var target = SafePaths.Child(root, relative);
        if (CacheFileReuse.Matches(target, bytes)) return;
        var temporary = SafePaths.Child(root, "forge/work-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
