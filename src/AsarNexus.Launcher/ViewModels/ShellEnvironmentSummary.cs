using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Semantic environment readiness category for the NavigationRail bottom chip.</summary>
public enum EnvironmentChipKind
{
    Checking = 0,
    ForgeReady = 1,
    ForgeInstalled = 2,
    UnattendedHostReady = 3,
    NeedsSetup = 4,
}

/// <summary>Immutable projected status shown on the NavigationRail environment chip and details modal.</summary>
public sealed record ShellEnvironmentSummary(
    EnvironmentChipKind Kind,
    string Label,
    string Detail,
    MaterialIconKind Icon);

/// <summary>
/// Pure deterministic projection from <see cref="WorkspaceSnapshot"/> to <see cref="ShellEnvironmentSummary"/>
/// strictly implementing A2–A4 environment semantics.
/// </summary>
public static class ShellEnvironmentEvaluator
{
    public static ShellEnvironmentSummary Evaluate(WorkspaceSnapshot snapshot, Loc? localization = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var loc = localization ?? Loc.Instance;
        var env = snapshot.Agent?.Environment;

        if (env is null)
        {
            var kind = snapshot.AgentLink == ChannelLinkState.Faulted
                ? EnvironmentChipKind.NeedsSetup
                : EnvironmentChipKind.Checking;
            var label = kind == EnvironmentChipKind.NeedsSetup
                ? loc["Shell.Env.NeedsSetup"]
                : loc["Shell.Env.Checking"];
            var detail = kind == EnvironmentChipKind.NeedsSetup
                ? loc["Shell.Env.ServiceUnavailable"]
                : loc["Shell.Env.Checking"];
            return new ShellEnvironmentSummary(kind, label, detail, ResolveIcon(kind));
        }

        var forgeReady = env.Forge.Availability == PackageAvailability.Ready;
        var campaignReady = env.Campaign.Ready;
        var dsReady = env.LocalDsRuntime.Ready;

        EnvironmentChipKind statusKind;
        string statusLabel;
        string? noteLine = null;

        if (forgeReady && campaignReady)
        {
            statusKind = EnvironmentChipKind.ForgeReady;
            statusLabel = loc["Shell.Env.ForgeReady"];
        }
        else if (forgeReady)
        {
            statusKind = EnvironmentChipKind.ForgeInstalled;
            statusLabel = loc["Shell.Env.ForgeInstalled"];
            noteLine = loc["Shell.Env.CampaignMissingNote"];
        }
        else if (dsReady)
        {
            statusKind = EnvironmentChipKind.UnattendedHostReady;
            statusLabel = loc["Shell.Env.UnattendedHostReady"];
            noteLine = loc["Shell.Env.UnattendedHostNote"];
        }
        else
        {
            statusKind = EnvironmentChipKind.NeedsSetup;
            statusLabel = !forgeReady && env.Forge.Availability == PackageAvailability.Missing
                ? loc["Shell.Env.ForgeMissing"]
                : loc["Shell.Env.NeedsSetup"];
        }

        var forgeText = forgeReady
            ? loc["Shell.Env.StateInstalled"]
            : loc["Shell.Env.StateMissing"];
        var localDsPkgText = env.LocalDs.Availability == PackageAvailability.Ready
            ? loc["Shell.Env.StateInstalled"]
            : loc["Shell.Env.StateMissing"];
        var campaignText = campaignReady
            ? loc["Shell.Env.StateReady"]
            : loc["Shell.Env.StateNotReady"];
        var dsText = dsReady
            ? (env.LocalDsRuntime.Kind == DsRuntimeKind.Standalone
                ? loc["Converter.Mode.Standalone"]
                : loc["Converter.Mode.Overlay"])
            : loc["Shell.Env.StateNotReady"];

        string programSourceText;
        if (dsReady && env.LocalDsRuntime.Kind == DsRuntimeKind.Standalone)
        {
            programSourceText = loc["Shell.Env.ProgramSelfContained"];
        }
        else if (env.LocalDsRuntime.ProgramSource is { } ps)
        {
            if (ps.Found)
            {
                programSourceText = ps.SourceKind == AsarNexus.Contracts.Coop.OverlayProgramSource.UnpackedDirectory
                    ? $"{loc["Shell.Env.ProgramUnpacked"]}: {ps.ResolvedRoot}"
                    : loc["Shell.Env.ProgramStoreInstalled"];
            }
            else
            {
                programSourceText = string.IsNullOrWhiteSpace(ps.ErrorMessage)
                    ? loc["Shell.Env.StateNotFound"]
                    : ps.ErrorMessage;
            }
        }
        else
        {
            programSourceText = localDsPkgText;
        }

        var lines = new List<string>(7)
        {
            $"{loc["Shell.Env.ItemForge"]}: {forgeText}",
            $"{loc["Shell.Env.ItemLocalDsPackage"]}: {localDsPkgText}",
            $"{loc["Shell.Env.ItemCampaign"]}: {campaignText}",
            $"{loc["Shell.Env.ItemDsRuntime"]}: {dsText}",
            $"{loc["Shell.Env.ItemProgramSource"]}: {programSourceText}",
        };
        if (!string.IsNullOrWhiteSpace(noteLine))
            lines.Add(string.Empty);
        if (!string.IsNullOrWhiteSpace(noteLine))
            lines.Add(noteLine);

        return new ShellEnvironmentSummary(statusKind, statusLabel, string.Join(Environment.NewLine, lines), ResolveIcon(statusKind));
    }

    public static MaterialIconKind ResolveIcon(EnvironmentChipKind kind) => kind switch
    {
        EnvironmentChipKind.ForgeReady => MaterialIconKind.CheckCircleOutline,
        EnvironmentChipKind.ForgeInstalled => MaterialIconKind.InformationOutline,
        EnvironmentChipKind.UnattendedHostReady => MaterialIconKind.ServerNetworkOutline,
        EnvironmentChipKind.NeedsSetup => MaterialIconKind.AlertOutline,
        _ => MaterialIconKind.ProgressClock,
    };
}
