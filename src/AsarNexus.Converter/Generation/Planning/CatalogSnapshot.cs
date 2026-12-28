using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Planning;

internal sealed record CatalogTag(string File, int Item, string Name, AssetReference Identity, string Checksum);

internal sealed class CatalogSnapshot : IDisposable
{
    private readonly WinSqliteDatabase db;
    public PlanInput[] Files { get; }
    public string Fingerprint { get; }
    public IndexSummary Summary { get; }

    public CatalogSnapshot(CacheLocation cache, SourceDescriptor source)
    {
        Summary = IndexCatalog.ReadSummary(cache.Root) ?? throw new CacheException("INDEX_REQUIRED", "Index the campaign files before checking dependencies.");
        if (Summary.State != "Indexed") throw new CacheException("INDEX_REQUIRED", "Finish or resume indexing before checking dependencies.");
        db = WinSqliteDatabase.OpenReadOnly(SafePaths.Child(cache.Root, "archive/converter/generated/catalog.sqlite"));
        try
        {
            if (Meta("cache-id") != cache.Id || Meta("source-identity") != source.Identity)
                throw new CacheException("CACHE_SOURCE_MISMATCH", "The index belongs to another cache or dump version. Index into a matching cache first.");
            using var cmd = db.Prepare("SELECT Path,Kind,Length,Digest FROM Files ORDER BY Path;");
            List<PlanInput> files = [];
            while (cmd.Step())
                files.Add(new(cmd.GetString(0), cmd.GetString(1), cmd.GetInt64(2), cmd.GetString(3)));
            Files = files.ToArray();
            Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new CatalogFingerprintKey(source.Identity, Files),
                ConverterJsonContext.Default.CatalogFingerprintKey)));
        }
        catch { db.Dispose(); throw; }
    }

    private string? Meta(string key)
    {
        using var c = db.Prepare("SELECT Value FROM Meta WHERE Key=$key;");
        c.BindText("$key", key);
        return c.Step() ? c.GetStringOrNull(0) : null;
    }

    public List<CatalogTag> InModule(string file) => Query("File=$file", ("$file", file));
    public List<CatalogTag> AllTags() => Query("1=1");
    public List<CatalogTag> Candidates(AssetReference identity) =>
        Query("TagGroup=$g AND TagId=$t AND AssetId=$a", ("$g", identity.Group), ("$t", identity.TagId), ("$a", identity.AssetId));

    private List<CatalogTag> Query(string where, params (string Key, string Value)[] args)
    {
        using var c = db.Prepare("SELECT File,Item,Name,TagGroup,TagId,AssetId,AssetChecksum FROM Entries WHERE StoredSize>0 AND TagId<>'ffffffff' AND (" + where + ") ORDER BY File,Item;");
        foreach (var (key, value) in args) c.BindText(key, value);
        List<CatalogTag> result = [];
        while (c.Step())
            result.Add(new(c.GetString(0), c.GetInt32(1), c.GetString(2), new(c.GetString(3), c.GetString(4), c.GetString(5)), c.GetString(6)));
        return result;
    }

    public string[] Languages() => Files.Where(x => x.Kind == "Audio").Select(x => LanguageOf(x.Path)).Where(x => x is not null && x != "SFX")
        .Cast<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public static string? LanguageOf(string path)
    {
        var parts = path.Split('/');
        return parts.Length >= 3 ? parts[^2] : null;
    }

    public void Dispose() => db.Dispose();
}
