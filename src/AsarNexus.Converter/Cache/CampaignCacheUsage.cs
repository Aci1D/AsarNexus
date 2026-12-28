using System.Diagnostics;
using System.Text.Json;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public sealed record CampaignCacheUsageRecord(int Format, string SnapshotId, int ProcessId, long CreationFileTime);

// The bridge retains resource paths after the launcher disconnects. A process
// identity (not the launch attempt's lifetime) owns the corresponding snapshot.
public static class CampaignCacheUsage
{
    private const string Folder = "runtime/cache-usage";

    public static FileStream AcquireLaunchLease(string root, string snapshotId)
    {
        var path = Paths.Child(root, "preparation.lock");
        FileStream lease;
        try { lease = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
        catch (IOException error) { throw new CoreFailure("CACHE_BUSY", $"Cache busy: preparation lock is held by another operation: {path}.", error); }
        try
        {
            var selected = ContentStore.ReadJson(root, "playable.json", ConverterJsonContext.Default.PlayablePointerRecord, 4096);
            if (string.IsNullOrEmpty(selected.Id) || ContentStore.Digest(selected.Id) != ContentStore.Digest(snapshotId))
                throw new CoreFailure("CACHE_SNAPSHOT_CHANGED", $"Cache snapshot changed before launch; expected {snapshotId}, got {selected.Id}.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    public static void Record(string root, string snapshotId, int processId, long creationFileTime)
    {
        if (processId <= 0 || creationFileTime <= 0)
            throw new ArgumentException($"Invalid game process identity: process id {processId}, creation time {creationFileTime}.");
        snapshotId = ContentStore.Digest(snapshotId);
        Paths.AtomicJson(Paths.Child(root, $"{Folder}/{processId}-{creationFileTime}-{snapshotId.ToLowerInvariant()}.json"),
            new CampaignCacheUsageRecord(1, snapshotId, processId, creationFileTime),
            ConverterJsonContext.Default.CampaignCacheUsageRecord);
    }

    internal static HashSet<string> ActiveSnapshots(string root)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        var folder = Paths.Child(root, Folder);
        if (!Directory.Exists(folder)) return result;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            CampaignCacheUsageRecord record;
            try { record = ContentStore.ReadJson(root, relative, ConverterJsonContext.Default.CampaignCacheUsageRecord, 4096); }
            catch (JsonException error)
            { throw new CoreFailure("CACHE_USAGE_INVALID", $"Cache usage record is corrupt: {relative}.", error); }
            if (record.Format != 1 || record.ProcessId <= 0 || record.CreationFileTime <= 0)
                throw new CoreFailure("CACHE_USAGE_INVALID", $"Cache usage record invalid: {relative}; format {record.Format}, process id {record.ProcessId}, creation time {record.CreationFileTime}.");
            var snapshot = ContentStore.Digest(record.SnapshotId);
            bool alive;
            try
            {
                using var process = Process.GetProcessById(record.ProcessId);
                alive = !process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == record.CreationFileTime;
            }
            catch (ArgumentException) { alive = false; }
            catch (InvalidOperationException) { alive = false; }
            catch (System.ComponentModel.Win32Exception error)
            { throw new CoreFailure("CACHE_USAGE_UNAVAILABLE", $"Game process liveness could not be determined: process id {record.ProcessId}.", error); }
            if (alive) result.Add(snapshot);
            else File.Delete(Paths.Child(root, relative));
        }
        return result;
    }
}
