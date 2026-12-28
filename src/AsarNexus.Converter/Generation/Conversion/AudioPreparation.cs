// Adapted source-generation algorithm; inputs are collected from the selected games.
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Converter.Conversion;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;
using AsarNexus.Converter.Generation.Storage;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record AudioPreparationRequest(ConversionAuditRequest Conversion, string AssetsId);
public sealed record AudioPackageProof(string Path, long Length, string TableSha256, long Modified);
public sealed record PreparedAudioEntry(string Kind, string Id, long Language, string Source, long SourceOffset, int SourceBytes, string SourceSha256,
    long Offset, int Bytes, string Sha256, int PreservedXma, int PreservedConvolution = 0, int MeterEffects = 0, int CinematicMixers = 0);
public sealed record PreparedAudio(int Format, string Rules, string EffectivePlanId, string AssetsId, string PackageFullName, string Language,
    string RelativePath, long Bytes, string Sha256, uint[] RequiredBanks, uint[] NativeBanks, AudioPackageProof[] NativePackages, AudioPackageProof[] SourcePackages, PreparedAudioEntry[] Entries, SourceAudioGap[]? SourceMissingBanks = null,
    uint[]? DialogueBanks = null, uint[]? DialogueEvents = null, uint[]? SourceMissingDialogueEvents = null);
public sealed record AudioPreparationResult(string State, string? ManifestId = null, int Banks = 0, int Media = 0, long Bytes = 0, bool Reused = false,
    int PreservedXma = 0, string? Code = null, string? Message = null, string? Details = null, int PreservedConvolution = 0);

public static class AudioPreparation
{
    public const string Rules = "campaign-audio-dialogue-3";
    private const int AudioTableChunkBytes = 256 * 1024;
    private const int MaxBatchEntries = 64;
    private const long MaxBatchSourceBytes = 64L * 1024 * 1024;
    private sealed record ConvertedAudioItem(int OriginalLength, string OriginalSha256, AudioConversion Converted, string ConvertedSha256);

    public static AudioPreparationResult Run(AudioPreparationRequest request, Func<IForgeAudioReader> readerFactory, IProgress<IndexProgress> progress, CancellationToken cancellation)
    {
        string? temporary = null, current = null;
        try
        {
            var input = request.Conversion.Inputs; var source = SourceDiscovery.Describe(input.SourceRoot); var cache = CacheFolders.Open(input.CacheRoot, source.Root, input.ForgeRoot);
            using var lease = new FileStream(SafePaths.Child(cache.Root, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var catalog = new CatalogSnapshot(cache, source); var sourcePlan = BuildPlanStore.ReadVerified(cache, catalog, input.PlanId);
            var plan = InputFiles.Read(cache.Root, InputFiles.PathFor("effective-plans", request.Conversion.EffectivePlanId), 128L * 1024 * 1024, ConverterJsonContext.Default.EffectivePlan, request.Conversion.EffectivePlanId);
            var assets = InputFiles.Read(cache.Root, InputFiles.PathFor("asset-manifests", request.AssetsId), 8 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetManifest, request.AssetsId);
            if (plan.SourcePlanId != input.PlanId || plan.InputFingerprint != catalog.Fingerprint || plan.Rules != EffectivePlanBuilder.Rules ||
                assets.Format != 1 || assets.Rules != ConvertedAssets.Rules || assets.EffectivePlanId != request.Conversion.EffectivePlanId) throw InputFiles.Damaged();
            using var streaming = new StreamingAssetReader(request.Conversion, plan, cancellation);
            var required = RequiredBanks(cache.Root, assets, cancellation, streaming);
            var dialogueEvents = RequiredDialogueEvents(cache.Root, assets, cancellation, streaming);
            using var reader = readerFactory(); List<AudioPackageProof> nativeProof = [], sourceProof = [];
            Dictionary<(string Kind, string Id, long Language), (string File, AudioEntry Entry)> candidates = [];
            HashSet<(string Kind, string Id, long Language)> native = []; HashSet<uint> nativeBanks = []; byte[]? languages = null;
            var files = catalog.Files.ToDictionary(x => x.Path);
            foreach (var pair in new[] { (Language: "SFX", Package: "soundbank"), (Language: "SFX", Package: "soundstream"), (Language: sourcePlan.Language, Package: "soundvoice") })
            {
                cancellation.ThrowIfCancellationRequested(); var relative = $"sound/win/{pair.Language}/{pair.Package}.pck"; current = relative;
                progress.Report(new("Checking installed audio tables", nativeProof.Count, 3, relative));
                var first = reader.ReadAudio(relative, 0, 28, cancellation); var length = FileMetadata.AudioTableLength(first.Bytes, first.FileLength); var tables = new byte[length];
                for (var offset = 0; offset < length;)
                {
                    var count = Math.Min(AudioTableChunkBytes, length - offset); var read = reader.ReadAudio(relative, offset, count, cancellation);
                    if (read.FileLength != first.FileLength || read.LastWriteFileTime != first.LastWriteFileTime || read.Bytes.Length != count) throw Changed();
                    read.Bytes.CopyTo(tables, offset); offset += count;
                }
                var metadata = FileMetadata.FromAudioTables(tables, first.FileLength, first.LastWriteFileTime);
                var proof = new AudioPackageProof(relative, first.FileLength, metadata.Digest, first.LastWriteFileTime); nativeProof.Add(proof);
                foreach (var entry in metadata.AudioEntries())
                { native.Add((entry.Kind, entry.Id, entry.Language)); if (entry.Kind == "Bank") nativeBanks.Add(uint.Parse(entry.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture)); }
                if (pair.Package == "soundvoice") languages = tables.AsSpan(28, checked((int)U(tables, 12))).ToArray();
                // Keep the collected metadata hash-addressed so diagnostics can reproduce ID comparisons.
                InputFiles.Write(cache.Root, InputFiles.PathFor("native-audio-tables", proof.TableSha256, ".bin"), tables);
                var original = $"sound/Durango/{pair.Language}/{pair.Package}.pck"; current = original;
                if (!sourcePlan.AudioPackages.Contains(original) || !files.TryGetValue(original, out var indexed)) throw new CacheException("AUDIO_SOURCE_MISSING", $"The selected dump has no indexed {original}.");
                var sourceTables = FileMetadata.Read(SafePaths.Child(source.Root, original), "Audio", cancellation);
                if (sourceTables.Digest != indexed.Digest || sourceTables.FileLength != indexed.Length) throw Changed();
                sourceProof.Add(new(original, sourceTables.FileLength, sourceTables.Digest, sourceTables.Ticks));
                foreach (var entry in sourceTables.AudioEntries())
                    if (!candidates.TryAdd((entry.Kind, entry.Id, entry.Language), (original, entry))) throw Invalid("Source audio packages contain competing payload identities.");
            }
            var dialogueBanks = new HashSet<uint>(); var suppliedEvents = new HashSet<uint>();
            foreach (var group in candidates.Values.Where(x => x.Entry.Kind == "Bank").GroupBy(x => x.File))
            {
                using var stream = File.OpenRead(SafePaths.Child(source.Root, group.Key));
                foreach (var (_, entry) in group)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var bank = uint.Parse(entry.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    var matches = DialogueAudioDependencies.BankEvents(stream, entry.Offset, entry.Length, bank).Where(dialogueEvents.Contains).ToArray();
                    if (matches.Length == 0) continue;
                    dialogueBanks.Add(bank); suppliedEvents.UnionWith(matches);
                }
            }
            if (dialogueEvents.Count > 0 && dialogueBanks.Count == 0) throw Invalid("No source bank supplies the AI dialogue events.");
            var missingDialogueEvents = dialogueEvents.Except(suppliedEvents).Order().ToArray();
            progress.Report(new("AI dialogue Bank dependencies", suppliedEvents.Count, dialogueEvents.Count,
                $"{dialogueBanks.Count} banks; {missingDialogueEvents.Length} source events have no provider"));
            required = required.Concat(dialogueBanks).Distinct().Order().ToArray();
            var missingBanks = required.Except(nativeBanks).ToHashSet();
            var availableBanks = candidates.Values.Where(x => x.Entry.Kind == "Bank").Select(x => uint.Parse(x.Entry.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToHashSet();
            var sourceGaps = SourceAudioGaps.Resolve(source.PackageVersion, missingBanks.Except(availableBanks).ToArray(),
                assets.BatchIds.SelectMany(id => InputFiles.Read(cache.Root, InputFiles.PathFor("asset-batches", id), 32 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetBatch, id).Assets));
            if (sourceGaps.Length > 0) progress.Report(new("Recording original source audio gaps", sourceGaps.Length, sourceGaps.Length, string.Join(", ", sourceGaps.Select(x => x.Name))));
            var selected = candidates.Where(x => !native.Contains(x.Key) && (x.Key.Kind == "Media" || x.Key.Kind == "Bank" && missingBanks.Contains(uint.Parse(x.Key.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture))))
                .Select(x => x.Value).OrderBy(x => x.Entry.Kind, StringComparer.Ordinal).ThenBy(x => x.Entry.Id, StringComparer.Ordinal).ThenBy(x => x.Entry.Language).ToArray();
            if (selected.Any(x => x.Entry.Length is < 12 or > 64 * 1024 * 1024)) throw Invalid("An audio payload exceeds the supported size.");
            var key = InputFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(new AudioPreparationKey(
                Rules, AudioConverter.Rules, MeterParams.Rules, CinematicMix.Rules,
                request.Conversion.EffectivePlanId, request.AssetsId, input.PackageFullName, sourcePlan.Language,
                required, dialogueBanks.Order().ToArray(), dialogueEvents.Order().ToArray(),
                missingDialogueEvents, nativeProof, sourceProof, sourceGaps, SourceAudioGaps.Rules),
                ConverterJsonContext.Default.AudioPreparationKey));
            var relativeOutput = "campaign/audio/" + key.ToLowerInvariant() + "/campaign.pck"; var destination = SafePaths.Child(cache.Root, relativeOutput);
            var checkpoint = InputFiles.PathFor("audio-checkpoints", key);
            if (!input.Rebuild && File.Exists(destination) && File.Exists(SafePaths.Child(cache.Root, checkpoint)))
            {
                try
                {
                    var old = InputFiles.Read(cache.Root, checkpoint, 32 * 1024 * 1024, ConverterJsonContext.Default.PreparedAudio);
                    using var stream = File.OpenRead(destination);
                    if (old.Format == 1 && old.Rules == Rules && old.AssetsId == request.AssetsId && old.EffectivePlanId == request.Conversion.EffectivePlanId &&
                        old.PackageFullName == input.PackageFullName && old.Language == sourcePlan.Language && old.RelativePath == relativeOutput &&
                        old.RequiredBanks.SequenceEqual(required) && old.NativePackages.SequenceEqual(nativeProof) && old.SourcePackages.SequenceEqual(sourceProof) &&
                        old.Bytes == stream.Length && InputFiles.Digest(stream, cancellation) == old.Sha256)
                    {
                        var verified = CampaignAudioCompatibility.VerifyPackage(stream, cancellation);
                        if (verified != Counts(old.Entries)) throw Invalid("Reused campaign audio compatibility counts differ.");
                        return Complete(old, InputFiles.Save(cache.Root, "audio-manifests", old, ConverterJsonContext.Default.PreparedAudio), true);
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or CacheException) { }
            }
            var banks = selected.Count(x => x.Entry.Kind == "Bank"); var media = selected.Length - banks;
            var headerLength = checked(28 + languages!.Length + 12 + selected.Length * 20);
            var estimate = selected.Sum(x => x.Entry.Length + 4096) + headerLength + 64L * 1024 * 1024;
            if (new DriveInfo(Path.GetPathRoot(cache.Root)!).AvailableFreeSpace < estimate + 512L * 1024 * 1024) throw new CacheException("AUDIO_CACHE_SPACE", "The cache drive needs more free space to write campaign audio. Free space and resume.");
            var destinationDir = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(destinationDir);
            temporary = Path.Combine(destinationDir, Guid.NewGuid().ToString("N") + ".tmp");
            List<PreparedAudioEntry> written = []; var converter = new AudioConverter();
            var sourceProofMap = sourceProof.ToDictionary(x => x.Path, StringComparer.Ordinal);
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
                CancellationToken = cancellation
            };
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024))
            {
                output.SetLength(Align(headerLength)); output.Position = output.Length;
                for (var batchStart = 0; batchStart < selected.Length;)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var batchCount = 0;
                    long batchSourceBytes = 0;
                    while (batchStart + batchCount < selected.Length && batchCount < MaxBatchEntries)
                    {
                        var nextBytes = selected[batchStart + batchCount].Entry.Length;
                        if (batchCount > 0 && batchSourceBytes + nextBytes > MaxBatchSourceBytes) break;
                        batchSourceBytes += nextBytes;
                        batchCount++;
                    }
                    var batchResults = new ConvertedAudioItem[batchCount];
                    try
                    {
                        Parallel.For(0, batchCount, parallelOptions,
                            static () => new Dictionary<string, FileStream>(StringComparer.Ordinal),
                            (offsetIndex, _, streams) =>
                            {
                                var (file, entry) = selected[batchStart + offsetIndex];
                                var itemLabel = file + "#" + entry.Id;
                                try
                                {
                                    cancellation.ThrowIfCancellationRequested();
                                    var original = ReadFromStream(streams, source.Root, file, entry, sourceProofMap[file]);
                                    var originalHash = InputFiles.Hash(original);
                                    var converted = entry.Kind == "Bank"
                                        ? converter.Bank(original, uint.Parse(entry.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                                        : AudioConverter.Wem(original);
                                    var convertedHash = InputFiles.Hash(converted.Bytes);
                                    batchResults[offsetIndex] = new(original.Length, originalHash, converted, convertedHash);
                                    return streams;
                                }
                                catch
                                {
                                    Volatile.Write(ref current, itemLabel);
                                    throw;
                                }
                            },
                            static streams =>
                            {
                                foreach (var stream in streams.Values) stream.Dispose();
                            });
                    }
                    catch (AggregateException ex)
                    {
                        var flat = ex.Flatten();
                        if (cancellation.IsCancellationRequested && flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault() is { } canceled)
                            ExceptionDispatchInfo.Capture(canceled).Throw();
                        var first = flat.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException) ?? flat.InnerExceptions.FirstOrDefault();
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                        throw;
                    }
                    for (var k = 0; k < batchCount; k++)
                    {
                        var (file, entry) = selected[batchStart + k];
                        var item = batchResults[k];
                        current = file + "#" + entry.Id;
                        cancellation.ThrowIfCancellationRequested();
                        var offset = Align(output.Position); output.SetLength(offset); output.Position = offset; output.Write(item.Converted.Bytes);
                        written.Add(new(entry.Kind, entry.Id, entry.Language, file, entry.Offset, item.OriginalLength, item.OriginalSha256,
                            offset, item.Converted.Bytes.Length, item.ConvertedSha256, item.Converted.PreservedXma,
                            item.Converted.PreservedConvolution, item.Converted.MeterEffects, item.Converted.CinematicMixers));
                    }
                    progress.Report(new("Preparing campaign audio", written.Count, selected.Length, current));
                    batchStart += batchCount;
                }
                var header = new byte[headerLength]; "AKPK"u8.CopyTo(header); W(header, 4, (uint)headerLength - 8); W(header, 8, 1); W(header, 12, (uint)languages.Length);
                W(header, 16, (uint)(4 + 20 * banks)); W(header, 20, (uint)(4 + 20 * media)); W(header, 24, 4); languages.CopyTo(header, 28);
                var cursor = 28 + languages.Length;
                foreach (var kind in new[] { "Bank", "Media", "External" })
                {
                    var rows = written.Where(x => x.Kind == kind).ToArray(); W(header, cursor, (uint)rows.Length); cursor += 4;
                    foreach (var row in rows)
                    {
                        W(header, cursor, uint.Parse(row.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture)); W(header, cursor + 4, 4096); W(header, cursor + 8, checked((uint)row.Bytes));
                        W(header, cursor + 12, checked((uint)(row.Offset / 4096))); W(header, cursor + 16, checked((uint)row.Language)); cursor += 20;
                    }
                }
                if (cursor != header.Length) throw Invalid("Audio package table sizes do not agree.");
                output.Position = 0; output.Write(header); output.Flush(true);
            }
            var parsed = FileMetadata.Read(temporary, "Audio", cancellation).AudioEntries().ToArray();
            if (parsed.Length != written.Count || !parsed.Zip(written).All(x => x.First.Kind == x.Second.Kind && x.First.Id == x.Second.Id && x.First.Language == x.Second.Language && x.First.Offset == x.Second.Offset && x.First.Length == x.Second.Bytes)) throw Invalid("Audio package failed table read-back.");
            string digest; long bytes;
            using (var verify = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024))
            {
                using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                bytes = verify.Length;
                long cursorPos = 0;
                var padBuffer = new byte[4096];
                void FeedRange(long targetEnd)
                {
                    while (cursorPos < targetEnd)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var take = (int)Math.Min(padBuffer.Length, targetEnd - cursorPos);
                        verify.ReadExactly(padBuffer.AsSpan(0, take));
                        fileHash.AppendData(padBuffer, 0, take);
                        cursorPos += take;
                    }
                }
                foreach (var row in written)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (row.Offset < cursorPos || row.Offset > bytes - row.Bytes)
                        throw Invalid("An audio payload offset is out of order or out of bounds.");
                    FeedRange(row.Offset);
                    var buffer = new byte[row.Bytes];
                    verify.ReadExactly(buffer);
                    fileHash.AppendData(buffer);
                    cursorPos += row.Bytes;
                    if (InputFiles.Hash(buffer) != row.Sha256)
                        throw Invalid("An audio payload failed read-back verification.");
                }
                FeedRange(bytes);
                digest = Convert.ToHexString(fileHash.GetHashAndReset());
                if (CampaignAudioCompatibility.VerifyPackage(verify, cancellation) != Counts(written))
                    throw Invalid("Campaign audio failed independent compatibility read-back.");
            }
            foreach (var proof in sourceProof)
            {
                var metadata = FileMetadata.Read(SafePaths.Child(source.Root, proof.Path), "Audio", cancellation);
                if (metadata.Digest != proof.TableSha256 || metadata.FileLength != proof.Length || metadata.Ticks != proof.Modified) throw Changed();
            }
            foreach (var proof in nativeProof)
            {
                var read = reader.ReadAudio(proof.Path, 0, 28, cancellation);
                if (read.FileLength != proof.Length || read.LastWriteFileTime != proof.Modified) throw Changed();
            }
            var manifest = new PreparedAudio(1, Rules, request.Conversion.EffectivePlanId, request.AssetsId, input.PackageFullName, sourcePlan.Language,
                  relativeOutput, bytes, digest, required, required.Intersect(nativeBanks).Order().ToArray(), nativeProof.ToArray(), sourceProof.ToArray(), written.ToArray(), sourceGaps,
                  dialogueBanks.Order().ToArray(), dialogueEvents.Order().ToArray(), missingDialogueEvents);
            cancellation.ThrowIfCancellationRequested();
            if (CacheFileReuse.MatchesDigest(destination, bytes, digest, cancellation))
                File.Delete(temporary);
            else File.Move(temporary, destination, overwrite: true);
            temporary = null;
            InputFiles.Write(cache.Root, checkpoint, JsonSerializer.SerializeToUtf8Bytes(manifest, ConverterJsonContext.Default.PreparedAudio));
            return Complete(manifest, InputFiles.Save(cache.Root, "audio-manifests", manifest, ConverterJsonContext.Default.PreparedAudio), false);
        }
        catch (OperationCanceledException) { return new("Paused", Message: "Audio preparation paused. Other completed cache stages were kept."); }
        catch (Exception e) { return new("Failed", Code: e is ICodedConverterError known ? known.Code : "AUDIO_PREPARATION_FAILED", Message: e.Message, Details: $"Audio: {Volatile.Read(ref current)}\n{e}"); }
        finally { if (temporary is not null && File.Exists(temporary)) File.Delete(temporary); }
    }

    private static AudioPreparationResult Complete(PreparedAudio value, string id, bool reused) => new("Prepared", id, value.Entries.Count(x => x.Kind == "Bank"), value.Entries.Count(x => x.Kind == "Media"), value.Bytes, reused,
        value.Entries.Sum(x => x.PreservedXma), Message: "Campaign audio built and verified.", PreservedConvolution: value.Entries.Sum(x => x.PreservedConvolution));

    private static byte[] ReadFromStream(Dictionary<string, FileStream> streams, string root, string file, AudioEntry entry, AudioPackageProof proof)
    {
        if (!streams.TryGetValue(file, out var stream))
        {
            var path = SafePaths.Child(root, file);
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != proof.Length || File.GetLastWriteTimeUtc(path).Ticks != proof.Modified)
            {
                stream.Dispose();
                throw Changed();
            }
            streams[file] = stream;
        }
        var bytes = new byte[checked((int)entry.Length)];
        stream.Position = entry.Offset;
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static uint[] RequiredBanks(string root, ConvertedAssetManifest assets, CancellationToken cancellation) => RequiredBanks(root, assets, cancellation, null);

    private static HashSet<uint> RequiredDialogueEvents(string root, ConvertedAssetManifest assets, CancellationToken cancellation, StreamingAssetReader streaming)
    {
        var batches = assets.BatchIds.Select(id => InputFiles.Read(root, InputFiles.PathFor("asset-batches", id), 32 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetBatch, id)).ToArray();
        HashSet<(uint Tag, ulong Asset)> sounds = []; HashSet<uint> events = []; HashSet<(uint, ulong)> seen = [];
        foreach (var batch in batches)
        foreach (var asset in batch.Assets.Where(x => x.Entry.AsSpan(64, 4).SequenceEqual("gldu"u8)))
        {
            cancellation.ThrowIfCancellationRequested();
            var tag = new TagDocument(ConvertedAssets.Read(root, batch, asset, cancellation, streaming));
            foreach (var dep in tag.Metadata.Dependencies.Where(x => x.Identity.Group == "snd!"))
                sounds.Add((uint.Parse(dep.Identity.TagId, NumberStyles.HexNumber, CultureInfo.InvariantCulture), ulong.Parse(dep.Identity.AssetId, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }
        foreach (var batch in batches)
        foreach (var asset in batch.Assets.Where(x => x.Entry.AsSpan(64, 4).SequenceEqual("!dns"u8)))
        {
            cancellation.ThrowIfCancellationRequested();
            var identity = (U(asset.Entry, 44), BinaryPrimitives.ReadUInt64LittleEndian(asset.Entry.AsSpan(48)));
            if (!sounds.Contains(identity) || !seen.Add(identity)) continue;
            events.UnionWith(DialogueAudioDependencies.Events(new(ConvertedAssets.Read(root, batch, asset, cancellation, streaming))));
        }
        return events;
    }

    private static uint[] RequiredBanks(string root, ConvertedAssetManifest assets, CancellationToken cancellation, StreamingAssetReader? streaming)
    {
        HashSet<uint> required = [];
        foreach (var id in assets.BatchIds)
        {
            var batch = InputFiles.Read(root, InputFiles.PathFor("asset-batches", id), 32 * 1024 * 1024, ConverterJsonContext.Default.ConvertedAssetBatch, id);
            if (batch.Rules != ConvertedAssets.Rules) throw InputFiles.Damaged();
            foreach (var asset in batch.Assets.Where(x => x.Entry.AsSpan(64, 4).SequenceEqual("knbs"u8)))
            {
                var tag = new TagDocument(ConvertedAssets.Read(root, batch, asset, cancellation, streaming));
                if (tag.Blocks.Length != 2 || tag.Blocks[0].Size != 64 || tag.Blocks[1].Size == 0 || tag.Blocks[1].Size % 4 != 0) throw Invalid("A sound-bank tag has an unsupported layout.");
                var name = Path.GetFileNameWithoutExtension(asset.Name.Replace('\\', '/')).ToLowerInvariant(); uint hash = 2166136261;
                foreach (var c in Encoding.UTF8.GetBytes(name)) hash = unchecked(hash * 16777619) ^ c;
                if (name == "sb_120_mus_campaign_campsite_return" &&
                    asset.Sha256 == "0920B2900D5D5D43B5805FDEA49482653A1072BBEC8D12206672492440D8736C")
                    hash = 0x6de0d5f8;
                if (U(tag.Block(0), 56) != hash) throw Invalid($"Sound-bank {asset.Name} ({batch.SourceFile}, item {asset.Item}) has identity {U(tag.Block(0), 56):x8}, expected {hash:x8} from its name.");
                var found = false; var ids = tag.Block(1);
                for (var at = 0; at < ids.Length; at += 4) { var bank = U(ids, at); required.Add(bank); if (bank == hash) found = true; }
                if (!found) throw Invalid("A sound-bank tag omits its own bank identity.");
            }
        }
        return required.Order().ToArray();
    }

    private static long Align(long value) => checked((value + 4095) & ~4095L);
    private static CampaignAudioCounts Counts(IEnumerable<PreparedAudioEntry> rows) =>
        new(rows.Count(x => x.Kind == "Bank"), rows.Sum(x => x.MeterEffects), rows.Sum(x => x.CinematicMixers));
    private static uint U(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static void W(Span<byte> bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes[at..], value);
    private static CacheException Invalid(string message) => new("AUDIO_PREPARATION_INVALID", message);
    private static CacheException Changed() => new("AUDIO_SOURCE_CHANGED", "An audio package changed during preparation. Let updates or extraction finish, then resume.");
}
