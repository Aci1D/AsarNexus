using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.VirtualLan;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsarNexus.Launcher.ViewModels;

/// <summary>Open-source license row inside the About page expander.</summary>
public sealed record OpenSourceComponentItem(string Name, string Version, string License);

/// <summary>
/// About page ViewModel exposing app version, community/author links, acknowledgements,
/// and open-source licenses. Records <see cref="LauncherSettings.LastSeenAboutVersion"/> when viewed.
/// </summary>
public sealed partial class AboutViewModel : ObservableObject
{
    private const string QqGroupNumber = "1004564784";

    private readonly ISettingsStore? settingsStore;
    private readonly IClipboardService? clipboard;
    private readonly FunctionAreaViewModel? functionArea;
    private readonly SnackbarViewModel? snackbar;
    private readonly Loc localization;

    public AboutViewModel(
        ISettingsStore? settingsStore = null,
        IClipboardService? clipboard = null,
        FunctionAreaViewModel? functionArea = null,
        SnackbarViewModel? snackbar = null,
        Loc? localization = null,
        string? appVersion = null)
    {
        this.settingsStore = settingsStore;
        this.clipboard = clipboard;
        this.functionArea = functionArea;
        this.snackbar = snackbar;
        this.localization = localization ?? Loc.Instance;

        AppVersion = string.IsNullOrWhiteSpace(appVersion) ? PreviewBuildInfo.DisplayVersion : appVersion.Trim();
        VersionLine = string.IsNullOrWhiteSpace(appVersion)
            ? "Revived " + PreviewBuildInfo.ReleaseVersion
                .Replace("-preview-", " Preview ", StringComparison.Ordinal)
                .Replace("-release", " Release", StringComparison.Ordinal)
            : AppVersion;
        IsVersionRecorded = string.Equals(
            settingsStore?.Current.LastSeenAboutVersion,
            AppVersion,
            StringComparison.Ordinal);

        StackCredits = BuildStackCredits();
    }

    public string AppVersion { get; }
    public string VersionLine { get; }
    public IReadOnlyList<OpenSourceComponentItem> StackCredits { get; }

    [ObservableProperty]
    public partial bool IsVersionRecorded { get; private set; }

    public void ApplyFunctionArea()
    {
        functionArea?.ClearPageActions();
        MarkViewed();
    }

    public void MarkViewed()
    {
        if (settingsStore is null) return;
        if (!string.Equals(settingsStore.Current.LastSeenAboutVersion, AppVersion, StringComparison.Ordinal))
            settingsStore.Update(s => s with { LastSeenAboutVersion = AppVersion });
        IsVersionRecorded = true;
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    public async Task CopyGroupNumberAsync()
    {
        if (clipboard is null) return;
        await clipboard.SetTextAsync(QqGroupNumber).ConfigureAwait(true);
        snackbar?.Show(localization["Snackbar.Copied"], SnackbarSeverity.Success);
    }

    [RelayCommand]
    public void OpenUrl(string? url) => DesktopShellLauncher.OpenHttpsUrl(url);

    private static IReadOnlyList<OpenSourceComponentItem> BuildStackCredits() =>
    [
        new("Avalonia", "12.1.6", "MIT"),
        new("CCSWE.Avalonia.Material", "12.3.1", "MIT"),
        new("MaterialColorUtilities", "0.3.0", "Apache-2.0"),
        new("Material.Icons.Avalonia", "3.0.2", "MIT"),
        new("CommunityToolkit.Mvvm", "8.4.2", "MIT"),
        new("miniz", "3.0.2", "MIT"),
        new("dxilhash", string.Empty, "LLVM / NCSA"),
        new(VirtualLanRuntimeDescriptor.ProductName, VirtualLanRuntimeDescriptor.Version, VirtualLanRuntimeDescriptor.License),
    ];
}
