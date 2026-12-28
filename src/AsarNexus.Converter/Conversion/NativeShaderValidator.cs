using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace AsarNexus.Converter.Conversion;

[StructLayout(LayoutKind.Sequential)]
public struct ShaderBindingNative
{
    public uint Type, Register, Count, Flags, Return, Dimension, Samples, ConstantBytes;
}

[StructLayout(LayoutKind.Sequential)]
public struct ShaderValidationResult
{
    public uint Version, Bindings, ConstantBuffers, FeatureLevel;
}

public sealed record ShaderSelfCheckResult(string SampleHashHex, bool HardwareDeviceAvailable, int DeviceHResult);

public sealed class NativeShaderException(string code, int hresult, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
    public int HResultCode { get; } = hresult;
}

public sealed unsafe class NativeShaderValidator : IDisposable
{
    public const string DllFileName = "AsarNexus.ShaderTools.dll";
    private const int ErrorInvalidArg = unchecked((int)0x80070057);
    private const int ErrorCrc = unchecked((int)0x80070017);

    private readonly delegate* unmanaged[Stdcall]<byte*, uint, byte*, int> asarShaderHash;
    private readonly delegate* unmanaged[Stdcall]<nint*, int> asarShaderOpen;
    private readonly delegate* unmanaged[Stdcall]<nint, void> asarShaderClose;
    private readonly delegate* unmanaged[Stdcall]<nint, byte*, uint, uint, ShaderBindingNative*, uint, ShaderValidationResult*, int> asarShaderValidateSession;

    private readonly object lifecycleGate = new();
    private nint library;
    private nint device;

    public NativeShaderValidator(string nativeDirectoryOrDllPath, bool openDeviceImmediately = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectoryOrDllPath);
        LibraryPath = nativeDirectoryOrDllPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(nativeDirectoryOrDllPath)
            : Path.GetFullPath(Path.Combine(nativeDirectoryOrDllPath, DllFileName));

        try { library = NativeLibrary.Load(LibraryPath); }
        catch (Exception ex)
        {
            throw new NativeShaderException("SHADER_TOOLS_LOAD_FAILED", ex.HResult, $"Could not load '{LibraryPath}': {ex.Message}", ex);
        }

        try
        {
            asarShaderHash = (delegate* unmanaged[Stdcall]<byte*, uint, byte*, int>)NativeLibrary.GetExport(library, "AsarShaderHash");
            asarShaderOpen = (delegate* unmanaged[Stdcall]<nint*, int>)NativeLibrary.GetExport(library, "AsarShaderOpen");
            asarShaderClose = (delegate* unmanaged[Stdcall]<nint, void>)NativeLibrary.GetExport(library, "AsarShaderClose");
            asarShaderValidateSession = (delegate* unmanaged[Stdcall]<nint, byte*, uint, uint, ShaderBindingNative*, uint, ShaderValidationResult*, int>)
                NativeLibrary.GetExport(library, "AsarShaderValidateSession");
            if (openDeviceImmediately) OpenSession();
        }
        catch { Dispose(); throw; }
    }

    ~NativeShaderValidator() => ReleaseNative();

    public string LibraryPath { get; }
    public bool HasOpenSession => Volatile.Read(ref device) != 0;

    public void OpenSession()
    {
        lock (lifecycleGate)
        {
            ThrowIfDisposed();
            if (device != 0) return;

            nint opened = 0;
            var hr = asarShaderOpen(&opened);
            GC.KeepAlive(this);
            if (hr < 0 || opened == 0)
            {
                if (opened != 0)
                {
                    asarShaderClose(opened);
                    GC.KeepAlive(this);
                }
                throw new NativeShaderException("SHADER_DEVICE_UNAVAILABLE", hr, $"The graphics driver could not prepare shader validation (0x{hr:x8}).");
            }

            if (library == 0)
            {
                asarShaderClose(opened);
                GC.KeepAlive(this);
                throw new ObjectDisposedException(nameof(NativeShaderValidator));
            }

            Volatile.Write(ref device, opened);
        }
    }

    public void CloseSession()
    {
        lock (lifecycleGate)
        {
            var current = Interlocked.Exchange(ref device, 0);
            if (current != 0 && asarShaderClose != null)
            {
                asarShaderClose(current);
                GC.KeepAlive(this);
            }
        }
    }

    public byte[] HashBytes(ReadOnlySpan<byte> dxbcContainer)
    {
        var hash = new byte[16];
        HashBytes(dxbcContainer, hash);
        return hash;
    }

    public void HashBytes(ReadOnlySpan<byte> dxbcContainer, Span<byte> destination16)
    {
        ThrowIfDisposed();
        if (destination16.Length < 16)
            throw new ArgumentException("Destination span must be at least 16 bytes.", nameof(destination16));
        if (dxbcContainer.Length < 32)
            throw new NativeShaderException("SHADER_CONTAINER_INVALID", ErrorInvalidArg, "The shader container is too short to contain a DXBC header.");

        fixed (byte* dataPtr = dxbcContainer)
        fixed (byte* hashPtr = destination16)
        {
            var hr = asarShaderHash(dataPtr, (uint)dxbcContainer.Length, hashPtr);
            GC.KeepAlive(this);
            if (hr < 0)
                throw new NativeShaderException("SHADER_CONTAINER_INVALID", hr, $"The shader container checksum could not be calculated (0x{hr:x8}).");
        }
    }

    public void VerifyContainerHash(ReadOnlySpan<byte> dxbcContainer)
    {
        Span<byte> computed = stackalloc byte[16];
        HashBytes(dxbcContainer, computed);
        if (!computed.SequenceEqual(dxbcContainer.Slice(4, 16)))
            throw new NativeShaderException("SHADER_SOURCE_CHECKSUM", ErrorCrc, "A shader program does not match its source container checksum.");
    }

    public ShaderValidationResult Validate(
        ReadOnlySpan<byte> signedDxbcContainer,
        uint expectedVersion,
        ReadOnlySpan<ShaderBindingNative> expectedBindings)
    {
        if (signedDxbcContainer.Length < 32)
            throw new NativeShaderException("SHADER_CONTAINER_INVALID", ErrorInvalidArg, "The shader container is too short to validate.");

        lock (lifecycleGate)
        {
            ThrowIfDisposed();
            if (device == 0) OpenSession();

            var currentDevice = device;
            ShaderValidationResult result = default;
            fixed (byte* dataPtr = signedDxbcContainer)
            fixed (ShaderBindingNative* bindingsPtr = expectedBindings)
            {
                var hr = asarShaderValidateSession(
                    currentDevice, dataPtr, (uint)signedDxbcContainer.Length, expectedVersion,
                    expectedBindings.IsEmpty ? null : bindingsPtr, (uint)expectedBindings.Length, &result);
                GC.KeepAlive(this);
                if (hr < 0 || result.Version != expectedVersion || result.Bindings != (uint)expectedBindings.Length)
                    throw new NativeShaderException("SHADER_DRIVER_REJECTED", hr, $"The graphics driver or reflection check rejected a converted shader (0x{hr:x8}).");
            }

            return result;
        }
    }

    public byte[] SignAndValidate(
        ReadOnlySpan<byte> unsignedDxbcContainer,
        uint expectedVersion,
        ReadOnlySpan<ShaderBindingNative> expectedBindings)
    {
        if (unsignedDxbcContainer.Length < 32)
            throw new NativeShaderException("SHADER_CONTAINER_INVALID", ErrorInvalidArg, "The shader container is too short to contain a DXBC header.");
        var signed = unsignedDxbcContainer.ToArray();
        HashBytes(signed, signed.AsSpan(4, 16));
        _ = Validate(signed, expectedVersion, expectedBindings);
        VerifyContainerHash(signed);
        return signed;
    }

    public static ShaderSelfCheckResult SelfCheckAot(string nativeDir, bool requireHardwareDevice = false)
    {
        using var validator = new NativeShaderValidator(nativeDir, openDeviceImmediately: false);

        Span<byte> sample = stackalloc byte[32];
        "DXBC"u8.CopyTo(sample);
        BinaryPrimitives.WriteUInt32LittleEndian(sample.Slice(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(sample.Slice(24, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(sample.Slice(28, 4), 0u);

        var firstHash = validator.HashBytes(sample);
        var secondHash = validator.HashBytes(sample);
        if (firstHash.Length != 16 || !firstHash.AsSpan().SequenceEqual(secondHash))
            throw new InvalidOperationException("AsarShaderHash did not produce deterministic 16-byte digests.");
        if (firstHash.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidOperationException("AsarShaderHash returned an all-zero digest for a valid DXBC container.");

        firstHash.CopyTo(sample.Slice(4, 16));
        validator.VerifyContainerHash(sample);

        sample[4] ^= 0x01;
        var checksumRejected = false;
        try { validator.VerifyContainerHash(sample); }
        catch (NativeShaderException ex) when (ex.Code == "SHADER_SOURCE_CHECKSUM") { checksumRejected = true; }
        if (!checksumRejected)
            throw new InvalidOperationException("VerifyContainerHash did not reject a corrupted DXBC hash.");

        var hardwareAvailable = false;
        var deviceHr = 0;
        try
        {
            validator.OpenSession();
            if (!validator.HasOpenSession)
                throw new InvalidOperationException("OpenSession succeeded without recording an active D3D11 device.");
            validator.CloseSession();
            if (validator.HasOpenSession)
                throw new InvalidOperationException("CloseSession did not clear the active D3D11 device.");
            validator.OpenSession();
            hardwareAvailable = validator.HasOpenSession;
        }
        catch (NativeShaderException ex) when (!requireHardwareDevice && ex.Code == "SHADER_DEVICE_UNAVAILABLE")
        {
            deviceHr = ex.HResultCode;
        }

        return new ShaderSelfCheckResult(Convert.ToHexString(firstHash), hardwareAvailable, deviceHr);
    }

    public void Dispose() { ReleaseNative(); GC.SuppressFinalize(this); }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref library) == 0, this);

    private void ReleaseNative()
    {
        lock (lifecycleGate)
        {
            var current = Interlocked.Exchange(ref device, 0);
            if (current != 0 && asarShaderClose != null) asarShaderClose(current);
            var lib = Interlocked.Exchange(ref library, 0);
            if (lib != 0) NativeLibrary.Free(lib);
        }
    }
}
