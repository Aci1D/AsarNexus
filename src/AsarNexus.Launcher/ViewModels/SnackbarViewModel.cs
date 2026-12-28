using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Semantic tone of an Android Material 3 bottom snackbar.</summary>
public enum SnackbarSeverity
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
}

/// <summary>
/// Android Material 3 bottom snackbar queue and host state.
/// 100% headless-testable (supports zero-timer manual dismissal and injectable dispatch).
/// </summary>
public sealed partial class SnackbarViewModel : ObservableObject, IDisposable
{
    private readonly Queue<SnackbarEntry> queue = new();
    private readonly Action<Action> dispatch;
    private readonly Loc localization;
    private CancellationTokenSource? autoDismissCts;
    private Action? currentAction;
    private bool disposed;

    public SnackbarViewModel(Loc? localization = null, Action<Action>? dispatchToUi = null)
    {
        this.localization = localization ?? Loc.Instance;
        dispatch = dispatchToUi ?? (static action => action());
        Message = string.Empty;
        Severity = SnackbarSeverity.Info;
    }

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAction))]
    public partial string? ActionLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(IsError))]
    [NotifyPropertyChangedFor(nameof(IsWarning))]
    [NotifyPropertyChangedFor(nameof(IsSuccess))]
    public partial SnackbarSeverity Severity { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRawCode))]
    public partial string? RawCode { get; set; }

    public bool HasAction => !string.IsNullOrWhiteSpace(ActionLabel) && currentAction is not null;

    public bool HasRawCode => !string.IsNullOrWhiteSpace(RawCode);

    public bool IsError => Severity == SnackbarSeverity.Error;

    public bool IsWarning => Severity == SnackbarSeverity.Warning;

    public bool IsSuccess => Severity == SnackbarSeverity.Success;

    public int QueuedCount => queue.Count;

    public MaterialIconKind StatusIcon => Severity switch
    {
        SnackbarSeverity.Success => MaterialIconKind.CheckCircleOutline,
        SnackbarSeverity.Warning => MaterialIconKind.AlertOutline,
        SnackbarSeverity.Error => MaterialIconKind.AlertCircleOutline,
        _ => MaterialIconKind.InformationOutline,
    };

    public void Show(
        string message,
        SnackbarSeverity severity = SnackbarSeverity.Info,
        string? actionLabel = null,
        Action? action = null,
        TimeSpan? duration = null,
        string? rawCode = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var entry = new SnackbarEntry(
            Message: message.Trim(),
            Severity: severity,
            ActionLabel: string.IsNullOrWhiteSpace(actionLabel) || action is null ? null : actionLabel.Trim(),
            Action: action,
            Duration: duration ?? DefaultDuration(severity),
            RawCode: string.IsNullOrWhiteSpace(rawCode) ? null : rawCode.Trim());

        dispatch(() => EnqueueOrShow(entry));
    }

    public void ShowError(MappedErrorPresentation error, Action? suggestedAction = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (ErrorMapper.IsCancelledCode(error.RawCode))
        {
            Show(error.Title);
            return;
        }

        var actionLabel = suggestedAction is not null && !string.IsNullOrWhiteSpace(error.ActionLabelKey)
            ? localization[error.ActionLabelKey]
            : null;
        Show(
            message: error.FormatMessage(localization),
            severity: SnackbarSeverity.Error,
            actionLabel: actionLabel,
            action: suggestedAction,
            duration: TimeSpan.FromSeconds(7),
            rawCode: error.RawCode);
    }

    [RelayCommand]
    public void Dismiss()
    {
        CancelAutoDismiss();
        currentAction = null;

        if (queue.Count > 0)
        {
            Present(queue.Dequeue());
            return;
        }

        IsVisible = false;
        ActionLabel = null;
        RawCode = null;
        OnPropertyChanged(nameof(HasAction));
    }

    [RelayCommand]
    public void InvokeAction()
    {
        var callback = currentAction;
        Dismiss();
        callback?.Invoke();
    }

    public void ClearAll()
    {
        queue.Clear();
        Dismiss();
    }

    public void Dispose()
    {
        disposed = true;
        queue.Clear();
        CancelAutoDismiss();
    }

    private void EnqueueOrShow(SnackbarEntry entry)
    {
        if (disposed)
            return;

        if (IsVisible)
        {
            // Deduplicate identical consecutive notifications.
            if (string.Equals(Message, entry.Message, StringComparison.Ordinal) && Severity == entry.Severity)
                return;

            // Errors preempt lower-priority informational toasts immediately.
            if (entry.Severity == SnackbarSeverity.Error && Severity != SnackbarSeverity.Error)
            {
                Present(entry);
                return;
            }

            if (queue.Count < 8)
                queue.Enqueue(entry);
            return;
        }

        Present(entry);
    }

    private void Present(SnackbarEntry entry)
    {
        CancelAutoDismiss();
        currentAction = entry.Action;
        Message = entry.Message;
        Severity = entry.Severity;
        ActionLabel = entry.ActionLabel;
        RawCode = entry.RawCode;
        IsVisible = true;
        OnPropertyChanged(nameof(HasAction));

        if (entry.Duration > TimeSpan.Zero)
        {
            var cts = new CancellationTokenSource();
            autoDismissCts = cts;
            _ = AutoDismissAfterAsync(entry.Duration, cts.Token);
        }
    }

    private async Task AutoDismissAfterAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (!ct.IsCancellationRequested && !disposed)
                dispatch(Dismiss);
        }
        catch (OperationCanceledException) { }
    }

    private void CancelAutoDismiss()
    {
        var cts = autoDismissCts;
        autoDismissCts = null;
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private static TimeSpan DefaultDuration(SnackbarSeverity severity) => severity switch
    {
        SnackbarSeverity.Error => TimeSpan.FromSeconds(7),
        SnackbarSeverity.Warning => TimeSpan.FromSeconds(6),
        _ => TimeSpan.FromSeconds(4.5),
    };

    private sealed record SnackbarEntry(
        string Message,
        SnackbarSeverity Severity,
        string? ActionLabel,
        Action? Action,
        TimeSpan Duration,
        string? RawCode);
}
