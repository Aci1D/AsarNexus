using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.V2.Tests.Agent;

internal static class TransportSuite
{
    internal static void Register(TestRegistry registry)
    {
        registry.Add("Agent", "CacheHandleRejectsEscapeAndAcceptsRootJunction", CacheHandleBoundary);
        registry.Add("Agent", "LateReplyRetainsRemoteHandle", LateReplyRetainsRemoteHandle);
        registry.Add("Agent", "StaticProbePeAndContentAddressedStaging", StaticProbePeAndContentAddressedStaging);
        registry.Add("Agent", "ForgeLoopbackExemptionChecksAndIntentPolicy", ForgeLoopbackExemptionChecksAndIntentPolicy);
        registry.Add("Agent", "ScopedCacheAclIgnoresUnreferencedLegacyDirsAndZeroWritesWhenCovered", ScopedCacheAclIgnoresUnreferencedLegacyDirsAndZeroWritesWhenCovered);
    }

    private static void CacheHandleBoundary()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("asarnexus-cache-path-").FullName;
        var linkedRoot = Path.Combine(temp, "cache-link");
        var directoryEscape = Path.Combine(temp, "real-cache", "campaign", "outside-link");
        var preparedEscape = Path.Combine(temp, "real-cache", "runtime", "inputs", "outside-link");
        try
        {
            var cache = Path.Combine(temp, "real-cache");
            var outside = Path.Combine(temp, "outside");
            Directory.CreateDirectory(Path.Combine(cache, "campaign"));
            Directory.CreateDirectory(Path.Combine(cache, "base"));
            Directory.CreateDirectory(Path.Combine(cache, "runtime", "inputs"));
            Directory.CreateDirectory(outside);
            var file = Path.Combine(outside, "marker.module");
            File.WriteAllBytes(file, [4, 7]);
            File.WriteAllBytes(Path.Combine(cache, "campaign", "module.bin"), [8, 9]);
            var link = Path.Combine(cache, "campaign", "escape.module");
            var escaped = "campaign/escape.module";
            try
            {
                File.CreateSymbolicLink(link, file);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 5 or 1314)
            {
                CreateJunction(directoryEscape, outside);
                escaped = "campaign/outside-link/marker.module";
                Console.WriteLine("Agent.CacheHandle used an NTFS directory junction for the internal reparse point.");
            }
            CreateJunction(linkedRoot, cache);
            var forgeSid = AppContainerSecurity.DeriveForgeSid();
            AppContainerSecurity.EnsureCacheDirectoriesReadable(linkedRoot, forgeSid);
            var acl = new DirectoryInfo(Path.Combine(cache, "campaign")).GetAccessControl().GetSecurityDescriptorBinaryForm();
            AppContainerSecurity.EnsureCacheDirectoriesReadable(linkedRoot, forgeSid);
            TestAssert.True(acl.AsSpan().SequenceEqual(new DirectoryInfo(Path.Combine(cache, "campaign"))
                .GetAccessControl().GetSecurityDescriptorBinaryForm()), "The second ACL check preserves the existing descriptor.");
            using var verified = new AppContainerSecurity.VerifiedCacheRoot(linkedRoot);
            using var legitimate = verified.OpenVerifiedCacheAssetHandle("campaign/module.bin", 2);
            Span<byte> actual = stackalloc byte[2];
            RandomAccess.Read(legitimate, actual, 0);
            TestAssert.True(actual.SequenceEqual(new byte[] { 8, 9 }), "A top-level junction resolves to the legitimate cache.");
            try
            {
                using var forbidden = verified.OpenVerifiedCacheAssetHandle(escaped, 2);
                throw new InvalidOperationException("Outside asset was opened.");
            }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_FILE_OUTSIDE_CACHE", error.Code, "A cache-internal link cannot expose outside data.");
            }

            verified.PublishPreparedFile("runtime/inputs/prepared/inside.bin", [6, 2]);
            TestAssert.True(File.ReadAllBytes(Path.Combine(cache, "runtime", "inputs", "prepared", "inside.bin"))
                .AsSpan().SequenceEqual(new byte[] { 6, 2 }), "Publication follows a legitimate cache-root junction.");
            CreateJunction(preparedEscape, outside);
            try
            {
                verified.PublishPreparedFile("runtime/inputs/outside-link/generated/outside.bin", [1]);
                throw new InvalidOperationException("Prepared data escaped the cache.");
            }
            catch (ForgeOperationException error)
            {
                TestAssert.Equal("CAMPAIGN_FILE_OUTSIDE_CACHE", error.Code, "Publication rejects an internal reparse point.");
                TestAssert.True(!Directory.Exists(Path.Combine(outside, "generated")), "Publication leaves the external directory untouched.");
            }
        }
        finally
        {
            if (Directory.Exists(linkedRoot)) Directory.Delete(linkedRoot);
            if (Directory.Exists(directoryEscape)) Directory.Delete(directoryEscape);
            if (Directory.Exists(preparedEscape)) Directory.Delete(preparedEscape);
            Directory.Delete(temp, recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateJunction(string path, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Arguments = $"""/d /v:off /c mklink /J "{path}" "{target}" """
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot create a test junction.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            process.Kill();
            throw new TimeoutException("Creating the test junction timed out.");
        }
        TestAssert.True(process.ExitCode == 0, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }

    private static async Task LateReplyRetainsRemoteHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = "asarnexus-step03-test-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = ForgeProbeTransport.CreateLocalProbePipe(name, security);
        await using var native = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var listening = server.WaitForConnectionAsync(deadline.Token);
        await native.ConnectAsync(deadline.Token);
        await listening;
        var released = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ForgeProbeTransport(server, _ => (nint)0x1234, handle => released.TrySetResult(handle),
            _ => Task.FromResult(false), () => false);
        await using (probe)
        {
            using var fixture = new SafeFileHandle(0, ownsHandle: false);
            var first = probe.ExchangeAsync(new(7) { Requested = 1 }, TimeSpan.FromMilliseconds(250), deadline.Token, fixture);
            var packet = new byte[ProbeFrame.Size + ForgeProbeTransport.EnvelopeSize];
            await native.ReadExactlyAsync(packet, deadline.Token);
            TestAssert.Equal(0x4e505242u, BinaryPrimitives.ReadUInt32LittleEndian(packet), "NPRB envelope magic.");
            TestAssert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(8)), "First request ID.");
            TestAssert.Equal(0x1234ul, BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(16 + ProbeFrame.DataOffset)),
                "The duplicated handle reaches the probe frame.");
            await TestAssert.ThrowsAsync<TimeoutException>(async () => _ = await first, "The caller can time out.");
            TestAssert.True(!released.Task.IsCompleted && probe.PendingHandleCount == 1, "The timed-out remote handle stays open.");
            var second = probe.ExchangeAsync(new(12), TimeSpan.FromSeconds(3), deadline.Token);
            await native.WriteAsync(packet, deadline.Token);
            TestAssert.Equal((nint)0x1234, await released.Task.WaitAsync(deadline.Token), "Only the matched late reply releases the handle.");
            var duplicateReply = (byte[])packet.Clone();
            await native.ReadExactlyAsync(packet, deadline.Token);
            TestAssert.Equal(2ul, BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(8)), "The next request has a new envelope.");
            TestAssert.Equal(12u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(24)), "The next request keeps its own opcode.");
            await native.WriteAsync(duplicateReply, deadline.Token);
            await native.WriteAsync(packet, deadline.Token);
            TestAssert.Equal(12u, (await second).Opcode, "A stale reply cannot satisfy the following request.");
            TestAssert.Equal(0, probe.PendingHandleCount, "All acknowledged copies were released.");
        }
    }

    private static void StaticProbePeAndContentAddressedStaging()
    {
        if (!OperatingSystem.IsWindows()) return;
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AsarNexus.slnx"))) root = root.Parent;
        TestAssert.True(root is not null, "Locate the native build directory.");
        var native = Path.Combine(root!.FullName, "artifacts", "native", "injector", "Release");
        var temp = Directory.CreateTempSubdirectory("asarnexus-probe-stage-").FullName;
        try
        {
            var sid = AppContainerSecurity.DeriveForgeSid();
            var first = ProbeStager.Stage(native, temp, sid);
            var second = ProbeStager.Stage(native, temp, sid);
            TestAssert.Equal(first, second, "The same bytes reuse the same staged path.");
            var file = Path.GetFileName(first.Probe);
            TestAssert.True(file.StartsWith("AsarNexus.ForgeProbe.", StringComparison.Ordinal) &&
                file.Length == "AsarNexus.ForgeProbe.".Length + 16 + ".dll".Length,
                "Probe staging uses a 16-digit content key.");
            using var image = File.OpenRead(first.Probe);
            try
            {
                ProbeStager.VerifyPe(image, true, "MissingProbeExport");
                throw new InvalidOperationException("PE verification accepted a missing export.");
            }
            catch (BadImageFormatException) { }
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private static void ForgeLoopbackExemptionChecksAndIntentPolicy()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string family = WindowsPackages.ForgeFamily;

        // 1. Strict word-boundary matching (case-insensitive, no System.Xml).
        TestAssert.True(AppContainerSecurity.ContainsPackageExemption($"[1] Name: {family.ToLowerInvariant()}\r\n", family),
            "Matches exact lowercase package family bounded by whitespace.");
        TestAssert.True(AppContainerSecurity.ContainsPackageExemption(family, family),
            "Matches exact package family spanning entire string.");
        TestAssert.True(AppContainerSecurity.ContainsPackageExemption($"\"{family}\"", family),
            "Matches package family bounded by punctuation.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption($"{family}2", family),
            "Rejects trailing token character.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption($"x{family}", family),
            "Rejects leading token character.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption($"prefix.{family}", family),
            "Rejects dotted prefix token.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption($"{family}-beta", family),
            "Rejects hyphenated suffix token.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption($"{family}_alt", family),
            "Rejects underscored suffix token.");
        TestAssert.True(!AppContainerSecurity.ContainsPackageExemption("", family),
            "Rejects empty output.");

        // 2. Fast path: AlreadyExempt calls only -s and does not attempt -a.
        var calls = new List<string>();
        var already = AppContainerSecurity.EnsureForgeLoopbackExempt(args =>
        {
            calls.Add(string.Join(' ', args));
            return (0, $"List of Loopback Exempt AppContainers\r\n[1] Name: {family.ToLowerInvariant()}\r\n");
        });
        TestAssert.Equal(LoopbackExemptionOutcome.AlreadyExempt, already.Outcome, "Already exempt detected on fast path.");
        TestAssert.True(already.IsReady && calls.Count == 1 && calls[0] == "LoopbackExempt -s",
            "Fast path invokes only CheckNetIsolation LoopbackExempt -s.");

        // 3. Auto-add path: missing on -s -> calls -a -n=microsoft.halo5forge_8wekyb3d8bbwe -> Added.
        calls.Clear();
        var added = AppContainerSecurity.EnsureForgeLoopbackExempt(args =>
        {
            calls.Add(string.Join(' ', args));
            return calls.Count == 1 ? (0, "No exemptions configured.") : (0, "OK.");
        });
        TestAssert.Equal(LoopbackExemptionOutcome.Added, added.Outcome, "Missing exemption is added automatically.");
        TestAssert.True(added.IsReady && calls.Count == 2 &&
            calls[1] == "LoopbackExempt -a -n=microsoft.halo5forge_8wekyb3d8bbwe",
            "Auto-add passes lowercase Forge family to CheckNetIsolation.");

        // 4. Elevation failure split: StandbyLocal requires a loopback exemption, MainMenu tolerates the failure.
        var denied = AppContainerSecurity.EnsureForgeLoopbackExempt(args =>
            args.Count == 2 ? (0, "") : (5, "Access is denied."));
        TestAssert.Equal(LoopbackExemptionOutcome.Failed, denied.Outcome, "Access denied produces Failed outcome.");
        TestAssert.True(!denied.IsReady && denied.ExitCode == 5, "Failure preserves exit code.");

        var rejectedStandby = false;
        try
        {
            _ = ForgeAgentActor.EnsureForgeLoopbackForIntent(LaunchIntentMode.StandbyLocal, () => denied);
        }
        catch (ForgeOperationException error)
        {
            TestAssert.Equal("FORGE_LOOPBACK_EXEMPTION_REQUIRED", error.Code,
                "StandbyLocal rejects missing loopback exemption with explicit error code.");
            rejectedStandby = true;
        }
        TestAssert.True(rejectedStandby, "StandbyLocal must throw when loopback exemption fails.");

        string? soloWarning = null;
        var soloOutcome = ForgeAgentActor.EnsureForgeLoopbackForIntent(LaunchIntentMode.MainMenu, () => denied, msg => soloWarning = msg);
        TestAssert.Equal(LoopbackExemptionOutcome.Failed, soloOutcome.Outcome, "MainMenu reports failed check result.");
        TestAssert.True(!string.IsNullOrWhiteSpace(soloWarning) && soloWarning.Contains("exit=5", StringComparison.Ordinal),
            "MainMenu records the warning and continues offline launch.");

        string? mainMenuWarning = null;
        var mainMenuOutcome = ForgeAgentActor.EnsureForgeLoopbackForIntent(LaunchIntentMode.MainMenu, () => denied, msg => mainMenuWarning = msg);
        TestAssert.Equal(LoopbackExemptionOutcome.Failed, mainMenuOutcome.Outcome, "MainMenu reports failed check result.");
        TestAssert.True(!string.IsNullOrWhiteSpace(mainMenuWarning) && mainMenuWarning.Contains("exit=5", StringComparison.Ordinal),
            "MainMenu records warning and does not block offline launch.");
    }

    private static void ScopedCacheAclIgnoresUnreferencedLegacyDirsAndZeroWritesWhenCovered()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("asarnexus-scoped-acl-").FullName;
        try
        {
            var cache = Path.Combine(temp, "cache");
            var outside = Path.Combine(temp, "outside");
            var campModDir = Path.Combine(cache, "campaign", "modules");
            var baseDir = Path.Combine(cache, "base");
            var preparedDir = Path.Combine(cache, "runtime", "inputs", "v2-prepared", "snap1");
            var legacyDir = Path.Combine(cache, "runtime", "inputs", "launch-menu");
            Directory.CreateDirectory(campModDir);
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(preparedDir);
            Directory.CreateDirectory(legacyDir);
            Directory.CreateDirectory(outside);

            var forgeSid = AppContainerSecurity.DeriveForgeSid();
            // First grant area roots so normal inheritance is established
            AppContainerSecurity.EnsureCacheDirectoriesReadable(cache, forgeSid, []);

            // Move 3 files from outside (lacking Forge Read ACE): 2 referenced + 1 unreferenced legacy
            var srcRefMod = Path.Combine(outside, "ref.module");
            var srcRefInput = Path.Combine(outside, "menu.bin");
            var srcLegacy = Path.Combine(outside, "legacy.bin");
            File.WriteAllBytes(srcRefMod, [1, 2]);
            File.WriteAllBytes(srcRefInput, [3, 4]);
            File.WriteAllBytes(srcLegacy, [5, 6]);

            var refMod = Path.Combine(campModDir, "ref.module");
            var refInput = Path.Combine(preparedDir, "menu.bin");
            var legacyFile = Path.Combine(legacyDir, "legacy.bin");
            File.Move(srcRefMod, refMod);
            File.Move(srcRefInput, refInput);
            File.Move(srcLegacy, legacyFile);

            string[] required = ["campaign/modules/ref.module", "runtime/inputs/v2-prepared/snap1/menu.bin"];
            AppContainerSecurity.EnsureCacheDirectoriesReadable(cache, forgeSid, required);

            TestAssert.True(HasAllowReadAce(refMod, forgeSid), "Scoped ACL pass must heal referenced campaign file.");
            TestAssert.True(HasAllowReadAce(refInput, forgeSid), "Scoped ACL pass must heal referenced runtime/inputs file.");
            TestAssert.True(!HasAllowReadAce(legacyFile, forgeSid),
                "Scoped ACL pass must NOT walk or modify unreferenced legacy subdirectories (launch-menu).");

            // Second pass on already-covered entries preserves descriptors identically (0 WRITE_DAC changes)
            var campaignAclBefore = new DirectoryInfo(Path.Combine(cache, "campaign")).GetAccessControl().GetSecurityDescriptorBinaryForm();
            var refModAclBefore = new FileInfo(refMod).GetAccessControl().GetSecurityDescriptorBinaryForm();
            AppContainerSecurity.EnsureCacheDirectoriesReadable(cache, forgeSid, required);
            TestAssert.True(campaignAclBefore.AsSpan().SequenceEqual(
                new DirectoryInfo(Path.Combine(cache, "campaign")).GetAccessControl().GetSecurityDescriptorBinaryForm()),
                "Covered area directory descriptor must remain unchanged.");
            TestAssert.True(refModAclBefore.AsSpan().SequenceEqual(
                new FileInfo(refMod).GetAccessControl().GetSecurityDescriptorBinaryForm()),
                "Covered referenced file descriptor must remain unchanged.");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }

        [SupportedOSPlatform("windows")]
        static bool HasAllowReadAce(string filePath, SecurityIdentifier sid)
        {
            var requiredRights = FileSystemRights.Read | FileSystemRights.Synchronize;
            foreach (FileSystemAccessRule rule in new FileInfo(filePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (sid.Equals(rule.IdentityReference) &&
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & requiredRights) == requiredRights)
                    return true;
            }
            return false;
        }
    }
}
