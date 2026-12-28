using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

public enum KeybindCaptureTarget
{
    None,
    SquadCommand,
    SpartanScan,
}

public sealed partial class KeybindDialogViewModel(
    IConversionWorkerClient? workerClient,
    string backupDirectory,
    Loc localization) : ObservableObject
{
    private ForgeControlState? state;
    private string? locationId;
    private bool restoreDefaults;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsForgeRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SquadCommandDisplay))]
    public partial string? SquadCommandKey { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpartanScanDisplay))]
    public partial string? SpartanScanKey { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCapturingSquadCommand))]
    [NotifyPropertyChangedFor(nameof(IsCapturingSpartanScan))]
    [NotifyPropertyChangedFor(nameof(SquadCommandDisplay))]
    [NotifyPropertyChangedFor(nameof(SpartanScanDisplay))]
    public partial KeybindCaptureTarget ActiveCaptureTarget { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    public bool CanEdit => state is not null && !IsForgeRunning && !IsBusy;
    public bool HasError => ErrorMessage is not null;
    public bool IsCapturingSquadCommand => ActiveCaptureTarget == KeybindCaptureTarget.SquadCommand;
    public bool IsCapturingSpartanScan => ActiveCaptureTarget == KeybindCaptureTarget.SpartanScan;
    public string SquadCommandDisplay => Display(SquadCommandKey, IsCapturingSquadCommand);
    public string SpartanScanDisplay => Display(SpartanScanKey, IsCapturingSpartanScan);
    public bool Saved { get; private set; }
    public ForgeControlConflict[] Conflicts { get; private set; } = [];

    private string Display(string? key, bool capturing) => capturing ? localization["Launch.Keybind.PressPrompt"]
        : key is null ? (state is null ? string.Empty : localization["Launch.Keybind.Unset"])
        : FormatKey(key);

    private static string FormatKey(string key) => key.Replace('_', ' ').ToUpperInvariant();

    partial void OnIsForgeRunningChanged(bool value)
    {
        ActiveCaptureTarget = KeybindCaptureTarget.None;
        SetState(null);
        ErrorMessage = null;
    }

    [RelayCommand]
    private void BeginCapture(KeybindCaptureTarget target)
    {
        if (!CanEdit) return;
        ErrorMessage = null;
        ActiveCaptureTarget = ActiveCaptureTarget == target ? KeybindCaptureTarget.None : target;
    }

    [RelayCommand]
    private void RestoreDefaults()
    {
        if (!CanEdit) return;
        ActiveCaptureTarget = KeybindCaptureTarget.None;
        ErrorMessage = null;
        SquadCommandKey = "x";
        SpartanScanKey = "c";
        restoreDefaults = true;
    }

    public bool CaptureKey(Key key, KeyModifiers modifiers)
    {
        if (ActiveCaptureTarget == KeybindCaptureTarget.None) return false;
        if (key == Key.Escape)
        {
            ActiveCaptureTarget = KeybindCaptureTarget.None;
            return true;
        }

        var token = modifiers == KeyModifiers.None ? key switch
        {
            >= Key.A and <= Key.Z => ((char)('a' + (key - Key.A))).ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => "pad_" + (char)('0' + (key - Key.NumPad0)),
            _ => null,
        } : null;
        if (token is null)
        {
            ErrorMessage = localization["Launch.Keybind.SingleKeyOnly"];
            return true;
        }

        if (IsCapturingSquadCommand)
            SquadCommandKey = token;
        else
            SpartanScanKey = token;
        ActiveCaptureTarget = KeybindCaptureTarget.None;
        ErrorMessage = null;
        return true;
    }

    public async Task ReadAsync(CancellationToken ct = default)
    {
        if (IsBusy || IsForgeRunning) return;
        IsBusy = true;
        try
        {
            ErrorMessage = null;
            SetState(null);
            await ReadCoreAsync(ct);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReadCoreAsync(CancellationToken ct)
    {
        if (IsForgeRunning) return;
        if (workerClient is null)
        {
            ShowError(new("WORKER_NOT_FOUND", "ConversionWorker is unavailable."), saving: false);
            return;
        }

        var reply = await workerClient.RunWgsSavesAsync(new(WgsSaveAction.ControlsRead, backupDirectory), ct: ct);
        if (IsForgeRunning) return;

        if (reply.Ok && reply.WgsSave is { SelectedLocationId: { } id, ControlsState: { } readback })
        {
            if (readback.ForgeRunning)
            {
                IsForgeRunning = true;
                return;
            }
            locationId = id;
            SetState(readback);
        }
        else if (reply.Error?.Code == "SAVE_GAME_RUNNING")
            IsForgeRunning = true;
        else if (!reply.Cancelled)
            ShowError(reply.Error, saving: false);
    }

    public async Task<bool> ApplyAsync(CancellationToken ct = default, bool overwrite = false)
    {
        Conflicts = [];
        if (!CanEdit || state is null || workerClient is null) return false;
        ActiveCaptureTarget = KeybindCaptureTarget.None;
        ErrorMessage = null;

        var squad = restoreDefaults || SquadCommandKey != state.SquadCommandKey ? SquadCommandKey : null;
        var scan = restoreDefaults || SpartanScanKey != state.SpartanScanKey ? SpartanScanKey : null;
        if (squad is null && scan is null) return true;
        if (SquadCommandKey is not null && SquadCommandKey == SpartanScanKey)
        {
            ErrorMessage = localization["Launch.Keybind.DuplicateKey"];
            return false;
        }

        IsBusy = true;
        try
        {
            var request = new WgsSaveRequest(WgsSaveAction.ControlsApply, backupDirectory, SaveLocationId: locationId,
                Controls: new(state.Revision, squad, scan, overwrite));
            var reply = await workerClient.RunWgsSavesAsync(request, ct: ct);
            if (!reply.Ok)
            {
                if (reply.Error?.Code == "SAVE_CHANGED")
                {
                    SetState(null);
                    await ReadCoreAsync(ct);
                    if (state is not null) ShowError(reply.Error, saving: true);
                }
                else if (reply.Error?.Code == "SAVE_GAME_RUNNING")
                    IsForgeRunning = true;
                else if (!reply.Cancelled)
                    ShowError(reply.Error, saving: true);
                return false;
            }
            if (reply.WgsSave?.ControlsWrite is { Conflicts.Length: > 0 } conflictResult)
            {
                Conflicts = conflictResult.Conflicts!;
                return true;
            }
            if (reply.WgsSave is not { ControlsState: { } readback, ControlsWrite: { } result })
            {
                ShowError(null, saving: true);
                return false;
            }

            SetState(readback);
            Saved = result.Changed;
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetState(ForgeControlState? value)
    {
        state = value;
        restoreDefaults = false;
        SquadCommandKey = value?.SquadCommandKey;
        SpartanScanKey = value?.SpartanScanKey;
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(SquadCommandDisplay));
        OnPropertyChanged(nameof(SpartanScanDisplay));
    }

    private void ShowError(ControlError? error, bool saving)
    {
        var key = error?.Code switch
        {
            "CONTROLS_NOT_FOUND" => "NoSaveLocation",
            "CONTROLS_AMBIGUOUS" => "Ambiguous",
            "SAVE_CHANGED" => "Changed",
            "SAVE_BUSY" => "Busy",
            "SAVE_GAME_RUNNING" => "Running",
            "CONTROLS_DUPLICATE" => "DuplicateKey",
            "CONTROLS_RELOAD_CONFLICT" => "ReloadConflict",
            "CONTROLS_KEY_INVALID" => "SingleKeyOnly",
            null or "CONTROLS_READ_FAILED" or "CONTROLS_ACCESS_DENIED" or "INVALID_DATA" or "IO_ERROR" or
                "ACCESS_DENIED" or "PATH_NOT_FOUND" => saving ? "SaveFailed" : "ReadFailed",
            _ => null,
        };
        ErrorMessage = key is null ? ErrorMapper.Map(error!, localization).FormatMessage(localization)
            : localization["Launch.Keybind." + key];
    }

    public string FormatConflicts() => string.Join("\n", Conflicts.Select(conflict =>
    {
        var labelKey = "Launch.Keybind.Action." + conflict.Action;
        var action = localization[labelKey];
        if (action == labelKey) action = conflict.Action.Replace('_', ' ');
        return localization.Format("Launch.Keybind.ConflictLine", FormatKey(conflict.Key), action);
    }));
}
