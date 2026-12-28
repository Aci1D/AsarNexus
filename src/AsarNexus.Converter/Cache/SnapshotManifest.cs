namespace AsarNexus.Converter.Cache;

public sealed record SnapshotFile(string OriginalPath, string CachePath, long Bytes, string Sha256, string Kind, string Owner);
public sealed record SnapshotConfiguration(string Kind, string CachePath, long Bytes, string Sha256);
public sealed record SnapshotRoute(uint MapId, string Scenario, int Mission, int Sublevel, uint NextMapId,
    string MetadataPath, string MetadataSha256, string[] ModulePaths, bool Available, byte[]? SourceModules = null, byte[]? TargetModules = null);
// Sha256 is the archived module catalog digest (tables), not a full-file hash.
// The installed payload remains native; live validation covers size and tables.
public sealed record InstalledModule(string OriginalPath, long Bytes, string Sha256, string TablesPath, string TablesSha256);
public sealed record BaseSnapshot(int Format, string PackageFullName, string Provider, SnapshotFile[] Files, InstalledModule[]? InstalledModules = null);
public sealed record SnapshotImport(string Kind, string ProofPath, string ProofSha256);
public sealed record SnapshotManifest(int Format, string Mode, string Language, string SourceFingerprint, string Rules,
    string PackageFullName, string ForgeProfileId, string BaseSnapshotId, SnapshotFile[] Files,
    SnapshotRoute[] Maps, SnapshotConfiguration[] Configurations, bool Complete, SnapshotImport? Import = null);
