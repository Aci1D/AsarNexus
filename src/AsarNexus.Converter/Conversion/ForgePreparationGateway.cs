using AsarNexus.Contracts.Environment;
using AsarNexus.Converter.Generation.Content;
using AsarNexus.Converter.Generation.Conversion;
using AsarNexus.Converter.Generation.Forge;
using AsarNexus.Converter.Generation.Runtime;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Conversion;

public sealed record ForgeSliceData(byte[] Bytes, long FileLength, long LastWriteFileTime);

public sealed record ForgeModuleExportResult(
    string RelativePath,
    string DestinationPath,
    long FileLength,
    long LastWriteFileTime,
    string Sha256);

/// <summary>
/// Decoupled host gateway for Forge capture/export. After Stage 3 finishes,
/// SourceCacheConverter calls ReleaseForgeSessionAsync and completes all heavy
/// conversion stages (Assets, Shaders, Modules, Audio, Runtime, Publication) 100% offline.
/// </summary>
public interface IForgePreparationGateway
{
    string ReaderMode { get; }
    Task<ForgeConversionCaptureResult> CaptureInputsAsync(ForgeConversionCaptureRequest request, CancellationToken ct = default);
    Task<ForgeSliceData> ReadForgeSliceAsync(string relativePath, long offset, int count, CancellationToken ct = default);
    Task<ForgeModuleExportResult> ExportForgeModuleAsync(string relativePath, string destinationPath, CancellationToken ct = default);
    Task ReleaseForgeSessionAsync(CancellationToken ct = default);
}

public interface IShaderValidationHost : IShaderValidator
{
}

public sealed class NativeShaderValidationHost : IShaderValidationHost
{
    private readonly NativeShaderValidator validator;
    private readonly bool ownsValidator;

    public NativeShaderValidationHost(string nativeDirectoryOrDllPath, bool openDeviceImmediately = false)
    {
        validator = new NativeShaderValidator(nativeDirectoryOrDllPath, openDeviceImmediately);
        ownsValidator = true;
    }

    public NativeShaderValidationHost(NativeShaderValidator validator, bool ownsValidator = false)
    {
        this.validator = validator ?? throw new ArgumentNullException(nameof(validator));
        this.ownsValidator = ownsValidator;
    }

    public void VerifyHash(byte[] program)
    {
        try { validator.VerifyContainerHash(program); }
        catch (NativeShaderException ex) { throw new CoreFailure(ex.Code, ex.Message, ex); }
    }

    public byte[] FinalizeAndValidate(TranslatedShader program)
    {
        var nativeBindings = new ShaderBindingNative[program.Bindings.Length];
        for (var i = 0; i < program.Bindings.Length; i++)
        {
            var b = program.Bindings[i];
            nativeBindings[i] = new ShaderBindingNative
            {
                Type = b.Type,
                Register = b.Register,
                Count = b.Count,
                Flags = b.Flags,
                Return = b.Return,
                Dimension = b.Dimension,
                Samples = b.Samples,
                ConstantBytes = b.ConstantBytes
            };
        }

        try { return validator.SignAndValidate(program.Unsigned, program.Version, nativeBindings); }
        catch (NativeShaderException ex) { throw new CoreFailure(ex.Code, ex.Message, ex); }
    }

    public void Dispose()
    {
        if (ownsValidator) validator.Dispose();
    }
}

public sealed record NativeLayout(string Guid, ulong Schema, int Size);
public sealed record NativeAudioDirectory(string RelativePath, long Length, long Modified, string TablesPath, string TablesSha256);

public sealed record ForgePreparationSnapshot(
    int Format,
    string PackageFullName,
    string ExecutableSha256,
    NativeLayout[] Layouts,
    string[] Capabilities,
    string[] TableHashes,
    string? NativeManifestId = null,
    string? SchemaId = null,
    CampaignMapMetadata[]? Maps = null,
    CachedNativeModule[]? Modules = null,
    NativeAudioDirectory[]? AudioDirectories = null);

/// <summary>
/// Offline IForgeAudioReader backed strictly by the 3 verified .bin audio table headers
/// captured during Stage 3 so AudioPreparation executes 100% offline after Forge closes.
/// </summary>
internal sealed class CachedForgeAudioReader : IForgeAudioReader
{
    private sealed record CachedEntry(byte[] Tables, long FileLength, long LastWriteFileTime);
    private readonly Dictionary<string, CachedEntry> entries;

    public CachedForgeAudioReader(string cacheRoot, IReadOnlyList<NativeAudioDirectory> directories)
    {
        entries = new Dictionary<string, CachedEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in directories)
        {
            var bytes = ContentStore.Read(cacheRoot, dir.TablesPath, 64 * 1024 * 1024);
            var actualHash = ContentStore.Hash(bytes);
            if (!string.Equals(actualHash, dir.TablesSha256, StringComparison.OrdinalIgnoreCase))
                throw new CoreFailure("CONVERSION_NATIVE_CHANGED", $"Cached audio table digest mismatch for {dir.RelativePath}.");
            _ = FileMetadata.FromAudioTables(bytes, dir.Length, dir.Modified);
            entries[dir.RelativePath.Replace('\\', '/')] = new CachedEntry(bytes, dir.Length, dir.Modified);
        }
    }

    public ForgeRead ReadAudio(string relative, long offset, int count, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var normalized = relative.Replace('\\', '/');
        if (!entries.TryGetValue(normalized, out var entry))
            throw new CoreFailure("CONVERSION_NATIVE_RESOURCE_UNAVAILABLE", $"Captured audio header not available offline: {normalized}");
        if (offset < 0 || count <= 0 || offset > entry.Tables.Length - count)
            throw new CoreFailure("CONVERSION_NATIVE_RANGE", $"Offline audio table read out of range for {normalized}: offset={offset}, count={count}, length={entry.Tables.Length}.");
        var slice = entry.Tables.AsSpan(checked((int)offset), count).ToArray();
        return new ForgeRead(slice, entry.FileLength, entry.LastWriteFileTime);
    }

    public void Dispose() { }
}
