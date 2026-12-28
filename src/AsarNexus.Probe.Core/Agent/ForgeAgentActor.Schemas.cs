using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Agent;

[SupportedOSPlatform("windows")]
public sealed partial class ForgeAgentActor
{
    private const string SchemaProfile = "forge-1.194.6192.2-schemas-1";
    private const uint SchemaLookupRva = 0x29EE790u;
    private const uint SchemaRegistryRva = 0x6CB56D8u;

    private static readonly byte[] SchemaLookupGuard = Convert.FromHexString(
        "4883ec084c8b153d6f2c044c8bd948891c24498bc2498b5208807a190075434c8b4908488b4a28493bc97c137509498b0b48394a207c08488bc2488b12eb04488b5210807a190074da493bc27414488b50284c3bca7c0b750c488b482049390b7d03498bc2488b1c24493bc274094883c0304883c408c333c04883c408c3");

    private static readonly (uint Rva, byte[] Bytes)[] LegacySchemaGuards =
    [
        (0x29044b0u, Convert.FromHexString("493bd07503b001c3488d05e9390801488bc84c8d0def3908010f1f8000000000483911740c4883c108493bc975f232c0c3493bc9750a32c0c30f1f80000000004c390074094883c008493bc1ebe6493bc174e3483bc80f93c0c3")),
        (0x14f54e0u, Convert.FromHexString("493bd07503b001c3488d05a9611102488bc84c8d0daf6111020f1f8000000000483911740c4883c108493bc975f232c0c3493bc9750a32c0c30f1f80000000004c390074094883c008493bc1ebe6493bc174e3483bc80f93c0c3")),
        (0xa7ba60u, Convert.FromHexString("493bd0742148b8537170113925fc91483bd0750f48b8b7111d53d742c0924c3bc0740332c0c3b001c3")),
        (0x119fac0u, Convert.FromHexString("493bd0742148b8bd5c29ef0f642262483bd0750f48b8a17106a79814a44f4c3bc0740332c0c3b001c3")),
        (0x3987ea8u, Convert.FromHexString("1b08328ec63abd7526388b73cb72018f")),
        (0x360b698u, Convert.FromHexString("57480236502293c30415b644b359534c")),
        (0x28b8320u, Convert.FromHexString("493bd07503b001c3488d0541e70b01488bc84c8d0d57e70b010f1f8000000000483911740c4883c108493bc975f232c0c3493bc9750a32c0c30f1f80000000004c390074094883c008493bc1ebe6493bc174e3483bc80f93c0c3")),
        (0x3976a70u, Convert.FromHexString("b6b051626d649d3730494da18e5df4c908013127d5b3aa6937e74cf32c808601")),
        (0x290a0c0u, Convert.FromHexString("493bd07503b001c348b860141420836a4ec9483bd0751548b840114c226fd61db34c3bc07506b801000000c333c0c3")),
    ];

    private static readonly CapturedNativeLegacyAcceptance[] SupportedLegacySchemas =
    [
        new("873a3c7935406c5095fc3bbfe49b45f0", "75bd3ac68e32081b", "8f0172cb738b3826"),
        new("0cf698cea2431e8337675597e2a20d2d", "4fa41498a70671a1", "6222640fef295cbd"),
        new("46e72696024560c8b6584cac8130f914", "c393225036024857", "4c5359b344b61504"),
        new("2e88aeef1d4dc90d6acb58a3405d8734", "92c042d7531d11b7", "91fc253911707153"),
        new("66fbc6ffc84e908860918db9de7c0afa", "379d646d6251b0b6", "0186802cf34ce737"),
        new("66fbc6ffc84e908860918db9de7c0afa", "c9f45d8ea14d4930", "0186802cf34ce737"),
        new("66fbc6ffc84e908860918db9de7c0afa", "69aab3d527310108", "0186802cf34ce737"),
        new("782ed8f78c4b07197294d480c100d67b", "b31dd66f224c1140", "c94e6a8320141460"),
    ];

    private static async Task<(string RelativePath, string Sha256, int Count)> CaptureNativeSchemasAsync(
        WindowsPackages.ForgeProcess forge, string packageFullName, string cacheDir, CancellationToken ct)
    {
        if (packageFullName != WindowsPackages.ForgeFullName)
            throw OpFault("FORGE_VERSION_UNSUPPORTED", "This Forge version requires a different campaign compatibility profile.");
        var deadline = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snapshot = CaptureNativeSchemasOnce(forge, packageFullName, ct);
                var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, NativeSchemaJsonContext.Default.CapturedNativeSchemaSnapshot);
                var sha256 = Convert.ToHexString(SHA256.HashData(json));
                var relative = $"archive/converter/generated/native-schemas/{sha256.ToLowerInvariant()}.json";
                WriteContentAddressedAtomically(cacheDir, relative, json);
                return (relative, sha256, snapshot.Structures.Length);
            }
            catch (ForgeOperationException error) when (
                error.Code is "FORGE_SCHEMAS_NOT_READY" or "FORGE_SCHEMA_POINTER" or "FORGE_SCHEMA_CHANGED" &&
                Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private static CapturedNativeSchemaSnapshot CaptureNativeSchemasOnce(
        WindowsPackages.ForgeProcess forge, string packageFullName, CancellationToken ct)
    {
        using var readHandle = forge.OpenReadMemoryHandle();
        using var process = Process.GetProcessById(forge.Pid);
        if (process.HasExited || !process.ProcessName.Equals("halo5forge", StringComparison.OrdinalIgnoreCase) ||
            process.StartTime.ToUniversalTime().ToFileTimeUtc() != forge.CreationFileTime)
            throw OpFault("FORGE_PROCESS_IDENTITY", "Forge process identity changed before reading schemas.");
        var imageBase = checked((ulong)(process.MainModule?.BaseAddress
            ?? throw OpFault("CONVERSION_NATIVE_MEMORY_READ", "Forge main module address unavailable.")));
        forge.VerifyReadIdentity(readHandle);

        var lookup = ReadForgeMemory(readHandle, forge, checked(imageBase + SchemaLookupRva), SchemaLookupGuard.Length);
        if (!lookup.AsSpan().SequenceEqual(SchemaLookupGuard))
            throw OpFault("FORGE_SCHEMA_GUARD", "Forge schema lookup bytes differ from supported build.");
        var first = ReadSchemaTree(readHandle, forge, imageBase, ct);
        forge.VerifyReadIdentity(readHandle);
        var second = ReadSchemaTree(readHandle, forge, imageBase, ct);
        forge.VerifyReadIdentity(readHandle);
        if (!first.SequenceEqual(second) ||
            !ReadForgeMemory(readHandle, forge, checked(imageBase + SchemaLookupRva), SchemaLookupGuard.Length).AsSpan().SequenceEqual(lookup))
            throw OpFault("FORGE_SCHEMA_CHANGED", "Forge schema layouts changed during capture.");

        foreach (var (rva, expected) in LegacySchemaGuards)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReadForgeMemory(readHandle, forge, checked(imageBase + rva), expected.Length).AsSpan().SequenceEqual(expected))
                throw OpFault("FORGE_LEGACY_SCHEMA_GUARD", "Forge legacy layout compatibility guard differs from supported build.");
        }

        foreach (var item in SupportedLegacySchemas)
        {
            if (!first.Any(s => s.Guid == item.Guid && s.Schema == item.NativeSchema))
                throw OpFault("FORGE_LEGACY_SCHEMA_GUARD", "Forge schema registry is missing an expected legacy layout identity.");
        }

        forge.VerifyReadIdentity(readHandle);
        return new(1, SchemaProfile, packageFullName, first, SupportedLegacySchemas.ToArray());
    }

    private static CapturedNativeSchema[] ReadSchemaTree(
        SafeProcessHandle readHandle, WindowsPackages.ForgeProcess forge, ulong imageBase, CancellationToken ct)
    {
        static void Pointer(ulong value)
        {
            if (value < 0x10000 || value > 0x00007ffffffffff0 || (value & 7) != 0)
                throw OpFault("FORGE_SCHEMA_POINTER", "Invalid schema registry pointer.");
        }

        var sentinel = U64(ReadForgeMemory(readHandle, forge, checked(imageBase + SchemaRegistryRva), 8), 0);
        Pointer(sentinel);
        var root = U64(ReadForgeMemory(readHandle, forge, checked(sentinel + 8), 8), 0);
        Pointer(root);

        var pending = new Stack<ulong>();
        pending.Push(root);
        var visited = new HashSet<ulong>();
        var structures = new Dictionary<string, CapturedNativeSchema>(StringComparer.Ordinal);
        while (pending.TryPop(out var address))
        {
            ct.ThrowIfCancellationRequested();
            Pointer(address);
            if (address == sentinel) continue;
            if (!visited.Add(address) || visited.Count > 20000)
                throw OpFault("FORGE_SCHEMA_TREE", "Schema tree cycle or size limit exceeded.");
            var node = ReadForgeMemory(readHandle, forge, address, 56);
            if (node[25] != 0) throw OpFault("FORGE_SCHEMA_TREE", "Unexpected sentinel node in schema tree.");
            pending.Push(U64(node, 0));
            pending.Push(U64(node, 16));
            var def = U64(node, 48);
            Pointer(def);
            var data = ReadForgeMemory(readHandle, forge, def, 0x98);
            if (!data.AsSpan(16, 16).SequenceEqual(node.AsSpan(32, 16))) continue;
            var guid = Convert.ToHexString(node.AsSpan(32, 16)).ToLowerInvariant();
            var size = U32(data, 40);
            if (size > 64 * 1024 * 1024) throw OpFault("FORGE_SCHEMA_SIZE", "A Forge structure exceeds supported size.");
            if (!structures.TryAdd(guid, new(guid, size, U64(data, 144).ToString("x16"))))
                throw OpFault("FORGE_SCHEMA_DUPLICATE", "Duplicate schema identity.");
        }

        if (structures.Count < 100)
            throw OpFault("FORGE_SCHEMAS_NOT_READY", "Forge is still loading its layout registry.");
        return structures.Values.OrderBy(static x => x.Guid, StringComparer.Ordinal).ToArray();
    }

    private static unsafe byte[] ReadForgeMemory(
        SafeProcessHandle readHandle, WindowsPackages.ForgeProcess forge, ulong address, int count)
    {
        forge.VerifyReadIdentity(readHandle);
        if (count < 0 || count > 16 * 1024 * 1024 || address < 0x10000 || address > 0x00007fffffffffffUL - (uint)count)
            throw OpFault("CONVERSION_NATIVE_MEMORY_RANGE", "Native schema memory read is out of range.");
        var bytes = new byte[count];
        fixed (byte* buffer = bytes)
            if (!ReadProcessMemory(readHandle, (nint)address, buffer, (nuint)count, out var read) || read != (nuint)count)
                throw OpFault("CONVERSION_NATIVE_MEMORY_READ", "Could not read Forge schema memory.");
        return bytes;
    }

    private static string[] ValidateAudioPackagePaths(string[]? requested)
    {
        if (requested is null) return DefaultAudioPackages;
        foreach (var path in requested)
        {
            var standard = path is "sound/win/SFX/soundbank.pck" or "sound/win/SFX/soundstream.pck";
            var voice = path.StartsWith("sound/win/", StringComparison.Ordinal) && path.EndsWith("/soundvoice.pck", StringComparison.Ordinal) &&
                path["sound/win/".Length..^"/soundvoice.pck".Length] is { Length: > 0 and <= 40 } lang &&
                lang.All(static c => char.IsAsciiLetter(c) || c is '(' or ')' or '-');
            if (!standard && !voice) throw OpFault("CONVERSION_AUDIO_PATH_INVALID", $"Unsupported Forge audio package path: {path}.");
        }
        return requested;
    }

    private static int ParseAudioTableLength(byte[] header, long fileLength)
    {
        if (header.Length < 28 || !header.AsSpan(0, 4).SequenceEqual("AKPK"u8) || U32(header, 8) != 1)
            throw OpFault("AUDIO_HEADER_INVALID", "Forge audio package header is invalid.");
        var length = U32(header, 4) + 8L;
        var parts = 28L + U32(header, 12) + U32(header, 16) + U32(header, 20) + U32(header, 24);
        if (length != parts || length > fileLength || length > 128L * 1024 * 1024)
            throw OpFault("AUDIO_HEADER_INVALID", "Forge audio table length is truncated or exceeds 128 MiB.");
        return checked((int)length);
    }

    private static void WriteContentAddressedAtomically(string cacheDir, string relative, byte[] bytes)
    {
        var target = CampaignBundleIndex.Child(cacheDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target) && new FileInfo(target).Length == bytes.Length && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) return;
        CampaignBundleIndex.WriteAtomically(target, bytes);
    }

    private static bool IsLocalFullPath(string? value) =>
        DsRuntimeReader.IsAllowedLocalRoot(value);

    private static void EnsurePathsSeparate(string a, string b, string errorCode)
    {
        var left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) + Path.DirectorySeparatorChar;
        var right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)) + Path.DirectorySeparatorChar;
        if (left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase))
            throw OpFault(errorCode, "Output path must not overlap the Forge installation directory.");
    }

    private static JsonElement DecodeProbeJson(ProbeFrame frame) { using var doc = JsonDocument.Parse(frame.Bytes.AsMemory(ProbeFrame.DataOffset, checked((int)frame.Returned))); return doc.RootElement.Clone(); }
    private static bool JsonFlag(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    private static uint JsonU32(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetUInt32(out var n) ? n : 0;
    private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
    private static ForgeOperationException OpFault(string code, string message) => new(code, message);
}

internal sealed record CapturedNativeSchema(string Guid, uint Size, string Schema);
internal sealed record CapturedNativeLegacyAcceptance(string Guid, string SourceSchema, string NativeSchema);
internal sealed record CapturedNativeSchemaSnapshot(
    int Format,
    string Profile,
    string PackageFullName,
    CapturedNativeSchema[] Structures,
    CapturedNativeLegacyAcceptance[]? Legacy = null);

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(CapturedNativeSchemaSnapshot))]
internal sealed partial class NativeSchemaJsonContext : JsonSerializerContext;
