using System.Buffers.Binary;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache.Scnr;

internal static class SingletonLightingPlanner
{
    internal const int ParentCountOffset = 116;
    internal const uint RootLightingBit = 0x00040000;
    internal const int StructureListHeaderBytes = 8;
    internal const string StructureListIdentity16 = "1015730F605371F41993A098E73B1E8C";
    internal static readonly byte[] StructureListHeaderMagic = [0x3B, 0x4C, 0x4D, 0x22];
    internal static readonly HashSet<string> RemovedDependencyGroups = ["strl", "LigS", "blvo"];

    public static SingletonLightingPlan BuildPlan(HeadLayout source)
    {
        var analysis = LightingVectorAnalyzer.AnalyzeSource(source);
        var parentByBlock = analysis.ParentArrays.ToDictionary(parent => parent.BlockIndex);
        var invalidShape = analysis.ParentArrays
            .Where(parent =>
                parent.ElementCount < 1 ||
                !parent.ElementShapeMatches ||
                parent.BlockSize != (uint)(parent.ElementCount * LightingVectorAnalyzer.LightingElementBytes))
            .ToArray();
        if (invalidShape.Length != 0)
        {
            throw new InputRejection(
                "LIGHTING_PARENT_ELEMENT_SHAPE_UNSUPPORTED",
                "3E61 parent arrays must contain 140-byte elements with strl/stlm/LigS or null refs; observed " +
                string.Join(", ", invalidShape.Select(parent =>
                    $"block[{parent.BlockIndex}]={parent.BlockSize}B/{parent.ElementCount}/shape={parent.ElementShapeMatches}")));
        }

        if (analysis.ParentArrays.Length == 0)
        {
            throw new InputRejection(
                "LIGHTING_PARENT_MISSING",
                "no 3E61 lighting parents were found");
        }

        var parentSections = source.SectionsTable
            .Where(section =>
                section.Identity16Hex == LightingVectorAnalyzer.LightingParentIdentity16 &&
                section.TargetBlock >= 0)
            .GroupBy(section => section.TargetBlock)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(section => section.Offset).ThenBy(section => section.Index).ToArray());
        foreach (var parent in analysis.ParentArrays)
        {
            if (!parentSections.TryGetValue(parent.BlockIndex, out var rows))
            {
                if (parent.ElementCount > 1)
                {
                    throw new InputRejection(
                        "LIGHTING_PARENT_SECTION_UNRESOLVED",
                        $"multi-element parent block[{parent.BlockIndex}] has no 3E61 section row");
                }

                continue;
            }

            if (rows.Length != 1)
            {
                throw new InputRejection(
                    "LIGHTING_PARENT_SECTION_DUPLICATE",
                    $"3E61 parent block[{parent.BlockIndex}] has {rows.Length} section rows");
            }

            var row = rows[0];
            if (row.FieldBlock < 0 || row.FieldBlock >= source.BlocksTable.Length)
            {
                throw new InputRejection(
                    "LIGHTING_PARENT_DESCRIPTOR",
                    $"3E61 section[{row.Index}] field block {row.FieldBlock} is outside the block table");
            }

            var field = source.BlocksTable[row.FieldBlock];
            if ((long)row.Offset + 20 > field.Size)
            {
                throw new InputRejection(
                    "LIGHTING_PARENT_DESCRIPTOR",
                    $"3E61 section[{row.Index}] descriptor at block[{field.Index}]+{row.Offset} exceeds size {field.Size}");
            }

            var observed = UcshHeadLayout.ReadBlockUInt32(source, field, checked((int)row.Offset + 16));
            if (observed != parent.ElementCount)
            {
                throw new InputRejection(
                    "LIGHTING_PARENT_ARRAY_COUNT_MISMATCH",
                    $"3E61 parent block[{parent.BlockIndex}] has {parent.ElementCount} elements but section[{row.Index}] descriptor count is {observed}");
            }
        }

        foreach (var group in analysis.SectionPlan.Groups)
        {
            if (!parentByBlock.TryGetValue(group.FieldBlock, out var parent))
            {
                throw new InputRejection(
                    "LIGHTING_VECTOR_PARENT_MISSING",
                    $"12D container field block[{group.FieldBlock}] has no 3E61 lighting parent");
            }

            if (group.SectionIndices.Length > parent.ElementCount)
            {
                throw new InputRejection(
                    "LIGHTING_VECTOR_ROW_COUNT",
                    $"12D container field block[{group.FieldBlock}] has {group.SectionIndices.Length} rows for {parent.ElementCount} parent elements");
            }

            for (var row = 0; row < group.Offsets.Length; row++)
            {
                var expected = 100 + row * LightingVectorAnalyzer.LightingElementBytes;
                if (group.Offsets[row] != expected)
                {
                    throw new InputRejection(
                        "LIGHTING_VECTOR_CONTAINER_OFFSET",
                        $"12D container field block[{group.FieldBlock}] row {row} has offset {group.Offsets[row]}, expected {expected}");
                }
            }
        }

        var candidatesByParent = analysis.Candidates
            .SelectMany(candidate => candidate.SectionFieldBlocks.Distinct().Select(parent => (parent, candidate.BlockIndex)))
            .GroupBy(item => item.parent)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.BlockIndex).Distinct().Order().ToArray());

        var retainedElementSections = analysis.SectionPlan.Groups
            .SelectMany(group => group.SectionIndices.Take(1))
            .ToHashSet();
        foreach (var removed in analysis.SectionPlan.RemovedSectionIndices)
        {
            if (retainedElementSections.Contains(removed))
            {
                throw new InputRejection(
                    "LIGHTING_SECTION_PROJECTION",
                    $"section[{removed}] is both retained and removed");
            }
        }

        var parentEdits = analysis.ParentArrays
            .OrderBy(parent => parent.BlockIndex)
            .Select(parent =>
            {
                var candidateBlocks = candidatesByParent.TryGetValue(parent.BlockIndex, out var blocks)
                    ? blocks
                    : [];
                return new SingletonParentCountEdit
                {
                    BlockIndex = parent.BlockIndex,
                    BlockSize = parent.BlockSize,
                    CountOffset = ParentCountOffset,
                    SourceCount = UcshHeadLayout.ReadBlockUInt32(
                        source,
                        source.BlocksTable[parent.BlockIndex],
                        ParentCountOffset),
                    TargetCount = 0,
                    CandidateBlockIndices = candidateBlocks
                };
            })
            .ToArray();

        var parentArrayEdits = analysis.ParentArrays
            .Where(parent => parent.ElementCount > 1)
            .OrderBy(parent => parent.BlockIndex)
            .Select(parent =>
            {
                var row = parentSections[parent.BlockIndex][0];
                return new SingletonParentArrayEdit
                {
                    ParentBlockIndex = parent.BlockIndex,
                    FieldBlock = row.FieldBlock,
                    SectionIndex = row.Index,
                    DescriptorOffset = row.Offset,
                    SourceElementCount = (uint)parent.ElementCount,
                    TargetElementCount = 1
                };
            })
            .ToArray();
        var parentShrinkEdits = analysis.ParentArrays
            .Where(parent => parent.ElementCount > 1)
            .OrderBy(parent => parent.BlockIndex)
            .Select(parent => new SingletonParentShrinkEdit
            {
                BlockIndex = parent.BlockIndex,
                SourceSize = parent.BlockSize,
                TargetSize = LightingVectorAnalyzer.LightingElementBytes,
                RemovedOffset = LightingVectorAnalyzer.LightingElementBytes,
                RemovedBytes = checked((int)parent.BlockSize - LightingVectorAnalyzer.LightingElementBytes),
                Reason = "DROP_LIGHTING_PARENT_ELEMENTS_AFTER_FIRST"
            })
            .ToArray();
        var structureList = BuildStructureListEdits(source);
        var structureListShrinkEdits = structureList.ShrinkEdits;
        var removedBlocks = analysis.Candidates
            .Select(candidate => candidate.BlockIndex)
            .Distinct()
            .Order()
            .ToArray();
        if (removedBlocks.Length == 0)
        {
            throw new InputRejection(
                "SINGLETON_VECTOR_MISSING",
                "no 12D lighting-vector candidates were found");
        }

        foreach (var edit in structureListShrinkEdits)
        {
            if (removedBlocks.Contains(edit.BlockIndex) ||
                parentShrinkEdits.Any(parent => parent.BlockIndex == edit.BlockIndex))
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_BLOCK_OVERLAP",
                    $"structure-list block[{edit.BlockIndex}] is also projected as a removed or lighting-parent block");
            }
        }

        foreach (var edit in structureList.CountEdits)
        {
            if (removedBlocks.Contains(edit.FieldBlock) ||
                ShrinkEditsOf(parentShrinkEdits, structureListShrinkEdits).Contains(edit.FieldBlock))
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_CONTAINER_OVERLAP",
                    $"structure-list container block[{edit.FieldBlock}] is also projected as a removed, parent or structure-list target block");
            }
        }

        var removedDependencyRows = source.StructuresTable.Count(row => RemovedDependencyGroups.Contains(row.Group));
        var rootWord48 = analysis.Root.Word48;
        return new SingletonLightingPlan
        {
            Schema = "scnr-singleton-lighting-plan/1",
            Profile = DsProfileDigests.ApprovedAlgorithmProfile,
            Status = "EXECUTABLE_EXPERIMENTAL",
            CanExecute = true,
            Source = source.Input,
            SchemaRawHex = analysis.SchemaRawHex,
            Root = analysis.Root,
            RemovedBlockIndices = removedBlocks,
            RemovedSectionIndices = analysis.SectionPlan.RemovedSectionIndices,
            ParentCountEdits = parentEdits,
            ParentArrayEdits = parentArrayEdits,
            ParentShrinkEdits = parentShrinkEdits,
            StructureListShrinkEdits = structureListShrinkEdits,
            StructureListCountEdits = structureList.CountEdits,
            LiveTailRootKeys = structureList.LiveKeys,
            DroppedTailRootKeys = structureList.DroppedKeys,
            RootWord48Source = rootWord48,
            RootWord48Target = rootWord48 | RootLightingBit,
            RemovedDependencyStructureRows = removedDependencyRows,
            Operations =
            [
                "Delete every block reached from a 12D section row only after verifying consecutive 32-byte blvo refs.",
                "Keep only the element-0 12D container row per parent field block, write target=-1, drop the remaining element rows, and rank-compact surviving section block references.",
                "Set element-0 3E61 parent count at +116 to zero and reduce every multi-element parent array descriptor count to one.",
                "Shrink multi-element 3E61 parent blocks to their first 140-byte element and delete the remaining element bytes with their references.",
                "Shrink identity16 1015730F605371F41993A098E73B1E8C structure-list blocks to their first 8 header bytes.",
                "Rebuild dependency/ref/name/string/tail metadata through AsarNexus.DsCache.Scnr.Metadata.",
                "Apply metadata null-tagref patches, remove vector block data, and preserve unrelated data bytes.",
                "Set the lighting bit in the block reached by the real root section marker at +48."
            ],
            Unknowns =
            [
                "The native meaning of identity16 12D27542F641434CE1B5DDB118493B4D is not proven.",
                "The native meaning of identity16 3E61ACEC9815B134783D437AC6559074 is not proven.",
                "The native meaning of identity16 1015730F605371F41993A098E73B1E8C and its 8-byte retained header is not proven.",
                "The native meaning of parent +116 and root +48 0x40000 is not proven.",
                "Metadata string ordering remains source-normalized rather than a factory-order promise.",
                "Native acceptance and gameplay are not evaluated."
            ]
        };
    }

    private static HashSet<int> ShrinkEditsOf(
        IReadOnlyList<SingletonParentShrinkEdit> parents,
        IReadOnlyList<SingletonParentShrinkEdit> structureLists) =>
        parents.Concat(structureLists).Select(edit => edit.BlockIndex).ToHashSet();

    private static (SingletonParentShrinkEdit[] ShrinkEdits, SingletonStructureListCountEdit[] CountEdits,
        uint[] LiveKeys, uint[] DroppedKeys) BuildStructureListEdits(
        HeadLayout source)
    {
        var edits = new List<SingletonParentShrinkEdit>();
        var countEdits = new List<SingletonStructureListCountEdit>();
        var claimedBlocks = new HashSet<int>();
        var liveKeys = new HashSet<uint>();
        var droppedKeys = new HashSet<uint>();
        foreach (var section in source.SectionsTable.OrderBy(section => section.Index))
        {
            if (section.Identity16Hex != StructureListIdentity16)
            {
                continue;
            }

            if (section.TargetBlock < 0 || section.TargetBlock >= source.BlocksTable.Length)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_TARGET",
                    $"structure-list section[{section.Index}] target {section.TargetBlock} is outside the block table");
            }

            if (!claimedBlocks.Add(section.TargetBlock))
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_DUPLICATE",
                    $"structure-list block[{section.TargetBlock}] is reached by more than one section row");
            }

            var block = source.BlocksTable[section.TargetBlock];
            if (block.Size < StructureListHeaderBytes || block.Size % StructureListHeaderBytes != 0)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_SIZE",
                    $"structure-list block[{block.Index}] is {block.Size} bytes, below the retained {StructureListHeaderBytes}-byte header");
            }

            if (section.FieldBlock < 0 || section.FieldBlock >= source.BlocksTable.Length)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_CONTAINER",
                    $"structure-list section[{section.Index}] field block {section.FieldBlock} is outside the block table");
            }

            var field = source.BlocksTable[section.FieldBlock];
            var countOffset = (long)section.Offset + 16;
            if (countOffset + 4 > field.Size)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_CONTAINER",
                    $"structure-list section[{section.Index}] count at block[{field.Index}]+{countOffset} exceeds size {field.Size}");
            }

            var sourceCount = UcshHeadLayout.ReadBlockUInt32(source, field, checked((int)countOffset));
            var expectedCount = block.Size / StructureListHeaderBytes;
            if (sourceCount != expectedCount)
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_COUNT_MISMATCH",
                    $"structure-list block[{block.Index}] has {expectedCount} 8-byte entries but section[{section.Index}] container count is {sourceCount}");
            }

            countEdits.Add(new SingletonStructureListCountEdit
            {
                SectionIndex = section.Index,
                FieldBlock = field.Index,
                CountOffset = (uint)countOffset,
                SourceCount = sourceCount,
                TargetCount = 1,
                TargetBlock = block.Index
            });

            var blockStart = UcshHeadLayout.BlockDataOffset(source, block);
            liveKeys.Add(BinaryPrimitives.ReadUInt32LittleEndian(source.Payload.AsSpan(blockStart + 4)));
            for (var at = StructureListHeaderBytes; at < block.Size; at += StructureListHeaderBytes)
                droppedKeys.Add(BinaryPrimitives.ReadUInt32LittleEndian(source.Payload.AsSpan(blockStart + at + 4)));
            if (block.Size == StructureListHeaderBytes)
            {
                continue;
            }

            var header = source.Payload.AsSpan(UcshHeadLayout.BlockDataOffset(source, block), 4);
            if (!header.SequenceEqual(StructureListHeaderMagic))
            {
                throw new InputRejection(
                    "STRUCTURE_LIST_HEADER_SHAPE",
                    $"structure-list block[{block.Index}] header {Convert.ToHexString(header)} does not match the observed 3B4C4D22 shape");
            }

            edits.Add(new SingletonParentShrinkEdit
            {
                BlockIndex = block.Index,
                SourceSize = block.Size,
                TargetSize = StructureListHeaderBytes,
                RemovedOffset = StructureListHeaderBytes,
                RemovedBytes = checked((int)block.Size - StructureListHeaderBytes),
                Reason = "STRUCTURE_LIST_LIGHTING_HEADER_PRESERVE_8_BYTES"
            });
        }

        if (edits.Count != 0)
        {
            var shrunk = edits.Select(edit => edit.BlockIndex).ToHashSet();
            for (var index = 0; index < source.Counts.Records16; index++)
            {
                var at = checked(source.Record16Start + index * 16);
                var blockIndex = BinaryPrimitives.ReadInt32LittleEndian(source.Payload.AsSpan(at, 4));
                if (shrunk.Contains(blockIndex))
                {
                    throw new InputRejection(
                        "STRUCTURE_LIST_REFERENCE",
                        $"16B reference[{index}] points into structure-list block[{blockIndex}] below its retained 8-byte header");
                }
            }
        }

        return (edits.ToArray(), countEdits.ToArray(), liveKeys.Order().ToArray(), droppedKeys.Order().ToArray());
    }
}
