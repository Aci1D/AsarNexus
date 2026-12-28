namespace AsarNexus.DsCache.Scnr;

internal sealed record SectionContainerGroup(
    string Identity16Hex,
    int FieldBlock,
    int[] SectionIndices,
    uint[] Offsets,
    int RootSectionIndex,
    int RootTargetBlock,
    int[] TargetBlockIndices,
    int[] RemovedSectionIndices);

internal sealed record SectionSourcePlan(
    string RuleId,
    string Identity16Hex,
    string SchemaRawHex,
    string Status,
    SectionContainerGroup[] Groups,
    int[] CandidateTargetBlockIndices,
    int[] RemovedSectionIndices);

internal static class SectionTransformer
{
    public const string RootContainerIdentity16 = "12D27542F641434CE1B5DDB118493B4D";

    public static SectionSourcePlan PlanKnownRootContainers(HeadLayout source)
    {
        var groups = source.SectionsTable
            .Where(section => section.Identity16Hex == RootContainerIdentity16)
            .GroupBy(section => section.FieldBlock)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var rows = group.OrderBy(section => section.Offset).ThenBy(section => section.Index).ToArray();
                return new SectionContainerGroup(
                    RootContainerIdentity16,
                    group.Key,
                    rows.Select(row => row.Index).ToArray(),
                    rows.Select(row => row.Offset).ToArray(),
                    rows[0].Index,
                    rows[0].TargetBlock,
                    rows.Select(row => row.TargetBlock).Distinct().Order().ToArray(),
                    rows.Skip(1).Select(row => row.Index).ToArray());
            })
            .ToArray();
        var candidates = groups
            .SelectMany(group => group.TargetBlockIndices)
            .Where(index => index >= 0)
            .Distinct()
            .Order()
            .ToArray();

        return new SectionSourcePlan(
            "LIGHTING_OVERLAY_ROOT_CONTAINER_V1",
            RootContainerIdentity16,
            Convert.ToHexString(source.Payload.AsSpan(8, 8)),
            groups.Length == 0 ? "NO_SOURCE_ROWS" : "SOURCE_SHAPE_OBSERVED",
            groups,
            candidates,
            groups.SelectMany(group => group.RemovedSectionIndices).Order().ToArray());
    }

    public static byte[] ProjectSections(
        HeadLayout source,
        IReadOnlySet<int> removedSections,
        IReadOnlySet<int> removedBlocks)
    {
        var sections = source.SectionsTable
            .Where(section => !removedSections.Contains(section.Index))
            .ToArray();
        var containerTransformActive = removedSections.Count > 0 || removedBlocks.Count > 0;
        var output = new byte[checked(sections.Length * UcshHeadLayout.SectionBytes)];
        for (var index = 0; index < sections.Length; index++)
        {
            var section = sections[index];
            var sourceAt = source.SectionStart + section.Index * UcshHeadLayout.SectionBytes;
            var targetAt = index * UcshHeadLayout.SectionBytes;
            source.Payload.AsSpan(sourceAt, UcshHeadLayout.SectionBytes).CopyTo(output.AsSpan(targetAt));
            var targetBlock = containerTransformActive &&
                              section.Identity16Hex == RootContainerIdentity16
                ? -1
                : RemapBlockReference(section.TargetBlock, removedBlocks);
            WriteInt32(output, targetAt + 20, targetBlock);
            WriteInt32(output, targetAt + 24, RemapBlockReference(section.FieldBlock, removedBlocks));
        }

        return output;
    }

    public static int RemapBlockReference(int value, IReadOnlySet<int> removedBlocks)
    {
        if (value < 0)
        {
            return value;
        }

        return value - removedBlocks.Count(removed => removed >= 0 && removed <= value);
    }

    public static SectionRecord[] ProjectRows(
        HeadLayout source,
        IReadOnlySet<int> removedSections,
        IReadOnlySet<int> removedBlocks) =>
        source.SectionsTable
            .Where(section => !removedSections.Contains(section.Index))
            .Select(section => section with
            {
                Index = -1,
                TargetBlock = (removedSections.Count > 0 || removedBlocks.Count > 0) &&
                              section.Identity16Hex == RootContainerIdentity16
                    ? -1
                    : RemapBlockReference(section.TargetBlock, removedBlocks),
                FieldBlock = RemapBlockReference(section.FieldBlock, removedBlocks)
            })
            .ToArray();

    private static void WriteInt32(byte[] bytes, int offset, int value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), value);
}
