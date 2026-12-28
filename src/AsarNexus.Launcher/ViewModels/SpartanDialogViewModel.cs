using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Compiled-binding option row for Halo 5 Spartan character selection.</summary>
public sealed record SpartanCharacterOption(byte? SlotIndex, string Label);

/// <summary>
/// Modal ViewModel for Spartan character override preferences (Fireteam Osiris &amp; Blue Team).
/// Live-applies via <c>apply-live-options</c> when Forge is ready, or persists to draft for next launch.
/// </summary>
public sealed partial class SpartanDialogViewModel : ObservableObject
{
    private readonly Loc localization;

    public SpartanDialogViewModel(
        SpartanDraft initialDraft,
        bool canApplyLiveOptions,
        Loc? localization = null)
    {
        ArgumentNullException.ThrowIfNull(initialDraft);
        this.localization = localization ?? Loc.Instance;
        CanApplyLiveOptions = canApplyLiveOptions;

        var sanitized = initialDraft.Sanitize();
        OsirisOptions = BuildOsirisOptions(this.localization);
        BlueTeamOptions = BuildBlueTeamOptions(this.localization);

        Enabled = sanitized.Enabled;
        InGameSelection = sanitized.InGameSelection;
        SelectedOsirisIndex = sanitized.Osiris is { } osiris ? osiris + 1 : 0;
        SelectedBlueTeamIndex = sanitized.BlueTeam is { } blue ? blue + 1 : 0;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyModeHint))]
    public partial bool CanApplyLiveOptions { get; set; }

    public IReadOnlyList<SpartanCharacterOption> OsirisOptions { get; }

    public IReadOnlyList<SpartanCharacterOption> BlueTeamOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPickCharacters))]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPickCharacters))]
    public partial bool InGameSelection { get; set; }

    [ObservableProperty]
    public partial int SelectedOsirisIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedBlueTeamIndex { get; set; }

    public bool CanPickCharacters => Enabled && !InGameSelection;

    public string ApplyModeHint => CanApplyLiveOptions
        ? localization["Launch.Spartan.LiveApplyHint"]
        : localization["Launch.Spartan.NextLaunchHint"];

    public SpartanDraft ToDraft()
    {
        var osiris = SelectedOsirisIndex is >= 1 and <= 4
            ? (byte?)(SelectedOsirisIndex - 1)
            : null;
        var blueTeam = SelectedBlueTeamIndex is >= 1 and <= 4
            ? (byte?)(SelectedBlueTeamIndex - 1)
            : null;
        return new SpartanDraft(
            Enabled: Enabled,
            Osiris: osiris,
            BlueTeam: blueTeam,
            InGameSelection: InGameSelection).Sanitize();
    }

    public static string FormatOsirisName(byte? slot, Loc localization) => slot switch
    {
        0 => "Locke",
        1 => "Buck",
        2 => "Tanaka",
        3 => "Vale",
        _ => localization["Launch.Spartan.Default"],
    };

    public static string FormatBlueTeamName(byte? slot, Loc localization) => slot switch
    {
        0 => "Master Chief",
        1 => "Fred",
        2 => "Kelly",
        3 => "Linda",
        _ => localization["Launch.Spartan.Default"],
    };

    public static string FormatSummary(SpartanDraft draft, Loc localization)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(localization);

        if (!draft.Enabled)
            return localization["Launch.Spartan.DisabledSummary"];

        if (draft.InGameSelection)
            return localization["Launch.Spartan.InGameSelection"];

        return localization.Format("Launch.Spartan.Summary",
            FormatOsirisName(draft.Osiris, localization), FormatBlueTeamName(draft.BlueTeam, localization));
    }

    private static IReadOnlyList<SpartanCharacterOption> BuildOsirisOptions(Loc loc) =>
    [
        new(null, loc["Launch.Spartan.Default"]),
        new(0, "Locke"),
        new(1, "Buck"),
        new(2, "Tanaka"),
        new(3, "Vale"),
    ];

    private static IReadOnlyList<SpartanCharacterOption> BuildBlueTeamOptions(Loc loc) =>
    [
        new(null, loc["Launch.Spartan.Default"]),
        new(0, "Master Chief"),
        new(1, "Fred"),
        new(2, "Kelly"),
        new(3, "Linda"),
    ];
}
