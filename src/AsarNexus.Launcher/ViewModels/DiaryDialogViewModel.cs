using Avalonia.Platform;

namespace AsarNexus.Launcher.ViewModels;

public sealed class DiaryDialogViewModel
{
    public DiaryDialogViewModel()
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri("avares://AsarNexus.Launcher/Assets/OsirisNexus.txt")));
        var text = reader.ReadToEnd().Replace("\r\n", "\n").TrimEnd();
        var signatureStart = text.LastIndexOf("\n\n", StringComparison.Ordinal);
        Body = text[..signatureStart];
        Signature = text[(signatureStart + 2)..];
    }

    public string Body { get; }
    public string Signature { get; }
}
