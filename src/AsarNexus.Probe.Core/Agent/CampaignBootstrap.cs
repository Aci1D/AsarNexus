using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Environment;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Transport;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Agent;

// One launch attempt owns the pre-commit native transaction and its cleanup.
[SupportedOSPlatform("windows")]
internal sealed class CampaignBootstrap(ForgeProbeTransport transport)
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private bool bridgeInstalled;
    private bool standaloneUpdateLease;
    private bool acquiredServiceLink;
    private bool acquiredDocumentBoundary;
    private bool rolledBack;
    private bool resumedSuspendedForge;

    internal bool BridgeInstalled => bridgeInstalled;

    internal sealed record Result(bool ReusedRunningForge, bool StorageReady, ulong Xuid, ulong IdentityRevision,
        ulong MailboxCursor, bool MailboxTruncated, ulong BridgeSequence, ulong CommandGeneration, ulong ScreenShared,
        AsarNexus.Contracts.Coop.SubmittedMailboxEntry[]? InitialMailboxEntries = null);

    internal async Task<Result> RunAsync(string root, PreparedCampaignBundle bundle, ForgeLaunchRequest launch,
        int pid, long creation, Func<string, double, ValueTask> progress, CancellationToken ct)
    {
        resumedSuspendedForge = false;
        try
        {
            return await BootstrapAsync(root, bundle, launch, pid, creation, progress, ct).ConfigureAwait(false);
        }
        catch
        {
            if (!bridgeInstalled)
            {
                try { await RollbackAsync().ConfigureAwait(false); }
                catch (Exception cleanup) when (cleanup is not OperationCanceledException)
                {
                    throw new ForgeOperationException("CAMPAIGN_ROLLBACK_UNCONFIRMED",
                        "The staged native inputs could not be confirmed cleared.", cleanup);
                }
            }
            throw;
        }
    }

    private async Task<Result> BootstrapAsync(string root, PreparedCampaignBundle bundle, ForgeLaunchRequest launch,
        int pid, long creation, Func<string, double, ValueTask> progress, CancellationToken ct)
    {
        var state = await ReadBootstrapEvidenceAsync(ct).ConfigureAwait(false);
        var reused = Number(state, "registryPhase") == 3 && Number(state, "menuPhase") == 4 &&
            Number(state, "reportPhase") == 3;
        bridgeInstalled = reused || Flag(await EvidenceAsync(9, ct).ConfigureAwait(false), "active");
        var storageReady = false;
        var display = ValidateDisplay(launch.Display ?? new());

        if (!reused)
        {
            if (Number(state, "menuPhase") == 0)
                await WaitForMenuResourceTargetAsync(state, progress, ct).ConfigureAwait(false);
            await progress("CheckingConnectedStorage", 0.35).ConfigureAwait(false);
            storageReady = await WaitForStorageAsync(launch.Intent, ct).ConfigureAwait(false);
            if (storageReady)
            {
                standaloneUpdateLease = !bridgeInstalled;
                await SetUpdateLeaseAsync(1, ct).ConfigureAwait(false);
                await EnsureLobbyGuardsAsync(ct).ConfigureAwait(false);
            }

            if (!bridgeInstalled)
            {
                await progress("RegisteringCampaignAssets", 0.45).ConfigureAwait(false);
                using var cache = new AppContainerSecurity.VerifiedCacheRoot(root);
                foreach (var asset in bundle.Assets)
                {
                    using var handle = cache.OpenVerifiedCacheAssetHandle(asset.CachePath, asset.Bytes);
                    var frame = new ProbeFrame(7) { Requested = 1 };
                    frame.SetRelative(asset.OriginalPath);
                    var reply = await CheckedAsync(frame, ct, handle).ConfigureAwait(false);
                    if (reply.Length != (ulong)asset.Bytes)
                        throw Fault("CAMPAIGN_FILE_LENGTH", $"Forge registered a different length for {asset.OriginalPath}.");
                }
                foreach (var route in bundle.Routes)
                    await CheckedAsync(RouteFrame(route), ct).ConfigureAwait(false);

                await CheckedAsync(DisplayFrame(display), ct).ConfigureAwait(false);
                await ApplySpartanAsync(launch.Spartans ?? new(), ct).ConfigureAwait(false);
                await ApplyPerfOverlayAsync(launch.PerfOverlay ?? new(), ct).ConfigureAwait(false);
                if (standaloneUpdateLease)
                {
                    await SetUpdateLeaseAsync(2, ct).ConfigureAwait(false);
                    standaloneUpdateLease = false;
                }
                // After op 22 is accepted, a cancellation can no longer roll back
                // the installed bridge. Resolve its bounded completion first.
                ct.ThrowIfCancellationRequested();
                await CheckedAsync(new(22), CancellationToken.None).ConfigureAwait(false);
                bridgeInstalled = true;
                ct.ThrowIfCancellationRequested();
            }

            if (storageReady)
            {
                await SetUpdateLeaseAsync(1, ct).ConfigureAwait(false);
                await EnsureLobbyGuardsAsync(ct).ConfigureAwait(false);
            }
            await progress("ApplyingCampaignMenu", 0.68).ConfigureAwait(false);
            state = await ApplyMenuAsync(root, bundle, display, ct).ConfigureAwait(false);
        }
        else
        {
            var current = await ObservePlayerAsync(pid, creation, ct).ConfigureAwait(false);
            storageReady = current.StorageReady && current.Xuid != 0;
            if (storageReady)
            {
                await SetUpdateLeaseAsync(1, ct).ConfigureAwait(false);
                await EnsureLobbyGuardsAsync(ct).ConfigureAwait(false);
            }
            else if (launch.Intent == LaunchIntentMode.StandbyLocal)
            {
                storageReady = await WaitForStorageAsync(launch.Intent, ct).ConfigureAwait(false);
                await SetUpdateLeaseAsync(1, ct).ConfigureAwait(false);
                await EnsureLobbyGuardsAsync(ct).ConfigureAwait(false);
            }
            if (launch.Spartans is { } spartans)
                await ApplySpartanAsync(spartans, ct).ConfigureAwait(false);
            if (launch.PerfOverlay is { } perfOverlay)
                await ApplyPerfOverlayAsync(perfOverlay, ct).ConfigureAwait(false);
        }

        var player = await ObservePlayerAsync(pid, creation, ct).ConfigureAwait(false);
        var (cursor, truncated, initialMailboxEntries) = await SynchronizeLeasesAndMailboxAsync(ct).ConfigureAwait(false);
        return new(reused, storageReady, player.Xuid, player.IdentityRevision, cursor, truncated,
            player.Sequence, player.Generation, LargeNumber(Nested(state, "display"), "screenShared"),
            initialMailboxEntries);
    }

    private async Task<JsonElement> ApplyMenuAsync(string root, PreparedCampaignBundle bundle, ForgeDisplayOptions display,
        CancellationToken ct)
    {
        var state = await ReadBootstrapEvidenceAsync(ct).ConfigureAwait(false);
        if (Number(state, "registryPhase") == 0) await CheckedAsync(new(20), ct).ConfigureAwait(false);
        state = await WaitEvidenceAsync(value => Number(value, "registryPhase") == 3, "REGISTRY", 30, ct).ConfigureAwait(false);

        using var cache = new AppContainerSecurity.VerifiedCacheRoot(root);
        if (Number(state, "menuPhase") == 0) await MountInput(16, "menu").ConfigureAwait(false);
        state = await WaitEvidenceAsync(value => Number(value, "menuPhase") == 4, "MENU", 60, ct).ConfigureAwait(false);
        if (Number(Nested(state, "display"), "phase") == 0)
        {
            var input = bundle.Input(display.HighFrameRate ? "display-hfr" : "display-60");
            using var handle = cache.OpenVerifiedCacheAssetHandle(input.CachePath, input.Bytes);
            var image = FileBytes(handle, input.Bytes);
            var script = CampaignInputs.ReadDisplay(image, bundle.PackageFullName);
            var read = await CheckedAsync(new(35) { Offset = script.AssetId, Length = script.Checksum }, ct).ConfigureAwait(false);
            if (!read.Payload.SequenceEqual(script.Before))
                throw Fault("CAMPAIGN_DISPLAY_SOURCE_CHANGED", "The native display script differs from the expected original bytes.");
            await CheckedAsync(WithPayload(35, script.After, script.AssetId, script.Checksum), ct).ConfigureAwait(false);
        }
        state = await WaitEvidenceAsync(value => Number(Nested(value, "display"), "phase") == 3, "DISPLAY", 30, ct)
            .ConfigureAwait(false);
        if (Number(state, "retained") == 0) await MountInput(17, "ui").ConfigureAwait(false);
        await RegisterMediaAsync(ct).ConfigureAwait(false);
        if (Number(state, "controlsReady") == 0) await CheckedAsync(new(18), ct).ConfigureAwait(false);
        if (Number(state, "reportPhase") is 0 or 1)
        {
            var report = await CheckedAsync(new(30), ct).ConfigureAwait(false);
            await CheckedAsync(WithPayload(31, report.Payload, offset: 1), ct).ConfigureAwait(false);
        }
        return await WaitEvidenceAsync(value => Number(value, "reportPhase") == 3, "REPORT", 30, ct).ConfigureAwait(false);

        async Task MountInput(uint opcode, string kind)
        {
            var input = bundle.Input(kind);
            using var handle = cache.OpenVerifiedCacheAssetHandle(input.CachePath, input.Bytes);
            await CheckedAsync(new(opcode) { Requested = 1 }, ct, handle).ConfigureAwait(false);
        }
    }

    private async Task WaitForMenuResourceTargetAsync(JsonElement state,
        Func<string, double, ValueTask> progress, CancellationToken ct)
    {
        async Task ResumeAsync()
        {
            await progress("ForgeSuspended", 0.25).ConfigureAwait(false);
            await ResumeBootstrapAsync(ct).ConfigureAwait(false);
            await progress("Bootstrapping", 0.25).ConfigureAwait(false);
        }

        if (!Flag(state, "mainMenu"))
        {
            var wake = Stopwatch.GetTimestamp();
            var submit = true;
            while (Stopwatch.GetElapsedTime(wake) < TimeSpan.FromSeconds(20))
            {
                try
                {
                    var result = await CheckedAsync(new(23) { Requested = submit ? 1u : 0u }, ct).ConfigureAwait(false);
                    submit = false;
                    if (result.Returned == 2 && result.Length != 0) break;
                    if (result.Returned == 3) throw Fault("CAMPAIGN_WINDOW_ACTIVATION", $"Forge window activation failed with 0x{result.Offset:x}.");
                }
                catch (ForgeSuspendedException) { await ResumeAsync().ConfigureAwait(false); }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }

        var start = Stopwatch.GetTimestamp();
        var titlePending = Number(state, "titlePhase") is 1 or 2;
        var stable = 0;
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMinutes(5))
        {
            try
            {
                state = await EvidenceAsync(titlePending ? 15u : 12u, ct).ConfigureAwait(false);
                CheckEvidence(state, "MENU");
                var title = Number(state, "titlePhase");
                titlePending = title is 1 or 2;
                stable = Flag(state, "mainMenu") && !titlePending ? stable + 1 : 0;
                if (stable == 2) return;
                if (title == 0 && Flag(state, "titleScreen"))
                {
                    var original = await CheckedAsync(new(13), ct).ConfigureAwait(false);
                    var patched = CampaignInputs.PatchTitleContinueXaml(original.Payload);
                    await CheckedAsync(WithPayload(14, patched), ct).ConfigureAwait(false);
                    titlePending = true;
                }
            }
            catch (ForgeSuspendedException) { await ResumeAsync().ConfigureAwait(false); }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw Fault("CAMPAIGN_MENU_TIMEOUT", "The Forge main menu was unavailable for mounting campaign resources.");
    }

    private async Task<bool> WaitForStorageAsync(LaunchIntentMode intent, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(120))
        {
            var state = Decode(await CheckedAsync(new(27) { Requested = 0 }, ct).ConfigureAwait(false));
            if (StorageIsReady(state)) return true;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        if (intent == LaunchIntentMode.MainMenu) return false;
        throw Fault("CAMPAIGN_NATIVE_STORAGE_TIMEOUT", "The native Xbox identity and ConnectedStorage are not ready.");
    }

    private static bool StorageIsReady(JsonElement state)
    {
        var user = Nested(state, "wrapperUser");
        var storage = Nested(user, "storageMap");
        return Flag(user, "hasSignedInUser") && Flag(user, "currentXuidPresent") && Flag(user, "xboxLiveConnected") &&
            Flag(user, "connectedStorageReady") && HasNumber(user, "fault", 0) && HasNumber(user, "engineFault", 0) &&
            Flag(storage, "versionMatched") && Flag(storage, "stable") && Flag(storage, "storageObjectPresent") &&
            HasNumber(storage, "fault", 0);
    }

    private async Task SetUpdateLeaseAsync(ulong control, CancellationToken ct)
    {
        var frame = CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction31UpdateLease(control));
        var reply = await CheckedAsync(frame, ct).ConfigureAwait(false);
        var obs = CoopNativeFrames.DecodeAction31Observation(reply.Payload);
        if (obs.Error != 0 || (control == CoopNativeFrames.UpdateLeaseControlRelease ? obs.Mode != 0 : obs.Mode is not (1 or 2)))
            throw Fault("COOP_UPDATE_NOT_CONFIRMED", $"Native update lease control {control} returned mode {obs.Mode}.");
    }

    private async Task EnsureLobbyGuardsAsync(CancellationToken ct)
    {
        await SetServiceLinkHookAsync(install: true, ct).ConfigureAwait(false);
        await SetDocumentBoundaryHookAsync(install: true, ct).ConfigureAwait(false);
    }

    private Task SetServiceLinkHookAsync(bool install, CancellationToken ct) =>
        SetHookAsync(
            install,
            CoopNativeFrames.LobbyHookControlAction,
            () => CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction30Observe()),
            () => CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction29Control(install)),
            static payload =>
            {
                var status = CoopNativeFrames.DecodeAction29Or30Observation(payload);
                return (status.Error, status.InstalledMask, status.Pending);
            },
            () => acquiredServiceLink = true,
            ct);

    private Task SetDocumentBoundaryHookAsync(bool install, CancellationToken ct) =>
        SetHookAsync(
            install,
            CoopNativeFrames.SessionDocumentBoundaryAction,
            () => CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction37(CoopNativeFrames.SessionDocumentBoundaryObserveFlag)),
            () => CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction37(
                install ? CoopNativeFrames.SessionDocumentBoundaryInstallFlag : CoopNativeFrames.SessionDocumentBoundaryUninstallFlag)),
            static payload =>
            {
                var status = CoopNativeFrames.DecodeAction37Observation(payload);
                return (status.Error, status.InstalledMask, status.Pending);
            },
            () => acquiredDocumentBoundary = true,
            ct);

    private async Task SetHookAsync(
        bool install,
        uint actionId,
        Func<ProbeFrame> buildObserve,
        Func<ProbeFrame> buildChange,
        Func<ReadOnlySpan<byte>, (uint Error, uint Mask, uint Pending)> decode,
        Action markAcquired,
        CancellationToken ct)
    {
        var expectedMask = install ? 7u : 0u;
        var reply = await CheckedAsync(buildObserve(), ct).ConfigureAwait(false);
        var state = decode(reply.Payload);
        if (IsHookSettled(state, install, expectedMask, actionId)) return;
        if (install && !bridgeInstalled) markAcquired();
        reply = await CheckedAsync(buildChange(), ct).ConfigureAwait(false);
        state = decode(reply.Payload);
        var start = Stopwatch.GetTimestamp();
        while (!IsHookSettled(state, install, expectedMask, actionId))
        {
            if (state.Pending == 0 || Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(60))
                throw Fault("COOP_BOOTSTRAP_HOOK", $"Native hook {actionId} did not report mask {expectedMask}.");
            await Task.Delay(100, ct).ConfigureAwait(false);
            reply = await CheckedAsync(buildObserve(), ct).ConfigureAwait(false);
            state = decode(reply.Payload);
        }

        static bool IsHookSettled((uint Error, uint Mask, uint Pending) status, bool installing, uint expected, uint id)
        {
            if (status.Error != 0 && (installing || status.Mask == expected))
                throw Fault("COOP_BOOTSTRAP_HOOK", $"Native hook {id} returned error {status.Error}.");
            return status.Mask == expected && status.Pending == 0;
        }
    }

    internal async Task RollbackAsync()
    {
        if (rolledBack || bridgeInstalled || transport.ProcessHasExited) return;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await CheckedAsync(new(11), cleanup.Token).ConfigureAwait(false);
            // A late successful op 22 makes op 11 a native no-op. Preserve the
            // installed guards when the transport drains that completion first.
            bridgeInstalled = Flag(await EvidenceAsync(9, cleanup.Token).ConfigureAwait(false), "active");
            if (bridgeInstalled) return;
            if ((acquiredDocumentBoundary || acquiredServiceLink) && !standaloneUpdateLease)
            {
                standaloneUpdateLease = true;
                await SetUpdateLeaseAsync(CoopNativeFrames.UpdateLeaseControlInstall, cleanup.Token).ConfigureAwait(false);
            }
            if (acquiredDocumentBoundary)
            {
                await SetDocumentBoundaryHookAsync(install: false, cleanup.Token).ConfigureAwait(false);
                acquiredDocumentBoundary = false;
            }
            if (acquiredServiceLink)
            {
                await SetServiceLinkHookAsync(install: false, cleanup.Token).ConfigureAwait(false);
                acquiredServiceLink = false;
            }
            if (standaloneUpdateLease)
            {
                await SetUpdateLeaseAsync(CoopNativeFrames.UpdateLeaseControlRelease, cleanup.Token).ConfigureAwait(false);
                standaloneUpdateLease = false;
            }
            rolledBack = true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ForgeOperationException or
                                   ObjectDisposedException || ex is OperationCanceledException && cleanup.IsCancellationRequested)
        {
            throw new ForgeOperationException("CAMPAIGN_ROLLBACK_UNCONFIRMED",
                "The staged native inputs could not be confirmed cleared.", ex);
        }
    }

    private async Task<(ulong Xuid, ulong IdentityRevision, bool StorageReady, ulong Sequence, ulong Generation)>
        ObservePlayerAsync(int pid, long creation, CancellationToken ct)
    {
        var frame = CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction1Observe());
        var reply = await CheckedAsync(frame, ct, permittedError: CoopNativeFrames.ErrorMoreData).ConfigureAwait(false);
        var obs = CoopNativeFrames.DecodeAction1Observation(reply.Payload);
        if (obs.Pid != (uint)pid || obs.CreationFileTime != (ulong)creation)
            throw Fault("FORGE_PROBE_PLAYER_IDENTITY", "The native identity response does not belong to this Forge session.");
        var signedIn = obs.SignedIn && obs.IdentityError == 0;
        return (signedIn ? obs.Xuid : 0, obs.IdentityRevision, obs.StorageReady, obs.Sequence, obs.CommandGeneration);
    }

    private async Task<(ulong Cursor, bool Truncated, AsarNexus.Contracts.Coop.SubmittedMailboxEntry[] Entries)>
        SynchronizeLeasesAndMailboxAsync(CancellationToken ct)
    {
        var lobbyReply = await CheckedAsync(
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction27Query()), ct).ConfigureAwait(false);
        var lobbyQuery = CoopNativeFrames.DecodeAction27QueryReply(lobbyReply.Payload);
        var gameReply = await CheckedAsync(
            CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction34Query()), ct).ConfigureAwait(false);
        var gameQuery = CoopNativeFrames.DecodeAction34QueryReply(gameReply.Payload);
        if (lobbyQuery.Error != 0 || gameQuery.Error != 0)
            throw Fault("COOP_GRANT_BASELINE", "The native grant high-water marks are unavailable.");
        transport.ObserveGrantLease(gameSession: false, lobbyQuery.HighestLeaseId);
        transport.ObserveGrantLease(gameSession: true, gameQuery.HighestLeaseId);

        // E-02 §4.2: Capture early Action 28 entries instead of discarding them to head,
        // handing ownership cleanly to the Actor's single native bridge consumer.
        ulong cursor = 0;
        var truncated = false;
        List<AsarNexus.Contracts.Coop.SubmittedMailboxEntry>? captured = null;
        for (var page = 0; page < 32; page++)
        {
            var reply = await CheckedAsync(
                CoopNativeFrames.ToOp39Frame(CoopNativeFrames.EncodeAction28ReadMailbox(cursor)), ct).ConfigureAwait(false);
            CoopLobbyMailboxBatch batch;
            try { batch = CoopNativeFrames.DecodeAction28Mailbox(reply.Payload); }
            catch (ForgeOperationException error) when (error.Code == "CAMPAIGN_PROBE_ABI")
            {
                throw Fault("COOP_MAILBOX_PROTOCOL", error.Message);
            }
            if (batch.Error != 0)
                throw Fault("COOP_MAILBOX_PROTOCOL", "Native request mailbox header is invalid.");
            truncated |= batch.Truncated;
            if (batch.Entries.Length == 0)
                return (cursor, truncated, captured is null ? [] : captured.ToArray());
            if (batch.NextSequence <= cursor)
                throw Fault("COOP_MAILBOX_PROTOCOL", "Native request mailbox did not advance.");
            captured ??= new List<AsarNexus.Contracts.Coop.SubmittedMailboxEntry>(batch.Entries.Length);
            captured.AddRange(batch.Entries);
            cursor = batch.NextSequence;
        }
        throw Fault("COOP_MAILBOX_DRAIN_TIMEOUT", "The native request mailbox did not quiesce.");
    }

    internal async Task RegisterMediaAsync(CancellationToken ct)
    {
        var audio = Decode(await CheckedAsync(new(24), ct).ConfigureAwait(false));
        if (Number(audio, "phase") == 0)
            audio = Decode(await CheckedAsync(new(24) { Requested = 1 }, ct).ConfigureAwait(false));
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            if (Number(audio, "phase") == 2 && Number(audio, "result") is 1 or 22 && HasNumber(audio, "fault", 0) &&
                HasNumber(audio, "languageResult", 1) && Nested(audio, "language").GetString() == "English(US)" &&
                Number(audio, "dialogueRequired") == Number(audio, "dialogueLoaded")) break;
            if (Number(audio, "phase") == 3 || Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(90))
                throw Fault("CAMPAIGN_AUDIO_REGISTRATION", "The English audio and campaign dialogue registration failed.");
            await Task.Delay(100, ct).ConfigureAwait(false);
            audio = Decode(await CheckedAsync(new(24), ct).ConfigureAwait(false));
        }
        var movies = Decode(await CheckedAsync(new(26), ct).ConfigureAwait(false));
        if (Number(movies, "phase") == 0)
            movies = Decode(await CheckedAsync(new(26) { Requested = 1 }, ct).ConfigureAwait(false));
        if (!HasNumber(movies, "phase", 2) || !HasNumber(movies, "fault", 0))
            throw Fault("CAMPAIGN_MOVIE_REGISTRATION", "Forge did not install the Bink route.");
    }

    internal async Task ApplyLiveOptionsAsync(ForgeLiveOptions options, CancellationToken ct)
    {
        if (options.Spartans is { } spartans) await ApplySpartanAsync(spartans, ct).ConfigureAwait(false);
        if (options.PerfOverlay is { } perfOverlay) await ApplyPerfOverlayAsync(perfOverlay, ct).ConfigureAwait(false);
        if (options.ResolutionHeight is { } height)
            await ResizeWindowAsync(height, ct).ConfigureAwait(false);
    }

    private async Task ApplyPerfOverlayAsync(ForgePerfOverlayOptions value, CancellationToken ct)
    {
        await CheckedAsync(PerfOverlayFrame(value), ct).ConfigureAwait(false);
        var receipt = await CheckedAsync(new(51), ct).ConfigureAwait(false);
        VerifyPerfOverlayReceipt(receipt, value);
    }

    internal static void VerifyPerfOverlayReceipt(ProbeFrame reply, ForgePerfOverlayOptions expected)
    {
        if (reply.Returned == 0)
            throw Fault("CAMPAIGN_PERF_OVERLAY_OPTIONS", "Forge returned an empty perf overlay receipt.");
        JsonElement state;
        try { state = Decode(reply); }
        catch (JsonException error)
        {
            throw new ForgeOperationException("CAMPAIGN_PERF_OVERLAY_OPTIONS",
                "Forge returned a malformed perf overlay receipt.", error);
        }
        var expectedKey = ResolvePerfOverlayToggleKey(expected.ToggleKey);
        if (!Flag(state, "configured") || !HasNumber(state, "mode", (uint)expected.Mode) ||
            !HasNumber(state, "toggleKey", expectedKey))
            throw Fault("CAMPAIGN_PERF_OVERLAY_OPTIONS",
                $"Forge perf overlay receipt did not confirm mode={expected.Mode} toggleKey={expectedKey}.");
    }

    private async Task ApplySpartanAsync(ForgeSpartanOptions value, CancellationToken ct)
    {
        var reply = await CheckedAsync(SpartanFrame(value), ct).ConfigureAwait(false);
        VerifySpartanReceipt(reply, value);
    }

    internal static void VerifySpartanReceipt(ProbeFrame reply, ForgeSpartanOptions expected)
    {
        if (reply.Returned == 0)
            throw Fault("CAMPAIGN_SPARTAN_OPTIONS", "Forge returned an empty Spartan option receipt.");
        JsonElement state;
        try { state = Decode(reply); }
        catch (JsonException error)
        {
            throw new ForgeOperationException("CAMPAIGN_SPARTAN_OPTIONS", "Forge returned a malformed Spartan option receipt.", error);
        }
        var field = Nested(state, "inGameSelection");
        if (field.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            (field.ValueKind == JsonValueKind.True) != expected.InGameSelection)
        {
            var observed = field.ValueKind == JsonValueKind.Undefined ? "missing" : field.GetRawText();
            throw Fault("CAMPAIGN_SPARTAN_OPTIONS",
                $"Forge reported inGameSelection={observed} instead of {expected.InGameSelection}.");
        }
    }

    private async Task ResizeWindowAsync(int height, CancellationToken ct)
    {
        if (!ForgeDisplayOptions.PresetResolutionHeights.Contains(height))
            throw Fault("FORGE_WINDOW_RESIZE", "The requested window resolution is unsupported.");
        var requested = (uint)height;
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
        {
            var answer = await CheckedAsync(new(42) { Requested = requested }, ct, permittedError: 170).ConfigureAwait(false);
            if (answer.Error == 0) requested = 0;
            var expectedWidth = (uint)(height * 16 / 9);
            if (answer.Returned == 3 && answer.Length == ((ulong)expectedWidth << 32 | (uint)height) &&
                U32(answer.Data, 0) == expectedWidth && U32(answer.Data, 4) == (uint)height)
                return;
            if (answer.Returned == 4) throw Fault("FORGE_WINDOW_RESIZE", $"Forge refused the window size (0x{answer.Offset:x}).");
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw Fault("FORGE_WINDOW_RESIZE", "The new Forge window size was not observed.");
    }

    private async Task<JsonElement> WaitEvidenceAsync(Func<JsonElement, bool> ready, string phase, int seconds, CancellationToken ct)
    {
        using var stageBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stageBudget.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = stageBudget.Token;
        var lastProgress = Stopwatch.GetTimestamp();
        var wakePending = phase is "MENU" or "DISPLAY";
        JsonElement evidence = default;
        (uint Phase, uint Node, bool Screen)? last = null;
        try
        {
            while (true)
            {
                try { evidence = await ReadBootstrapEvidenceAsync(token).ConfigureAwait(false); }
                catch (TimeoutException) { continue; }
                CheckEvidence(evidence, phase);
                if (ready(evidence)) return evidence;

                if (wakePending)
                {
                    var progress = (phase == "MENU" ? Number(evidence, "menuPhase") :
                        Number(Nested(evidence, "display"), "phase"), Number(evidence, "node"), Flag(evidence, "screen"));
                    if (last != progress)
                    {
                        last = progress;
                        lastProgress = Stopwatch.GetTimestamp();
                    }
                    else if (Stopwatch.GetElapsedTime(lastProgress) >= TimeSpan.FromSeconds(5))
                    {
                        wakePending = false;
                        try { await CheckedAsync(new(23) { Requested = 1 }, token).ConfigureAwait(false); }
                        catch (ForgeSuspendedException) { await ResumeBootstrapAsync(token).ConfigureAwait(false); }
                        catch (TimeoutException) { } // The wake is advisory. Keep waiting on native evidence.
                    }
                }
                await Task.Delay(150, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stageBudget.IsCancellationRequested && !ct.IsCancellationRequested) { }

        throw Fault($"CAMPAIGN_BOOTSTRAP_{phase}_TIMEOUT",
            $"Forge did not complete {phase}. Last op 12: menuPhase={Number(evidence, "menuPhase")}, " +
            $"registryPhase={Number(evidence, "registryPhase")}, reportPhase={Number(evidence, "reportPhase")}, " +
            $"mainMenu={Flag(evidence, "mainMenu")}, screen={Flag(evidence, "screen")}, node={Number(evidence, "node")}.");
    }

    private async Task<JsonElement> ReadBootstrapEvidenceAsync(CancellationToken ct)
    {
        while (true)
        {
            try { return await EvidenceAsync(12, ct).ConfigureAwait(false); }
            catch (ForgeSuspendedException) { await ResumeBootstrapAsync(ct).ConfigureAwait(false); }
        }
    }

    private async Task ResumeBootstrapAsync(CancellationToken ct)
    {
        if (resumedSuspendedForge)
            throw Fault("CAMPAIGN_FORGE_SUSPENDED", "Forge suspended again during campaign bootstrap.");
        resumedSuspendedForge = true;
        await transport.ResumeSuspendedAsync(ct).ConfigureAwait(false);
    }

    private static void CheckEvidence(JsonElement evidence, string phase)
    {
        foreach (var field in new[] { "error", "registryFault", "retentionFault", "startFault" })
            if (Number(evidence, field) is > 0 and not 1237)
                throw Fault($"CAMPAIGN_BOOTSTRAP_{phase}", $"Forge reports {field}={Number(evidence, field)}.");
        if (Number(Nested(evidence, "display"), "fault") != 0)
            throw Fault("CAMPAIGN_DISPLAY_SETTINGS", "The native display stage failed.");
    }

    internal async Task<ProbeFrame> CheckedAsync(ProbeFrame frame, CancellationToken ct, SafeFileHandle? file = null,
        uint permittedError = 0)
    {
        var reply = await transport.ExchangeAsync(frame, RequestTimeout, ct, file).ConfigureAwait(false);
        if (reply.Error != 0 && reply.Error != permittedError)
            throw Fault("CAMPAIGN_BRIDGE_NATIVE", $"Forge op {frame.Opcode} failed with Windows error {reply.Error}.");
        return reply;
    }

    private async Task<JsonElement> EvidenceAsync(uint opcode, CancellationToken ct) =>
        Decode(await CheckedAsync(new(opcode), ct).ConfigureAwait(false));

    private static JsonElement Decode(ProbeFrame frame)
    {
        using var document = JsonDocument.Parse(frame.Bytes.AsMemory(ProbeFrame.DataOffset, checked((int)frame.Returned)));
        return document.RootElement.Clone();
    }

    internal static ForgeDisplayOptions ValidateDisplay(ForgeDisplayOptions value)
    {
        if (!float.IsFinite(value.FieldOfView) || value.FieldOfView is < 60 or > 120 ||
            value.FrameRate is not (30 or 60 or 120 or 144 or 180) || !Enum.IsDefined(value.ScreenMode) ||
            value.FullScreenKind is not (ForgeScreenMode.FullScreen or ForgeScreenMode.Borderless) ||
            (value.ResolutionHeight != 0 && !ForgeDisplayOptions.PresetResolutionHeights.Contains(value.ResolutionHeight)))
            throw Fault("CAMPAIGN_DISPLAY_OPTIONS", "The Forge display options are outside the supported range.");
        return value with { FieldOfView = MathF.Floor(value.FieldOfView + 0.5f),
            FrameRate = value.HighFrameRate ? value.FrameRate : Math.Min(value.FrameRate, 60) };
    }

    private static ProbeFrame DisplayFrame(ForgeDisplayOptions value) => NativeWords(34, [
        0x53445341, 3, value.HighFrameRate ? 1u : 0u, (uint)value.FrameRate, BitConverter.SingleToUInt32Bits(value.FieldOfView),
        (uint)value.ScreenMode, (uint)value.FullScreenKind, (uint)value.ResolutionHeight
    ]);

    internal static ProbeFrame SpartanFrame(ForgeSpartanOptions value)
    {
        if (value.Osiris is > 3 || value.BlueTeam is > 3) throw Fault("CAMPAIGN_SPARTAN_OPTIONS", "Spartan slots must be 0 through 3.");
        var reserved = value.InGameSelection ? 1u : 2u;
        return NativeWords(40, [0x53505341, 2, value.Enabled ? 1u : 0u, value.Osiris ?? 255u, value.BlueTeam ?? 255u, reserved]);
    }

    internal static uint ResolvePerfOverlayToggleKey(string? toggleKey)
    {
        if (string.IsNullOrWhiteSpace(toggleKey)) return 0u;
        var trimmed = toggleKey.Trim();
        if (string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)) return 0u;
        if (trimmed.Length is 2 or 3 && trimmed[0] is 'F' or 'f' && trimmed[1] != '0' &&
            uint.TryParse(trimmed.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 12)
            return 0x70u + (n - 1u);
        throw Fault("CAMPAIGN_PERF_OVERLAY_OPTIONS", "Perf overlay toggle key must be F1-F12 or None.");
    }

    internal static ProbeFrame PerfOverlayFrame(ForgePerfOverlayOptions value)
    {
        if (!Enum.IsDefined(value.Mode))
            throw Fault("CAMPAIGN_PERF_OVERLAY_OPTIONS", "The perf overlay mode is unsupported.");
        var key = ResolvePerfOverlayToggleKey(value.ToggleKey);
        return NativeWords(50, [0x504F5341u, 1u, (uint)value.Mode | (key << 16), 0u]);
    }

    private static ProbeFrame RouteFrame(BundleRoute route)
    {
        var name = Encoding.ASCII.GetBytes(route.Scenario.Replace('/', '\\'));
        var frame = NativeWords(10, [route.MapId, (uint)name.Length, (uint)route.TargetModules.Length,
            route.ScenarioTagId, (uint)route.Mission, (uint)route.Sublevel, (uint)route.SourceModules.Length, route.NextMapId]);
        var payload = frame.Data[32..];
        name.CopyTo(payload);
        route.TargetModules.CopyTo(payload[name.Length..]);
        route.SourceModules.CopyTo(payload[(name.Length + route.TargetModules.Length)..]);
        frame.Requested += (uint)(name.Length + route.SourceModules.Length + route.TargetModules.Length);
        frame.Offset = 4;
        return frame;
    }

    private static ProbeFrame WithPayload(uint opcode, ReadOnlySpan<byte> bytes, ulong offset = 0, ulong length = 0)
    {
        var frame = new ProbeFrame(opcode) { Offset = offset, Length = length };
        frame.SetPayload(bytes);
        return frame;
    }

    private static ProbeFrame NativeWords(uint opcode, ReadOnlySpan<uint> words)
    {
        var frame = new ProbeFrame(opcode) { Requested = (uint)(words.Length * 4) };
        for (var i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Data[(i * 4)..], words[i]);
        return frame;
    }

    private static byte[] FileBytes(SafeFileHandle handle, long bytes)
    {
        if (bytes is <= 0 or > 256 * 1024) throw Fault("CAMPAIGN_DISPLAY_SOURCE_CHANGED", "Display input size is invalid.");
        var content = new byte[(int)bytes];
        var offset = 0;
        while (offset < content.Length)
        {
            var read = RandomAccess.Read(handle, content.AsSpan(offset), offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        return content;
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static JsonElement Nested(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static bool Flag(JsonElement value, string name) => Nested(value, name).ValueKind == JsonValueKind.True;
    private static uint Number(JsonElement value, string name) =>
        Nested(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt32(out var number) ? number : 0;
    private static ulong LargeNumber(JsonElement value, string name) =>
        Nested(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt64(out var number) ? number : 0;
    private static bool HasNumber(JsonElement value, string name, uint expected) =>
        Nested(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt32(out var number) && number == expected;
    private static ForgeOperationException Fault(string code, string text) => new(code, text);
}
