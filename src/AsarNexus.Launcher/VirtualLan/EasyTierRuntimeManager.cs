using System.Security.Cryptography;

namespace AsarNexus.Launcher.VirtualLan;

/// <summary>
/// Locates and SHA-256-verifies the bundled official unmodified EasyTier win-x64 binaries
/// (<c>easytier-core.exe</c>, <c>easytier-cli.exe</c>, and its static dependency <c>Packet.dll</c>).
/// </summary>
public sealed class EasyTierRuntimeManager
{
    private readonly string? explicitOverrideDirectory;
    private readonly string bundledDirectory;

    public EasyTierRuntimeManager(
        string? explicitOverrideDirectory = null,
        string? bundledDirectory = null)
    {
        this.explicitOverrideDirectory = string.IsNullOrWhiteSpace(explicitOverrideDirectory)
            ? null
            : Path.GetFullPath(explicitOverrideDirectory);
        this.bundledDirectory = string.IsNullOrWhiteSpace(bundledDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "bin", "easytier")
            : Path.GetFullPath(bundledDirectory);
    }

    public static string DefaultRootDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AsarNexus",
            "VirtualLan");

    public VirtualLanBinaryStatus Inspect(bool verifyHashes = true)
    {
        VirtualLanBinaryStatus? mismatch = null;

        foreach (var dir in EnumerateSearchDirectories())
        {
            var status = InspectDirectory(dir, verifyHashes);
            if (status.IsReady)
                return status;
            if (status.DiagnosticCode == "VLAN_RUNTIME_HASH_MISMATCH")
                mismatch ??= status;
        }

        return mismatch ?? new VirtualLanBinaryStatus(
            IsReady: false,
            Version: VirtualLanRuntimeDescriptor.Version,
            CorePath: null,
            CliPath: null,
            DiagnosticCode: "VLAN_RUNTIME_MISSING",
            DiagnosticMessage: $"Bundled EasyTier {VirtualLanRuntimeDescriptor.Version} binaries are missing.");
    }

    public static VirtualLanBinaryStatus InspectDirectory(string directory, bool verifyHashes)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return new VirtualLanBinaryStatus(
                IsReady: false,
                Version: VirtualLanRuntimeDescriptor.Version,
                CorePath: null,
                CliPath: null,
                DiagnosticCode: "VLAN_RUNTIME_MISSING",
                DiagnosticMessage: "Virtual LAN runtime directory does not exist.");
        }

        var corePath = Path.Combine(directory, VirtualLanRuntimeDescriptor.CoreFileName);
        var cliPath = Path.Combine(directory, VirtualLanRuntimeDescriptor.CliFileName);
        var packetPath = Path.Combine(directory, VirtualLanRuntimeDescriptor.PacketDllFileName);
        if (!File.Exists(corePath) || !File.Exists(cliPath) || !File.Exists(packetPath))
        {
            return new VirtualLanBinaryStatus(
                IsReady: false,
                Version: VirtualLanRuntimeDescriptor.Version,
                CorePath: File.Exists(corePath) ? corePath : null,
                CliPath: File.Exists(cliPath) ? cliPath : null,
                DiagnosticCode: "VLAN_RUNTIME_MISSING",
                DiagnosticMessage: "EasyTier core, CLI, or Packet.dll is missing.");
        }

        if (verifyHashes)
        {
            if (!VerifyFileHash(corePath, VirtualLanRuntimeDescriptor.ExpectedCoreExeSha256))
                return HashMismatch(corePath, cliPath, VirtualLanRuntimeDescriptor.CoreFileName);

            if (!VerifyFileHash(cliPath, VirtualLanRuntimeDescriptor.ExpectedCliExeSha256))
                return HashMismatch(corePath, cliPath, VirtualLanRuntimeDescriptor.CliFileName);

            if (!VerifyFileHash(packetPath, VirtualLanRuntimeDescriptor.ExpectedPacketDllSha256))
                return HashMismatch(corePath, cliPath, VirtualLanRuntimeDescriptor.PacketDllFileName);
        }

        return new VirtualLanBinaryStatus(
            IsReady: true,
            Version: VirtualLanRuntimeDescriptor.Version,
            CorePath: corePath,
            CliPath: cliPath);
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static bool VerifyFileHash(string path, string expectedHex) =>
        string.Equals(ComputeSha256Hex(path), expectedHex, StringComparison.OrdinalIgnoreCase);

    private static VirtualLanBinaryStatus HashMismatch(string corePath, string cliPath, string fileName) => new(
        IsReady: false,
        Version: VirtualLanRuntimeDescriptor.Version,
        CorePath: corePath,
        CliPath: cliPath,
        DiagnosticCode: "VLAN_RUNTIME_HASH_MISMATCH",
        DiagnosticMessage: $"SHA-256 mismatch for {fileName}.");

    private IEnumerable<string> EnumerateSearchDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(explicitOverrideDirectory) && seen.Add(explicitOverrideDirectory))
            yield return explicitOverrideDirectory;

        var envDir = Environment.GetEnvironmentVariable(VirtualLanRuntimeDescriptor.BinaryDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            var full = Path.GetFullPath(envDir.Trim());
            if (seen.Add(full))
                yield return full;
        }

        if (seen.Add(bundledDirectory))
            yield return bundledDirectory;
    }
}
