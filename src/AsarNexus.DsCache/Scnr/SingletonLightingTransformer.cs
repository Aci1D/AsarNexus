using System.Buffers.Binary;
using System.Security.Cryptography;
using AsarNexus.Contracts.Coop;

namespace AsarNexus.DsCache.Scnr;

internal static class SingletonLightingTransformer
{
    public static SingletonLightingPlan BuildPlan(HeadLayout source) =>
        SingletonLightingPlanner.BuildPlan(source);

    public static SingletonTransformOutput Transform(HeadLayout source)
    {
        var plan = SingletonLightingPlanner.BuildPlan(source);
        var removedBlocks = plan.RemovedBlockIndices.ToHashSet();
        var removedSections = plan.RemovedSectionIndices.ToHashSet();
        var shrinkEdits = plan.ParentShrinkEdits.Concat(plan.StructureListShrinkEdits).ToArray();
        var shrinkSizes = shrinkEdits.ToDictionary(edit => edit.BlockIndex, edit => edit.TargetSize);
        var dataProjection = SingletonLightingEmitter.BuildDataProjection(source, removedBlocks, shrinkEdits);
        var blockMap = SingletonLightingEmitter.BuildBlockMap(source.BlocksTable.Length, removedBlocks);
        var targetSizes = source.BlocksTable
            .ToDictionary(
                block => block.Index,
                block => shrinkSizes.TryGetValue(block.Index, out var size) ? size : block.Size);
        var removedTailRoots = plan.DroppedTailRootKeys.Except(plan.LiveTailRootKeys).ToHashSet();
        var liveTailRoots = plan.LiveTailRootKeys.ToHashSet();
        var metadata = RebuildMetadata(source, blockMap, plan, targetSizes, removedTailRoots, liveTailRoots);
        var blocks = SingletonLightingEmitter.BuildBlocks(source, removedBlocks, dataProjection, shrinkSizes);
        var sections = SectionTransformer.ProjectSections(source, removedSections, removedBlocks);
        var record20 = source.Payload.AsSpan(source.Record20Start, checked((int)source.Counts.Records20 * 20)).ToArray();
        var unknown = source.Payload.AsSpan(source.UnclassifiedStart, source.DataStart - source.UnclassifiedStart).ToArray();
        var data = SingletonLightingEmitter.BuildData(source, metadata, plan, removedBlocks, dataProjection);
        var dataStart = checked(
            UcshHeadLayout.PrefixBytes +
            metadata.Dependencies.Length +
            blocks.Length +
            sections.Length +
            record20.Length +
            metadata.References.Length +
            metadata.Names.Length +
            metadata.Strings.Length +
            metadata.Tail.Length +
            unknown.Length);
        var output = new byte[checked(dataStart + data.Length)];
        source.Payload.AsSpan(0, UcshHeadLayout.PrefixBytes).CopyTo(output);
        WriteUInt32(output, 28, checked((uint)metadata.Dependencies.Length / UcshHeadLayout.StructureBytes));
        WriteUInt32(output, 32, checked((uint)blocks.Length / UcshHeadLayout.BlockBytes));
        WriteUInt32(output, 36, checked((uint)sections.Length / UcshHeadLayout.SectionBytes));
        WriteUInt32(output, 40, checked((uint)record20.Length / 20));
        WriteUInt32(output, 44, checked((uint)metadata.References.Length / 16));
        WriteUInt32(output, 48, checked((uint)metadata.Names.Length / 8));
        WriteUInt32(output, 52, checked((uint)metadata.Strings.Length));
        WriteUInt32(output, 56, checked((uint)metadata.Tail.Length));
        WriteUInt32(output, 60, checked((uint)dataStart));
        WriteUInt32(output, 64, checked((uint)dataProjection.TargetSection2Offset));

        var cursor = UcshHeadLayout.PrefixBytes;
        cursor = Copy(metadata.Dependencies, output, cursor);
        cursor = Copy(blocks, output, cursor);
        cursor = Copy(sections, output, cursor);
        cursor = Copy(record20, output, cursor);
        cursor = Copy(metadata.References, output, cursor);
        cursor = Copy(metadata.Names, output, cursor);
        cursor = Copy(metadata.Strings, output, cursor);
        cursor = Copy(metadata.Tail, output, cursor);
        cursor = Copy(unknown, output, cursor);
        cursor = Copy(data, output, cursor);
        if (cursor != output.Length)
        {
            throw new InvalidOperationException($"singleton payload assembly ended at {cursor}, expected {output.Length}");
        }

        if (!output.AsSpan(16, 12).SequenceEqual(source.Payload.AsSpan(16, 12)))
        {
            throw new InvalidOperationException("singleton payload changed SOURCE_PRESERVE_UNVERIFIED header bytes 16..27");
        }

        var parsed = UcshHeadLayout.Parse(output, "singleton.payload");
        SingletonLightingEmitter.ValidateReferenceBounds(parsed);
        SingletonLightingEmitter.ValidateParentElementShape(parsed, plan, blockMap);
        SingletonLightingEmitter.ValidateStructureListShape(parsed, plan, blockMap);
        var outputHash = Convert.ToHexString(SHA256.HashData(output));
        var sourceHeaderHash = Convert.ToHexString(SHA256.HashData(source.Payload.AsSpan(16, 12)));
        var outputHeaderHash = Convert.ToHexString(SHA256.HashData(output.AsSpan(16, 12)));
        return new SingletonTransformOutput
        {
            Payload = output,
            Metadata = metadata,
            Receipt = new SingletonTransformReceipt
            {
                Schema = "scnr-singleton-lighting-transform/1",
                RemovedTailRootKeys = removedTailRoots.Order().Select(k => k.ToString("X8")).ToArray(),
                Profile = DsProfileDigests.ApprovedAlgorithmProfile,
                Result = "EXPERIMENTAL_SOURCE_ONLY_PAYLOAD_WRITTEN",
                Status = "EXPERIMENTAL_UNVERIFIED",
                Complete = false,
                NativeReady = false,
                NativeReadiness = "UNKNOWN",
                TargetUsedForGeneration = false,
                Source = source.Input,
                Output = new InputReceipt
                {
                    Path = "singleton.payload",
                    Bytes = output.Length,
                    Sha256 = outputHash
                },
                Plan = plan,
                StructureRecords = metadata.Dependencies.Length / UcshHeadLayout.StructureBytes,
                BlockRecords = blocks.Length / UcshHeadLayout.BlockBytes,
                SectionRecords = sections.Length / UcshHeadLayout.SectionBytes,
                Metadata16Records = metadata.References.Length / 16,
                Metadata8Records = metadata.Names.Length / 8,
                StringBytes = checked((uint)metadata.Strings.Length),
                TailBytes = checked((uint)metadata.Tail.Length),
                Section2OffsetSource = dataProjection.SourceSection2Offset,
                Section2OffsetTarget = dataProjection.TargetSection2Offset,
                Header16Through27Policy = "SOURCE_PRESERVE_UNVERIFIED",
                Header16Through27SourceHex = Convert.ToHexString(source.Payload.AsSpan(16, 12)),
                Header16Through27SourceSha256 = sourceHeaderHash,
                Header16Through27OutputSha256 = outputHeaderHash,
                MetadataStringPolicy = "NORMALIZE_SEMANTIC_STRING_OFFSETS_AND_LIVE_BOUNDARIES",
                MetadataNamePolicy = metadata.RemovedNames > 0
                    ? "DELETE_RENDER_GEO_SAMPLE_RULE"
                    : "SOURCE_NAMES_PRESERVED",
                AssetTagPolicy =
                    "SOURCE_ASSET_AND_TAG_FIELDS_PRESERVED_IN_RETAINED_ROWS_LIGHTING_DEPENDENCY_REMOVALS_REPORTED",
                RemovedReferences = metadata.RemovedReferences,
                RemovedNames = metadata.RemovedNames,
                RemovedTailKeys = metadata.RemovedTailKeys,
                DataPatches = metadata.DataPatches.Count +
                    plan.ParentCountEdits.Length +
                    plan.ParentArrayEdits.Length +
                    plan.StructureListCountEdits.Length +
                    1,
                RemovedTagIds = metadata.RemovedTagIds.Order().Select(value => $"{value:x8}").ToArray(),
                DroppedRenderGeoName = metadata.RemovedNames > 0,
                RootWord48Source = plan.RootWord48Source,
                RootWord48Target = plan.RootWord48Target,
                AppliedOperations = plan.Operations,
                PreservedUnknowns = plan.Unknowns,
                Limitations =
                [
                    "Generation consumes only the supplied source payload and derived source rules.",
                    "Target payload comparison is a separate post-generation observer operation.",
                    "No digest repair, module assembly, native load, client admission or gameplay is claimed.",
                    "The output is experimental; native readiness is UNKNOWN rather than a claim that generation did not occur.",
                    "Header bytes 16..27 are preserved from source and remain unverified.",
                    "Metadata strings are normalized by live NUL-boundary semantics rather than factory byte ordering."
                ],
                Toolchain = CaptureToolchain()
            }
        };
    }

    private static AsarNexus.DsCache.Scnr.Metadata.MetadataResult RebuildMetadata(
        HeadLayout source,
        IReadOnlyDictionary<int, int> blockMap,
        SingletonLightingPlan plan,
        IReadOnlyDictionary<int, uint> targetBlockSizes,
        IReadOnlySet<uint> removedTailRoots,
        IReadOnlySet<uint> liveTailRoots)
    {
        AsarNexus.DsCache.Scnr.Metadata.MetadataResult result;
        try
        {
            result = AsarNexus.DsCache.Scnr.Metadata.MetadataRebuilder.Rebuild(
                source.Payload,
                blockMap,
                new HashSet<uint>(),
                dropRenderGeoName: true,
                targetBlockSizes,
                removedTailRootKeys: removedTailRoots,
                liveTailRootKeys: liveTailRoots);
        }
        catch (InvalidDataException exception)
        {
            throw new InputRejection("METADATA_REBUILD_REJECTED", exception.Message);
        }

        if (result.Dependencies.Length % 24 != 0 ||
            result.References.Length % 16 != 0 ||
            result.Names.Length % 8 != 0)
        {
            throw new InputRejection("METADATA_STRIDE", "external rebuilder returned a non-integral table stride");
        }

        var expectedStructures = source.StructuresTable.Length - plan.RemovedDependencyStructureRows;
        if (result.Dependencies.Length != expectedStructures * 24)
        {
            throw new InputRejection(
                "METADATA_COUNT_MISMATCH",
                $"dependency rows were {result.Dependencies.Length / 24}, expected {expectedStructures}");
        }

        if (result.NativeAcceptance != "NOT_EVALUATED")
        {
            throw new InputRejection(
                "METADATA_ACCEPTANCE_OVERCLAIM",
                $"external rebuilder reported acceptance {result.NativeAcceptance}");
        }

        var removedBlocks = plan.RemovedBlockIndices.ToHashSet();
        var invalidPatch = result.DataPatches.FirstOrDefault(patch => removedBlocks.Contains(patch.SourceBlock));
        if (invalidPatch is not null)
        {
            throw new InputRejection(
                "METADATA_PATCH_REMOVED_BLOCK",
                $"metadata patch targets removed source block {invalidPatch.SourceBlock}");
        }

        return result;
    }

    private static int Copy(byte[] source, byte[] destination, int cursor)
    {
        source.CopyTo(destination.AsSpan(cursor));
        return checked(cursor + source.Length);
    }

    private static void WriteUInt32(byte[] output, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset, 4), value);

    internal static SingletonToolchainEvidence CaptureToolchain()
    {
        var current = ToolBinaryIdentity.GetCurrent();
        var evidence = new ToolBinaryEvidence
        {
            Path = current.FileName,
            Bytes = current.Bytes,
            Sha256 = current.Sha256,
            LastWriteUtc = current.LastWriteUtc
        };

        return new SingletonToolchainEvidence
        {
            TransformAssembly = evidence,
            MetadataRebuilderAssembly = evidence
        };
    }
}
