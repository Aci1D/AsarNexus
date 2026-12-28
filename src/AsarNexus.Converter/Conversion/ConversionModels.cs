using AsarNexus.Contracts.Control;

namespace AsarNexus.Converter.Conversion;

public sealed record CacheInfo(string Root, string Id, int Resources, string Language);

public sealed record ConversionOptions(string[]? Scenarios = null, string[]? ResourceTypes = null, string Language = "English(US)");

public sealed record OperationProgress(string Phase, long Completed = 0, long Total = 0, int Stage = 0, int Stages = 0, bool IsIndeterminate = false);

public static class ProgressSteps
{
    public const long Resolution = 1_000_000;

    public static OperationProgress Within(OperationProgress value, int step, int steps)
    {
        if (steps <= 0 || step < 0 || step >= steps) throw new ArgumentOutOfRangeException(nameof(step));
        if (value.Total <= 0 || value.Completed < 0)
            return value with { Completed = (long)step * Resolution, Total = (long)steps * Resolution, IsIndeterminate = true };
        if (steps == 1) return value;
        var fraction = (long)(Math.Clamp((decimal)value.Completed / value.Total, 0, 1) * Resolution);
        return value with { Completed = (long)step * Resolution + fraction, Total = (long)steps * Resolution };
    }
}

public sealed record ConversionProgress(
    string JobId,
    string Phase,
    long Completed,
    long Total,
    string? Resource = null,
    int Reused = 0,
    long? OverallCompleted = null,
    long? OverallTotal = null,
    int Stage = 0,
    int Stages = 0,
    long? StageCompleted = null,
    long? StageTotal = null,
    bool StageIndeterminate = false)
{
    public ConversionProgressFrame ToFrame()
    {
        double? fraction = null;
        if (!StageIndeterminate && StageTotal is > 0 && StageCompleted is >= 0)
            fraction = Math.Clamp((double)StageCompleted.Value / StageTotal.Value, 0.0, 1.0);
        else if (Total > 0 && Completed >= 0)
            fraction = Math.Clamp((double)Completed / Total, 0.0, 1.0);

        return new ConversionProgressFrame(
            JobId: JobId,
            Stage: Phase,
            StageIndex: Stage,
            StageCount: Stages,
            Completed: StageCompleted ?? Completed,
            Total: StageTotal ?? Total,
            Fraction: fraction,
            CurrentItem: Resource,
            Message: Phase,
            IsIndeterminate: StageIndeterminate);
    }
}

public sealed record ConverterInput(
    string? SourceRoot = null,
    string? CacheRoot = null,
    string? ForgeRoot = null,
    string? PackageFullName = null,
    string Mode = "campaign",
    string? PreparedId = null,
    string Language = "English(US)",
    bool KeepRebuildData = false,
    bool AllowReplace = false);

public sealed record SourceConversionResult(
    string CacheRoot,
    string SnapshotId,
    string GenerationVersion,
    int Resources,
    int Modules,
    int Routes,
    int Reused,
    long Bytes,
    long Payloads,
    bool RuntimeVerified,
    string PackageFullName = "",
    bool MenuOnlyUpdate = false);

public sealed record SourceTextureMip(int Width, int Height, int Slices, ulong Origin, ulong[] X, ulong[] Y, ulong[] Z, ulong[] Tiles);
public sealed record SourceTextureProfile(string Key, SourceTextureMip[] Mips, long ElementsChecked, long MaximumEnd, bool Exhaustive);
