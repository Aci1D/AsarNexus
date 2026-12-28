using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Semantic dialog category rendered inside the single-window modal overlay host.</summary>
public enum DialogKind
{
    None = 0,
    Confirm = 1,
    CloseThreeWay = 2,
    InviteConflict = 3,
    StoppingProgress = 4,
    Custom = 5,
}

/// <summary>
/// Single-window modal dialog host implementing <see cref="IDialogService"/>.
/// Supports confirm dialogs, 3-way close (<c>StopServices</c> / <c>Detach</c> / <c>Cancel</c>),
/// invite conflict resolution, progress overlays, and extensible custom <see cref="ContentViewModel"/> modals.
/// </summary>
public sealed partial class DialogHostViewModel : ObservableObject, IDialogService
{
    private readonly Loc localization;
    private readonly Action<Action> dispatch;
    private TaskCompletionSource<DialogOutcome>? pendingCompletion;
    private CancellationTokenRegistration cancelRegistration;
    private Func<Task<bool>>? primaryAsyncValidator;
    private int modalGeneration;

    internal event Action<int>? VisualCloseRequested;
    internal int ModalGeneration => modalGeneration;

    public DialogHostViewModel(Loc? localization = null, Action<Action>? dispatchToUi = null)
    {
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        Title = string.Empty;
        AllowEscapeDismiss = true;
    }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloseThreeWay))]
    [NotifyPropertyChangedFor(nameof(IsProgressOnly))]
    [NotifyPropertyChangedFor(nameof(ShowActionRow))]
    [NotifyPropertyChangedFor(nameof(ShowStandardActionRow))]
    public partial DialogKind ActiveKind { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string? Message { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContentViewModel))]
    [NotifyPropertyChangedFor(nameof(IsDiary))]
    public partial object? ContentViewModel { get; set; }

    public bool IsDiary => ContentViewModel is DiaryDialogViewModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryButton))]
    public partial string? PrimaryLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSecondaryButton))]
    public partial string? SecondaryLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCancelButton))]
    public partial string? CancelLabel { get; set; }

    [ObservableProperty]
    public partial bool IsPrimaryDestructive { get; set; }

    [ObservableProperty]
    public partial bool AllowEscapeDismiss { get; set; }

    [ObservableProperty]
    public partial bool AllowScrimDismiss { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoosePrimary))]
    public partial bool IsSubmitting { get; set; }

    public bool CanChoosePrimary => !IsSubmitting && ContentViewModel is not KeybindDialogViewModel { CanEdit: false };

    partial void OnContentViewModelChanged(object? oldValue, object? newValue)
    {
        if (oldValue is KeybindDialogViewModel previous) previous.PropertyChanged -= OnKeybindChanged;
        if (newValue is KeybindDialogViewModel next) next.PropertyChanged += OnKeybindChanged;
        OnPropertyChanged(nameof(CanChoosePrimary));
    }

    private void OnKeybindChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(KeybindDialogViewModel.CanEdit))
            OnPropertyChanged(nameof(CanChoosePrimary));
    }

    public bool IsCloseThreeWay => ActiveKind == DialogKind.CloseThreeWay;

    public bool IsProgressOnly => ActiveKind == DialogKind.StoppingProgress;

    public bool ShowActionRow => !IsProgressOnly;

    public bool ShowStandardActionRow => ShowActionRow && !IsCloseThreeWay;

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);

    public bool HasContentViewModel => ContentViewModel is not null;

    public bool HasPrimaryButton => !string.IsNullOrWhiteSpace(PrimaryLabel);

    public bool HasSecondaryButton => !string.IsNullOrWhiteSpace(SecondaryLabel);

    public bool HasCancelButton => !string.IsNullOrWhiteSpace(CancelLabel);

    public async Task<bool> ShowConfirmAsync(
        string title,
        string message,
        string confirmLabel,
        string? cancelLabel = null,
        bool isDestructive = false,
        CancellationToken ct = default)
    {
        var outcome = await PresentModalAsync(
            kind: DialogKind.Confirm,
            request: new DialogRequest(
                Title: title,
                Message: message,
                PrimaryLabel: confirmLabel,
                CancelLabel: cancelLabel ?? localization["Dialog.Cancel"],
                IsPrimaryDestructive: isDestructive,
                AllowEscapeDismiss: true,
                AllowScrimDismiss: false),
            ct).ConfigureAwait(false);
        return outcome == DialogOutcome.Primary;
    }

    public async Task<CloseChoice> ShowCloseConfirmationAsync(
        CancellationToken ct = default,
        string? title = null,
        string? message = null,
        string? stopLabel = null,
        string? detachLabel = null,
        string? cancelLabel = null,
        bool includeDetach = true)
    {
        var outcome = await PresentModalAsync(
            kind: DialogKind.CloseThreeWay,
            request: new DialogRequest(
                Title: title ?? localization["Dialog.CloseWindow.Title"],
                Message: message ?? localization["Dialog.CloseWindow.RoomMessage"],
                PrimaryLabel: stopLabel ?? localization["Dialog.CloseWindow.StopAndExit"],
                SecondaryLabel: includeDetach ? (detachLabel ?? localization["Dialog.CloseWindow.KeepBackground"]) : null,
                CancelLabel: cancelLabel ?? localization["Dialog.Cancel"],
                IsPrimaryDestructive: true,
                AllowEscapeDismiss: true,
                AllowScrimDismiss: false),
            ct).ConfigureAwait(false);

        return outcome switch
        {
            DialogOutcome.Primary => CloseChoice.StopServices,
            DialogOutcome.Secondary => CloseChoice.Detach,
            _ => CloseChoice.Cancel,
        };
    }

    public async Task<bool> ShowInviteConflictAsync(
        string incomingEndpoint,
        string? currentSummary = null,
        CancellationToken ct = default)
    {
        var baseMessage = localization["Dialog.InviteConflict.Message"];
        var endpointLine = localization.Format("Dialog.InviteConflict.Incoming", incomingEndpoint);
        var combined = string.IsNullOrWhiteSpace(currentSummary)
            ? $"{baseMessage}\n\n{endpointLine}"
            : $"{baseMessage}\n\n{localization.Format("Dialog.InviteConflict.Current", currentSummary)}\n{endpointLine}";

        var outcome = await PresentModalAsync(
            kind: DialogKind.InviteConflict,
            request: new DialogRequest(
                Title: localization["Dialog.InviteConflict.Title"],
                Message: combined,
                PrimaryLabel: localization["Dialog.Confirm"],
                CancelLabel: localization["Dialog.Cancel"],
                IsPrimaryDestructive: false,
                AllowEscapeDismiss: true,
                AllowScrimDismiss: false),
            ct).ConfigureAwait(false);
        return outcome == DialogOutcome.Primary;
    }

    public async Task<DialogResult> ShowCustomAsync(DialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var outcome = await PresentModalAsync(DialogKind.Custom, request, ct).ConfigureAwait(false);
        return new DialogResult(outcome);
    }

    public void ShowStoppingOverlay(string title, string message)
    {
        modalGeneration++;
        CompleteActive(DialogOutcome.Cancelled);
        ActiveKind = DialogKind.StoppingProgress;
        Title = title;
        Message = message;
        ContentViewModel = null;
        PrimaryLabel = null;
        SecondaryLabel = null;
        CancelLabel = null;
        IsPrimaryDestructive = false;
        AllowEscapeDismiss = false;
        AllowScrimDismiss = false;
        IsSubmitting = false;
        IsOpen = true;
    }

    public void DismissOverlay() => CloseWith(DialogOutcome.Cancelled);

    private bool IsContentBusy =>
        ContentViewModel is WgsSavesDialogViewModel { IsBusy: true } or KeybindDialogViewModel { IsBusy: true };

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task ChoosePrimaryAsync()
    {
        if (!IsOpen || IsProgressOnly || !HasPrimaryButton || !CanChoosePrimary || IsContentBusy)
            return;

        var expectedGeneration = modalGeneration;
        if (primaryAsyncValidator is { } validator)
        {
            IsSubmitting = true;
            try
            {
                if (!await validator().ConfigureAwait(true))
                    return;
            }
            finally
            {
                if (modalGeneration == expectedGeneration)
                    IsSubmitting = false;
            }
        }

        if (modalGeneration != expectedGeneration)
            return;

        CloseWith(DialogOutcome.Primary);
    }

    [RelayCommand]
    public void ChooseSecondary()
    {
        if (!IsOpen || IsProgressOnly || !HasSecondaryButton || IsSubmitting || IsContentBusy)
            return;
        CloseWith(DialogOutcome.Secondary);
    }

    [RelayCommand]
    public void ChooseCancel()
    {
        if (!IsOpen || IsProgressOnly || IsSubmitting || IsContentBusy)
            return;
        CloseWith(DialogOutcome.Cancelled);
    }

    [RelayCommand]
    public void TryDismissByEscape()
    {
        if (IsOpen && AllowEscapeDismiss && !IsProgressOnly && !IsSubmitting && !IsContentBusy)
            CloseWith(DialogOutcome.Cancelled);
    }

    [RelayCommand]
    public void TryDismissByScrim()
    {
        if (IsOpen && AllowScrimDismiss && !IsProgressOnly && !IsSubmitting && !IsContentBusy)
            CloseWith(DialogOutcome.Cancelled);
    }

    private Task<DialogOutcome> PresentModalAsync(DialogKind kind, DialogRequest request, CancellationToken ct)
    {
        var generation = ++modalGeneration;
        CompleteActive(DialogOutcome.Cancelled);

        var tcs = new TaskCompletionSource<DialogOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingCompletion = tcs;
        primaryAsyncValidator = request.OnPrimaryAsync;

        ActiveKind = kind;
        Title = request.Title;
        Message = request.Message;
        ContentViewModel = request.ContentViewModel;
        PrimaryLabel = request.PrimaryLabel;
        SecondaryLabel = request.SecondaryLabel;
        CancelLabel = request.CancelLabel;
        IsPrimaryDestructive = request.IsPrimaryDestructive;
        AllowEscapeDismiss = request.AllowEscapeDismiss;
        AllowScrimDismiss = request.AllowScrimDismiss;
        IsSubmitting = false;
        IsOpen = true;

        if (ct.CanBeCanceled)
        {
            cancelRegistration = ct.Register(() =>
                dispatch(() =>
                {
                    if (modalGeneration == generation)
                        CloseWith(DialogOutcome.Cancelled);
                }));
        }

        return tcs.Task;
    }

    private void CloseWith(DialogOutcome outcome)
    {
        if (!IsOpen)
            return;

        var generation = ++modalGeneration;
        CompleteActive(outcome);
        IsOpen = false;
        if (VisualCloseRequested is { } closeVisuals)
            closeVisuals(generation);
        else
            CompleteVisualClose(generation);
    }

    private void CompleteActive(DialogOutcome outcome)
    {
        cancelRegistration.Dispose();
        cancelRegistration = default;
        primaryAsyncValidator = null;
        var completion = pendingCompletion;
        pendingCompletion = null;
        completion?.TrySetResult(outcome);
    }

    internal void CompleteVisualClose(int generation)
    {
        if (generation != modalGeneration || IsOpen)
            return;

        ActiveKind = DialogKind.None;
        IsSubmitting = false;
        ContentViewModel = null;
    }
}
