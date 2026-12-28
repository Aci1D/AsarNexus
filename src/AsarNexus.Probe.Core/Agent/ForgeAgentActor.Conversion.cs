using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Agent;

[SupportedOSPlatform("windows")]
public sealed partial class ForgeAgentActor
{
    private const int InlinePackageSliceCapacity = 256 * 1024;

    private static readonly string[] DefaultAudioPackages =
        ["sound/win/SFX/soundbank.pck", "sound/win/SFX/soundstream.pck", "sound/win/English(US)/soundvoice.pck"];

    private sealed class ProbeReadMode { internal bool UseProbe; }

    private ControlReply CaptureForgeConversionInputs(Guid owner, ControlRequest request)
    {
        if (campaign is not null || retainedBridge || snapshotId is not null || coop.IsActiveSession || coop.CleanupInProgress)
            return Fail(request.RequestId, "FORGE_ALREADY_BOOTSTRAPPED", "Close or restart Halo 5 Forge before capturing conversion inputs.");
        if (request.ConversionCapture is not { CacheRoot: { Length: > 0 } } capture || !IsLocalFullPath(capture.CacheRoot))
            return Fail(request.RequestId, "CONVERSION_CAPTURE_INVALID", "A fully qualified local CacheRoot is required for conversion capture.");
        if (capture.CaptureSourceRegistry && capture.StagedMaps is not { Length: 19 })
            return Fail(request.RequestId, "CONVERSION_METADATA_INVALID", "Exactly 19 staged mapinfo inputs are required when CaptureSourceRegistry is enabled.");
        var audioPaths = ValidateAudioPackagePaths(capture.AudioPackagePaths);
        var attempt = new ForgeAttempt(UsableSession());
        var priorRelease = droppedSession;
        var reply = StartOperation(owner, request.RequestId, "CapturingConversionInputs", async (stamp, ct) =>
            await CaptureConversionInputsCoreAsync(capture, audioPaths, attempt, priorRelease,
                (stage, value) => Report(stamp, stage, value), ct).ConfigureAwait(false),
            attempt.CleanupAsync, cleanUpOnFailure: true, replyOnCompletion: true);
        if (reply.Outcome == CommandOutcomeKind.AcceptedPending) launchAttempt = attempt;
        return reply;
    }

    private async Task<CapturedConversion> CaptureConversionInputsCoreAsync(
        ForgeConversionCaptureRequest capture, string[] audioPaths, ForgeAttempt attempt, Task priorRelease,
        Func<string, double, ValueTask> reportProgress, CancellationToken ct)
    {
        await priorRelease.ConfigureAwait(false);
        var cacheDir = Path.GetFullPath(capture.CacheRoot);
        var package = RequireForgePackage();
        var (installDir, packageFullName) = (package.InstallDirectory!, package.FullName!);
        EnsurePathsSeparate(cacheDir, installDir, "CONVERSION_CAPTURE_INVALID");
        var sid = AppContainerSecurity.DeriveForgeSid();
        var product = NativeDirectory();
        var injector = Path.Combine(product, "AsarNexus.InjectorHost.exe");
        var activatedForCapture = false;
        if (attempt.Session is null)
        {
            ct.ThrowIfCancellationRequested();
            var process = capture.ActivateIfNotRunning
                ? await WindowsPackages.FindOrActivateForgeAsync(injector, package, 0, CancellationToken.None).ConfigureAwait(false)
                : WindowsPackages.FindRunning(wasAlreadyRunning: true) ?? throw OpFault("FORGE_NOT_RUNNING", "Start Forge before capturing conversion inputs.");
            activatedForCapture = !process.WasAlreadyRunning;
            await ObserveForgeProcessAsync(attempt, process).ConfigureAwait(false);
            await reportProgress("AttachingProbe", 0.10).ConfigureAwait(false);
            await AttachAsync(attempt, process, product, package, sid, ct, drainOnCancellation: true).ConfigureAwait(false);
        }

        var attached = attempt.Session!;
        var bootstrap = new CampaignBootstrap(attached.Transport);
        await VerifyStockForgeAsync(bootstrap, ct).ConfigureAwait(false);
        Func<CancellationToken, Task<ForgeProbeTransport>> getTransport = _ => Task.FromResult(attached.Transport);
        var mode = new ProbeReadMode();

        ForgeSourceRegistrySlot[] registrySlots = [];
        if (capture.CaptureSourceRegistry)
        {
            await reportProgress("CapturingSourceRegistry", 0.25).ConfigureAwait(false);
            registrySlots = await CaptureSourceRegistryAsync(attached, bootstrap, injector, cacheDir, sid, capture.StagedMaps!, ct).ConfigureAwait(false);
        }

        string? schemaPath = null, schemaSha256 = null, executableSha256 = null;
        int schemaCount = 0;
        long executableLength = 0;
        if (capture.CaptureNativeSchemas)
        {
            await reportProgress("CapturingNativeSchemas", 0.55).ConfigureAwait(false);
            (schemaPath, schemaSha256, schemaCount) = await CaptureNativeSchemasAsync(attached.Process, packageFullName, cacheDir, ct).ConfigureAwait(false);
        }

        ForgeAudioHeaderSnapshot[] audioHeaders = [];
        if (audioPaths.Length > 0)
        {
            await reportProgress("CapturingAudioHeaders", 0.72).ConfigureAwait(false);
            audioHeaders = await CaptureAudioHeadersAsync(installDir, cacheDir, getTransport, mode, audioPaths, ct).ConfigureAwait(false);
        }

        if (capture.CaptureExecutableSha256)
        {
            await reportProgress("HashingForgeExecutable", 0.88).ConfigureAwait(false);
            var (len, _, sha) = await StreamPackageFileAsync(installDir, "halo5forge.exe", getTransport, mode, 64, 256L * 1024 * 1024, null, null, ct).ConfigureAwait(false);
            (executableSha256, executableLength) = (sha, len);
        }

        if (attached.Process.HasExited) throw OpFault("FORGE_EXITED", "Forge exited during conversion input capture.");
        return new(attached, new(packageFullName, installDir, executableSha256, executableLength,
            schemaPath, schemaSha256, schemaCount, registrySlots, audioHeaders,
            ActivatedByCapture: activatedForCapture,
            CapturedForgePid: attached.Process.Pid,
            CapturedForgeCreationFileTime: attached.Process.CreationFileTime));
    }

    private static async Task VerifyStockForgeAsync(CampaignBootstrap bootstrap, CancellationToken ct)
    {
        var image = await bootstrap.CheckedAsync(new(5), ct).ConfigureAwait(false);
        if (image.Returned != 48) throw OpFault("FORGE_IMAGE_PROTOCOL", "Forge returned invalid image header evidence.");
        if (U64(image.Payload, 0) != 0x8664 || U64(image.Payload, 8) != NativeBinaryFingerprints.ForgeExe.TimeDateStamp ||
            U64(image.Payload, 16) != NativeBinaryFingerprints.ForgeExe.SizeOfImage)
            throw OpFault("FORGE_IMAGE_PROFILE_MISMATCH", "The running Forge image does not match the supported x64 build.");

        var bridge = DecodeProbeJson(await bootstrap.CheckedAsync(new(9), ct).ConfigureAwait(false));
        if (JsonFlag(bridge, "active"))
            throw OpFault("FORGE_ALREADY_BOOTSTRAPPED", "The running Forge process already has the campaign bridge installed.");

        var evidence = DecodeProbeJson(await bootstrap.CheckedAsync(new(12), ct).ConfigureAwait(false));
        if (JsonU32(evidence, "registryPhase") != 0 || JsonU32(evidence, "menuPhase") != 0 || JsonU32(evidence, "reportPhase") != 0)
            throw OpFault("FORGE_ALREADY_BOOTSTRAPPED", "The running Forge process already initialized campaign menus.");
    }

    private static async Task<ForgeSourceRegistrySlot[]> CaptureSourceRegistryAsync(
        ForgeSession attached, CampaignBootstrap bootstrap, string injector, string cacheDir,
        System.Security.Principal.SecurityIdentifier forgeSid, ForgeStagedMapInfo[] stagedMaps, CancellationToken ct)
    {
        foreach (var area in new[] { "campaign", "base", "runtime/inputs" }) Directory.CreateDirectory(CampaignBundleIndex.Child(cacheDir, area));
        AppContainerSecurity.EnsureCacheDirectoriesReadable(cacheDir, forgeSid);
        await WaitForSourceRegistryReadyAsync(attached, bootstrap, injector, ct).ConfigureAwait(false);
        try
        {
            using (var verifiedCache = new AppContainerSecurity.VerifiedCacheRoot(cacheDir))
            {
                for (var i = 0; i < stagedMaps.Length; i++)
                {
                    var map = stagedMaps[i];
                    if (string.IsNullOrWhiteSpace(map.SourcePath) || map.SourcePath.Length >= 1024 || map.SourcePath.Contains("..", StringComparison.Ordinal) ||
                        map.SourcePath.Contains(':') || map.Sha256 is not { Length: 64 } || !map.Sha256.All(Uri.IsHexDigit))
                        throw OpFault("CONVERSION_METADATA_INVALID", "A staged mapinfo specification is invalid.");
                    var absPath = CampaignBundleIndex.Child(cacheDir, map.CachePath);
                    var info = new FileInfo(absPath);
                    if (!info.Exists || info.Length is <= 0 or > 1024 * 1024) throw OpFault("CONVERSION_METADATA_INVALID", $"Staged mapinfo missing or invalid: {map.CachePath}.");
                    var encodedPath = Encoding.Unicode.GetBytes(absPath);
                    if (encodedPath.Length > 4094) throw OpFault("CONVERSION_METADATA_INVALID", "Staged mapinfo path exceeds native limit.");
                    using var handle = verifiedCache.OpenVerifiedCacheAssetHandle(map.CachePath, info.Length);
                    var frame = new ProbeFrame(32) { Offset = (ulong)i, Requested = 1 };
                    frame.SetRelative(map.SourcePath);
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.Data, 1u);
                    BinaryPrimitives.WriteInt32LittleEndian(frame.Data[4..], encodedPath.Length);
                    BinaryPrimitives.WriteInt64LittleEndian(frame.Data[8..], info.Length);
                    Convert.FromHexString(map.Sha256).CopyTo(frame.Data[16..]);
                    encodedPath.CopyTo(frame.Data[48..]);
                    var staged = await bootstrap.CheckedAsync(frame, ct, handle).ConfigureAwait(false);
                    if (staged.Returned != 0 || BinaryPrimitives.ReadInt64LittleEndian(staged.Data[8..]) != info.Length)
                        throw OpFault("CONVERSION_METADATA_STAGING", "Map metadata staging confirmation is invalid.");
                }
            }

            var creation = attached.Process.CreationFileTime;
            var status = await bootstrap.CheckedAsync(Op32Frame(creation, 2), ct).ConfigureAwait(false);
            var waitStart = Stopwatch.GetTimestamp();
            while (status.Length < 3)
            {
                if (Stopwatch.GetElapsedTime(waitStart) >= TimeSpan.FromSeconds(35)) throw OpFault("CONVERSION_METADATA_TIMEOUT", "Forge did not finish importing source maps.");
                await Task.Delay(200, ct).ConfigureAwait(false);
                status = await bootstrap.CheckedAsync(Op32Frame(creation, 3), ct).ConfigureAwait(false);
            }
            if (status.Returned != 12 || U32(status.Data, 0) != 19 || U32(status.Data, 4) != 15 || U32(status.Data, 8) != 15)
                throw OpFault("CONVERSION_METADATA_INCOMPLETE", "Forge did not register all 19 scenarios and 15 campaign missions.");

            var slots = new ForgeSourceRegistrySlot[stagedMaps.Length];
            for (var i = 0; i < slots.Length; i++)
            {
                var read = await bootstrap.CheckedAsync(Op32Frame(creation, 4, i), ct).ConfigureAwait(false);
                var count = read.Returned == 4112 ? BinaryPrimitives.ReadInt32LittleEndian(read.Data[12..]) : -1;
                if (count is <= 0 or > 4096) throw OpFault("CONVERSION_METADATA_RANGE", "Native map module list is invalid.");
                slots[i] = new(i, U32(read.Data, 0), BinaryPrimitives.ReadInt32LittleEndian(read.Data[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(read.Data[8..]), read.Data.Slice(16, count).ToArray());
            }
            return slots;
        }
        finally { await CleanupSourceRegistryAsync(attached).ConfigureAwait(false); }
    }

    private static async Task WaitForSourceRegistryReadyAsync(ForgeSession attached, CampaignBootstrap bootstrap, string injector, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        bool windowActivated = false, titleContinued = false, resetAttempted = false;
        uint lastPhase = 0, lastReady = 0;
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(150))
        {
            ct.ThrowIfCancellationRequested();
            var status = await attached.Transport.ExchangeAsync(Op32Frame(attached.Process.CreationFileTime, 3), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (status.Error == 5023 && !resetAttempted) { resetAttempted = true; await CleanupSourceRegistryAsync(attached).ConfigureAwait(false); continue; }
            if (status.Error != 0) throw OpFault("CONVERSION_METADATA_STATUS", $"Forge op 32 status failed with error {status.Error}.");
            if (status.Returned != 12 || status.Length > 4) throw OpFault("CONVERSION_METADATA_STATUS", "Forge map registry status frame is invalid.");
            (lastPhase, lastReady) = ((uint)status.Length, U32(status.Data, 8));
            if (lastPhase == 0 && lastReady == 15) return;
            if (lastPhase >= 3 && !resetAttempted) { resetAttempted = true; await CleanupSourceRegistryAsync(attached).ConfigureAwait(false); continue; }
            if (lastPhase != 0) throw OpFault("CONVERSION_METADATA_BUSY", "Forge is busy processing map metadata.");
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(3))
            {
                if (!windowActivated) { await ActivateForgeWindowAsync(attached, bootstrap, injector, ct).ConfigureAwait(false); windowActivated = true; }
                var evidence = DecodeProbeJson(await bootstrap.CheckedAsync(new(titleContinued ? 15u : 12u), ct).ConfigureAwait(false));
                if (!titleContinued && JsonFlag(evidence, "titleScreen") && JsonU32(evidence, "titlePhase") == 0 && !JsonFlag(evidence, "mainMenu"))
                {
                    var write = new ProbeFrame(14);
                    write.SetPayload(CampaignInputs.PatchTitleContinueXaml((await bootstrap.CheckedAsync(new(13), ct).ConfigureAwait(false)).Payload));
                    _ = await bootstrap.CheckedAsync(write, ct).ConfigureAwait(false);
                    titleContinued = true;
                }
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        throw OpFault("CONVERSION_METADATA_NOT_READY", $"Forge did not finish map data initialization: phase {lastPhase}, ready {lastReady}.");
    }

    private static async Task ActivateForgeWindowAsync(ForgeSession attached, CampaignBootstrap bootstrap, string injector, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var start = Stopwatch.GetTimestamp();
            for (var submit = true; Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20); submit = false)
            {
                try
                {
                    var result = await bootstrap.CheckedAsync(new(23) { Requested = submit ? 1u : 0u }, ct).ConfigureAwait(false);
                    if (result.Returned == 2 && result.Length != 0) return;
                    if (result.Returned == 3) throw OpFault("CAMPAIGN_WINDOW_ACTIVATION", $"Forge window activation failed with 0x{result.Offset:x}.");
                }
                catch (ForgeSuspendedException) { }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
            if (attempt == 0 && !attached.Process.HasExited)
                _ = await WindowsPackages.RunInjectorAsync(injector, ["--activate-forge-app", WindowsPackages.ForgeAumid], ct).ConfigureAwait(false);
        }
    }

    private static async Task CleanupSourceRegistryAsync(ForgeSession attached)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (!deadline.IsCancellationRequested && !attached.Process.HasExited)
        {
            try
            {
                var reply = await attached.Transport.ExchangeAsync(new ProbeFrame(32) { Requested = 5 }, TimeSpan.FromSeconds(5), deadline.Token).ConfigureAwait(false);
                if (reply.Error != 5023) return;
                await Task.Delay(200, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or TimeoutException or ObjectDisposedException) { return; }
        }
    }

    private static async Task<ForgeAudioHeaderSnapshot[]> CaptureAudioHeadersAsync(
        string installDir, string cacheDir, Func<CancellationToken, Task<ForgeProbeTransport>> getTransport, ProbeReadMode mode, string[] audioPaths, CancellationToken ct)
    {
        var results = new ForgeAudioHeaderSnapshot[audioPaths.Length];
        for (var i = 0; i < audioPaths.Length; i++)
        {
            var relative = audioPaths[i];
            var (header, fileLength, modified) = await ReadPackageRangeAsync(installDir, relative, 0, 28, getTransport, mode, ct).ConfigureAwait(false);
            var tableLength = ParseAudioTableLength(header, fileLength);
            var tables = new byte[tableLength];
            header.CopyTo(tables, 0);
            if (tableLength > 28)
            {
                var (rest, len2, mod2) = await ReadPackageRangeAsync(installDir, relative, 28, tableLength - 28, getTransport, mode, ct).ConfigureAwait(false);
                if (len2 != fileLength || mod2 != modified) throw OpFault("FORGE_CHANGED", $"Native audio package changed during capture: {relative}.");
                rest.CopyTo(tables, 28);
            }
            var sha256 = Convert.ToHexString(SHA256.HashData(tables));
            var tableRelative = $"archive/converter/generated/native-audio-tables/{sha256.ToLowerInvariant()}.bin";
            WriteContentAddressedAtomically(cacheDir, tableRelative, tables);
            results[i] = new(relative, fileLength, modified, tableRelative, sha256, tableLength);
        }
        return results;
    }

    private ControlReply ReadForgeSlice(Guid owner, ControlRequest request)
    {
        if (request.ForgeSlice is not { } slice) return Fail(request.RequestId, "FORGE_SLICE_INVALID", "A Forge slice is required.");
        ValidateSliceRequest(slice);
        var attempt = new ForgeAttempt(UsableSession());
        var priorRelease = droppedSession;
        var reply = StartOperation(owner, request.RequestId, "ReadingForgeSlice", async (stamp, ct) =>
            await ExecuteReadForgeSliceAsync(slice, attempt, priorRelease, (stage, value) => Report(stamp, stage, value), ct).ConfigureAwait(false),
            attempt.CleanupAsync, cleanUpOnFailure: true, replyOnCompletion: true);
        if (reply.Outcome == CommandOutcomeKind.AcceptedPending) launchAttempt = attempt;
        return reply;
    }

    private async Task<Attached> ExecuteReadForgeSliceAsync(
        ForgeSliceRequest slice, ForgeAttempt attempt, Task priorRelease, Func<string, double, ValueTask> reportProgress, CancellationToken ct)
    {
        await priorRelease.ConfigureAwait(false);
        var package = RequireForgePackage();
        async Task<ForgeProbeTransport> GetTransportAsync(CancellationToken token) =>
            (await EnsureRunningForgeAttachedAsync(attempt, package, token).ConfigureAwait(false)).Transport;

        if (slice.Kind == ForgeSliceKind.PackageFile)
        {
            var installDir = package.InstallDirectory!;
            var mode = new ProbeReadMode();
            if (slice.DestinationPath is not null)
            {
                var fullDest = Path.GetFullPath(slice.DestinationPath);
                EnsurePathsSeparate(fullDest, installDir, "FORGE_SLICE_INVALID");
                var (length, modified, sha256) = await StreamPackageFileAsync(installDir, slice.RelativePath!, GetTransportAsync, mode, 48, long.MaxValue, fullDest, reportProgress, ct).ConfigureAwait(false);
                return new(attempt.Session, new(slice.Kind, unchecked((ulong)modified), (ulong)length, [], WrittenPath: fullDest, LastWriteFileTime: modified, Sha256: sha256));
            }
            var (bytes, fileLength, lastWrite) = await ReadPackageRangeAsync(installDir, slice.RelativePath!, (long)slice.Offset, slice.Count, GetTransportAsync, mode, ct).ConfigureAwait(false);
            return new(attempt.Session, new(slice.Kind, unchecked((ulong)lastWrite), (ulong)fileLength, bytes, WrittenPath: null, LastWriteFileTime: lastWrite));
        }

        var attached = await EnsureRunningForgeAttachedAsync(attempt, package, ct).ConfigureAwait(false);
        var result = await new CampaignBootstrap(attached.Transport).CheckedAsync(NonPackageSliceFrame(slice), ct).ConfigureAwait(false);
        return new(attached, new(slice.Kind, result.Offset, result.Length, result.Payload.ToArray()));
    }

    private static async Task<(long Length, long Modified, string Sha256)> StreamPackageFileAsync(
        string installDir, string relative, Func<CancellationToken, Task<ForgeProbeTransport>> getTransport, ProbeReadMode mode,
        int headerLength, long maxLength, string? destination, Func<string, double, ValueTask>? progress, CancellationToken ct)
    {
        var tempPath = destination is null ? null : $"{destination}.{Guid.NewGuid():N}.tmp";
        if (destination is not null) Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            var first = await ReadPackageChunkAsync(installDir, relative, 0, headerLength, getTransport, mode, ct).ConfigureAwait(false);
            if (first.FileLength < headerLength || first.FileLength > maxLength)
                throw OpFault(destination is null ? "CONVERSION_NATIVE_IMAGE_RANGE" : "FORGE_SLICE_INVALID", $"Package file length is unsupported: {relative}.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = first.Bytes.Length, lastReported = 0;
            using (var output = tempPath is null ? null : new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                if (output is not null) await output.WriteAsync(first.Bytes, ct).ConfigureAwait(false);
                hash.AppendData(first.Bytes);
                while (written < first.FileLength)
                {
                    var count = (int)Math.Min(ProbeFrame.DataCapacity, first.FileLength - written);
                    var chunk = await ReadPackageChunkAsync(installDir, relative, written, count, getTransport, mode, ct).ConfigureAwait(false);
                    if (chunk.FileLength != first.FileLength || chunk.LastWriteFileTime != first.LastWriteFileTime || chunk.Bytes.Length != count)
                        throw OpFault("FORGE_CHANGED", $"Forge file changed during capture: {relative}.");
                    if (output is not null) await output.WriteAsync(chunk.Bytes, ct).ConfigureAwait(false);
                    hash.AppendData(chunk.Bytes);
                    written += count;
                    if (progress is not null && (written - lastReported >= 16L * 1024 * 1024 || written == first.FileLength))
                    {
                        lastReported = written;
                        await progress("ExportingForgeModule", (double)written / first.FileLength).ConfigureAwait(false);
                    }
                }
                if (output is not null) { await output.FlushAsync(ct).ConfigureAwait(false); output.Flush(flushToDisk: true); }
            }
            var final = await ReadPackageChunkAsync(installDir, relative, 0, headerLength, getTransport, mode, ct).ConfigureAwait(false);
            if (final.FileLength != first.FileLength || final.LastWriteFileTime != first.LastWriteFileTime || !final.Bytes.AsSpan().SequenceEqual(first.Bytes))
                throw OpFault("FORGE_CHANGED", $"Forge file changed during capture: {relative}.");
            if (tempPath is not null && destination is not null) File.Move(tempPath, destination, overwrite: true);
            return (written, first.LastWriteFileTime, Convert.ToHexString(hash.GetHashAndReset()));
        }
        finally
        {
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private async Task<ForgeSession> EnsureRunningForgeAttachedAsync(ForgeAttempt attempt, GamePackageStatus package, CancellationToken ct)
    {
        if (attempt.Session is not null) return attempt.Session;
        var existing = WindowsPackages.FindRunning(wasAlreadyRunning: true) ?? throw OpFault("FORGE_NOT_RUNNING", "Start Forge before reading its package assets.");
        await ObserveForgeProcessAsync(attempt, existing).ConfigureAwait(false);
        await AttachAsync(attempt, existing, NativeDirectory(), package, AppContainerSecurity.DeriveForgeSid(), ct).ConfigureAwait(false);
        return attempt.Session!;
    }

    private static async Task<(byte[] Bytes, long FileLength, long LastWriteFileTime)> ReadPackageRangeAsync(
        string installDir, string relative, long offset, int count, Func<CancellationToken, Task<ForgeProbeTransport>> getTransport, ProbeReadMode mode, CancellationToken ct)
    {
        var buffer = new byte[count];
        long fileLength = 0, modified = 0;
        for (var at = 0; at < count;)
        {
            var chunkCount = Math.Min(ProbeFrame.DataCapacity, count - at);
            var chunk = await ReadPackageChunkAsync(installDir, relative, offset + at, chunkCount, getTransport, mode, ct).ConfigureAwait(false);
            if (chunk.Bytes.Length != chunkCount || (at != 0 && (chunk.FileLength != fileLength || chunk.LastWriteFileTime != modified)))
                throw OpFault("FORGE_CHANGED", $"Forge file changed during read: {relative}.");
            (fileLength, modified) = (chunk.FileLength, chunk.LastWriteFileTime);
            chunk.Bytes.CopyTo(buffer, at);
            at += chunkCount;
        }
        return (buffer, fileLength, modified);
    }

    private static async Task<(byte[] Bytes, long FileLength, long LastWriteFileTime)> ReadPackageChunkAsync(
        string installDir, string relative, long offset, int count, Func<CancellationToken, Task<ForgeProbeTransport>> getTransport, ProbeReadMode mode, CancellationToken ct)
    {
        if (!mode.UseProbe)
        {
            var fullPath = CampaignBundleIndex.Child(installDir, relative);
            try
            {
                var modifiedBefore = File.GetLastWriteTimeUtc(fullPath).ToFileTimeUtc();
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset < 0 || offset > stream.Length - count) throw OpFault("FORGE_SLICE_INVALID", "Requested Forge package offset is out of range.");
                var bytes = new byte[count];
                stream.Position = offset;
                stream.ReadExactly(bytes);
                if (File.GetLastWriteTimeUtc(fullPath).ToFileTimeUtc() != modifiedBefore)
                    throw OpFault("FORGE_CHANGED", $"Forge file changed during read: {relative}.");
                return (bytes, stream.Length, modifiedBefore);
            }
            catch (UnauthorizedAccessException) { mode.UseProbe = true; }
        }

        var transport = await getTransport(ct).ConfigureAwait(false);
        var frame = new ProbeFrame(1) { Offset = (ulong)offset, Requested = (uint)count };
        frame.SetRelative(relative);
        var reply = await new CampaignBootstrap(transport).CheckedAsync(frame, ct).ConfigureAwait(false);
        if (reply.Length > long.MaxValue || reply.Returned > (uint)count || (ulong)offset + reply.Returned > reply.Length)
            throw OpFault("FORGE_SLICE_PROTOCOL", "Forge probe returned an out-of-range package slice.");
        if ((ulong)offset + (ulong)count > reply.Length)
            throw OpFault("FORGE_SLICE_INVALID", "Requested Forge package offset is out of range.");
        return (reply.Payload.ToArray(), (long)reply.Length, unchecked((long)reply.Offset));
    }

    internal static void ValidateSliceRequest(ForgeSliceRequest slice)
    {
        if (slice.DestinationPath is not null)
        {
            if (slice.Kind != ForgeSliceKind.PackageFile || slice.Offset != 0 || !IsAllowedBulkGlobalModulePath(slice.RelativePath) || !IsLocalFullPath(slice.DestinationPath))
                throw OpFault("FORGE_SLICE_INVALID", "Bulk Forge slice export requires an allowlisted globals*.module path and a local full destination path.");
            return;
        }
        if (slice.Kind == ForgeSliceKind.PackageFile)
        {
            if (slice.RelativePath is not { Length: > 0 and < 1024 } path || path.Contains('\0') || path.Contains("..", StringComparison.Ordinal) ||
                path.Contains(':') || path.Contains('\\') || slice.Count is <= 0 or > InlinePackageSliceCapacity || slice.Offset > long.MaxValue)
                throw OpFault("FORGE_SLICE_INVALID", "The requested Forge package slice is out of range.");
            return;
        }
        _ = NonPackageSliceFrame(slice);
    }

    private static ProbeFrame NonPackageSliceFrame(ForgeSliceRequest slice) => slice.Kind switch
    {
        ForgeSliceKind.ImageHeaders => new(5),
        ForgeSliceKind.Exports when slice.Count is > 0 and <= 64 => new(6) { Offset = slice.Offset, Requested = (uint)slice.Count },
        ForgeSliceKind.SourceRegistry when slice.Offset < 19 => new(32) { Offset = slice.Offset, Requested = 4 },
        _ => throw OpFault("FORGE_SLICE_INVALID", "The requested Forge slice is out of range.")
    };

    private static ProbeFrame Op32Frame(long creationFileTime, uint command, int index = 0)
    {
        var frame = new ProbeFrame(32) { Offset = (ulong)index, Requested = command };
        BinaryPrimitives.WriteInt64LittleEndian(frame.Data, creationFileTime);
        return frame;
    }

    internal static bool IsAllowedBulkGlobalModulePath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length >= 1024 || relative.Contains('\0') ||
            relative.Contains('\\') || relative.Contains(':') || relative.StartsWith('/') || relative.EndsWith('/')) return false;
        var segments = relative.Split('/');
        if (segments.Any(static s => s.Length == 0 || s is "." or "..")) return false;
        var leaf = segments[^1];
        if (!leaf.StartsWith("globals", StringComparison.Ordinal) || !leaf.EndsWith(".module", StringComparison.Ordinal)) return false;
        if (segments.Length > 1 && segments[0] != "deploy") return false;
        return leaf["globals".Length..^".module".Length].All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    private ControlReply ReleaseConversionForge(Guid owner, ControlRequest request)
    {
        if (campaign is not null || retainedBridge || snapshotId is not null || coop.IsActiveSession || coop.CleanupInProgress)
            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        if (request.ReleaseConversionForge is not { Pid: > 0, CreationFileTime: > 0 } release ||
            captureOwnedForge is not { } owned ||
            owned.Pid != release.Pid || owned.CreationFileTime != release.CreationFileTime)
            return Reply(request.RequestId, CommandOutcomeKind.Applied);
        if (OperationConflict(request.RequestId) is { } conflict)
            return conflict;

        var gracefulTimeoutMs = Math.Clamp(release.GracefulTimeoutMs, 1_000, 30_000);
        return StartOperation(owner, request.RequestId, "ReleasingConversionForge", async (_, ct) =>
        {
            await StopOwnedForgeProcessAsync(owned.Pid, owned.CreationFileTime, gracefulTimeoutMs, ct).ConfigureAwait(false);
            return new ReleasedConversionForge(owned.Pid, owned.CreationFileTime);
        }, static () => Task.CompletedTask, replyOnCompletion: true);
    }

    private sealed record ReleasedConversionForge(int Pid, long CreationFileTime);

    internal static async Task StopOwnedForgeProcessAsync(int pid, long expectedCreationFileTime, int gracefulTimeoutMs, CancellationToken ct)
    {
        const uint processTerminate = 0x0001, processQueryLimitedInformation = 0x1000, synchronize = 0x00100000;
        if (pid <= 0 || expectedCreationFileTime <= 0) return;
        var clampedGracefulMs = Math.Clamp(gracefulTimeoutMs, 1_000, 30_000);
        using var handle = OpenProcess(processTerminate | processQueryLimitedInformation | synchronize, inherit: false, pid);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 87) return; // ERROR_INVALID_PARAMETER: the original PID no longer exists.
            throw OpFault("FORGE_EXIT_UNCONFIRMED", $"Could not open owned Forge PID {pid} (Win32 {error}).");
        }
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
            throw OpFault("FORGE_EXIT_UNCONFIRMED", $"Could not verify the creation time of owned Forge PID {pid}.");
        if (creation != expectedCreationFileTime || IsProcessHandleSignaled(handle)) return;

        _ = TryPostCloseToOwnedForge(handle, pid, expectedCreationFileTime);
        var gracefulWait = TimeSpan.FromMilliseconds(clampedGracefulMs);
        if (await WaitForProcessHandleExitAsync(handle, gracefulWait, ct).ConfigureAwait(false))
            return;

        if (IsProcessHandleSignaled(handle))
            return;

        var forced = TerminateProcess(handle, 0);
        Console.Error.WriteLine($"[Forge] PID={pid} Creation={expectedCreationFileTime} ForcedKill={forced}");
        if (!await WaitForProcessHandleExitAsync(handle, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            throw OpFault("FORGE_EXIT_UNCONFIRMED", $"Owned Forge PID {pid} did not exit.");
    }

    private static bool TryPostCloseToOwnedForge(SafeProcessHandle handle, int pid, long expectedCreationFileTime)
    {
        const uint wmClose = 0x0010;
        var (frame, core) = FindForgeWindow(pid);
        if (IsProcessHandleSignaled(handle)) return false;
        if (frame != 0 && PostMessageW(frame, wmClose, 0, 0)) return true;
        if (core != 0 && PostMessageW(core, wmClose, 0, 0)) return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == expectedCreationFileTime)
            {
                var mainHwnd = process.MainWindowHandle;
                if (mainHwnd != 0 && PostMessageW(mainHwnd, wmClose, 0, 0)) return true;
                if (process.CloseMainWindow()) return true;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }
        return false;
    }

    private static bool IsProcessHandleSignaled(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == 0;

    private static async Task<bool> WaitForProcessHandleExitAsync(SafeProcessHandle handle, TimeSpan timeout, CancellationToken ct)
    {
        if (IsProcessHandleSignaled(handle)) return true;
        if (timeout <= TimeSpan.Zero) return false;
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            using var waitHandle = new OwnedProcessWaitHandle(handle.DangerousGetHandle());
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(waitHandle,
                static (state, timedOut) => ((TaskCompletionSource<bool>)state!).TrySetResult(!timedOut),
                completion, timeout, executeOnlyOnce: true);
            try { return await completion.Task.WaitAsync(ct).ConfigureAwait(false); }
            finally
            {
                using var unregistered = new ManualResetEvent(false);
                if (registration.Unregister(unregistered))
                    unregistered.WaitOne(TimeSpan.FromSeconds(5));
            }
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    private sealed class OwnedProcessWaitHandle : WaitHandle
    {
        internal OwnedProcessWaitHandle(nint handle) => SafeWaitHandle = new(handle, ownsHandle: false);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
}
