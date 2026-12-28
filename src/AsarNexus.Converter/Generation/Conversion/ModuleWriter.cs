using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using AsarNexus.Converter.Generation.Content;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record ModuleWritePayload(byte[] Logical, byte[]? OriginalStoredManifest = null, bool RehashAsset = false);
public sealed record ModuleWriteEntry(byte[] Raw, Func<ModuleWritePayload?> Payload, int ExpectedBlockCount = -1);
public sealed record ModuleWriteLayout(byte[] Header, ModuleWriteEntry[] Entries, byte[] Strings, int[] Resources, int ResourceBoundary);
public sealed record ModuleWriteResult(long Bytes, string Sha256, string TableSha256, int Entries, int Blocks, int VerifiedPayloads);
public sealed record ModuleWriteProgress(string Stage, long Completed, long Total);

/// <summary>Streams revision-27 modules, verifies every logical payload and integrity block, then atomically publishes.</summary>
public static class ModuleWriter
{
    public const int PieceBytes = 4 * 1024 * 1024;
    private const long InMemoryLimitBytes = 128L * 1024 * 1024;
    private const int SmallBatchMaxBytes = 16 * 1024 * 1024;
    private const int LargeAssetBatchMaxBytes = 32 * 1024 * 1024;
    private const int BatchMaxPieces = 64;
    private const int CopyBufferBytes = 4 * 1024 * 1024;
    private const int StreamBufferBytes = 1024 * 1024;

    private sealed record PendingAsset(byte[] Entry, byte[] Bytes, List<(int Start, int Length)> Pieces, int FirstJobIndex, int BlockIndex);

    public static ModuleWriteResult Write(string destination, ModuleWriteLayout layout, CancellationToken cancellation = default,
        Action<ModuleWriteProgress>? progress = null, bool verifyReadback = true)
        => WriteWithWorkers(destination, layout, ModuleBlockCompression.DefaultWorkers, cancellation, progress, verifyReadback);

    internal static ModuleWriteResult WriteWithWorkers(string destination, ModuleWriteLayout layout, int compressionWorkers,
        CancellationToken cancellation = default, Action<ModuleWriteProgress>? progress = null, bool verifyReadback = true,
        Func<int>? compressionWorkerProvider = null)
    {
        if (compressionWorkers is < 1 or > ModuleBlockCompression.MaximumWorkers) throw new ArgumentOutOfRangeException(nameof(compressionWorkers));
        if (layout.Header.Length is not (48 or 56) || !layout.Header.AsSpan(0, 4).SequenceEqual("mohd"u8) ||
            layout.ResourceBoundary < 0 || layout.ResourceBoundary > layout.Entries.Length || layout.Entries.Any(x => x.Raw.Length != 88))
            throw Invalid("The output module layout is invalid.");
        var order = PayloadOrder(layout, cancellation);
        var logicalTotal = layout.Entries.Sum(x => (long)U(x.Raw, 36));
        long logicalDone = 0;
        var parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".tmp");
        var reservedTablesSize = TryComputeReservedTablesSize(layout, out var expectedTablesSize) ? expectedTablesSize : (long?)null;
        int ResolveWorkers() => Math.Clamp(compressionWorkerProvider?.Invoke() ?? compressionWorkers, 1, ModuleBlockCompression.MaximumWorkers);

        try
        {
            var entries = layout.Entries.Select(x => (byte[])x.Raw.Clone()).ToArray();
            using var blocks = new MemoryStream();
            List<(int Index, string Sha256)> proofs = [];
            var payloadCount = 0;
            string digest;
            byte[] tables;
            FileMetadata metadata;

            using (var sink = new PayloadSink(temporary, parent, reservedTablesSize))
            {
                List<PendingAsset> pendingAssets = [];
                List<CompressionPieceJob> pendingJobs = [];
                long pendingBytes = 0;
                var writtenBlocks = 0;

                void FlushPendingBatch()
                {
                    if (pendingJobs.Count == 0) return;
                    var prepared = ModuleBlockCompression.PrepareBatch(pendingJobs, ResolveWorkers(), cancellation);
                    try
                    {
                        Span<byte> block = stackalloc byte[32];
                        foreach (var item in pendingAssets)
                        {
                            var start = sink.PayloadPosition;
                            Q(item.Entry, 24, checked((ulong)start));
                            var anyCompressed = false;
                            for (var p = 0; p < item.Pieces.Count; p++)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                anyCompressed |= WriteBlockPiece(blocks, sink, item.Bytes, item.Pieces[p], prepared[item.FirstJobIndex + p], start, block);
                            }
                            FinalizeEntryRow(item.Entry, item.Pieces.Count, item.BlockIndex, sink.PayloadPosition - start, item.Bytes.Length, anyCompressed);
                            logicalDone += item.Bytes.Length;
                            progress?.Invoke(new("Writing module payloads (MiB)", logicalDone, logicalTotal));
                        }
                        writtenBlocks += pendingJobs.Count;
                    }
                    finally
                    {
                        ModuleBlockCompression.ReturnBatch(prepared);
                        pendingAssets.Clear(); pendingJobs.Clear(); pendingBytes = 0;
                    }
                }

                foreach (var index in order)
                {
                    progress?.Invoke(new("Writing module payloads (MiB)", logicalDone, logicalTotal));
                    cancellation.ThrowIfCancellationRequested();
                    var entry = entries[index];
                    var value = layout.Entries[index].Payload();
                    if (value is null)
                    {
                        if (U(entry, 32) != 0 || U(entry, 36) != 0) throw Invalid("A stored module entry has no converted payload.");
                        W(entry, 16, 0); W(entry, 20, (uint)(writtenBlocks + pendingJobs.Count)); Q(entry, 24, 0);
                        continue;
                    }
                    var bytes = value.Logical;
                    if (bytes.Length == 0 || bytes.Length > ModulePayloadReader.MaximumResourceBytes)
                        throw Invalid("An output payload exceeds the supported size.");
                    logicalTotal += bytes.Length - (long)U(entry, 36);
                    payloadCount++;
                    if (verifyReadback) proofs.Add((index, Convert.ToHexString(SHA256.HashData(bytes))));
                    if (value.OriginalStoredManifest is not null)
                    {
                        FlushPendingBatch();
                        if (I(entry, 4) != -1 || U(entry, 44) != uint.MaxValue || entry[43] != 5 || U(entry, 16) != 0 ||
                            bytes.Length != checked(4L * U(layout.Header, 20)) || bytes.Length != U(entry, 36) || value.OriginalStoredManifest.Length != U(entry, 32))
                            throw Invalid("The original load manifest doesn't match its module header.");
                        Q(entry, 24, checked((ulong)sink.PayloadPosition));
                        sink.WritePayload(value.OriginalStoredManifest);
                        logicalDone += bytes.Length;
                        continue;
                    }
                    var pieces = SlicePieces(entry, bytes);
                    if (value.RehashAsset) Q(entry, 56, ModuleChecksum.Hash(bytes));
                    if (bytes.Length > SmallBatchMaxBytes || pieces.Count > BatchMaxPieces)
                    {
                        FlushPendingBatch();
                        WriteLargeAsset(entry, bytes, pieces, blocks, sink, ref writtenBlocks, ref logicalDone, logicalTotal, ResolveWorkers, cancellation, progress);
                        continue;
                    }
                    if (pendingJobs.Count > 0 && (pendingBytes + bytes.Length > SmallBatchMaxBytes || pendingJobs.Count + pieces.Count > BatchMaxPieces))
                        FlushPendingBatch();
                    var firstJob = pendingJobs.Count;
                    pendingAssets.Add(new(entry, bytes, pieces, firstJob, writtenBlocks + firstJob));
                    for (var p = 0; p < pieces.Count; p++) pendingJobs.Add(new(bytes, pieces[p].Start, pieces[p].Length));
                    pendingBytes += bytes.Length;
                    if (pendingBytes >= SmallBatchMaxBytes || pendingJobs.Count >= BatchMaxPieces) FlushPendingBatch();
                }

                FlushPendingBatch();
                progress?.Invoke(new("Writing module payloads (MiB)", logicalDone, logicalDone));
                tables = BuildTables(layout, entries, blocks);
                metadata = FileMetadata.FromModuleTables(tables, checked(tables.Length + sink.PayloadPosition), 0);
                ValidateGraph(metadata, layout.ResourceBoundary);
                digest = sink.FinalizeToFile(tables, cancellation, progress);
            }

            if (verifyReadback) VerifyWrittenModule(temporary, tables, metadata, proofs, cancellation, progress);
            cancellation.ThrowIfCancellationRequested();
            var identical = false;
            if (File.Exists(destination))
                using (var existing = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferBytes, FileOptions.SequentialScan))
                    identical = existing.Length == metadata.FileLength && ComputeDigest(existing, cancellation,
                        (done, length) => progress?.Invoke(new("Checking existing module (MiB)", done, length))) == digest;
            cancellation.ThrowIfCancellationRequested();
            if (!identical) File.Move(temporary, destination, overwrite: true);
            return new(metadata.FileLength, digest, metadata.Digest, entries.Length, metadata.BlockCount, payloadCount);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool WriteBlockPiece(MemoryStream blocks, PayloadSink sink, byte[] sourceBytes, (int Start, int Length) piece,
        CompressedModuleBlock compressed, long entryStart, Span<byte> block)
    {
        var useCompressed = compressed.Bytes is not null;
        var storedLength = compressed.StoredLength;
        block.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(block, compressed.Checksum);
        BinaryPrimitives.WriteUInt32LittleEndian(block[8..], checked((uint)(sink.PayloadPosition - entryStart)));
        BinaryPrimitives.WriteUInt32LittleEndian(block[12..], (uint)storedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(block[16..], (uint)piece.Start);
        BinaryPrimitives.WriteUInt32LittleEndian(block[20..], (uint)piece.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(block[24..], useCompressed ? 1u : 0u);
        blocks.Write(block);
        if (compressed.Bytes is { } compressedBytes) sink.WritePayload(compressedBytes.AsSpan(0, storedLength));
        else sink.WritePayload(sourceBytes.AsSpan(piece.Start, piece.Length));
        return useCompressed;
    }

    private static void FinalizeEntryRow(byte[] entry, int pieceCount, int blockIndex, long storedSize, int logicalSize, bool anyCompressed)
    {
        W(entry, 16, (uint)pieceCount);
        W(entry, 20, (uint)blockIndex);
        W(entry, 32, checked((uint)storedSize));
        W(entry, 36, (uint)logicalSize);
        entry[43] = (byte)((entry[43] & ~1) | 2 | (anyCompressed ? 1 : 0));
    }

    private static List<(int Start, int Length)> SlicePieces(byte[] entry, byte[] bytes)
    {
        List<(int Start, int Length)> pieces = [];
        if (bytes.AsSpan().StartsWith("ucsh"u8))
        {
            var document = new TagDocument(bytes, resource: true);
            int hs = document.HeaderSize, ds = document.DataSize, rs = document.ResourceSize;
            pieces.Add((0, hs));
            for (var at = hs; at < hs + ds; at += PieceBytes) pieces.Add((at, Math.Min(PieceBytes, hs + ds - at)));
            for (var at = hs + ds; at < bytes.Length; at += PieceBytes) pieces.Add((at, Math.Min(PieceBytes, bytes.Length - at)));
            bytes.AsSpan(72, 3).CopyTo(entry.AsSpan(40));
            W(entry, 68, (uint)hs); W(entry, 72, (uint)ds); W(entry, 76, (uint)rs);
            H(entry, 80, 1);
            H(entry, 82, checked((ushort)((ds + (long)PieceBytes - 1) / PieceBytes)));
            H(entry, 84, checked((ushort)((rs + (long)PieceBytes - 1) / PieceBytes)));
        }
        else
        {
            if (U(entry, 68) != 0 || U(entry, 72) != 0 || U(entry, 76) != 0) throw Invalid("A raw resource unexpectedly declares tag sections.");
            for (var at = 0; at < bytes.Length; at += PieceBytes) pieces.Add((at, Math.Min(PieceBytes, bytes.Length - at)));
            entry.AsSpan(80, 6).Clear();
        }
        return pieces;
    }

    private static void WriteLargeAsset(byte[] entry, byte[] bytes, List<(int Start, int Length)> pieces, MemoryStream blocks,
        PayloadSink sink, ref int writtenBlocks, ref long logicalDone, long logicalTotal, Func<int> resolveWorkers,
        CancellationToken cancellation, Action<ModuleWriteProgress>? progress)
    {
        var start = sink.PayloadPosition;
        var blockIndex = writtenBlocks;
        Q(entry, 24, checked((ulong)start));
        var anyCompressed = false;
        Span<byte> block = stackalloc byte[32];
        for (var batchStart = 0; batchStart < pieces.Count;)
        {
            var take = 0; long chunkBytes = 0;
            while (batchStart + take < pieces.Count && take < BatchMaxPieces)
            {
                var nextLen = pieces[batchStart + take].Length;
                if (take > 0 && chunkBytes + nextLen > LargeAssetBatchMaxBytes) break;
                chunkBytes += nextLen; take++;
            }
            var jobs = new CompressionPieceJob[take];
            for (var i = 0; i < take; i++) { var p = pieces[batchStart + i]; jobs[i] = new(bytes, p.Start, p.Length); }
            var prepared = ModuleBlockCompression.PrepareBatch(jobs, resolveWorkers(), cancellation);
            try
            {
                for (var i = 0; i < take; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var piece = pieces[batchStart + i];
                    anyCompressed |= WriteBlockPiece(blocks, sink, bytes, piece, prepared[i], start, block);
                    progress?.Invoke(new("Writing module payloads (MiB)", logicalDone + piece.Start + piece.Length, logicalTotal));
                }
                writtenBlocks += take;
            }
            finally { ModuleBlockCompression.ReturnBatch(prepared); }
            batchStart += take;
        }
        FinalizeEntryRow(entry, pieces.Count, blockIndex, sink.PayloadPosition - start, bytes.Length, anyCompressed);
        logicalDone += bytes.Length;
    }

    private static byte[] BuildTables(ModuleWriteLayout layout, byte[][] entries, MemoryStream blocks)
    {
        var size = checked(56L + entries.Length * 88L + layout.Strings.Length + layout.Resources.Length * 4L + blocks.Length);
        if (size > FileMetadata.MaximumTableBytes) throw Invalid("The converted module tables exceed the supported size.");
        var tables = new byte[(int)size];
        layout.Header.AsSpan(0, 48).CopyTo(tables);
        W(tables, 4, 27); W(tables, 16, (uint)entries.Length); W(tables, 24, (uint)layout.ResourceBoundary);
        W(tables, 28, (uint)layout.Strings.Length); W(tables, 32, (uint)layout.Resources.Length);
        W(tables, 36, checked((uint)(blocks.Length / 32)));
        var cursor = 56;
        foreach (var entry in entries) { entry.CopyTo(tables, cursor); cursor += 88; }
        layout.Strings.CopyTo(tables, cursor); cursor += layout.Strings.Length;
        foreach (var resource in layout.Resources) { W(tables, cursor, checked((uint)resource)); cursor += 4; }
        blocks.GetBuffer().AsSpan(0, (int)blocks.Length).CopyTo(tables.AsSpan(cursor));
        Q(tables, 48, ModuleChecksum.Metadata(tables));
        return tables;
    }

    private static void VerifyWrittenModule(string temporary, byte[] tables, FileMetadata metadata,
        List<(int Index, string Sha256)> proofs, CancellationToken cancellation, Action<ModuleWriteProgress>? progress)
    {
        var written = FileMetadata.Read(temporary, "Module", cancellation);
        if (written.FileLength != metadata.FileLength || !written.Tables.AsSpan().SequenceEqual(tables) ||
            ModuleChecksum.Metadata(written.Tables) != BinaryPrimitives.ReadUInt64LittleEndian(tables.AsSpan(48)))
            throw Invalid("The output module tables failed verification.");
        using var output = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferBytes, FileOptions.SequentialScan);
        var verified = 0;
        progress?.Invoke(new("Verifying module payloads", 0, proofs.Count));
        foreach (var proof in proofs)
        {
            var entry = written.Entry(proof.Index);
            var decoded = ModulePayloadReader.ReadResource(output, written, entry, cancellation);
            if (decoded.Sha256 != proof.Sha256) throw Invalid("A converted payload failed read-back verification.");
            for (var i = 0; i < entry.BlockCount; i++)
            {
                var block = written.Block(entry.BlockIndex + i);
                if (ModuleChecksum.Hash(decoded.Bytes.AsSpan((int)block.LogicalOffset, (int)block.LogicalSize)) != BinaryPrimitives.ReadUInt64LittleEndian(block.Raw))
                    throw Invalid("A converted block failed its native integrity check.");
            }
            progress?.Invoke(new("Verifying module payloads", ++verified, proofs.Count));
        }
    }

    private static bool TryComputeReservedTablesSize(ModuleWriteLayout layout, out long expectedTablesSize)
    {
        expectedTablesSize = 0; long totalBlocks = 0;
        for (var i = 0; i < layout.Entries.Length; i++)
        {
            var expected = layout.Entries[i].ExpectedBlockCount;
            if (expected < 0) return false;
            totalBlocks += expected;
            if (totalBlocks > FileMetadata.MaximumTableBytes / 32) return false;
        }
        var size = checked(56L + layout.Entries.Length * 88L + layout.Strings.Length + layout.Resources.Length * 4L + totalBlocks * 32L);
        if (size > FileMetadata.MaximumTableBytes) return false;
        expectedTablesSize = size;
        return true;
    }

    private static string ComputeDigest(Stream stream, CancellationToken cancellation, Action<long, long>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            var length = stream.Length; long done = 0; int read;
            progress?.Invoke(0, length);
            while ((read = stream.Read(buffer, 0, StreamBufferBytes)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                done += read; progress?.Invoke(done, length);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void CopyExactAndHash(Stream source, Stream destination, long length, IncrementalHash hash,
        CancellationToken cancellation, Action<ModuleWriteProgress>? progress)
    {
        if (length == 0) return;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            long copied = 0;
            progress?.Invoke(new("Relocating module payloads (MiB)", 0, length));
            while (copied < length)
            {
                cancellation.ThrowIfCancellationRequested();
                var take = (int)Math.Min(length - copied, CopyBufferBytes);
                source.ReadExactly(buffer.AsSpan(0, take));
                destination.Write(buffer, 0, take);
                hash.AppendData(buffer, 0, take);
                copied += take;
                progress?.Invoke(new("Relocating module payloads (MiB)", copied, length));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static int[] PayloadOrder(ModuleWriteLayout layout, CancellationToken cancellation)
    {
        var count = layout.Entries.Length;
        var linked = new bool[count];
        for (var index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var row = layout.Entries[index].Raw;
            if ((I(row, 4) == -1) != (index < layout.ResourceBoundary))
                throw Invalid("The module's tag/resource boundary is inconsistent.");
            var start = U(row, 12); var children = U(row, 8);
            if (start > layout.Resources.Length || children > layout.Resources.Length - start)
                throw Invalid("The module resource range is invalid.");
            for (var childAt = 0u; childAt < children; childAt++)
            {
                var child = layout.Resources[checked((int)(start + childAt))];
                if ((uint)child >= count || I(layout.Entries[child].Raw, 4) != index || linked[child])
                    throw Invalid("The module resource graph has an invalid owner or duplicate link.");
                linked[child] = true;
            }
        }
        List<int> order = new(count); Stack<int> pending = new();
        for (var root = 0; root < layout.ResourceBoundary; root++)
        {
            pending.Push(root);
            while (pending.TryPop(out var index))
            {
                cancellation.ThrowIfCancellationRequested();
                order.Add(index);
                var row = layout.Entries[index].Raw;
                var start = checked((int)U(row, 12));
                for (var j = checked((int)U(row, 8)) - 1; j >= 0; j--) pending.Push(layout.Resources[start + j]);
            }
        }
        if (order.Count != count) throw Invalid("The module contains an unowned resource or a resource cycle.");
        return order.ToArray();
    }

    private static void ValidateGraph(FileMetadata metadata, int boundary)
    {
        var linked = new HashSet<int>();
        for (var i = 0; i < metadata.ItemCount; i++)
        {
            var entry = metadata.Entry(i);
            if ((entry.Parent == -1) != (i < boundary)) throw Invalid("The module's tag/resource boundary is inconsistent.");
            for (var j = 0; j < entry.ResourceCount; j++)
            {
                var child = metadata.Resource(entry.ResourceIndex + j);
                if (metadata.Entry(child).Parent != i || !linked.Add(child))
                    throw Invalid("The module resource graph has an invalid owner or duplicate link.");
            }
        }
        for (var i = boundary; i < metadata.ItemCount; i++)
            if (!linked.Contains(i)) throw Invalid("The module contains an unowned resource.");
    }

    private sealed class PayloadSink : IDisposable
    {
        private readonly string temporaryPath, parentDirectory;
        private readonly long? reservedTablesSize;
        private readonly List<(byte[] Buffer, int Count)> slabs = [];
        private FileStream? directStream, spillStream;
        private string? spillPath;
        private byte[]? activeSlab;
        private int activeSlabUsed;
        public long PayloadPosition { get; private set; }

        public PayloadSink(string temporaryPath, string parentDirectory, long? reservedTablesSize)
        {
            this.temporaryPath = temporaryPath; this.parentDirectory = parentDirectory; this.reservedTablesSize = reservedTablesSize;
            if (reservedTablesSize is { } reserved)
            {
                directStream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, StreamBufferBytes, FileOptions.SequentialScan);
                directStream.Position = reserved;
            }
        }

        public void WritePayload(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            if (directStream is not null) { directStream.Write(data); PayloadPosition += data.Length; return; }
            if (spillStream is not null) { spillStream.Write(data); PayloadPosition += data.Length; return; }
            if (PayloadPosition + data.Length > InMemoryLimitBytes)
            {
                SpillToTemp(); spillStream!.Write(data); PayloadPosition += data.Length; return;
            }
            while (!data.IsEmpty)
            {
                if (activeSlab is null || activeSlabUsed == activeSlab.Length)
                {
                    if (activeSlab is not null) { slabs.Add((activeSlab, activeSlabUsed)); activeSlab = null; activeSlabUsed = 0; }
                    var desired = PayloadPosition == 0 && data.Length <= 64 * 1024 ? 64 * 1024 : StreamBufferBytes;
                    activeSlab = ArrayPool<byte>.Shared.Rent(desired); activeSlabUsed = 0;
                }
                var take = Math.Min(data.Length, activeSlab.Length - activeSlabUsed);
                data[..take].CopyTo(activeSlab.AsSpan(activeSlabUsed));
                activeSlabUsed += take; PayloadPosition += take; data = data[take..];
            }
        }

        public string FinalizeToFile(byte[] tables, CancellationToken cancellation, Action<ModuleWriteProgress>? progress)
        {
            if (directStream is not null)
            {
                var reserved = reservedTablesSize!.Value;
                if (tables.Length == reserved)
                {
                    directStream.Position = 0; directStream.Write(tables); directStream.Flush();
                    if (directStream.Length != checked(tables.Length + PayloadPosition))
                        throw Invalid("The output module length does not match its tables and payloads.");
                    directStream.Position = 0;
                    var digest = ComputeDigest(directStream, cancellation,
                        (done, length) => progress?.Invoke(new("Hashing module output (MiB)", done, length)));
                    directStream.Dispose(); directStream = null;
                    return digest;
                }
                var relocTemp = Path.Combine(parentDirectory, Guid.NewGuid().ToString("N") + ".reloc.tmp");
                try
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using (var reloc = new FileStream(relocTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferBytes, FileOptions.SequentialScan))
                    {
                        reloc.Write(tables); hash.AppendData(tables);
                        directStream.Position = reserved;
                        CopyExactAndHash(directStream, reloc, PayloadPosition, hash, cancellation, progress);
                        reloc.Flush();
                    }
                    directStream.Dispose(); directStream = null;
                    cancellation.ThrowIfCancellationRequested();
                    File.Move(relocTemp, temporaryPath, overwrite: true);
                    return Convert.ToHexString(hash.GetHashAndReset());
                }
                finally { if (File.Exists(relocTemp)) File.Delete(relocTemp); }
            }

            using var finalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferBytes, FileOptions.SequentialScan))
            {
                output.Write(tables); finalHash.AppendData(tables);
                if (spillStream is not null)
                {
                    spillStream.Flush(); spillStream.Position = 0;
                    CopyExactAndHash(spillStream, output, PayloadPosition, finalHash, cancellation, progress);
                }
                else
                {
                    for (var i = 0; i < slabs.Count; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var (buffer, count) = slabs[i];
                        output.Write(buffer, 0, count); finalHash.AppendData(buffer, 0, count);
                    }
                    if (activeSlab is not null && activeSlabUsed > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        output.Write(activeSlab, 0, activeSlabUsed); finalHash.AppendData(activeSlab, 0, activeSlabUsed);
                    }
                }
                output.Flush();
            }
            CloseSpill(); ReturnSlabs();
            return Convert.ToHexString(finalHash.GetHashAndReset());
        }

        public void Dispose() { directStream?.Dispose(); directStream = null; CloseSpill(); ReturnSlabs(); }

        private void SpillToTemp()
        {
            spillPath = Path.Combine(parentDirectory, Guid.NewGuid().ToString("N") + ".payload.tmp");
            var stream = new FileStream(spillPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, StreamBufferBytes, FileOptions.SequentialScan);
            try
            {
                for (var i = 0; i < slabs.Count; i++) stream.Write(slabs[i].Buffer, 0, slabs[i].Count);
                if (activeSlab is not null && activeSlabUsed > 0) stream.Write(activeSlab, 0, activeSlabUsed);
            }
            catch { stream.Dispose(); throw; }
            ReturnSlabs(); spillStream = stream;
        }

        private void CloseSpill()
        {
            spillStream?.Dispose(); spillStream = null;
            if (spillPath is not null) { if (File.Exists(spillPath)) File.Delete(spillPath); spillPath = null; }
        }

        private void ReturnSlabs()
        {
            for (var i = 0; i < slabs.Count; i++) ArrayPool<byte>.Shared.Return(slabs[i].Buffer);
            slabs.Clear();
            if (activeSlab is not null) { ArrayPool<byte>.Shared.Return(activeSlab); activeSlab = null; activeSlabUsed = 0; }
        }
    }

    private static uint U(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static int I(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
    private static void W(byte[] b, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);
    private static void Q(byte[] b, int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), value);
    private static void H(byte[] b, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
    private static CacheException Invalid(string message) => new("MODULE_OUTPUT_INVALID", message);
}
