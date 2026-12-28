using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using AsarNexus.Converter.Cache;
using AsarNexus.Converter.Content;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record SourceSnapshotAudit(string Rules, int Files, int Modules, int TaskModules, int Payloads,
    long Blocks, int ShaderClones, int Scenes, CampaignAudioCounts Audio);

/// <summary>Read-only verifier of published bytes. No converter, checkpoint or source directory is consulted.</summary>
public static class SourceSnapshotValidator
{
    public const string Rules = "asar-source-output-validation-1";

    public static void ValidateContract(SnapshotManifest manifest, SourceGenerationProof proof)
    {
        var compatibility = proof.Compatibility ?? throw Invalid("Cache lacks required content.");
        if (manifest.Format != 2 || manifest.Mode != "campaign" || !manifest.Complete || manifest.Maps.Length != 19 ||
            proof.MaterialShaderClones is not { Length: > 0 and <= 4096 } ||
            proof.Rules != SourceGenerationProof.Version || compatibility.Rules != SourceCompatibilityProof.Version ||
            compatibility.PlanRules != EffectivePlanBuilder.Rules || compatibility.AssetRules != ConvertedAssets.Rules ||
            !ModuleAssembly.IsCompatibleSnapshotRule(compatibility.ModuleRules) || compatibility.AudioRules != AudioPreparation.Rules ||
            compatibility.AudioConverterRules != AudioConverter.Rules || compatibility.MeterRules != MeterParams.Rules ||
            compatibility.CinematicRules != CinematicMix.Rules || compatibility.Audio is not { Banks: > 0, MeterEffects: > 0, CinematicMixers: > 0 } ||
            compatibility.TaskModules is not { Length: > 0 and <= 4096 } ||
            compatibility.TaskModules.Distinct(StringComparer.OrdinalIgnoreCase).Count() != compatibility.TaskModules.Length ||
            compatibility.TaskModules.Any(x => !x.StartsWith("deploy/", StringComparison.Ordinal) || !x.EndsWith(".module", StringComparison.Ordinal) ||
                !manifest.Files.Any(f => f.Kind == "Module" && f.OriginalPath == x)) ||
            !manifest.Files.Any(x => x.Kind == "Audio" && x.OriginalPath == "sound/win/h5solo-campaign.pck") ||
            !manifest.Files.Any(x => x.Kind == "AudioDependencies" && x.OriginalPath == CampaignDialoguePlan.OriginalPath))
            throw Invalid("Cache files are incomplete or the version does not match.");
        foreach (var path in compatibility.TaskModules) Paths.Relative(path);
        if (proof.ScorchGradient is { } scorch && (scorch.Rules != ScorchGradientCache.Rules ||
            manifest.Files.Count(x => x.OriginalPath == scorch.Module && x.Sha256 == scorch.Sha256 && x.Kind == "Module") != 1 ||
            manifest.Maps.Any(x => x.TargetModules is null || !ModuleRoutes.Decode(x.TargetModules).Contains(scorch.Module))))
            throw Invalid("Scorch gradient module is missing or not wired into all maps.");
    }

    public static CampaignAudioCounts VerifyAudio(string root, SnapshotManifest manifest, SourceGenerationProof proof, CancellationToken ct = default)
    {
        ValidateContract(manifest, proof);
        var file = manifest.Files.Single(x => x.Kind == "Audio" && x.OriginalPath == "sound/win/h5solo-campaign.pck");
        using var stream = File.OpenRead(Paths.Child(root, file.CachePath));
        if (stream.Length != file.Bytes || ContentStore.HashFile(Paths.Child(root, file.CachePath), ct) != file.Sha256)
            throw Invalid("Campaign audio package length or hash does not match.");
        var dependencies = manifest.Files.Single(x => x.OriginalPath == CampaignDialoguePlan.OriginalPath);
        var bytes = ContentStore.Read(root, dependencies.CachePath, 556);
        if (bytes.Length != dependencies.Bytes || ContentStore.Hash(bytes) != dependencies.Sha256) throw Invalid("Campaign dialogue dependency hash does not match.");
        var banks = CampaignDialoguePlan.Read(bytes, file.Sha256);
        if (proof.Compatibility?.Dialogue is { } dialogue && !banks.SequenceEqual(dialogue.Banks)) throw Invalid("Campaign dialogue banks do not match the generation proof.");
        var actual = CampaignAudioCompatibility.VerifyPackage(stream, ct);
        if (actual != proof.Compatibility!.Audio) throw Invalid("Cached audio files do not match.");
        return actual;
    }

    public static SourceSnapshotAudit Verify(string root, SnapshotManifest manifest, SourceGenerationProof proof,
        CancellationToken ct = default, Action<string>? progress = null)
    {
        ValidateContract(manifest, proof);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 12),
            CancellationToken = ct
        };
        var progressGate = new Lock();
        void Report(string message)
        {
            if (progress is null) return;
            lock (progressGate) progress(message);
        }

        // Phase 1: parallel file length + SHA-256 verification across every manifest file (largest first).
        var filesBySize = manifest.Files.OrderByDescending(x => x.Bytes).ToArray();
        RunParallel(filesBySize.Length, options, ct, i =>
        {
            ct.ThrowIfCancellationRequested();
            var file = filesBySize[i];
            Report("Verifying file: " + file.OriginalPath);
            SnapshotRepository.CheckFile(root, file.CachePath, file.Bytes, file.Sha256, true, ct);
        });

        // Phase 2: parallel full module decode + block checksum + ucsh + dependency + clone audit.
        var modules = manifest.Files.Where(x => x.Kind == "Module").ToArray();
        var expected = proof.MaterialShaderClones.ToHashSet();
        var expectedTagIds = expected.Select(x => x.TagId).ToHashSet();
        var expectedAssetIds = expected.Select(x => x.AssetId).ToHashSet();
        var perModuleResults = new ModuleAuditResult[modules.Length];
        var moduleOrder = Enumerable.Range(0, modules.Length).OrderByDescending(i => modules[i].Bytes).ToArray();
        RunParallel(moduleOrder.Length, options, ct, slot =>
        {
            ct.ThrowIfCancellationRequested();
            var moduleIndex = moduleOrder[slot];
            var file = modules[moduleIndex];
            Report("Auditing module: " + file.OriginalPath);
            using var stream = File.OpenRead(Paths.Child(root, file.CachePath));
            var table = ModuleFile.Read(stream);
            var bytes = table.Tables;
            if (table.Revision != 27 || ModuleChecksum.Metadata(bytes) != U64(bytes, 48))
                throw Invalid("Native module metadata checksum mismatch: " + file.OriginalPath);
            var boundary = U(bytes, 24);
            var owned = new HashSet<int>();
            foreach (var item in table.Items)
            {
                if ((item.Parent == -1) != (item.Index < boundary))
                    throw Invalid("Module tag/resource boundary does not match.");
                foreach (var child in item.Children)
                    if (!owned.Add(child) || table.Items[child].Parent != item.Index)
                        throw Invalid("Resource ownership is duplicated or does not match.");
            }
            if (table.Items.Where(x => x.Parent >= 0).Any(x => !owned.Contains(x.Index)))
                throw Invalid("Module contains unowned resources.");
            var metadata = FileMetadata.FromModuleTables(bytes, file.Bytes, 0);
            var references = new HashSet<AssetIdentity>();
            var moduleFound = new HashSet<AssetIdentity>();
            var modulePayloads = 0;
            long moduleBlocks = 0;
            foreach (var item in table.Items.Where(x => x.StoredBytes > 0))
            {
                ct.ThrowIfCancellationRequested();
                var raw = table.Decode(stream, item.Index, ct);
                modulePayloads++;
                for (var i = 0; i < item.BlockCount; i++)
                {
                    var block = metadata.Block(item.BlockStart + i);
                    if (ModuleChecksum.Hash(raw.AsSpan((int)block.LogicalOffset, (int)block.LogicalSize)) != U64(block.Raw, 0))
                        throw Invalid($"Native payload checksum mismatch: {file.OriginalPath}#{item.Index}");
                    moduleBlocks++;
                }
                if (item.Name == "loadmanifest" && item.Parent == -1)
                {
                    if (raw.Length % 4 != 0 || raw.Length / 4 != U(bytes, 20) || ModuleChecksum.Hash(raw) != U64(item.Descriptor, 56))
                        throw Invalid("loadmanifest length/count/hash does not match.");
                }
                else if (raw.AsSpan().StartsWith("ucsh"u8))
                {
                    var tag = new TagFile(raw);
                    var doc = new TagDocument(raw, resource: true);
                    if (tag.HeaderBytes != U(item.Descriptor, 68) || tag.DataBytes != U(item.Descriptor, 72) || tag.ResourceBytes != U(item.Descriptor, 76))
                        throw Invalid("Module row does not match the tag section length.");
                    references.UnionWith(tag.Dependencies.Select(x => x.Identity));
                    foreach (var reference in doc.References.Where(x => x.Dependency >= 0))
                    {
                        var at = 80 + reference.Dependency * 24;
                        var field = doc.BlockOffset(reference.FieldBlock) + reference.FieldOffset;
                        var id = U(raw, at + 16);
                        if (!expectedTagIds.Contains(id)) continue;
                        if (!raw.AsSpan(at, 4).SequenceEqual(raw.AsSpan(field + 24, 4)) || id != U(raw, field + 12) || U64(raw, at + 8) != U64(raw, field + 16))
                            throw Invalid("Shader clone dependency does not match TagReference.");
                    }
                }
                else if (item.Parent == -1) throw Invalid("Root tag is not ucsh/loadmanifest.");
                if (item.Parent == -1 && item.Name.EndsWith("{x1}.material_shader", StringComparison.Ordinal))
                    moduleFound.Add(item.Identity);
            }
            perModuleResults[moduleIndex] = new(table, references, moduleFound, modulePayloads, moduleBlocks);
        });

        var tables = new Dictionary<string, ModuleFile>(modules.Length, StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<string, HashSet<AssetIdentity>>(modules.Length, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<AssetIdentity>();
        var payloads = 0;
        long blocks = 0;
        for (var i = 0; i < modules.Length; i++)
        {
            var file = modules[i];
            var result = perModuleResults[i];
            tables.Add(file.OriginalPath, result.Table);
            dependencies[file.OriginalPath] = result.References;
            found.UnionWith(result.Found);
            payloads += result.Payloads;
            blocks += result.Blocks;
        }
        if (!found.SetEquals(expected))
            throw Invalid("Published modules do not contain every declared Xbox material shader clone.");

        // Phase 3: check every scenario's providers, scnr root tag, and clone coverage, then run deduplicated material verification in parallel.
        var materialChecks = new Dictionary<(string ModulePath, string CloneScopeKey), (SnapshotFile File, ModuleFile[] Scope)>();
        foreach (var route in manifest.Maps)
        {
            ct.ThrowIfCancellationRequested();
            Report("Auditing scenario: " + route.Scenario);
            var selected = route.TargetModules is null ? route.ModulePaths : ModuleRoutes.Decode(route.TargetModules);
            var scope = selected.Where(tables.ContainsKey).Select(x => tables[x]).ToArray();
            var providers = scope.SelectMany(x => x.Items).Where(x => x.Parent == -1 && x.StoredBytes > 0).Select(x => x.Identity).ToHashSet();
            foreach (var reference in selected.Where(dependencies.ContainsKey).SelectMany(x => dependencies[x]))
                if ((expectedTagIds.Contains(reference.TagId) || expectedAssetIds.Contains(reference.AssetId)) && !providers.Contains(reference))
                    throw Invalid("Scenario lacks a matching shader clone provider: " + route.Scenario);
            if (!scope.SelectMany(x => x.Items).Any(x => x.Parent == -1 && x.StoredBytes > 0 && x.Identity.Group == "scnr" &&
                x.Name.Replace('\\', '/').Equals(route.Scenario + ".scenario", StringComparison.OrdinalIgnoreCase)))
                throw Invalid("Scenario route lacks the scenario root tag: " + route.Scenario);

            var cloneScopeKey = string.Join('\0', scope.SelectMany(x => x.Items)
                .Where(x => x.Parent == -1 && x.Identity.Group == "mats" && MaterialLayoutConversion.IsCloneName(x.Name))
                .Select(x => $"{x.Identity.Group}:{x.Identity.TagId:x8}:{x.Identity.AssetId:x16}:{x.Name}:{(x.StoredBytes == 0 ? 0 : 1)}")
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal));
            var selectedSet = selected.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in modules)
            {
                if (!selectedSet.Contains(file.OriginalPath)) continue;
                materialChecks.TryAdd((file.OriginalPath.ToLowerInvariant(), cloneScopeKey), (file, scope));
            }
        }

        var uniqueMaterialChecks = materialChecks.Values.OrderByDescending(x => x.File.Bytes).ToArray();
        RunParallel(uniqueMaterialChecks.Length, options, ct, i =>
        {
            ct.ThrowIfCancellationRequested();
            var (file, scope) = uniqueMaterialChecks[i];
            Report("Auditing materials: " + file.OriginalPath);
            using var stream = File.OpenRead(Paths.Child(root, file.CachePath));
            _ = MaterialLayoutConversion.VerifyModuleTarget(stream, tables[file.OriginalPath], ct, scope, expected);
        });

        return new(Rules, manifest.Files.Length, modules.Length, proof.Compatibility!.TaskModules.Length, payloads, blocks,
            found.Count, manifest.Maps.Length, VerifyAudio(root, manifest, proof, ct));
    }

    private sealed record ModuleAuditResult(ModuleFile Table, HashSet<AssetIdentity> References, HashSet<AssetIdentity> Found, int Payloads, long Blocks);

    private static void RunParallel(int count, ParallelOptions options, CancellationToken ct, Action<int> body)
    {
        if (count == 0) return;
        try
        {
            Parallel.For(0, count, options, body);
        }
        catch (AggregateException ex)
        {
            var flat = ex.Flatten();
            if (ct.IsCancellationRequested && flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault() is { } canceled)
                ExceptionDispatchInfo.Capture(canceled).Throw();
            var first = flat.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException) ?? flat.InnerExceptions.FirstOrDefault();
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            throw;
        }
    }

    private static uint U(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
    private static CoreFailure Invalid(string message) => new("CACHE_SOURCE_COMPATIBILITY_INVALID", message);
}
