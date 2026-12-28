using System.Text.Json.Serialization;

namespace AsarNexus.DsCache.Scnr;

public sealed record InputReceipt
{
    public required string Path { get; init; }
    public required int Bytes { get; init; }
    public required string Sha256 { get; init; }
}

internal sealed record StructureRecord
{
    public required int Index { get; init; }
    public required string KeyRawHex { get; init; }
    public required string Group { get; init; }
    public required uint StringOffset { get; init; }
    public required string StringValue { get; init; }
    public required uint AssetIdLow { get; init; }
    public required uint AssetIdHigh { get; init; }
    public required uint TagIdCandidate { get; init; }
    public required int ParentIndex { get; init; }
    public required string RawHex { get; init; }
}

internal sealed record BlockRecord
{
    public required int Index { get; init; }
    public required uint Size { get; init; }
    public required short UnknownI16 { get; init; }
    public required short SectionClass { get; init; }
    public required ulong Start { get; init; }
    public required string RawHex { get; init; }
}

internal sealed record SectionRecord
{
    public required int Index { get; init; }
    public required string Identity16Hex { get; init; }
    public required uint UnknownWord16 { get; init; }
    public required int TargetBlock { get; init; }
    public required int FieldBlock { get; init; }
    public required uint Offset { get; init; }
    public required string RawHex { get; init; }
}

public sealed record RootContainerEvidence
{
    public required int SectionIndex { get; init; }
    public required string Identity16Hex { get; init; }
    public required uint Kind { get; init; }
    public required int TargetBlock { get; init; }
    public required int FieldBlock { get; init; }
    public required uint Offset { get; init; }
    public required uint BlockSize { get; init; }
    public required short BlockSectionClass { get; init; }
    public required ulong BlockRelativeStart { get; init; }
    public required int BlockSectionBase { get; init; }
    public required int BlockAbsoluteStart { get; init; }
    public required uint Word48 { get; init; }
}

internal sealed record LightingVectorReferenceEvidence
{
    public required int ReferenceIndex { get; init; }
    public required int Offset { get; init; }
    public required string Group { get; init; }
    public required string TagId { get; init; }
    public required bool IsNullPlaceholder { get; init; }
}

internal sealed record LightingVectorCandidateEvidence
{
    public required int BlockIndex { get; init; }
    public required uint BlockSize { get; init; }
    public required int[] SectionIndices { get; init; }
    public required int[] SectionFieldBlocks { get; init; }
    public required uint[] SectionOffsets { get; init; }
    public required LightingVectorReferenceEvidence[] References { get; init; }
}

internal sealed record LightingParentElementEvidence
{
    public required int ElementIndex { get; init; }
    public required int BaseOffset { get; init; }
    public required LightingVectorReferenceEvidence[] References { get; init; }
}

internal sealed record LightingParentEvidence
{
    public required int BlockIndex { get; init; }
    public required uint BlockSize { get; init; }
    public required int ElementBytes { get; init; }
    public required int ElementCount { get; init; }
    public required int[] SectionIndices { get; init; }
    public required uint[] SectionOffsets { get; init; }
    public required bool ElementShapeMatches { get; init; }
    public required LightingParentElementEvidence[] Elements { get; init; }
}

internal sealed record SourceLightingVectorAnalysis
{
    public required string Schema { get; init; }
    public required string Status { get; init; }
    public required InputReceipt Source { get; init; }
    public required string SchemaRawHex { get; init; }
    public required RootContainerEvidence Root { get; init; }
    public required SectionSourcePlan SectionPlan { get; init; }
    public required LightingVectorCandidateEvidence[] Candidates { get; init; }
    public required LightingParentEvidence[] ParentArrays { get; init; }
    public required string[] Limitations { get; init; }
}

public sealed record SingletonParentCountEdit
{
    public required int BlockIndex { get; init; }
    public required uint BlockSize { get; init; }
    public required int CountOffset { get; init; }
    public required uint SourceCount { get; init; }
    public required uint TargetCount { get; init; }
    public required int[] CandidateBlockIndices { get; init; }
}

public sealed record SingletonParentArrayEdit
{
    public required int ParentBlockIndex { get; init; }
    public required int FieldBlock { get; init; }
    public required int SectionIndex { get; init; }
    public required uint DescriptorOffset { get; init; }
    public required uint SourceElementCount { get; init; }
    public required uint TargetElementCount { get; init; }
}

public sealed record SingletonParentShrinkEdit
{
    public required int BlockIndex { get; init; }
    public required uint SourceSize { get; init; }
    public required uint TargetSize { get; init; }
    public required int RemovedOffset { get; init; }
    public required int RemovedBytes { get; init; }
    public required string Reason { get; init; }
}

public sealed record SingletonStructureListCountEdit
{
    public required int SectionIndex { get; init; }
    public required int FieldBlock { get; init; }
    public required uint CountOffset { get; init; }
    public required uint SourceCount { get; init; }
    public required uint TargetCount { get; init; }
    public required int TargetBlock { get; init; }
}

public sealed record SingletonLightingPlan
{
    public required string Schema { get; init; }
    public required string Profile { get; init; }
    public required string Status { get; init; }
    public required bool CanExecute { get; init; }
    public required InputReceipt Source { get; init; }
    public required string SchemaRawHex { get; init; }
    public required RootContainerEvidence Root { get; init; }
    public required int[] RemovedBlockIndices { get; init; }
    public required int[] RemovedSectionIndices { get; init; }
    public required SingletonParentCountEdit[] ParentCountEdits { get; init; }
    public required SingletonParentArrayEdit[] ParentArrayEdits { get; init; }
    public required SingletonParentShrinkEdit[] ParentShrinkEdits { get; init; }
    public required SingletonParentShrinkEdit[] StructureListShrinkEdits { get; init; }
    public required SingletonStructureListCountEdit[] StructureListCountEdits { get; init; }
    public required uint[] LiveTailRootKeys { get; init; }
    public required uint[] DroppedTailRootKeys { get; init; }
    public required uint RootWord48Source { get; init; }
    public required uint RootWord48Target { get; init; }
    public required int RemovedDependencyStructureRows { get; init; }
    public required string[] Operations { get; init; }
    public required string[] Unknowns { get; init; }
}

internal sealed record HeadCounts
{
    public required uint Structures { get; init; }
    public required uint Blocks { get; init; }
    public required uint Sections { get; init; }
    public required uint Records20 { get; init; }
    public required uint Records16 { get; init; }
    public required uint Records8 { get; init; }
    public required uint StringBytes { get; init; }
    public required uint TailBytes { get; init; }
}

internal sealed record HeadLayout
{
    [JsonIgnore]
    public byte[] Payload { get; init; } = [];
    public required InputReceipt Input { get; init; }
    public required int Version { get; init; }
    public required HeadCounts Counts { get; init; }
    public required int StructureStart { get; init; }
    public required int BlockStart { get; init; }
    public required int SectionStart { get; init; }
    public required int Record20Start { get; init; }
    public required int Record16Start { get; init; }
    public required int Record8Start { get; init; }
    public required int StringStart { get; init; }
    public required int TailStart { get; init; }
    public required int UnclassifiedStart { get; init; }
    public required int DataStart { get; init; }
    public required StructureRecord[] StructuresTable { get; init; }
    public required BlockRecord[] BlocksTable { get; init; }
    public required SectionRecord[] SectionsTable { get; init; }
}

public sealed record SingletonTransformReceipt
{
    public string[] RemovedTailRootKeys { get; init; } = [];
    public required string Schema { get; init; }
    public required string Profile { get; init; }
    public required string Result { get; init; }
    public required string Status { get; init; }
    public required bool Complete { get; init; }
    public required bool NativeReady { get; init; }
    public required string NativeReadiness { get; init; }
    public required bool TargetUsedForGeneration { get; init; }
    public required InputReceipt Source { get; init; }
    public required InputReceipt Output { get; init; }
    public required SingletonLightingPlan Plan { get; init; }
    public required int StructureRecords { get; init; }
    public required int BlockRecords { get; init; }
    public required int SectionRecords { get; init; }
    public required int Metadata16Records { get; init; }
    public required int Metadata8Records { get; init; }
    public required uint StringBytes { get; init; }
    public required uint TailBytes { get; init; }
    public required uint Section2OffsetSource { get; init; }
    public required uint Section2OffsetTarget { get; init; }
    public required string Header16Through27Policy { get; init; }
    public required string Header16Through27SourceHex { get; init; }
    public required string Header16Through27SourceSha256 { get; init; }
    public required string Header16Through27OutputSha256 { get; init; }
    public required string MetadataStringPolicy { get; init; }
    public required string MetadataNamePolicy { get; init; }
    public required string AssetTagPolicy { get; init; }
    public required int RemovedReferences { get; init; }
    public required int RemovedNames { get; init; }
    public required int RemovedTailKeys { get; init; }
    public required int DataPatches { get; init; }
    public required string[] RemovedTagIds { get; init; }
    public required bool DroppedRenderGeoName { get; init; }
    public required uint RootWord48Source { get; init; }
    public required uint RootWord48Target { get; init; }
    public required string[] AppliedOperations { get; init; }
    public required string[] PreservedUnknowns { get; init; }
    public required string[] Limitations { get; init; }
    public required SingletonToolchainEvidence Toolchain { get; init; }
}

public sealed record ToolBinaryEvidence
{
    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required string Sha256 { get; init; }
    public required string LastWriteUtc { get; init; }
}

public sealed record SingletonToolchainEvidence
{
    public required ToolBinaryEvidence TransformAssembly { get; init; }
    public required ToolBinaryEvidence MetadataRebuilderAssembly { get; init; }
}

internal sealed record SingletonTransformOutput
{
    public required byte[] Payload { get; init; }
    public required SingletonTransformReceipt Receipt { get; init; }
    public required AsarNexus.DsCache.Scnr.Metadata.MetadataResult Metadata { get; init; }
}

internal sealed class InputRejection(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
