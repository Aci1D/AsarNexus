using System.Buffers.Binary;

namespace AsarNexus.DsCache.Scnr;

internal static class SingletonLightingEmitter
{
    internal readonly record struct DataSpan(ulong Start, ulong End);

    internal sealed record DataProjection
    {
        public required uint SourceSection2Offset { get; init; }
        public required uint TargetSection2Offset { get; init; }
        public required DataSpan[] Section1RemovedSpans { get; init; }
        public required DataSpan[] Section2RemovedSpans { get; init; }
    }

    internal static Dictionary<int, int> BuildBlockMap(int count, IReadOnlySet<int> removedBlocks)
    {
        var result = new Dictionary<int, int>();
        var next = 0;
        for (var index = 0; index < count; index++)
        {
            if (!removedBlocks.Contains(index))
            {
                result.Add(index, next++);
            }
        }

        return result;
    }

    internal static DataProjection BuildDataProjection(
        HeadLayout source,
        IReadOnlySet<int> removedBlocks,
        IReadOnlyList<SingletonParentShrinkEdit> shrinkEdits)
    {
        var sourceDataBytes = source.Payload.Length - source.DataStart;
        var section2Offset = BinaryPrimitives.ReadUInt32LittleEndian(source.Payload.AsSpan(64, 4));
        if (section2Offset > sourceDataBytes)
        {
            throw new InputRejection(
                "DATA_SECTION2_OFFSET",
                $"section-2 offset {section2Offset} exceeds data length {sourceDataBytes}");
        }

        var section1 = new List<DataSpan>();
        var section2 = new List<DataSpan>();
        foreach (var blockIndex in removedBlocks.Order())
        {
            if (blockIndex < 0 || blockIndex >= source.BlocksTable.Length)
            {
                throw new InputRejection(
                    "REMOVED_BLOCK_INDEX",
                    $"removed block index {blockIndex} is outside the block table");
            }

            var block = source.BlocksTable[blockIndex];
            var sectionBytes = block.SectionClass switch
            {
                1 => (ulong)section2Offset,
                2 => (ulong)sourceDataBytes - section2Offset,
                _ => throw new InputRejection(
                    "BLOCK_SECTION_CLASS",
                    $"block[{block.Index}] has unsupported section class {block.SectionClass}")
            };
            _ = UcshHeadLayout.BlockDataOffset(source, block);
            var end = checked(block.Start + block.Size);
            if (end > sectionBytes)
            {
                throw new InputRejection(
                    "REMOVED_BLOCK_DATA_BOUNDS",
                    $"removed block[{block.Index}] [{block.Start},{end}) exceeds section {block.SectionClass} size {sectionBytes}");
            }

            (block.SectionClass == 1 ? section1 : section2).Add(new DataSpan(block.Start, end));
        }

        foreach (var edit in shrinkEdits)
        {
            if (edit.BlockIndex < 0 || edit.BlockIndex >= source.BlocksTable.Length)
            {
                throw new InputRejection(
                    "SHRINK_BLOCK_INDEX",
                    $"parent shrink block index {edit.BlockIndex} is outside the block table");
            }

            if (removedBlocks.Contains(edit.BlockIndex))
            {
                throw new InputRejection(
                    "SHRINK_BLOCK_REMOVED",
                    $"parent shrink block[{edit.BlockIndex}] is also a removed vector block");
            }

            var block = source.BlocksTable[edit.BlockIndex];
            if (edit.RemovedOffset < 0 ||
                edit.RemovedBytes <= 0 ||
                (long)edit.RemovedOffset + edit.RemovedBytes != block.Size ||
                edit.TargetSize != edit.RemovedOffset)
            {
                throw new InputRejection(
                    "SHRINK_BLOCK_SHAPE",
                    $"parent shrink block[{block.Index}] does not describe a suffix removal of its current size");
            }

            var start = checked(block.Start + (ulong)edit.RemovedOffset);
            var end = checked(start + (ulong)edit.RemovedBytes);
            if (end > (block.SectionClass == 1 ? (ulong)section2Offset : (ulong)sourceDataBytes - section2Offset))
            {
                throw new InputRejection(
                    "SHRINK_BLOCK_DATA_BOUNDS",
                    $"parent shrink span [{start},{end}) exceeds section {block.SectionClass}");
            }

            (block.SectionClass == 1 ? section1 : section2).Add(new DataSpan(start, end));
        }

        ValidateSpans(section1, "section 1");
        ValidateSpans(section2, "section 2");
        var section1Removed = section1.Aggregate(
            0UL,
            (total, span) => checked(total + span.End - span.Start));
        if (section1Removed > section2Offset)
        {
            throw new InputRejection(
                "DATA_SECTION1_PROJECTION",
                $"removed section-1 bytes exceed section-1 offset {section2Offset}");
        }

        return new DataProjection
        {
            SourceSection2Offset = section2Offset,
            TargetSection2Offset = checked((uint)(section2Offset - section1Removed)),
            Section1RemovedSpans = section1.OrderBy(span => span.Start).ToArray(),
            Section2RemovedSpans = section2.OrderBy(span => span.Start).ToArray()
        };
    }

    private static void ValidateSpans(IReadOnlyList<DataSpan> spans, string sectionName)
    {
        ulong end = 0;
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (span.Start < end)
            {
                throw new InputRejection(
                    "REMOVED_BLOCK_DATA_OVERLAP",
                    $"{sectionName} removed spans overlap at [{span.Start},{span.End})");
            }

            end = span.End;
        }
    }

    internal static byte[] BuildBlocks(
        HeadLayout source,
        IReadOnlySet<int> removedBlocks,
        DataProjection dataProjection,
        IReadOnlyDictionary<int, uint> shrinkSizes)
    {
        var retainedCount = source.BlocksTable.Length - removedBlocks.Count;
        if (retainedCount < 0)
        {
            throw new InputRejection(
                "BLOCK_PROJECTION_COUNT",
                $"removed block count {removedBlocks.Count} exceeds source block count {source.BlocksTable.Length}");
        }

        var outputBytes = checked((long)retainedCount * UcshHeadLayout.BlockBytes);
        if (outputBytes > int.MaxValue)
        {
            throw new InputRejection(
                "BLOCK_PROJECTION_SIZE",
                $"projected block table is {outputBytes} bytes");
        }

        var output = new byte[(int)outputBytes];
        var cursor = 0;
        foreach (var block in source.BlocksTable)
        {
            if (removedBlocks.Contains(block.Index))
            {
                continue;
            }

            source.Payload.AsSpan(
                source.BlockStart + block.Index * UcshHeadLayout.BlockBytes,
                UcshHeadLayout.BlockBytes).CopyTo(output.AsSpan(cursor));
            var spans = block.SectionClass switch
            {
                1 => dataProjection.Section1RemovedSpans,
                2 => dataProjection.Section2RemovedSpans,
                _ => throw new InputRejection(
                    "BLOCK_SECTION_CLASS",
                    $"block[{block.Index}] has unsupported section class {block.SectionClass}")
            };
            var targetSize = shrinkSizes.TryGetValue(block.Index, out var shrunk) ? shrunk : block.Size;
            var overlap = spans.FirstOrDefault(span =>
                span.Start < block.Start + targetSize && span.End > block.Start);
            if (overlap != default)
            {
                throw new InputRejection(
                    "RETAINED_BLOCK_DATA_OVERLAP",
                    $"retained block[{block.Index}] at section-relative {block.Start} overlaps removed data");
            }

            var removedBefore = spans
                .Where(span => span.End <= block.Start)
                .Aggregate(0UL, (total, span) => checked(total + span.End - span.Start));
            var start = checked(block.Start - removedBefore);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(cursor), targetSize);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(cursor + 8, 8), start);

            cursor += UcshHeadLayout.BlockBytes;
        }

        return output;
    }

    internal static byte[] BuildData(
        HeadLayout source,
        AsarNexus.DsCache.Scnr.Metadata.MetadataResult metadata,
        SingletonLightingPlan plan,
        IReadOnlySet<int> removedBlocks,
        DataProjection dataProjection)
    {
        var sourceData = source.Payload.AsSpan(source.DataStart).ToArray();
        foreach (var patch in metadata.DataPatches)
        {
            if (patch.SourceBlock < 0 ||
                patch.SourceBlock >= source.BlocksTable.Length ||
                removedBlocks.Contains(patch.SourceBlock))
            {
                throw new InputRejection(
                    "DATA_PATCH_BLOCK",
                    $"metadata patch targets invalid/removed source block {patch.SourceBlock}");
            }

            var block = source.BlocksTable[patch.SourceBlock];
            if (patch.Offset < 0 || (long)patch.Offset + patch.Bytes.Length > block.Size)
            {
                throw new InputRejection(
                    "DATA_PATCH_BOUNDS",
                    $"metadata patch at block[{patch.SourceBlock}]+{patch.Offset} exceeds size {block.Size}");
            }

            var blockAt = checked(UcshHeadLayout.BlockDataOffset(source, block) - source.DataStart);
            patch.Bytes.CopyTo(sourceData.AsSpan(checked(blockAt + patch.Offset)));
        }

        foreach (var edit in plan.ParentCountEdits)
        {
            var block = source.BlocksTable[edit.BlockIndex];
            var at = checked(UcshHeadLayout.BlockDataOffset(source, block) - source.DataStart + edit.CountOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(sourceData.AsSpan(at, 4), edit.TargetCount);
        }

        foreach (var edit in plan.ParentArrayEdits)
        {
            var field = source.BlocksTable[edit.FieldBlock];
            var offset = checked((int)edit.DescriptorOffset + 16);
            if (offset < 0 || (long)offset + 4 > field.Size)
            {
                throw new InputRejection(
                    "PARENT_ARRAY_PATCH_BOUNDS",
                    $"parent array count for block[{edit.ParentBlockIndex}] exceeds field block[{field.Index}] size {field.Size}");
            }

            var at = checked(UcshHeadLayout.BlockDataOffset(source, field) - source.DataStart + offset);
            BinaryPrimitives.WriteUInt32LittleEndian(sourceData.AsSpan(at, 4), edit.TargetElementCount);
        }

        foreach (var edit in plan.StructureListCountEdits)
        {
            var field = source.BlocksTable[edit.FieldBlock];
            var offset = checked((int)edit.CountOffset);
            if (offset < 0 || (long)offset + 4 > field.Size)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_PATCH_BOUNDS",
                    $"structure-list count for section[{edit.SectionIndex}] exceeds field block[{field.Index}] size {field.Size}");
            }

            var at = checked(UcshHeadLayout.BlockDataOffset(source, field) - source.DataStart + offset);
            BinaryPrimitives.WriteUInt32LittleEndian(sourceData.AsSpan(at, 4), edit.TargetCount);
        }

        var rootBlock = source.BlocksTable[plan.Root.TargetBlock];
        var rootAt = checked(UcshHeadLayout.BlockDataOffset(source, rootBlock) - source.DataStart + 48);
        BinaryPrimitives.WriteUInt32LittleEndian(
            sourceData.AsSpan(rootAt, 4),
            plan.RootWord48Target);

        var removedSpans = dataProjection.Section1RemovedSpans
            .Select(span => (
                Start: checked((int)span.Start),
                End: checked((int)span.End)))
            .Concat(dataProjection.Section2RemovedSpans.Select(span => (
                Start: checked((int)(dataProjection.SourceSection2Offset + span.Start)),
                End: checked((int)(dataProjection.SourceSection2Offset + span.End)))))
            .OrderBy(span => span.Start)
            .ToArray();
        var end = 0;
        foreach (var span in removedSpans)
        {
            if (span.Start < end)
            {
                throw new InputRejection(
                    "REMOVED_BLOCK_DATA_OVERLAP",
                    $"removed vector data span [{span.Start},{span.End}) overlaps another removed block");
            }

            end = span.End;
        }

        using var compacted = new MemoryStream(sourceData.Length);
        var cursor = 0;
        foreach (var span in removedSpans)
        {
            compacted.Write(sourceData.AsSpan(cursor, span.Start - cursor));
            cursor = span.End;
        }

        compacted.Write(sourceData.AsSpan(cursor));
        return compacted.ToArray();
    }

    internal static void ValidateReferenceBounds(HeadLayout layout)
    {
        for (var index = 0; index < layout.Counts.Records16; index++)
        {
            var at = checked(layout.Record16Start + index * 16);
            var blockIndex = BinaryPrimitives.ReadInt32LittleEndian(layout.Payload.AsSpan(at, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(layout.Payload.AsSpan(at + 4, 4));
            if (blockIndex < 0 || blockIndex >= layout.BlocksTable.Length)
            {
                throw new InvalidOperationException($"output reference[{index}] block {blockIndex} is outside the block table");
            }

            var block = layout.BlocksTable[blockIndex];
            if ((long)offset + 28 > block.Size)
            {
                throw new InvalidOperationException(
                    $"output reference[{index}] at block[{blockIndex}]+{offset} exceeds rebuilt size {block.Size}");
            }

            _ = UcshHeadLayout.BlockDataOffset(layout, block);
        }
    }

    internal static void ValidateParentElementShape(
        HeadLayout layout,
        SingletonLightingPlan plan,
        IReadOnlyDictionary<int, int> blockMap)
    {
        foreach (var edit in plan.ParentCountEdits)
        {
            var block = layout.BlocksTable[blockMap[edit.BlockIndex]];
            if (block.Size != LightingVectorAnalyzer.LightingElementBytes)
            {
                throw new InvalidOperationException(
                    $"parent block[{block.Index}] is {block.Size} bytes after transform, expected one 140-byte element");
            }

            if (UcshHeadLayout.ReadBlockUInt32(layout, block, SingletonLightingPlanner.ParentCountOffset) != 0)
            {
                throw new InvalidOperationException($"parent block[{block.Index}] element-0 count is not zero");
            }
        }

        foreach (var edit in plan.ParentArrayEdits)
        {
            var field = layout.BlocksTable[blockMap[edit.FieldBlock]];
            var count = UcshHeadLayout.ReadBlockUInt32(layout, field, checked((int)edit.DescriptorOffset + 16));
            if (count != 1)
            {
                throw new InvalidOperationException(
                    $"parent array descriptor for block[{edit.ParentBlockIndex}] count is {count}, expected 1");
            }
        }
    }

    internal static void ValidateStructureListShape(
        HeadLayout layout,
        SingletonLightingPlan plan,
        IReadOnlyDictionary<int, int> blockMap)
    {
        foreach (var edit in plan.StructureListShrinkEdits)
        {
            var block = layout.BlocksTable[blockMap[edit.BlockIndex]];
            if (block.Size != SingletonLightingPlanner.StructureListHeaderBytes)
            {
                throw new InvalidOperationException(
                    $"structure-list block[{block.Index}] is {block.Size} bytes after transform, expected {SingletonLightingPlanner.StructureListHeaderBytes}");
            }
        }

        foreach (var edit in plan.StructureListCountEdits)
        {
            var field = layout.BlocksTable[blockMap[edit.FieldBlock]];
            var count = UcshHeadLayout.ReadBlockUInt32(layout, field, checked((int)edit.CountOffset));
            if (count != 1)
            {
                throw new InvalidOperationException(
                    $"structure-list count for section[{edit.SectionIndex}] is {count} after transform, expected 1");
            }
        }
    }
}
