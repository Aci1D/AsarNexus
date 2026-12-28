using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace AsarNexus.Launcher.Shell;

public partial class FunctionAreaOverlay : UserControl
{
    public FunctionAreaOverlay()
    {
        InitializeComponent();
    }
}

internal sealed class StageDetailTextBlock : SelectableTextBlock
{
    public static readonly StyledProperty<string?> FullTextProperty =
        AvaloniaProperty.Register<StageDetailTextBlock, string?>(nameof(FullText));

    static StageDetailTextBlock() => AffectsMeasure<StageDetailTextBlock>(FullTextProperty);

    public string? FullText
    {
        get => GetValue(FullTextProperty);
        set => SetValue(FullTextProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override Size MeasureOverride(Size availableSize)
    {
        var displayText = FitDetail(FullText ?? string.Empty, availableSize.Deflate(Padding).Width);
        if (Text != displayText)
            SetCurrentValue(TextProperty, displayText);
        return base.MeasureOverride(availableSize);
    }

    private string FitDetail(string text, double width)
    {
        if (text.Length == 0 || MaxLines <= 0 || !double.IsFinite(width) || width <= 0)
            return text;

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        if (Fits(text))
            return text;

        // Avalonia collapses only the last visible line, so fit text from both ends before wrapping.
        var starts = StringInfo.ParseCombiningCharacters(text);
        var minKept = 2;
        var maxKept = starts.Length - 1;
        var display = "…";
        while (minKept <= maxKept)
        {
            var kept = minKept + (maxKept - minKept) / 2;
            var headEnd = starts[(kept + 1) / 2];
            var tailStart = starts[starts.Length - kept / 2];
            var candidate = string.Concat(text.AsSpan(0, headEnd).TrimEnd(), "…", text.AsSpan(tailStart).TrimStart());
            if (Fits(candidate))
            {
                display = candidate;
                minKept = kept + 1;
            }
            else
            {
                maxKept = kept - 1;
            }
        }

        return display;

        bool Fits(string value)
        {
            using var layout = new TextLayout(value, typeface, FontSize,
                textWrapping: TextWrapping, flowDirection: FlowDirection, maxWidth: width,
                lineHeight: LineHeight, letterSpacing: LetterSpacing, maxLines: MaxLines + 1,
                fontFeatures: FontFeatures);
            return layout.TextLines.Count <= MaxLines && layout.Width <= width;
        }
    }
}
