using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AsarNexus.Probe.Core.Platform;

namespace AsarNexus.Probe.Core.Transport;

[SupportedOSPlatform("windows")]
internal static class ProbeStager
{
    internal sealed record StagedProbe(string Injector, string Probe, string Diagnostics, string Telemetry);

    internal static StagedProbe Stage(string nativeDirectory, string forgeState, SecurityIdentifier forgeSid)
    {
        var native = Path.GetFullPath(nativeDirectory);
        var injector = Path.Combine(native, "AsarNexus.InjectorHost.exe");
        var diagnostics = CampaignBundleIndex.ReadBytes(Path.Combine(native, "AsarNexus.Diagnostics.dll"), 32 * 1024 * 1024);
        var probe = CampaignBundleIndex.ReadBytes(Path.Combine(native, "AsarNexus.ForgeProbe.dll"), 32 * 1024 * 1024);
        using (var executable = File.OpenRead(injector)) VerifyPe(executable, isDll: false);
        using (var image = new MemoryStream(diagnostics, writable: false))
            VerifyPe(image, isDll: true, "AsarInitializeGame", "AsarInitialize");
        using (var image = new MemoryStream(probe, writable: false))
            VerifyPe(image, isDll: true, "AsarProbe", "AsarStartProbePipe", "AsarProbeDisplayContract");

        static string Key(byte[] image) => Convert.ToHexStringLower(SHA256.HashData(image).AsSpan(0, 8));
        var root = Path.Combine(forgeState, "AsarNexus", "preparation", Key(diagnostics));
        Directory.CreateDirectory(root);
        AppContainerSecurity.EnsureStagingExecutable(root, forgeSid);
        var diagnosticPath = Path.Combine(root, "AsarNexus.Diagnostics.dll");
        var probePath = Path.Combine(root, $"AsarNexus.ForgeProbe.{Key(probe)}.dll");
        StageImage(diagnosticPath, diagnostics);
        StageImage(probePath, probe);
        var telemetry = Path.Combine(root, "telemetry");
        Directory.CreateDirectory(telemetry);
        AppContainerSecurity.EnsureDirectoryWritable(telemetry, forgeSid);
        return new(injector, probePath, diagnosticPath, telemetry);
    }

    internal static async Task InjectAndStartPipeAsync(StagedProbe staged, WindowsPackages.ForgeProcess forge,
        string pipeName, CancellationToken cancellationToken)
    {
        var session = Guid.NewGuid().ToString("N");
        var output = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "AsarNexus", "diagnostics", session);
        Directory.CreateDirectory(output);
        var name = @"\\.\pipe\" + pipeName;
        string[] args = ["--inject-probe", forge.Pid.ToString(CultureInfo.InvariantCulture),
            forge.CreationFileTime.ToString(CultureInfo.InvariantCulture), forge.PackageFullName,
            staged.Probe, "-", staged.Diagnostics, "-", staged.Telemetry, name];
        var context = new Dictionary<string, string>
        {
            ["ASAR_SESSION_ID"] = session,
            ["ASAR_DIAGNOSTICS_ROOT"] = output
        };
        var (exitCode, reply) = await WindowsPackages.RunInjectorAsync(staged.Injector, args, cancellationToken, context)
            .ConfigureAwait(false);
        if (exitCode != 0 && reply.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
            code.ValueEquals("FORGE_PROBE_RESTART_REQUIRED"))
            throw new ForgeOperationException("FORGE_PROBE_RESTART_REQUIRED",
                "Forge still has a probe from another installation loaded. Exit Forge before starting it with this package.");
        if (exitCode != 0 || !reply.TryGetProperty("status", out var status) || status.GetString() != "ready" ||
            !reply.TryGetProperty("pipe", out var pipe) || pipe.GetString() != name ||
            !reply.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var echoedPid) || echoedPid != forge.Pid ||
            !reply.TryGetProperty("creation", out var creation) || !creation.TryGetInt64(out var time) || time != forge.CreationFileTime)
            throw new ForgeOperationException("FORGE_PROBE_NOT_READY", "InjectorHost did not confirm this Forge process and pipe.");
    }

    private static void StageImage(string path, byte[] content)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length)
        {
            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(content))) return;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static void VerifyPe(Stream stream, bool isDll, params string[] requiredExports)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        if (headers.CoffHeader.Machine != Machine.Amd64 || headers.IsDll != isDll ||
            headers.PEHeader is not { Magic: PEMagic.PE32Plus } header)
            throw new BadImageFormatException("Expected an AMD64 PE32+ image with the configured kind.");
        if (requiredExports.Length == 0) return;
        var exports = header.ExportTableDirectory;
        if (exports.RelativeVirtualAddress <= 0 || exports.Size < 40)
            throw new BadImageFormatException("The native library is missing its export directory.");
        var directory = pe.GetSectionData(exports.RelativeVirtualAddress);
        if (directory.Length < 40)
            throw new BadImageFormatException("The export directory is truncated.");
        var data = directory.GetContent(0, 40).AsSpan();
        var functionCount = BinaryPrimitives.ReadInt32LittleEndian(data[20..]);
        var nameCount = BinaryPrimitives.ReadInt32LittleEndian(data[24..]);
        if (nameCount is <= 0 or > 65536 || functionCount is <= 0 or > 65536)
            throw new BadImageFormatException("Invalid native export table count.");
        var funcs = pe.GetSectionData(BinaryPrimitives.ReadInt32LittleEndian(data[28..])).GetContent(0, functionCount * 4).AsSpan();
        var names = pe.GetSectionData(BinaryPrimitives.ReadInt32LittleEndian(data[32..])).GetContent(0, nameCount * 4).AsSpan();
        var ordinals = pe.GetSectionData(BinaryPrimitives.ReadInt32LittleEndian(data[36..])).GetContent(0, nameCount * 2).AsSpan();
        var missing = requiredExports.ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < nameCount && missing.Count != 0; i++)
        {
            var nameRva = BinaryPrimitives.ReadInt32LittleEndian(names[(i * 4)..]);
            var block = pe.GetSectionData(nameRva);
            var name = block.GetContent(0, Math.Min(block.Length, 256)).AsSpan();
            var length = name.IndexOf((byte)0);
            if (length <= 0) throw new BadImageFormatException("Invalid native export name.");
            var spelling = Encoding.ASCII.GetString(name[..length]);
            if (!missing.Contains(spelling)) continue;
            var ordinal = BinaryPrimitives.ReadUInt16LittleEndian(ordinals[(i * 2)..]);
            if (ordinal >= functionCount) throw new BadImageFormatException($"Invalid ordinal for {spelling}.");
            var function = BinaryPrimitives.ReadInt32LittleEndian(funcs[(ordinal * 4)..]);
            if (function <= 0 || function >= header.SizeOfImage ||
                (uint)(function - exports.RelativeVirtualAddress) < (uint)exports.Size ||
                pe.GetSectionData(function).Length == 0)
                throw new BadImageFormatException($"Export {spelling} is not a local entry point.");
            missing.Remove(spelling);
        }
        if (missing.Count > 0) throw new BadImageFormatException($"Missing exports: {string.Join(", ", missing)}.");
    }
}
