using System.Security.Cryptography;
using System.Text.Json;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Planning;

public sealed record SavedPlanSummary(string CacheId, PlanSummary Summary);

internal sealed class BuildPlanStore : IDisposable
{
    private readonly WinSqliteDatabase db;
    private readonly CacheLocation cache;

    public BuildPlanStore(CacheLocation cache)
    {
        this.cache = cache;
        foreach (var path in new[] { "archive/converter/generated/analysis.sqlite", "archive/converter/generated/analysis.sqlite-wal", "archive/converter/generated/analysis.sqlite-shm", "archive/converter/generated/analysis.sqlite-journal" })
            SafePaths.Child(cache.Root, path);
        var dbPath = SafePaths.Child(cache.Root, "archive/converter/generated/analysis.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        db = WinSqliteDatabase.OpenReadWrite(dbPath);
        try
        {
            try { db.EnsureHeader(WinSqliteDatabase.AnalysisAppId, WinSqliteDatabase.AnalysisUserVersion, "CACHE_DATABASE_UNSUPPORTED"); }
            catch (WinSqliteException ex) when (ex.Code == "CACHE_DATABASE_UNSUPPORTED")
            { throw new CacheException("CACHE_DATABASE_UNSUPPORTED", "The dependency checkpoint format is not supported. Choose another cache or update the launcher.", ex); }

            db.Execute("CREATE TABLE IF NOT EXISTS Analysis(Hash TEXT NOT NULL, Reader TEXT NOT NULL, Dependencies TEXT NOT NULL, PRIMARY KEY(Hash,Reader));");
        }
        catch { db.Dispose(); throw; }
    }

    public AssetReference[] Analyze(TagPayload payload, out bool reused)
    {
        string? cached = null;
        using (var select = db.Prepare("SELECT Dependencies FROM Analysis WHERE Hash=$hash AND Reader=$reader;"))
        {
            select.BindText("$hash", payload.Sha256);
            select.BindText("$reader", TagDependencyReader.Version);
            if (select.Step()) cached = select.GetStringOrNull(0);
        }
        if (cached is not null)
        {
            reused = true;
            return JsonSerializer.Deserialize(cached, ConverterJsonContext.Default.AssetReferenceArray)
                ?? throw new InvalidDataException("Dependency checkpoint is invalid.");
        }

        var dependencies = TagDependencyReader.Read(payload.Bytes);
        using (var insert = db.Prepare("INSERT OR REPLACE INTO Analysis VALUES($hash,$reader,$deps);"))
        {
            insert.BindText("$hash", payload.Sha256);
            insert.BindText("$reader", TagDependencyReader.Version);
            insert.BindText("$deps", JsonSerializer.Serialize(dependencies, ConverterJsonContext.Default.AssetReferenceArray));
            insert.ExecuteNonQuery();
        }
        reused = false;
        return dependencies;
    }

    public PlanSummary Publish(SourceBuildPlan plan, int reused, CancellationToken cancellation)
    {
        var directory = SafePaths.Child(cache.Root, "archive/converter/generated/plans");
        Directory.CreateDirectory(directory);
        var temporary = SafePaths.Child(cache.Root, "archive/converter/generated/plans/work-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, plan, ConverterJsonContext.Default.SourceBuildPlan);
                stream.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            string id;
            using (var stream = File.OpenRead(temporary)) id = Convert.ToHexString(SHA256.HashData(stream));
            var relative = "archive/converter/generated/plans/" + id.ToLowerInvariant() + ".json";
            var target = SafePaths.Child(cache.Root, relative);
            if (File.Exists(target))
            {
                using var check = File.OpenRead(target);
                if (Convert.ToHexString(SHA256.HashData(check)) != id)
                    throw new CacheException("PLAN_FILE_DAMAGED", "A saved plan was modified. Keep it for diagnosis and choose a new cache.");
            }
            else File.Move(temporary, target);

            var summary = new PlanSummary(id, plan.InputFingerprint, plan.Bundle.Id, plan.Bundle.Title, plan.Language,
                plan.RootModules.Length, plan.Tags.Length, plan.Tags.Sum(x => x.Dependencies.Length), plan.Tags.Sum(x => x.Resources.Length),
                plan.Issues.Length, plan.Issues.Count(x => x.Code == "DEPENDENCY_MISSING"), plan.Tags.Sum(x => x.StoredBytesRead),
                plan.Tags.Sum(x => x.LogicalBytes), relative, reused,
                plan.Issues.Count(x => x.Code == "LAYER_SELECTION_PENDING"), plan.Issues.Count(x => x.Code == "RESOURCE_UNRESOLVED"), plan.Rules, plan.Bundle.Revision);
            var marker = SafePaths.Child(cache.Root, "archive/converter/generated/plans/state-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new SavedPlanSummary(cache.Id, summary), ConverterJsonContext.Default.SavedPlanSummary);
                    stream.Flush(true);
                }
                File.Move(marker, SafePaths.Child(cache.Root, "archive/converter/generated/plan-summary.json"), overwrite: true);
            }
            finally { if (File.Exists(marker)) File.Delete(marker); }
            return summary;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static PlanSummary? ReadSummary(CacheLocation cache, string fingerprint)
    {
        var path = SafePaths.Child(cache.Root, "archive/converter/generated/plan-summary.json");
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 16384) throw new InvalidDataException("Plan summary is too large.");
        var saved = JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.SavedPlanSummary);
        if (saved?.CacheId != cache.Id || saved.Summary.InputFingerprint != fingerprint) return null;
        if (saved.Summary.RulesVersion != BuildPlanner.Rules ||
            !ContentBundles.All.Any(x => x.Id == saved.Summary.BundleId && x.Revision == saved.Summary.BundleRevision)) return null;
        if (saved.Summary.PlanId.Length != 64 || saved.Summary.PlanId.Any(x => !Uri.IsHexDigit(x)) ||
            saved.Summary.RelativePath != "archive/converter/generated/plans/" + saved.Summary.PlanId.ToLowerInvariant() + ".json")
            throw new InvalidDataException("The saved plan path does not match its identity.");
        if (!File.Exists(SafePaths.Child(cache.Root, saved.Summary.RelativePath))) return null;
        return saved.Summary;
    }

    internal static SourceBuildPlan ReadVerified(CacheLocation cache, CatalogSnapshot snapshot, string planId)
    {
        var summary = ReadSummary(cache, snapshot.Fingerprint);
        if (summary is null || summary.PlanId != planId)
            throw new CacheException("PLAN_REQUIRED", "Check campaign dependencies again before preparing Forge data.");
        using var stream = File.OpenRead(SafePaths.Child(cache.Root, summary.RelativePath));
        if (stream.Length > 256L * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(stream)) != summary.PlanId)
            throw new CacheException("PLAN_FILE_DAMAGED", "The saved plan was changed or is too large. Check dependencies again or choose a new cache.");
        stream.Position = 0;
        var plan = JsonSerializer.Deserialize(stream, ConverterJsonContext.Default.SourceBuildPlan);
        if (plan is null || plan.Format != 1 || plan.Rules != BuildPlanner.Rules || plan.InputFingerprint != snapshot.Fingerprint ||
            plan.Bundle.Id != summary.BundleId || plan.Bundle.Revision != summary.BundleRevision || plan.Language != summary.Language ||
            !plan.Inputs.SequenceEqual(snapshot.Files))
            throw new CacheException("PLAN_FILE_DAMAGED", "The saved plan does not agree with the current source index.");
        return plan;
    }

    public void Dispose() => db.Dispose();
}
