using System.Globalization;
using System.Windows.Input;
using AsarNexus.Contracts.Control;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Secondary floating action pill shown above the primary action button.</summary>
public sealed record FunctionAreaAction(
    string Label,
    MaterialIconKind Icon,
    ICommand Command,
    object? CommandParameter = null,
    bool IsDestructive = false,
    string? Tooltip = null);

/// <summary>
/// Stable always-attached secondary button slot updated in place so Avalonia 12
/// <c>FilledTonal</c> buttons are never detached from the visual tree mid-click or on page switch.
/// </summary>
public sealed partial class FunctionAreaSecondarySlot : ObservableObject
{
    public FunctionAreaSecondarySlot()
    {
        Label = string.Empty;
        IconKind = MaterialIconKind.Play;
        IsEnabled = false;
    }

    [ObservableProperty] public partial bool IsVisible { get; set; }
    [ObservableProperty] public partial string Label { get; set; }
    [ObservableProperty] public partial MaterialIconKind IconKind { get; set; }
    [ObservableProperty] public partial ICommand? Command { get; set; }
    [ObservableProperty] public partial object? CommandParameter { get; set; }
    [ObservableProperty] public partial bool IsDestructive { get; set; }
    [ObservableProperty] public partial string? Tooltip { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }

    public void Apply(FunctionAreaAction? action)
    {
        if (action is null)
        {
            IsVisible = false;
            IsEnabled = false;
            Command = null;
            CommandParameter = null;
            Tooltip = null;
            IsDestructive = false;
            Label = string.Empty;
            return;
        }

        Label = action.Label;
        IconKind = action.Icon;
        CommandParameter = action.CommandParameter;
        Command = action.Command;
        IsDestructive = action.IsDestructive;
        Tooltip = action.Tooltip;
        IsEnabled = true;
        IsVisible = true;
    }
}

/// <summary>
/// Bottom-right page action dock and quiet progress capsule state.
/// </summary>
public sealed partial class FunctionAreaViewModel : ObservableObject, IDisposable
{
    private readonly Loc localization;
    private readonly FunctionAreaSecondarySlot[] secondarySlots = [new(), new(), new()];
    private FunctionAreaAction[] secondaryActions = [];

    public FunctionAreaViewModel(Loc? localization = null)
    {
        this.localization = localization ?? Loc.Instance;
        PrimaryActionLabel = string.Empty;
        PrimaryActionIcon = MaterialIconKind.Play;
        ProgressText = string.Empty;
        CurrentStageTitle = this.localization["Capsule.Idle"];
        CurrentStageDetail = string.Empty;
        this.localization.LanguageChanged += OnLanguageChanged;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryAction))]
    public partial string PrimaryActionLabel { get; set; }

    [ObservableProperty]
    public partial MaterialIconKind PrimaryActionIcon { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryAction))]
    public partial ICommand? PrimaryActionCommand { get; set; }

    [ObservableProperty]
    public partial object? PrimaryActionCommandParameter { get; set; }

    [ObservableProperty]
    public partial string? PrimaryActionDisabledReason { get; set; }

    public FunctionAreaSecondarySlot SecondarySlot0 => secondarySlots[0];
    public FunctionAreaSecondarySlot SecondarySlot1 => secondarySlots[1];
    public FunctionAreaSecondarySlot SecondarySlot2 => secondarySlots[2];

    public IReadOnlyList<FunctionAreaAction> SecondaryActions => secondaryActions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIdleIcon))]
    [NotifyPropertyChangedFor(nameof(ShowErrorIcon))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIdleIcon))]
    [NotifyPropertyChangedFor(nameof(ShowErrorIcon))]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    public partial double ProgressFraction { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; }

    [ObservableProperty]
    public partial string CurrentStageTitle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStageDetail))]
    public partial string CurrentStageDetail { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorCode))]
    public partial string? ErrorCode { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCancelButton))]
    public partial bool CanCancel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCancelButton))]
    public partial ICommand? CancelCommand { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CancelButtonLabel))]
    public partial bool IsCancelling { get; set; }

    public bool HasPrimaryAction => !string.IsNullOrWhiteSpace(PrimaryActionLabel) && PrimaryActionCommand is not null;
    public bool HasSecondaryActions => secondaryActions.Length > 0;
    public bool HasStageDetail => !string.IsNullOrWhiteSpace(CurrentStageDetail);
    public bool HasErrorCode => !string.IsNullOrWhiteSpace(ErrorCode);
    public bool ShowCancelButton => CanCancel && CancelCommand is not null;
    public bool ShowIdleIcon => !IsBusy && !HasError;
    public bool ShowErrorIcon => !IsBusy && HasError;
    public double ProgressPercent => Math.Clamp(ProgressFraction, 0.0, 1.0) * 100.0;

    public string CancelButtonLabel => IsCancelling
        ? localization["Capsule.Stopping"]
        : localization["Capsule.Stop"];

    [RelayCommand]
    public void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    public void Expand() => IsExpanded = true;

    [RelayCommand]
    public void Collapse() => IsExpanded = false;

    [RelayCommand]
    public void RequestCancel()
    {
        if (!ShowCancelButton || IsCancelling || CancelCommand is null)
            return;
        if (!CancelCommand.CanExecute(null))
            return;
        IsCancelling = true;
        CancelCommand.Execute(null);
    }

    [RelayCommand]
    public void ClearError()
    {
        HasError = false;
        ErrorCode = null;
        if (!IsBusy)
        {
            CurrentStageTitle = localization["Capsule.Idle"];
            CurrentStageDetail = string.Empty;
        }
    }

    public void ConfigurePageActions(
        string? primaryLabel,
        MaterialIconKind primaryIcon,
        ICommand? primaryCommand,
        string? disabledReason = null,
        IEnumerable<FunctionAreaAction>? secondaryActions = null,
        object? primaryParameter = null)
    {
        PrimaryActionLabel = primaryLabel ?? string.Empty;
        PrimaryActionIcon = primaryIcon;
        PrimaryActionCommand = primaryCommand;
        PrimaryActionCommandParameter = primaryParameter;
        PrimaryActionDisabledReason = disabledReason;

        var nextSecondary = secondaryActions is null
            ? []
            : secondaryActions.Take(secondarySlots.Length).ToArray();

        for (var i = 0; i < secondarySlots.Length; i++)
            secondarySlots[i].Apply(i < nextSecondary.Length ? nextSecondary[i] : null);

        this.secondaryActions = nextSecondary;
        OnPropertyChanged(nameof(SecondaryActions));
        OnPropertyChanged(nameof(HasSecondaryActions));
    }

    public void ClearPageActions() =>
        ConfigurePageActions(null, MaterialIconKind.Play, null);

    public void ReportProgress(
        string stageTitle,
        string? stageDetail = null,
        double? fraction = null,
        bool isIndeterminate = false,
        bool canCancel = false,
        ICommand? cancelCommand = null)
    {
        HasError = false;
        ErrorCode = null;
        if (!IsBusy)
            IsCancelling = false;
        IsBusy = true;
        IsIndeterminate = isIndeterminate || !fraction.HasValue;
        ProgressFraction = fraction.HasValue ? Math.Clamp(fraction.Value, 0.0, 1.0) : 0.0;
        ProgressText = fraction.HasValue && !IsIndeterminate
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(ProgressFraction * 100.0)}%")
            : "…";
        CurrentStageTitle = string.IsNullOrWhiteSpace(stageTitle) ? localization["Capsule.Working"] : stageTitle;
        CurrentStageDetail = stageDetail ?? string.Empty;
        CanCancel = canCancel && cancelCommand is not null;
        CancelCommand = cancelCommand;
    }

    public void ReportWorkerProgress(ConversionProgressFrame frame, ICommand? cancelCommand = null)
    {
        ArgumentNullException.ThrowIfNull(frame);

        double? fraction = frame.Fraction;
        if (!fraction.HasValue && frame.Total > 0)
            fraction = Math.Clamp((double)frame.Completed / frame.Total, 0.0, 1.0);

        var stageHeader = frame.StageCount > 1
            ? string.Create(CultureInfo.InvariantCulture, $"[{Math.Max(1, frame.StageIndex)}/{frame.StageCount}] {frame.Stage}")
            : frame.Stage;

        var detail = !string.IsNullOrWhiteSpace(frame.Message)
            ? frame.Message
            : !string.IsNullOrWhiteSpace(frame.CurrentItem)
                ? frame.CurrentItem
                : frame.Total > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{frame.Completed} / {frame.Total}")
                    : string.Empty;

        ReportProgress(
            stageTitle: stageHeader,
            stageDetail: detail,
            fraction: fraction,
            isIndeterminate: frame.IsIndeterminate || !fraction.HasValue,
            canCancel: cancelCommand is not null,
            cancelCommand: cancelCommand);
    }

    public void ReportCompleted(string? summaryTitle = null)
    {
        IsBusy = false;
        IsIndeterminate = false;
        IsCancelling = false;
        HasError = false;
        ErrorCode = null;
        ProgressFraction = 1.0;
        ProgressText = "100%";
        CanCancel = false;
        CancelCommand = null;
        CurrentStageTitle = string.IsNullOrWhiteSpace(summaryTitle) ? localization["Capsule.Idle"] : summaryTitle;
        CurrentStageDetail = string.Empty;
    }

    public void ReportCancelled()
    {
        IsBusy = false;
        IsIndeterminate = false;
        IsCancelling = false;
        HasError = false;
        ErrorCode = null;
        ProgressFraction = 0.0;
        ProgressText = string.Empty;
        CanCancel = false;
        CancelCommand = null;
        CurrentStageTitle = localization["Error.Cancelled.Title"];
        CurrentStageDetail = string.Empty;
    }

    public void ReportError(MappedErrorPresentation error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (ErrorMapper.IsCancelledCode(error.RawCode))
        {
            ReportCancelled();
            return;
        }

        IsBusy = false;
        IsIndeterminate = false;
        IsCancelling = false;
        HasError = true;
        CanCancel = false;
        CancelCommand = null;
        ProgressFraction = 0.0;
        ProgressText = string.Empty;
        CurrentStageTitle = error.Title;
        CurrentStageDetail = error.Summary;
        ErrorCode = error.RawCode;
    }

    public void ResetActivity()
    {
        IsBusy = false;
        IsIndeterminate = false;
        IsCancelling = false;
        HasError = false;
        ErrorCode = null;
        ProgressFraction = 0.0;
        ProgressText = string.Empty;
        CanCancel = false;
        CancelCommand = null;
        CurrentStageTitle = localization["Capsule.Idle"];
        CurrentStageDetail = string.Empty;
        IsExpanded = false;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(CancelButtonLabel));
        if (!IsBusy && !HasError)
            CurrentStageTitle = localization["Capsule.Idle"];
    }

    public void Dispose()
    {
        localization.LanguageChanged -= OnLanguageChanged;
        ClearPageActions();
    }
}
