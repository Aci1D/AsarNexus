using System.Buffers;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using AsarNexus.Converter.Generation.Content;

namespace AsarNexus.Converter.Generation.Conversion;

internal readonly record struct CompressionPieceJob(byte[] Bytes, int Start, int Length);

internal sealed record CompressedModuleBlock(byte[]? Bytes, int StoredLength, ulong Checksum, bool IsPooled = false);

// Only independent zlib streams run on workers. The source reader, tag converter,
// tables, output stream and progress callbacks remain on the writer's thread.
internal static class ModuleBlockCompression
{
    public const int MaximumWorkers = 32;
    private const long ParallelMinBytes = 64 * 1024;
    public static int DefaultWorkers => Math.Clamp(Environment.ProcessorCount, 1, MaximumWorkers);

    public static CompressedModuleBlock[] Prepare(byte[] bytes, List<(int Start, int Length)> pieces, int start, int workers,
        CancellationToken cancellation)
    {
        if (workers is < 1 or > MaximumWorkers) throw new ArgumentOutOfRangeException(nameof(workers));
        var count = pieces[start].Length > ModuleWriter.PieceBytes ? 1 : Math.Min(workers, pieces.Count - start);
        var jobs = new CompressionPieceJob[count];
        for (var i = 0; i < count; i++)
        {
            var piece = pieces[start + i];
            jobs[i] = new(bytes, piece.Start, piece.Length);
        }
        return PrepareCore(jobs, workers, usePool: false, cancellation);
    }

    public static CompressedModuleBlock[] PrepareBatch(IReadOnlyList<CompressionPieceJob> jobs, int workers,
        CancellationToken cancellation)
    {
        if (workers is < 1 or > MaximumWorkers) throw new ArgumentOutOfRangeException(nameof(workers));
        if (jobs.Count == 0) return [];
        return PrepareCore(jobs, workers, usePool: true, cancellation);
    }

    public static void ReturnBatch(IReadOnlyList<CompressedModuleBlock?> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
            if (blocks[i] is { IsPooled: true, Bytes: { } buffer })
                ArrayPool<byte>.Shared.Return(buffer);
    }

    private static CompressedModuleBlock[] PrepareCore(IReadOnlyList<CompressionPieceJob> jobs, int workers, bool usePool,
        CancellationToken cancellation)
    {
        var count = jobs.Count;
        var result = new CompressedModuleBlock[count];
        long totalBytes = 0;
        for (var i = 0; i < count; i++) totalBytes += jobs[i].Length;

        if (workers < 2 || count < 2 || totalBytes < ParallelMinBytes)
        {
            try
            {
                for (var i = 0; i < count; i++)
                    result[i] = CompressPiece(jobs[i], usePool, cancellation);
                return result;
            }
            catch
            {
                if (usePool) ReturnBatch(result);
                throw;
            }
        }

        try
        {
            Parallel.For(0, count, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(workers, count),
                CancellationToken = cancellation,
                TaskScheduler = TaskScheduler.Default
            }, index => result[index] = CompressPiece(jobs[index], usePool, cancellation));
            return result;
        }
        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
        {
            if (usePool) ReturnBatch(result);
            ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
            throw;
        }
        catch
        {
            if (usePool) ReturnBatch(result);
            throw;
        }
    }

    private static CompressedModuleBlock CompressPiece(CompressionPieceJob job, bool usePool, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var part = job.Bytes.AsSpan(job.Start, job.Length);
        var checksum = ModuleChecksum.Hash(part);
        if (job.Length <= 0) return new(null, job.Length, checksum, IsPooled: false);
        if (usePool)
        {
            var rented = ArrayPool<byte>.Shared.Rent(job.Length);
            var keepRented = false;
            try
            {
                using var bounded = new BoundedBufferStream(rented, job.Length);
                using (var zlib = new ZLibStream(bounded, CompressionLevel.Optimal, leaveOpen: true))
                    zlib.Write(part);
                cancellation.ThrowIfCancellationRequested();
                if (!bounded.Overflowed && bounded.WrittenLength < job.Length)
                {
                    keepRented = true;
                    return new(rented, bounded.WrittenLength, checksum, IsPooled: true);
                }
                return new(null, job.Length, checksum, IsPooled: false);
            }
            finally
            {
                if (!keepRented) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        using var compressed = new MemoryStream(checked(job.Length + job.Length / 1000 + 64));
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(part);
        cancellation.ThrowIfCancellationRequested();
        var useCompressed = compressed.Length < job.Length;
        return new(useCompressed ? compressed.GetBuffer() : null,
            useCompressed ? checked((int)compressed.Length) : job.Length, checksum, IsPooled: false);
    }

    private sealed class BoundedBufferStream(byte[] target, int limit) : Stream
    {
        public int WrittenLength { get; private set; }
        public bool Overflowed { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => WrittenLength;
        public override long Position
        {
            get => WrittenLength;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Overflowed || buffer.IsEmpty) return;
            if (buffer.Length >= limit - WrittenLength)
            {
                Overflowed = true;
                return;
            }
            buffer.CopyTo(target.AsSpan(WrittenLength));
            WrittenLength += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            if (Overflowed) return;
            if (WrittenLength >= limit - 1)
            {
                Overflowed = true;
                return;
            }
            target[WrittenLength++] = value;
        }
    }
}
