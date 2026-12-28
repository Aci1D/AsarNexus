using System.Globalization;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Wire;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.Probe.Core.Saves;

namespace AsarNexus.Probe.Core.Host;

internal sealed class DsStartupCheckpoint(CoopTmsReadResult initial)
{
    private readonly object gate = new();
    private CoopTmsReadResult? snapshot = initial;
    private bool served;

    internal static DsStartupCheckpoint? Prepare(MatchLaunchRequest request, byte[] settings, TmsStore store, string runDir)
    {
        if (settings.Length is 0 or > DsPlatformWire.MaximumBodyBytes)
            throw new ForgeOperationException("DS_CAMPAIGN_INPUT_INVALID", "Campaign match settings exceed the LocalDS platform wire limit.");
        var ui = (WireObject)ForgeMatchCodec.DecodeMatchSettings(settings)["campaignUi"]!;
        var selection = ForgeCampaignCodec.DecodeCampaignClientState(ForgeMatchCodec.CampaignUiClientData(ui)!);
        var resume = request.VerifiedResume;
        var mutable = Path.Combine(runDir, "mutable");
        DsStartupCheckpoint? pinned = null;
        if (resume is not null || selection.CampaignSlotId.HasValue)
        {
            if (resume is null || !resume.TryValidate(out var intent, out _) || intent is null ||
                intent.SlotId != selection.CampaignSlotId ||
                intent.LeaderXuid != request.StarterXuid.ToString(CultureInfo.InvariantCulture) ||
                !string.IsNullOrEmpty(selection.CoreSaveLocalOverride))
                throw new ForgeOperationException("DS_RESUME_SELECTION_MISMATCH", "The selected slot must match the verified room leader checkpoint.");

            // A leader manifest can originate in either the Forge or LocalDS SCID.
            // Both the revision and content digest must identify the selected snapshot.
            CoopTmsReadResult? selected = null;
            string[] sources = intent.Scid is { } source ? [source] : [CoopTmsConstants.ServerScid, CoopTmsConstants.ClientScid];
            foreach (var scid in sources)
            {
                CoopTmsReadResult read;
                try { read = store.GetFile(intent.LeaderXuid, scid, intent.SlotPath); }
                catch (InvalidDataException ex)
                {
                    throw new ForgeOperationException("DS_RESUME_REVISION_UNAVAILABLE", $"Slot {intent.SlotId} revision {intent.SaveRevision}: {ex.Message}", ex);
                }
                if (read.Metadata?.SaveRevision == intent.SaveRevision &&
                    string.Equals(read.Metadata.Sha256Hex, intent.ExpectedSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    selected = read;
                    break;
                }
            }
            if (selected is null)
                throw new ForgeOperationException("DS_RESUME_REVISION_UNAVAILABLE", $"Selected slot {intent.SlotId} revision {intent.SaveRevision} is unavailable.");

            byte[] variant;
            try { variant = CheckpointCampaignVariant.Extract(selected.Payload); }
            catch (InvalidDataException ex)
            {
                throw new ForgeOperationException("DS_RESUME_VARIANT_INVALID", $"Slot {intent.SlotId} revision {intent.SaveRevision}: {ex.Message}", ex);
            }
            var cms = Directory.CreateDirectory(Path.Combine(mutable, "__cms__", "campaign"));
            File.WriteAllBytes(Path.Combine(cms.FullName, "asarnexus_resume.bin"), variant);
            pinned = new DsStartupCheckpoint(selected);
        }

        Directory.CreateDirectory(mutable);
        File.WriteAllBytes(Path.Combine(mutable, "campaign-start.bond"), settings);
        return pinned;
    }

    internal CoopTmsReadResult? Read(string xuid, string slotPath)
    {
        lock (gate)
        {
            if (snapshot?.Metadata is not { } meta || meta.Xuid != xuid || meta.SlotPath != slotPath)
                return null;
            served = true;
            return snapshot;
        }
    }

    internal void OnCommitted(CoopTmsBlobMetadata meta)
    {
        lock (gate)
            if (served && snapshot?.Metadata is { } old && old.Xuid == meta.Xuid && old.SlotPath == meta.SlotPath)
                snapshot = null;
    }

    internal void Release()
    {
        lock (gate) snapshot = null;
    }
}
