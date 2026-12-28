using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;

namespace AsarNexus.Launcher.Localization;

/// <summary>Supported launcher UI languages.</summary>
public enum AppLanguage
{
    ZhCn,
    EnUs,
}

/// <summary>
/// Live zero-restart localization hub with indexer binding support
/// (<c>{Binding [Coop.Title], Source={x:Static loc:Loc.Instance}}</c>).
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    private AppLanguage language = DetectDefaultLanguage();

    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public AppLanguage Language
    {
        get => language;
        set
        {
            if (language == value)
                return;
            language = value;
            NotifyAll();
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string LanguageCode => language == AppLanguage.ZhCn ? "zh-CN" : "en-US";

    public string ToggleLabel => Get("Shell.Lang.Toggle");

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var primary = ActiveTable;
        if (primary.TryGetValue(key, out var value))
            return value;

        var fallback = language == AppLanguage.ZhCn ? Strings.EnUs : Strings.ZhCn;
        return fallback.TryGetValue(key, out var fallbackValue) ? fallbackValue : key;
    }

    public string Format(string key, params object?[] args)
    {
        var template = Get(key);
        return args.Length == 0 ? template : string.Format(CultureInfo.CurrentUICulture, template, args);
    }

    public void ToggleLanguage() =>
        Language = language == AppLanguage.ZhCn ? AppLanguage.EnUs : AppLanguage.ZhCn;

    public void SetLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;
        Language = code.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.EnUs
            : AppLanguage.ZhCn;
    }

    private FrozenDictionary<string, string> ActiveTable =>
        language == AppLanguage.ZhCn ? Strings.ZhCn : Strings.EnUs;

    private static AppLanguage DetectDefaultLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.EnUs
            : AppLanguage.ZhCn;

    private void NotifyAll()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }
}
