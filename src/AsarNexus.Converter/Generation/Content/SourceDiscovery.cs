using System.Security.Cryptography;
using System.Text;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Planning;

namespace AsarNexus.Converter.Generation.Content;

public static class SourceDiscovery
{
    // Search at most the selected folder, Mount, or one package level below it.
    public static string ResolveRoot(string selected)
    {
        var root = SafePaths.Canonical(selected);
        if (Path.GetFileName(root).Equals("deploy", StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root)!;
        if (File.Exists(Path.Combine(root, "AppxManifest.xml"))) return root;
        var mount = Path.Combine(root, "Mount");
        if (File.Exists(Path.Combine(mount, "AppxManifest.xml"))) return mount;
        List<string> candidates = [];
        foreach (var child in new DirectoryInfo(root).EnumerateDirectories())
        {
            mount = Path.Combine(child.FullName, "Mount");
            if (File.Exists(Path.Combine(mount, "AppxManifest.xml"))) candidates.Add(mount);
            if (candidates.Count > 1) break;
        }
        if (candidates.Count > 1) throw new CacheException("DUMP_AMBIGUOUS", "Several exported packages were found. Choose the required package's Mount folder.");
        if (candidates.Count == 1) return candidates[0];
        return root;
    }

    public static SourceDescriptor Describe(string selected)
    {
        var root = ResolveRoot(selected);
        var path = SafePaths.Child(root, "AppxManifest.xml");
        AppxManifestIdentity manifest;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > 1024 * 1024)
                throw new CacheException("DUMP_INVALID", "Choose an extracted Halo 5: Guardians package with a readable manifest.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            manifest = SourceCatalog.ParseManifest(bytes);
        }
        catch (CacheException) { throw; }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException or IOException)
        {
            throw new CacheException("DUMP_INVALID", "Choose an extracted Halo 5: Guardians package with a readable manifest.", ex);
        }

        if (manifest.Name != SourceCatalog.ExpectedPackageName || !Version.TryParse(manifest.Version, out _))
            throw new CacheException("DUMP_INVALID", "Choose an extracted Halo 5: Guardians package with a readable manifest.");
        foreach (var required in new[] { "deploy/any/levels", "deploy/x1/levels", "__cms__", "sound", "bink" })
            if (!Directory.Exists(SafePaths.Child(root, required)))
                throw new CacheException("DUMP_INCOMPLETE", $"The export is missing {required}.");

        // A cache belongs to one source package version. Relocation is allowed;
        // actual table digests, not this descriptor, decide whether records can be reused.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("Halo5-Guardians\n" + manifest.Version)));
        return new(root, manifest.Version, key);
    }
}
