using System.Buffers.Binary;

namespace AsarNexus.DsCache.Scnr;

internal static class LightingVectorAnalyzer
{
    public const string RootSectionIdentity16 = "2E88AEEF1D4DC90D6ACB58A3405D8734";
    public const string LightingParentIdentity16 = "3E61ACEC9815B134783D437AC6559074";
    public const uint RootSectionKind = 0x00010000;
    public const int LightingElementBytes = 140;

    public static SourceLightingVectorAnalysis AnalyzeSource(HeadLayout source)
    {
        var root = ObserveRoot(source);
        var sectionPlan = SectionTransformer.PlanKnownRootContainers(source);
        var references = ReadReferences(source);
        var candidates = BuildCandidates(source, sectionPlan, references);
        var parentArrays = ObserveParentArrays(source, references);

        return new SourceLightingVectorAnalysis
        {
            Schema = "scnr-source-lighting-vector-analysis/1",
            Status = "SOURCE_HYPOTHESIS_ONLY",
            Source = source.Input,
            SchemaRawHex = Convert.ToHexString(source.Payload.AsSpan(8, 8)),
            Root = root,
            SectionPlan = sectionPlan,
            Candidates = candidates,
            ParentArrays = parentArrays,
            Limitations =
            [
                "The 12D and 3E61 identity16 values and the observed field offsets are not assigned native semantic names.",
                "Candidate discovery does not imply that a scene policy should delete the candidate blocks.",
                "Parent lighting element counts are inferred from 140-byte block layout and reference shape; the native tagblock counter location is not proven.",
                "No target payload, native consumer or gameplay state is consulted."
            ]
        };
    }

    public static RootContainerEvidence ObserveRoot(HeadLayout layout)
    {
        var markers = layout.SectionsTable
            .Where(section =>
                section.Identity16Hex == RootSectionIdentity16 &&
                section.UnknownWord16 == RootSectionKind &&
                section.FieldBlock == -1 &&
                section.Offset == 0)
            .ToArray();
        if (markers.Length != 1)
        {
            throw new InputRejection(
                "ROOT_SECTION_MARKER",
                $"expected one root section marker, got {markers.Length}");
        }

        var marker = markers[0];
        if (marker.TargetBlock < 0 || marker.TargetBlock >= layout.BlocksTable.Length)
        {
            throw new InputRejection(
                "ROOT_BLOCK_REFERENCE",
                $"root section[{marker.Index}] target {marker.TargetBlock} is outside the block table");
        }

        var block = layout.BlocksTable[marker.TargetBlock];
        if (block.Size < 52)
        {
            throw new InputRejection(
                "ROOT_BLOCK_SHAPE",
                $"root block[{block.Index}] has {block.Size} bytes, expected at least 52");
        }

        return new RootContainerEvidence
        {
            SectionIndex = marker.Index,
            Identity16Hex = marker.Identity16Hex,
            Kind = marker.UnknownWord16,
            TargetBlock = marker.TargetBlock,
            FieldBlock = marker.FieldBlock,
            Offset = marker.Offset,
            BlockSize = block.Size,
            BlockSectionClass = block.SectionClass,
            BlockRelativeStart = block.Start,
            BlockSectionBase = UcshHeadLayout.BlockSectionBase(layout, block),
            BlockAbsoluteStart = UcshHeadLayout.BlockDataOffset(layout, block),
            Word48 = UcshHeadLayout.ReadBlockUInt32(layout, block, 48)
        };
    }

    public static LightingParentEvidence[] ObserveParentArrays(
        HeadLayout layout,
        IReadOnlyList<LightingVectorReferenceEvidence>? references = null)
    {
        references ??= ReadReferences(layout);
        var sectionsByBlock = layout.SectionsTable
            .Where(section => section.Identity16Hex == LightingParentIdentity16 && section.TargetBlock >= 0)
            .GroupBy(section => section.TargetBlock)
            .OrderBy(group => group.Key);
        var result = new List<LightingParentEvidence>();
        foreach (var sectionGroup in sectionsByBlock)
        {
            if (sectionGroup.Key >= layout.BlocksTable.Length)
            {
                throw new InputRejection(
                    "LIGHTING_PARENT_REFERENCE",
                    $"lighting parent section target {sectionGroup.Key} is outside the block table");
            }

            var block = layout.BlocksTable[sectionGroup.Key];
            var rows = sectionGroup.OrderBy(section => section.Offset).ThenBy(section => section.Index).ToArray();
            var blockReferences = references
                .Where(reference => GetReferenceBlockIndex(layout, reference.ReferenceIndex) == block.Index)
                .OrderBy(reference => reference.Offset)
                .ToArray();
            var elementCount = block.Size % LightingElementBytes == 0
                ? checked((int)(block.Size / LightingElementBytes))
                : 0;
            var elements = BuildParentElements(blockReferences, elementCount);
            var expectedOffsets = Enumerable.Range(0, elementCount)
                .SelectMany(element => new[] { element * LightingElementBytes + 4, element * LightingElementBytes + 36, element * LightingElementBytes + 68 })
                .ToArray();
            var expectedGroups = Enumerable.Range(0, elementCount)
                .SelectMany(_ => new[] { "strl", "stlm", "LigS" })
                .ToArray();
            var shapeMatches =
                block.Size > 0 &&
                elementCount > 0 &&
                blockReferences.Length == expectedOffsets.Length &&
                blockReferences.Select(reference => reference.Offset).SequenceEqual(expectedOffsets) &&
                blockReferences
                    .Select((reference, index) =>
                        reference.IsNullPlaceholder ||
                        reference.Group == expectedGroups[index])
                    .All(value => value);

            result.Add(new LightingParentEvidence
            {
                BlockIndex = block.Index,
                BlockSize = block.Size,
                ElementBytes = LightingElementBytes,
                ElementCount = elementCount,
                SectionIndices = rows.Select(row => row.Index).ToArray(),
                SectionOffsets = rows.Select(row => row.Offset).ToArray(),
                ElementShapeMatches = shapeMatches,
                Elements = elements
            });
        }

        return result.ToArray();
    }

    private static LightingVectorCandidateEvidence[] BuildCandidates(
        HeadLayout layout,
        SectionSourcePlan sectionPlan,
        IReadOnlyList<LightingVectorReferenceEvidence> references)
    {
        var sectionsByTarget = layout.SectionsTable
            .Where(section =>
                section.Identity16Hex == SectionTransformer.RootContainerIdentity16 &&
                section.TargetBlock >= 0)
            .GroupBy(section => section.TargetBlock);
        var candidates = new List<LightingVectorCandidateEvidence>();
        foreach (var sectionGroup in sectionsByTarget.OrderBy(group => group.Key))
        {
            if (sectionGroup.Key >= layout.BlocksTable.Length)
            {
                throw new InputRejection(
                    "LIGHTING_VECTOR_REFERENCE",
                    $"12D section target {sectionGroup.Key} is outside the block table");
            }

            var block = layout.BlocksTable[sectionGroup.Key];
            var blockReferences = references
                .Where(reference => GetReferenceBlockIndex(layout, reference.ReferenceIndex) == block.Index)
                .OrderBy(reference => reference.Offset)
                .ToArray();
            var expectedCount = block.Size % 32 == 0 ? checked((int)(block.Size / 32)) : -1;
            var matches =
                expectedCount > 0 &&
                blockReferences.Length == expectedCount &&
                blockReferences.Select((reference, index) => reference.Offset == index * 32).All(value => value) &&
                blockReferences.All(reference => reference.Group == "blvo" || reference.IsNullPlaceholder);
            if (!matches)
            {
                throw new InputRejection(
                    "LIGHTING_VECTOR_SHAPE",
                    $"12D target block[{block.Index}] is not one or more consecutive 32-byte blvo tagrefs");
            }

            var sections = sectionGroup.OrderBy(section => section.Offset).ThenBy(section => section.Index).ToArray();
            candidates.Add(new LightingVectorCandidateEvidence
            {
                BlockIndex = block.Index,
                BlockSize = block.Size,
                SectionIndices = sections.Select(section => section.Index).ToArray(),
                SectionFieldBlocks = sections.Select(section => section.FieldBlock).ToArray(),
                SectionOffsets = sections.Select(section => section.Offset).ToArray(),
                References = blockReferences
            });
        }

        var derived = candidates.Select(candidate => candidate.BlockIndex).Order().ToArray();
        if (!derived.SequenceEqual(sectionPlan.CandidateTargetBlockIndices))
        {
            throw new InputRejection(
                "LIGHTING_VECTOR_CENSUS",
                "section-derived candidate blocks do not match the section source plan");
        }

        return candidates.ToArray();
    }

    private static LightingVectorReferenceEvidence[] ReadReferences(HeadLayout layout)
    {
        var references = new List<LightingVectorReferenceEvidence>();
        for (var index = 0; index < layout.Counts.Records16; index++)
        {
            var at = checked(layout.Record16Start + index * 16);
            var blockIndex = BinaryPrimitives.ReadInt32LittleEndian(layout.Payload.AsSpan(at, 4));
            if (blockIndex < 0 || blockIndex >= layout.BlocksTable.Length)
            {
                throw new InputRejection(
                    "REFERENCE_BLOCK_INDEX",
                    $"16B reference[{index}] block index {blockIndex} is outside the block table");
            }

            var offset = BinaryPrimitives.ReadUInt32LittleEndian(layout.Payload.AsSpan(at + 4, 4));
            if (offset > int.MaxValue)
            {
                throw new InputRejection(
                    "REFERENCE_OFFSET",
                    $"16B reference[{index}] offset {offset} is too large");
            }

            var block = layout.BlocksTable[blockIndex];
            if ((long)offset + 32 > block.Size)
            {
                throw new InputRejection(
                    "REFERENCE_BOUNDS",
                    $"16B reference[{index}] [{offset}, {offset + 32}) exceeds block[{blockIndex}] size {block.Size}");
            }

            var absolute = checked(UcshHeadLayout.BlockDataOffset(layout, block) + (int)offset);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(layout.Payload.AsSpan(absolute + 8, 4));
            var tagId = BinaryPrimitives.ReadUInt32LittleEndian(layout.Payload.AsSpan(absolute + 12, 4));
            var groupBytes = layout.Payload.AsSpan(absolute + 24, 4).ToArray();
            Array.Reverse(groupBytes);
            var rawGroupAllInvalid = layout.Payload.AsSpan(absolute + 24, 4).IndexOfAnyExcept((byte)0xff) < 0;
            references.Add(new LightingVectorReferenceEvidence
            {
                ReferenceIndex = index,
                Offset = checked((int)offset),
                Group = System.Text.Encoding.ASCII.GetString(groupBytes),
                TagId = $"{tagId:x8}",
                IsNullPlaceholder = size == 0 && tagId == uint.MaxValue && rawGroupAllInvalid
            });
        }

        return references.ToArray();
    }

    private static LightingParentElementEvidence[] BuildParentElements(
        LightingVectorReferenceEvidence[] references,
        int elementCount)
    {
        var elements = new List<LightingParentElementEvidence>();
        for (var element = 0; element < elementCount; element++)
        {
            var baseOffset = element * LightingElementBytes;
            elements.Add(new LightingParentElementEvidence
            {
                ElementIndex = element,
                BaseOffset = baseOffset,
                References = references
                    .Where(reference =>
                        reference.Offset >= baseOffset &&
                        reference.Offset < baseOffset + LightingElementBytes)
                    .ToArray()
            });
        }

        return elements.ToArray();
    }

    private static int GetReferenceBlockIndex(HeadLayout layout, int referenceIndex)
    {
        var at = checked(layout.Record16Start + referenceIndex * 16);
        return BinaryPrimitives.ReadInt32LittleEndian(layout.Payload.AsSpan(at, 4));
    }
}
