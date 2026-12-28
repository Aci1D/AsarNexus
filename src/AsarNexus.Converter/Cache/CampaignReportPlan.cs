using System.Text;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Cache;

public static class CampaignReportPlan
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string WpfNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    public static byte[] PrepareOfflineReport(byte[] source)
    {
        if (source.Length is <= 1 or > 65536 || source[^1] != 0 || source.AsSpan(0, source.Length - 1).Contains((byte)0))
            throw Invalid();
        List<Utf8XmlElement> elements;
        try
        {
            elements = Utf8XmlReader.ParseElements(source.AsSpan(0, source.Length - 1), 65536);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw Invalid();
        }

        var window = elements[0];
        var halo = window.NamespaceUri;
        if (window.LocalName != "ExitExperienceCampaignWindow" ||
            window.GetAttribute("Class", XamlNamespace) != "AnubisUI.matchstats_campaign_ingame_screen")
            throw Invalid();

        var layoutIndex = -1;
        for (var i = 1; i < elements.Count; i++)
        {
            var e = elements[i];
            if (e.Depth == 1 && e.LocalName == "HaloCanvas" && e.NamespaceUri == halo &&
                e.GetAttribute("Name", XamlNamespace) == "LayoutRoot")
            {
                if (layoutIndex >= 0) throw Invalid();
                layoutIndex = i;
            }
        }
        if (layoutIndex < 0) throw Invalid();

        var timeoutCount = 0;
        var bPushCount = 0;
        var hasYPush = false;
        var hasXPush = false;
        var hasTimeoutKeyFrame = false;

        for (var i = layoutIndex + 1; i < elements.Count && elements[i].Depth > 1; i++)
        {
            var e = elements[i];
            if (e.GetAttribute("Name", XamlNamespace) == "AsarNativeReportControls")
                throw Invalid();

            if (e.LocalName == "DoLuaAction" && e.NamespaceUri == halo)
            {
                var luaLine = e.GetAttribute("LuaLine");
                if (luaLine == "HandleTimeout()") timeoutCount++;
                else if (luaLine == "OnBPush()") bPushCount++;
                else if (luaLine == "OnYPush()") hasYPush = true;
                else if (luaLine == "OnXPush()") hasXPush = true;
            }
            else if (e.LocalName == "DiscreteObjectKeyFrame" && e.NamespaceUri == WpfNamespace)
            {
                if (e.GetAttribute("KeyTime") == "0:0:35" && e.GetAttribute("Value") == "HandleTimeout")
                    hasTimeoutKeyFrame = true;
            }
        }

        if (timeoutCount != 1 || bPushCount != 1 || !hasTimeoutKeyFrame || !hasYPush || !hasXPush)
            throw Invalid();

        // Preserve the native XAML byte-for-byte. Guardians implements the PGCR
        // action mapping in ClientEndGame and the Window input handlers; the
        // HKS OnXPush/OnYPush only dismiss the PGCR visible state.
        return source.ToArray();
    }

    private static CoreFailure Invalid() => new("CAMPAIGN_REPORT_SOURCE_INVALID", "Native mission report page layout does not match the expected layout.");
}
