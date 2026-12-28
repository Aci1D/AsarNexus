using System.Globalization;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.Motion;
using AsarNexus.Launcher.Shell;
using AsarNexus.Launcher.Theming;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.Launcher.Views;
using AsarNexus.Launcher.Views.Dialogs;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Embedding;
using Avalonia.Controls.Embedding.Offscreen;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Material.Icons.Avalonia;
using AvControl = Avalonia.Controls.Control;

namespace AsarNexus.V2.Tests.Ui;

public static class M3MotionAndThemeSuite
{
    private static readonly Lock AvaloniaInitLock = new();
    private static bool avaloniaInitialized;

    private static readonly string[] ExpectedStatusRoles =
    [
        "Success", "OnSuccess", "SuccessContainer", "OnSuccessContainer",
        "Warning", "OnWarning", "WarningContainer", "OnWarningContainer",
        "Info", "OnInfo", "InfoContainer", "OnInfoContainer",
    ];

    private static readonly string[] ExpectedCcsweDerivedKeys =
    [
        "PrimaryFill", "OnPrimaryFill", "ErrorFill", "OnErrorFill",
        "Accent", "AccentStrong", "SurfaceTint",
        "OnSurface12", "OnSurface38", "OnSurfaceMuted", "OnSurfaceStrong", "Scrim32",
    ];

    public static void Register(TestRegistry registry)
    {
        registry.Add("Ui", "M3SpringEasing_StandardSpatialCriticallyDampedAndOsReduced",
            M3SpringEasing_StandardSpatialCriticallyDampedAndOsReduced);
        registry.Add("Ui", "AppThemeService_LightAndDark46RolesCcsweKeysAndTonalHierarchy",
            AppThemeService_LightAndDark46RolesCcsweKeysAndTonalHierarchy);
        registry.Add("Ui", "Localization_BilingualKeyParityAndLiveToggleNotification",
            Localization_BilingualKeyParityAndLiveToggleNotification);
        registry.Add("Ui", "FunctionArea_FixedThreeSlotsUpdateInPlaceWithoutDetaching",
            FunctionArea_FixedThreeSlotsUpdateInPlaceWithoutDetaching);
        registry.Add("Ui", "FontFallback_EnUsCultureResolvesCjkToMicrosoftYaHeiUiAndLatinToSegoeUiVariable",
            FontFallback_EnUsCultureResolvesCjkToMicrosoftYaHeiUiAndLatinToSegoeUiVariable);
        registry.Add("Ui", "OffscreenSkiaLayout_780x570And720x540_BilingualV1Cohesion",
            OffscreenSkiaLayout_780x570And720x540_BilingualV1Cohesion);
    }

    private static void M3SpringEasing_StandardSpatialCriticallyDampedAndOsReduced()
    {
        foreach (var spatialSpec in new[] { M3MotionTokens.StandardSpatialFast, M3MotionTokens.StandardSpatialDefault, M3MotionTokens.StandardSpatialSlow })
        {
            TestAssert.True(spatialSpec.DampingRatio >= 0.9, $"Standard spatial damping ratio must be >= 0.9 (got {spatialSpec.DampingRatio})");
            TestAssert.Equal(0.0, M3SpringEasing.Evaluate(0.0, spatialSpec), "Standard spatial spring must start at 0");
            TestAssert.Equal(1.0, M3SpringEasing.Evaluate(1.0, spatialSpec), "Standard spatial spring must settle at 1");

            var maxPeak = 0.0;
            for (var i = 1; i < 100; i++)
            {
                var value = M3SpringEasing.Evaluate(i / 100.0, spatialSpec);
                if (value > maxPeak) maxPeak = value;
            }
            TestAssert.True(maxPeak <= 1.02, $"Standard spatial spring must stay restrained without bouncy overshoot (peak={maxPeak:F4})");
        }

        foreach (var effectsSpec in new[] { M3MotionTokens.EffectsFast, M3MotionTokens.EffectsDefault, M3MotionTokens.EffectsSlow })
        {
            TestAssert.Equal(1.0, effectsSpec.DampingRatio, "Effects springs must be critically damped (zeta=1.0)");
            TestAssert.Equal(0.0, M3SpringEasing.Evaluate(0.0, effectsSpec), "Effects spring must start at 0");
            TestAssert.Equal(1.0, M3SpringEasing.Evaluate(1.0, effectsSpec), "Effects spring must end at 1");

            var previous = 0.0;
            for (var i = 1; i <= 100; i++)
            {
                var current = M3SpringEasing.Evaluate(i / 100.0, effectsSpec);
                TestAssert.True(current <= 1.0 + 1e-12, $"Critically damped Effects spring must never overshoot (t={i / 100.0:F2}, v={current:F6})");
                TestAssert.True(current >= previous - 1e-12, $"Critically damped Effects spring must be monotonically non-decreasing (prev={previous:F6}, cur={current:F6})");
                previous = current;
            }
        }

        TestAssert.Equal(3800.0, M3MotionTokens.EffectsFast.Stiffness, "EffectsFast stiffness must be 3800");

        foreach (var role in Enum.GetValues<M3MotionRole>())
        {
            var osReduced = M3MotionTokens.Resolve(role, osReducedMotion: true);
            TestAssert.True(osReduced.IsInstant, $"OS reduced motion for {role} must be instant");
            TestAssert.Equal(TimeSpan.Zero, osReduced.SettlingDuration, $"OS reduced motion for {role} must have zero duration");
            TestAssert.Equal(0.0, M3SpringEasing.Evaluate(0.0, osReduced), $"Instant spring for {role} starts at 0");
            TestAssert.Equal(1.0, M3SpringEasing.Evaluate(0.001, osReduced), $"Instant spring for {role} settles immediately for t>0");
            TestAssert.Equal(1.0, M3SpringEasing.Evaluate(1.0, osReduced), $"Instant spring for {role} ends at 1");
        }

        TestAssert.True(M3MotionTokens.ParseWindowsReducedMotion(null, "0"), "MinAnimate=0 signals Windows reduced motion");
        TestAssert.True(M3MotionTokens.ParseWindowsReducedMotion([0x9E, 0x3E, 0x07, 0x00, 0x12], "1"), "Cleared UIEFFECTS bit signals reduced motion");
        TestAssert.True(M3MotionTokens.ParseWindowsReducedMotion([0x9E, 0x3E, 0x07, 0x80, 0x10], "1"), "Cleared CLIENTAREAANIMATION bit signals reduced motion");
        TestAssert.True(!M3MotionTokens.ParseWindowsReducedMotion([0x9E, 0x3E, 0x07, 0x80, 0x12], "1"), "Enabled animation bits must not trigger reduced motion");
    }

    private static void AppThemeService_LightAndDark46RolesCcsweKeysAndTonalHierarchy()
    {
        TestAssert.Equal(34, AppThemeService.CanonicalM3RoleNames.Count, "Canonical M3 role list must contain exactly 34 roles");

        foreach (var seed in new[] { AppThemeService.DefaultSeed, Color.FromRgb(0x3F, 0x51, 0xB5) })
        {
            var light = AppThemeService.BuildPalette(seed, isDark: false);
            var dark = AppThemeService.BuildPalette(seed, isDark: true);

            AssertCompleteOpaquePalette(light, "Light");
            AssertCompleteOpaquePalette(dark, "Dark");

            TestAssert.True(light["Surface"] != dark["Surface"], "Light and Dark Surface colors must differ");
            TestAssert.True(light["OnSurface"] != dark["OnSurface"], "Light and Dark OnSurface colors must differ");
            TestAssert.True(light["Primary"] != dark["Primary"], "Light and Dark Primary tones must differ");

            AssertDistinctTonalLadder(light, descendingLuminance: true);
            AssertDistinctTonalLadder(dark, descendingLuminance: false);

            var dict = new ResourceDictionary();
            AppThemeService.ApplyToDictionary(dict, light);
            foreach (var key in ExpectedCcsweDerivedKeys)
                TestAssert.True(dict.ContainsKey(key), $"ApplyToDictionary must populate CCSWE canonical key '{key}'");
        }

        using var themeService = new AppThemeService();
        foreach (IAppThemeState themeState in new IAppThemeState[] { themeService, new InMemoryAppThemeState() })
        {
            var changedCount = 0;
            themeState.ThemeChanged += (_, _) => changedCount++;
            TestAssert.Equal(ThemeModePreference.Dark, themeState.ThemePreference, "Default theme is dark");
            themeState.CycleThemePreference();
            TestAssert.True(!themeState.IsDarkTheme && themeState.ThemePreference == ThemeModePreference.Light && changedCount == 1,
                "First toggle selects light");
            themeState.CycleThemePreference();
            TestAssert.True(themeState.IsDarkTheme && themeState.ThemePreference == ThemeModePreference.Dark && changedCount == 2,
                "Second toggle selects dark without an automatic mode");
            themeState.ThemePreference = ThemeModePreference.System;
            TestAssert.True(themeState.IsDarkTheme && themeState.ThemePreference == ThemeModePreference.Dark,
                "Legacy System value is normalized, not activated");
        }
        TestAssert.Equal(ThemeModePreference.Dark,
            (LauncherSettings.CreateDefault() with { ThemeMode = ThemeModePreference.System }).Sanitize().ThemeMode,
            "Old settings are normalized without a schema migration");
    }

    private static void Localization_BilingualKeyParityAndLiveToggleNotification()
    {
        var zh = Strings.ZhCn;
        var en = Strings.EnUs;

        TestAssert.True(zh.Count >= 280, $"Expected complete bilingual catalog (>=280 keys), got {zh.Count}");
        TestAssert.Equal(zh.Count, en.Count, "ZhCn and EnUs dictionaries must have identical key counts");

        var missingInEn = zh.Keys.Where(k => !en.ContainsKey(k)).ToList();
        var missingInZh = en.Keys.Where(k => !zh.ContainsKey(k)).ToList();
        TestAssert.Equal(0, missingInEn.Count, $"Keys missing in EnUs: {string.Join(", ", missingInEn)}");
        TestAssert.Equal(0, missingInZh.Count, $"Keys missing in ZhCn: {string.Join(", ", missingInZh)}");

        TestAssert.Equal("开始游戏", zh["Launch.Action.Start"], "ZhCn launch copy for a stopped Forge.");
        TestAssert.Equal("Start Game", en["Launch.Action.Start"], "EnUs launch copy for a stopped Forge.");
        TestAssert.Equal("可以进入游戏", zh["Shell.Env.ForgeReady"], "ZhCn Shell.Env.ForgeReady must be '可以进入游戏'");
        TestAssert.Equal("Ready to Play", en["Shell.Env.ForgeReady"], "EnUs Shell.Env.ForgeReady must be 'Ready to Play'");
        TestAssert.True(!zh.ContainsKey("Diagnostics.Action.ExportZip"), "Dead ZIP export keys must be removed");
        TestAssert.True(!zh.ContainsKey("Dialog.CloseWindow.WgsRestoreTitle"), "Dead WgsRestoreTitle key must be removed");

        foreach (var (key, value) in zh)
        {
            // Error hints may be intentionally absent, but both languages must agree.
            if (key.StartsWith("Error.", StringComparison.Ordinal) && key.EndsWith(".Hint", StringComparison.Ordinal) &&
                value.Length == 0 && en[key].Length == 0)
                continue;
            TestAssert.True(!string.IsNullOrWhiteSpace(value), $"ZhCn value for '{key}' must not be empty");
            TestAssert.True(!string.IsNullOrWhiteSpace(en[key]), $"EnUs value for '{key}' must not be empty");
        }

        var loc = new Loc { Language = AppLanguage.ZhCn };
        var notifiedProps = new List<string?>();
        var languageChangedCount = 0;
        loc.PropertyChanged += (_, e) => notifiedProps.Add(e.PropertyName);
        loc.LanguageChanged += (_, _) => languageChangedCount++;

        var zhTitle = loc["Coop.Title"];
        loc.ToggleLanguage();

        TestAssert.Equal(AppLanguage.EnUs, loc.Language, "ToggleLanguage must switch ZhCn -> EnUs");
        TestAssert.Equal("en-US", loc.LanguageCode, "LanguageCode must reflect en-US");
        TestAssert.Equal(1, languageChangedCount, "LanguageChanged must fire once");
        TestAssert.True(notifiedProps.Contains("Item[]"), "ToggleLanguage must raise PropertyChanged(\"Item[]\") for indexer bindings");
        TestAssert.True(!string.Equals(zhTitle, loc["Coop.Title"], StringComparison.Ordinal), "Localized value must change immediately upon toggle");

        notifiedProps.Clear();
        loc.ToggleLanguage();
        TestAssert.Equal(AppLanguage.ZhCn, loc.Language, "Second ToggleLanguage must return to ZhCn");
        TestAssert.Equal(zhTitle, loc["Coop.Title"], "Localized text must restore original zh-CN string");
        TestAssert.True(notifiedProps.Contains("Item[]"), "Second toggle must also fire PropertyChanged(\"Item[]\")");
    }

    private static void FunctionArea_FixedThreeSlotsUpdateInPlaceWithoutDetaching()
    {
        using var fa = new FunctionAreaViewModel(new Loc { Language = AppLanguage.EnUs });
        var slot0 = fa.SecondarySlot0;
        var slot1 = fa.SecondarySlot1;
        var slot2 = fa.SecondarySlot2;
        var cmdA = new RelayCommand(() => { });
        var cmdB = new RelayCommand(() => { });
        var cmdC = new RelayCommand(() => { });
        var cmdD = new RelayCommand(() => { });

        fa.ConfigurePageActions(
            "Convert Campaign",
            MaterialIconKind.SwapHorizontal,
            cmdA,
            secondaryActions:
            [
                new FunctionAreaAction("Build Server Assets", MaterialIconKind.ServerNetworkOutline, cmdB),
                new FunctionAreaAction("Verify Assets", MaterialIconKind.CheckDecagramOutline, cmdC),
            ]);

        TestAssert.True(ReferenceEquals(slot0, fa.SecondarySlot0) && ReferenceEquals(slot1, fa.SecondarySlot1) && ReferenceEquals(slot2, fa.SecondarySlot2),
            "Secondary slot instances must stay permanently attached across updates");
        TestAssert.True(fa.HasSecondaryActions && fa.SecondaryActions.Count == 2, "SecondaryActions must reflect 2 configured actions");
        TestAssert.True(slot0.IsVisible && slot0.IsEnabled && ReferenceEquals(slot0.Command, cmdB), "Slot 0 must bind first action");
        TestAssert.True(slot1.IsVisible && slot1.IsEnabled && ReferenceEquals(slot1.Command, cmdC), "Slot 1 must bind second action");
        TestAssert.True(!slot2.IsVisible && !slot2.IsEnabled && slot2.Command is null, "Slot 2 must stay hidden when unused");

        fa.ConfigurePageActions(
            "Convert Campaign",
            MaterialIconKind.SwapHorizontal,
            cmdA,
            secondaryActions:
            [
                new FunctionAreaAction("Build Server Assets", MaterialIconKind.ServerNetworkOutline, cmdB),
                new FunctionAreaAction("Verify Assets", MaterialIconKind.CheckDecagramOutline, cmdC),
                new FunctionAreaAction("Cancel", MaterialIconKind.StopCircleOutline, cmdD, IsDestructive: true),
                new FunctionAreaAction("Overflow Ignored", MaterialIconKind.AlertOutline, cmdD),
            ]);

        TestAssert.True(ReferenceEquals(slot0, fa.SecondarySlot0) && ReferenceEquals(slot1, fa.SecondarySlot1) && ReferenceEquals(slot2, fa.SecondarySlot2),
            "Slot instances must never be recreated when third action is added");
        TestAssert.Equal(3, fa.SecondaryActions.Count, "SecondaryActions must cap cleanly at 3 fixed slots");
        TestAssert.True(slot2.IsVisible && slot2.IsDestructive && ReferenceEquals(slot2.Command, cmdD), "Slot 2 must update in place");

        fa.ClearPageActions();
        TestAssert.True(ReferenceEquals(slot0, fa.SecondarySlot0) && ReferenceEquals(slot1, fa.SecondarySlot1) && ReferenceEquals(slot2, fa.SecondarySlot2),
            "ClearPageActions must hide slots in place without replacing instances");
        TestAssert.True(!fa.HasSecondaryActions && fa.SecondaryActions.Count == 0, "Cleared actions must report empty SecondaryActions");
        TestAssert.True(!slot0.IsVisible && !slot1.IsVisible && !slot2.IsVisible && slot0.Command is null && slot2.Command is null,
            "Cleared slots must be hidden and detached from commands in place");
    }

    private static void FontFallback_EnUsCultureResolvesCjkToMicrosoftYaHeiUiAndLatinToSegoeUiVariable()
    {
        var prevSyncCtx = SynchronizationContext.Current;
        var prevUiCulture = CultureInfo.CurrentUICulture;
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            var enUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = enUs;
            CultureInfo.CurrentCulture = enUs;
            EnsureOffscreenAvaloniaInitialized();

            var app = Application.Current ?? throw new InvalidOperationException("Avalonia Application was not initialized.");
            TestAssert.True(app.TryFindResource("App.Font.Plain", out var plainObj) && plainObj is FontFamily,
                "DesignTokens must expose App.Font.Plain FontFamily");
            var plainFamily = (FontFamily)plainObj!;
            TestAssert.True(app.TryFindResource("BrandFontFamily", out var brandObj) && brandObj is FontFamily brandFamily &&
                            brandFamily.Name.Contains("Segoe UI Variable Display", StringComparison.OrdinalIgnoreCase),
                "DesignTokens must override CCSWE BrandFontFamily to match App.Font.Display");

            var fontManager = FontManager.Current;
            TestAssert.True(
                fontManager.TryMatchCharacter('合', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, plainFamily, enUs, out var cjkTypeface),
                "FontManager must match CJK glyph '合' under en-US culture");
            TestAssert.True(
                cjkTypeface.FontFamily.Name.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase) &&
                !cjkTypeface.FontFamily.Name.Contains("Yu Gothic", StringComparison.OrdinalIgnoreCase),
                $"en-US CJK glyph '合' must resolve to Microsoft YaHei UI (not Yu Gothic UI; got '{cjkTypeface.FontFamily.Name}')");

            TestAssert.True(
                fontManager.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, plainFamily, enUs, out var latinTypeface),
                "FontManager must match Latin glyph 'A' under en-US culture");
            TestAssert.True(
                latinTypeface.FontFamily.Name.Contains("Segoe UI Variable", StringComparison.OrdinalIgnoreCase),
                $"en-US Latin glyph 'A' must stay Segoe UI Variable (got '{latinTypeface.FontFamily.Name}')");
        }
        finally
        {
            CultureInfo.CurrentUICulture = prevUiCulture;
            CultureInfo.CurrentCulture = prevCulture;
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
        }
    }

    private static void OffscreenSkiaLayout_780x570And720x540_BilingualV1Cohesion()
    {
        var prevSyncCtx = SynchronizationContext.Current;
        var prevReduced = M3MotionTokens.SystemReducedMotionOverride;
        var prevLang = Loc.Instance.Language;
        M3MotionTokens.SystemReducedMotionOverride = true;

        try
        {
            EnsureOffscreenAvaloniaInitialized();
            foreach (var lang in new[] { AppLanguage.ZhCn, AppLanguage.EnUs })
            {
                Loc.Instance.Language = lang;
                foreach (var (width, height) in new[] { (1080.0, 720.0), (780.0, 570.0), (720.0, 540.0) })
                {
                    VerifyViewportLayout(width, height, lang);
                }
            }
        }
        finally
        {
            Loc.Instance.Language = prevLang;
            M3MotionTokens.SystemReducedMotionOverride = prevReduced;
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
        }
    }

    private static void VerifyViewportLayout(double width, double height, AppLanguage lang)
    {
        var tag = $"{width:F0}x{height:F0}/{lang}";
        var expectedCardWidth = width - 168.0 - 48.0; // 564px at 780w, 504px at 720w (or 552/492 if scrollbar visible)

        using var settings = new InMemorySettingsStore();
        using var shell = new ShellViewModel(supervisor: null, settingsStore: settings, localization: Loc.Instance);

        var launchVm = new LaunchViewModel(null, settings, null, shell.DialogService, shell.FunctionArea, shell.Snackbar, shell.Navigate, Loc.Instance);
        var serverVm = new ServerRuntimeViewModel(null, settings, shell.FunctionArea, shell.Snackbar, Loc.Instance);
        var converterVm = new ResourcesViewModel(null, null, settings, null, shell.FunctionArea, shell.Snackbar, Loc.Instance,
            dialogService: shell.DialogService, server: serverVm);
        var coopVm = new CoopViewModel(
            null, settings, shell.DialogService, null, shell.FunctionArea, shell.Snackbar, shell.Navigate, serverVm, Loc.Instance,
            localIpProvider: static () => ["26.34.59.95", "100.124.3.54", "10.5.128.111", "172.26.48.1", "172.19.224.1"]);
        var diagRoot = Path.Combine(Path.GetTempPath(), $"asarnexus-diag-layout-{Guid.NewGuid():N}");
        var diagPath = Path.Combine(diagRoot, "launcher.jsonl");
        var diagVm = new DiagnosticsViewModel(null, settings, null, shell.FunctionArea, shell.Snackbar, Loc.Instance,
            diagnosticsRoot: diagRoot, openFolder: static _ => { });
        var aboutVm = new AboutViewModel(settings, null, shell.FunctionArea, shell.Snackbar, Loc.Instance);

        shell.RegisterPageViewModel(NavSection.Launch, launchVm);
        shell.RegisterPageViewModel(NavSection.Resources, converterVm);
        shell.RegisterPageViewModel(NavSection.Coop, coopVm);
        shell.RegisterPageViewModel(NavSection.Diagnostics, diagVm);
        shell.RegisterPageViewModel(NavSection.About, aboutVm);

        using var impl = new SkiaOffscreenTopLevelImpl();
        using var root = BuildShellLayoutTree(
            impl, shell, out var rail, out var titleBarChips, out var chromeHost,
            out var pageHost, out var functionAreaOverlay, out var snackbarHost, out var dialogOverlay);
        root.Prepare();

        var decorations = new WindowDrawnDecorations
        {
            Title = Loc.Instance["App.Name"],
        };
        const System.Reflection.BindingFlags AnyInstance =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var enabledPartsProp = typeof(WindowDrawnDecorations).GetProperty("EnabledParts", AnyInstance)!;
        var allParts = Enum.GetValuesAsUnderlyingType(enabledPartsProp.PropertyType)
            .Cast<object>()
            .Aggregate(0, static (acc, value) => acc | Convert.ToInt32(value));
        enabledPartsProp.SetValue(decorations, Enum.ToObject(enabledPartsProp.PropertyType, allParts));
        ((IPseudoClasses)decorations.Classes).Add(":has-fullscreen");
        ((IPseudoClasses)decorations.Classes).Add(":has-minimize");
        ((IPseudoClasses)decorations.Classes).Add(":has-maximize");
        ((IPseudoClasses)decorations.Classes).Add(":has-border");
        ((ISetLogicalParent)decorations).SetParent(root);
        decorations.ApplyStyling();
        typeof(WindowDrawnDecorations).GetMethod("ApplyTemplate", AnyInstance)!.Invoke(decorations, null);

        try
        {
            var chromeOverlay = decorations.Content?.Overlay;
            TestAssert.True(chromeOverlay is not null,
                $"[{tag}] WindowDrawnDecorations must build an Overlay template");
            if (chromeOverlay is null)
                return;
            if (chromeOverlay.Parent is null)
                ((ISetLogicalParent)chromeOverlay).SetParent(decorations);
            chromeHost.SetChild(chromeOverlay);

            LayoutPass(root, impl, width, height);

            // 0. Brand zero-clip + NavigationRail Forge/LocalDS direct status (zero "可以进入游戏" / zero clipping) + FontWeight checks
            var brandText = rail.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("Brand"));
            var brandAdvance = brandText.TextLayout.WidthIncludingTrailingWhitespace;
            TestAssert.Equal(19.0, brandText.FontSize, $"[{tag}] Brand TextBlock must use V1 FontSize=19");
            TestAssert.True(brandAdvance > 50.0 && brandAdvance <= brandText.Bounds.Width + 0.5,
                $"[{tag}] Brand 'AsarNexus' advance ({brandAdvance:F2}px) must fit without horizontal clipping in slot ({brandText.Bounds.Width:F2}px)");

            static WorkspaceSnapshot MakeEnvSnap(ulong rev, PackageAvailability forge, PackageAvailability localDs) =>
                new(ChannelLinkState.Connected,
                    new AgentSnapshot("a", 1, rev, 100, "SoloReady", false, 0, 0, 0, null, null, null, DateTimeOffset.UtcNow,
                        Environment: new ForgeEnvironmentStatus(
                            new GamePackageStatus(forge, "Forge"),
                            new GamePackageStatus(localDs, "LocalDS"),
                            new CampaignBundleStatus(true, @"C:\cache"),
                            new DsRuntimeQuickStatus(false, null, null),
                            null)),
                    ChannelLinkState.Detached, null, false, null, null);

            shell.ApplyWorkspace(MakeEnvSnap(1, PackageAvailability.Ready, PackageAvailability.Missing));
            LayoutPass(root, impl, width, height);

            var railTexts = rail.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
            TestAssert.True(!railTexts.Contains("可以进入游戏", StringComparer.Ordinal) &&
                            !railTexts.Contains("Ready to Play", StringComparer.Ordinal),
                $"[{tag}] NavigationRail must no longer display single-pill '可以进入游戏'/'Ready to Play'");

            TestAssert.True(!rail.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("EnvStatusPill")) &&
                            !rail.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("EnvStatusCard")),
                $"[{tag}] NavigationRail no longer contains the installation badge");
            shell.ApplyWorkspace(MakeEnvSnap(2, PackageAvailability.Missing, PackageAvailability.Ready));
            LayoutPass(root, impl, width, height);
            TestAssert.True(!rail.GetVisualDescendants().OfType<Grid>().Any(g => g.Classes.Contains("EnvStatusRow")),
                $"[{tag}] Environment changes do not recreate the removed badge");

            var destinations = rail.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("NavDestination")).ToArray();
            var navOrder = new[] { NavSection.Launch, NavSection.Coop, NavSection.Resources, NavSection.Diagnostics, NavSection.About };
            TestAssert.True(destinations.Select(b => b.CommandParameter).SequenceEqual(navOrder.Cast<object>()),
                $"[{tag}] Navigation rail must follow the visible launch/co-op/resources/diagnostics/about order");
            var indicator = rail.GetVisualDescendants().OfType<Border>().Single(NavigationRailIndicatorBehavior.GetIsIndicator);
            var savedSection = shell.SelectedSection;
            try
            {
                shell.Navigate(NavSection.Launch);
                foreach (var index in new[] { 1, 2, 1 })
                {
                    var previous = shell.SelectedSectionIndex;
                    destinations[index].Command!.Execute(destinations[index].CommandParameter);
                    LayoutPass(root, impl, width, height);
                    TestAssert.True(shell.SelectedSection == navOrder[index] &&
                        shell.SelectedSectionIndex == index &&
                        NavigationRailIndicatorBehavior.GetSelectedIndex(indicator) == index &&
                        destinations[index].Classes.Contains("selected") &&
                        shell.PreviousSectionIndex == previous &&
                        shell.IsTransitionForward == (index > previous),
                        $"[{tag}] Navigation selection, indicator and transition direction must agree with the reordered rail");
                }
            }
            finally { shell.Navigate(savedSection); LayoutPass(root, impl, width, height); }

            var selectedNavBtn = rail.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("NavDestination") && b.Classes.Contains("selected"));
            TestAssert.Equal(FontWeight.Medium, selectedNavBtn.FontWeight,
                $"[{tag}] Selected NavDestination must use FontWeight.Medium (never SemiBold)");

            var primaryActionText = functionAreaOverlay.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("Filled"))
                .GetVisualDescendants().OfType<TextBlock>().First();
            TestAssert.Equal(FontWeight.Medium, primaryActionText.FontWeight,
                $"[{tag}] FunctionArea PrimaryAction must use FontWeight.Medium (never SemiBold)");

            var fullScreenBtn = chromeOverlay.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "PART_FullScreenButton");
            TestAssert.True(fullScreenBtn is not null, $"[{tag}] WindowDrawnDecorations must contain PART_FullScreenButton");
            TestAssert.True(!fullScreenBtn!.IsVisible || fullScreenBtn.Bounds.Width <= 0.01,
                $"[{tag}] PART_FullScreenButton must stay hidden even with :has-fullscreen (IsVisible={fullScreenBtn.IsVisible}, Bounds={fullScreenBtn.Bounds})");

            var titleTextPanel = chromeOverlay.GetVisualDescendants().OfType<Panel>()
                .FirstOrDefault(p => p.Name == "PART_TitleTextPanel");
            TestAssert.True(titleTextPanel is not null, $"[{tag}] WindowDrawnDecorations must contain PART_TitleTextPanel");
            var duplicateTitle = titleTextPanel!.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
            TestAssert.True(duplicateTitle is not null && (!duplicateTitle.IsVisible || duplicateTitle.Bounds.Width <= 0.01),
                $"[{tag}] PART_TitleTextPanel > TextBlock must be hidden (IsVisible={duplicateTitle?.IsVisible}, Bounds={duplicateTitle?.Bounds})");

            var visibleCaptions = chromeOverlay.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0 &&
                            b.Name is "PART_MinimizeButton" or "PART_MaximizeButton" or "PART_CloseButton")
                .ToList();
            TestAssert.Equal(3, visibleCaptions.Count, $"[{tag}] Exactly 3 Windows caption buttons (Min/Max/Close) must be visible");
            foreach (var cap in visibleCaptions)
            {
                var presenter = cap.GetVisualDescendants().OfType<ContentPresenter>()
                    .First(p => p.Name == "PART_ContentPresenter");
                var resting = presenter.Background;
                var states = (IPseudoClasses)cap.Classes;
                foreach (var state in new[] { ":pointerover", ":pressed" })
                {
                    states.Add(state);
                    try
                    {
                        TestAssert.True(presenter.Background is ISolidColorBrush brush && brush.Color.A == 0x1F,
                            $"[{tag}] {cap.Name} {state} must display the M3 hover tint");
                    }
                    finally { states.Remove(state); }
                    TestAssert.True(Equals(resting, presenter.Background),
                        $"[{tag}] {cap.Name} must restore its resting background");
                }
            }

            var chipsTopLeft = titleBarChips.TranslatePoint(default, root) ?? default;
            var chipsRect = new Rect(chipsTopLeft, titleBarChips.Bounds.Size);
            foreach (var cap in visibleCaptions)
            {
                var capTopLeft = cap.TranslatePoint(default, root) ?? default;
                var capRect = new Rect(capTopLeft, cap.Bounds.Size);
                TestAssert.True(!chipsRect.Intersects(capRect) && chipsRect.Right <= capRect.Left + 0.01,
                    $"[{tag}] TitleBar chips ({chipsRect}) must NOT collide with caption button {cap.Name} ({capRect})");
            }

            // 1. [H1] Flush-left card stretching across Launch, Converter, Coop, About (492..564px)
            foreach (var (section, view) in new (NavSection, AvControl)[]
            {
                (NavSection.Launch, new LaunchView { DataContext = launchVm }),
                (NavSection.Resources, new ResourcesView { DataContext = converterVm }),
                (NavSection.Coop, new CoopView { DataContext = coopVm }),
                (NavSection.About, new AboutView { DataContext = aboutVm }),
            })
            {
                shell.Navigate(section);
                pageHost.Content = view;
                LayoutPass(root, impl, width, height);

                var scroll = view.GetVisualDescendants().OfType<SmoothScrollViewer>().Single();
                if (section == NavSection.Launch)
                {
                    var maxY = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                    TestAssert.True(maxY > 0, $"[{tag}] Launch page must be scrollable");
                    TestAssert.True(!scroll.TryAnimateWheel(-1, reducedMotion: true), "Reduced motion uses native scrolling");
                    TestAssert.True(!scroll.TryAnimateWheel(-0.25, reducedMotion: false), "Fractional wheel input uses native scrolling");
                    TestAssert.True(!scroll.TryAnimateWheel(1, reducedMotion: false), "Top boundary does not consume wheel input");
                    TestAssert.True(scroll.TryAnimateWheel(-1, reducedMotion: false), "Wheel starts a smooth scroll");
                    TestAssert.Equal(0.0, scroll.Offset.Y, "Scroll does not jump on wheel input");
                    scroll.AdvanceScroll(42);
                    TestAssert.True(scroll.Offset.Y > 0 && scroll.Offset.Y < Math.Min(72, maxY), "Intermediate offset is visible");
                    TestAssert.True(scroll.TryAnimateWheel(-1, reducedMotion: false), "Consecutive wheel events accumulate");
                    scroll.AdvanceScroll(1000);
                    TestAssert.Equal(Math.Min(144, maxY), scroll.Offset.Y, "Scroll settles at accumulated and clamped target");
                    TestAssert.True(scroll.TryAnimateWheel(1, reducedMotion: false), "Wheel can reverse direction");
                    scroll.Offset = new Vector(0, 0);
                    scroll.AdvanceScroll(1000);
                    TestAssert.Equal(0.0, scroll.Offset.Y, "External scroll cancels pending animation");
                    TestAssert.True(scroll.TryAnimateWheel(-100, reducedMotion: false), "Long scroll starts");
                    scroll.AdvanceScroll(1000);
                    TestAssert.Equal(maxY, scroll.Offset.Y, "Scroll clamps to content end");
                    TestAssert.True(!scroll.TryAnimateWheel(-1, reducedMotion: false), "Bottom boundary does not consume wheel input");
                    scroll.Offset = default;

                    double SampleAt(double frameMs, int frames)
                    {
                        TestAssert.True(scroll.TryAnimateWheel(-1, reducedMotion: false), "Frame-rate sample starts");
                        for (var i = 0; i < frames; i++)
                            scroll.AdvanceScroll(frameMs);
                        var sampled = scroll.Offset.Y;
                        scroll.Offset = default;
                        return sampled;
                    }

                    var at60Hz = SampleAt(1000.0 / 60, 5);
                    var at144Hz = SampleAt(1000.0 / 144, 12);
                    TestAssert.True(at60Hz > 0 && Math.Abs(at60Hz - at144Hz) < 0.001,
                        "Equal elapsed time must produce the same offset at 60 and 144 Hz");

                    TestAssert.True(scroll.TryAnimateWheel(-1, reducedMotion: false), "Retarget sample starts");
                    scroll.AdvanceScroll(16);
                    var beforeReverse = scroll.Offset.Y;
                    TestAssert.True(scroll.TryAnimateWheel(1, reducedMotion: false), "Reverse discards pending forward distance");
                    scroll.AdvanceScroll(16);
                    TestAssert.True(scroll.Offset.Y < beforeReverse, "Reverse moves toward the new target on the next frame");
                    scroll.AdvanceScroll(1000);
                    TestAssert.Equal(0.0, scroll.Offset.Y, "Reverse settles at top");
                    LayoutPass(root, impl, width, height);
                }

                var card = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("M3Card"));
                TestAssert.True(card.Bounds.Width >= 488.0 && card.Bounds.Width <= expectedCardWidth + 1.0,
                    $"[{tag}] {section} M3Card width must stretch to ~492-564px (got {card.Bounds.Width:F1}px)");

                var headline = view.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("HeadlineSmall"));
                TestAssert.Equal(FontWeight.Normal, headline.FontWeight,
                    $"[{tag}] {section} HeadlineSmall must use FontWeight.Normal (matching V1 M3 display title)");
                TestAssert.True(view.GetVisualDescendants().OfType<Panel>().Any(p => M3CompositionBehaviors.GetEnableImplicitLayout(p)),
                    $"[{tag}] {section} must attach M3CompositionBehaviors.EnableImplicitLayout=True");
                TestAssert.True(!view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.TemplatedParent is null && t.FontWeight is FontWeight.SemiBold or FontWeight.Bold),
                    $"[{tag}] {section} must not use SemiBold/Bold weights that snap CJK to 700 Bold");

                if (section == NavSection.Resources)
                {
                    var cards = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("M3Card")).ToArray();
                    TestAssert.Equal(3, cards.Length, $"[{tag}] Resources page separates campaign, server generation and runtime cards");
                    TestAssert.True(cards[0].GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Loc.Instance["Resources.Campaign.Title"]) &&
                        cards[1].GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Loc.Instance["Resources.Server.Title"]),
                        $"[{tag}] Campaign resources precede server settings");
                    var statusLabels = cards[0].GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Classes.Contains("Supporting")).Select(t => t.Text);
                    TestAssert.True(statusLabels.SequenceEqual(new[] { converterVm.SourceAvailability, converterVm.PcAvailability }),
                        $"[{tag}] The campaign card retains its status rows");
                    string[] serverLabels =
                    [
                        Loc.Instance["Coop.Server.UnpackedRoot"],
                        Loc.Instance["Resources.Server.GenerationRoot"],
                        Loc.Instance["Converter.Mode.Title"],
                    ];
                    var orderedServerLabels = cards[1].GetVisualDescendants().OfType<TextBlock>()
                        .Select(t => t.Text).Where(text => serverLabels.Contains(text));
                    TestAssert.True(orderedServerLabels.SequenceEqual(serverLabels),
                        $"[{tag}] The dedicated directory, output and generation mode appear in order");
                    var runtimeLabels = cards[2].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                    TestAssert.True(runtimeLabels.Contains(Loc.Instance["Resources.Server.RuntimeTitle"]) &&
                        runtimeLabels.Contains(Loc.Instance["Resources.Server.RuntimeRoot"]) &&
                        runtimeLabels.Contains(converterVm.Server!.RuntimeAvailability),
                        $"[{tag}] The runtime card groups the run directory with its availability");
                    var runtimeButtons = cards[2].GetVisualDescendants().OfType<Button>().ToArray();
                    TestAssert.True(runtimeButtons.Any(b => ReferenceEquals(b.Command, converterVm.Server!.RefreshServerEnvironmentCommand)) &&
                        runtimeButtons.Any(b => ReferenceEquals(b.Command, converterVm.Server!.RunDsBootAcceptanceCommand)),
                        $"[{tag}] The runtime actions belong to the runtime card");
                    var generationPath = cards[1].GetVisualDescendants().OfType<TextBox>().First();
                    var runtimePath = cards[2].GetVisualDescendants().OfType<TextBox>().First();
                    TestAssert.True(cards[2].Padding == cards[1].Padding &&
                        Math.Abs(runtimePath.Bounds.Height - generationPath.Bounds.Height) < 0.5 &&
                        runtimeButtons.Any(b => ReferenceEquals(b.Command, serverVm.BrowseServerRuntimeRootCommand) && b.IsEffectivelyVisible),
                        $"[{tag}] Runtime card uses the same Material padding, path field height and visible folder control");
                    var choices = runtimeButtons.Where(b => b.Classes.Contains("M3Segment")).ToArray();
                    var unpackedDirectory = view.FindControl<StackPanel>("RuntimeUnpackedDirectory")!;
                    TestAssert.True(choices.Length == 2 && choices[0].Classes.Contains("active") && !unpackedDirectory.IsVisible,
                        $"[{tag}] The Store segment leaves the Win32 field hidden");
                    serverVm.OverlayUnpackedProgramRoot = @"C:\LocalDS";
                    choices[1].Command!.Execute(choices[1].CommandParameter);
                    LayoutPass(root, impl, width, height);
                    var directoryField = unpackedDirectory.GetVisualDescendants().OfType<TextBox>().Single();
                    TestAssert.True(choices[1].Classes.Contains("active") && unpackedDirectory.IsVisible &&
                        directoryField.Text == serverVm.OverlayUnpackedProgramRoot,
                        $"[{tag}] The Win32 segment reveals the prefilled directory");
                    TestAssert.True(unpackedDirectory.GetVisualDescendants().OfType<Button>().Any(b =>
                        ReferenceEquals(b.Command, serverVm.BrowseRuntimeUnpackedProgramRootCommand)),
                        $"[{tag}] The Win32 field exposes the folder picker");
                    choices[0].Command!.Execute(choices[0].CommandParameter);
                    LayoutPass(root, impl, width, height);
                    TestAssert.True(!unpackedDirectory.IsVisible, $"[{tag}] Returning to Store hides the Win32 field");
                }

                if (section == NavSection.About)
                {
                    foreach (var linkBtn in view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("InlineLink")))
                    {
                        var ownerCard = linkBtn.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("M3Card"));
                        TestAssert.True(ownerCard is not null, $"[{tag}] About InlineLink must sit inside an M3Card");
                        var rightInCard = (linkBtn.TranslatePoint(new Point(linkBtn.Bounds.Width, 0), ownerCard!) ?? default).X;
                        TestAssert.True(rightInCard <= ownerCard!.Bounds.Width + 0.5,
                            $"[{tag}] About InlineLink overflowed M3Card ({rightInCard:F1} > {ownerCard.Bounds.Width:F1})");
                    }
                }

                if (section == NavSection.Coop)
                {
                    // 2. [H2] 5 LAN IP adapters wrap inside the Create Room card with 0 horizontal overflow & visible Refresh button
                    var refreshBtn = view.GetVisualDescendants().OfType<Button>()
                        .First(b => ReferenceEquals(b.Command, coopVm.RefreshLocalAdaptersCommand));
                    var lanCard = refreshBtn.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("M3Card"));
                    var relRefresh = refreshBtn.TranslatePoint(new Point(refreshBtn.Bounds.Width, 0), lanCard) ?? default;
                    TestAssert.True(relRefresh.X <= lanCard.Bounds.Width + 0.5 && refreshBtn.Bounds.Width >= 26.0,
                        $"[{tag}] Coop LAN Refresh button must stay inside the Create Room card ({relRefresh.X:F1} <= {lanCard.Bounds.Width:F1})");

                    foreach (var chip in lanCard.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is LocalIpQuickFillItem))
                    {
                        var chipRight = (chip.TranslatePoint(new Point(chip.Bounds.Width, 0), lanCard) ?? default).X;
                        TestAssert.True(chipRight <= lanCard.Bounds.Width + 0.5,
                            $"[{tag}] LAN IP chip overflowed the Create Room card ({chipRight:F1} > {lanCard.Bounds.Width:F1})");
                    }
                }
            }

            // 3. [H3] Diagnostics log canvas >= 200px even at 720x540 en-US with ServiceStatus expanded
            diagVm.IsServiceStatusExpanded = true;
            var longLog = new string('a', 100) + " tail";
            Directory.CreateDirectory(diagRoot);
            File.WriteAllText(diagPath, $$"""{"utc":"2026-12-01T00:00:00Z","event":"console","stream":"stderr","text":"{{longLog}}"}""" + "\n");
            shell.Navigate(NavSection.Diagnostics);
            diagVm.RefreshAsync().GetAwaiter().GetResult();
            var diagView = new DiagnosticsView { DataContext = diagVm };
            pageHost.Content = diagView;
            LayoutPass(root, impl, width, height);

            var logWell = diagView.GetVisualDescendants().OfType<Border>().First(b => Grid.GetRow(b) == 2);
            TestAssert.True(logWell.Bounds.Height >= 200.0,
                $"[{tag}] Diagnostics LogWell height must be >= 200px with ServiceStatus expanded (got {logWell.Bounds.Height:F1}px)");
            var rawLog = diagView.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == longLog);
            TestAssert.True(rawLog.TextWrapping == TextWrapping.Wrap && rawLog.Bounds.Height > 17,
                $"[{tag}] A long original log line must wrap inside the diagnostics canvas");

            var diagHeadline = diagView.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("HeadlineSmall"));
            TestAssert.Equal(FontWeight.Normal, diagHeadline.FontWeight,
                $"[{tag}] Diagnostics HeadlineSmall must use FontWeight.Normal");
            var filterPills = diagView.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("FilterPill")).ToArray();
            TestAssert.Equal(6, filterPills.Length, $"[{tag}] Diagnostics retains all six filter buttons");
            TestAssert.True(filterPills.All(b => b.BorderThickness == new Thickness(0) &&
                b.CornerRadius.TopLeft >= b.Bounds.Height / 2),
                $"[{tag}] Diagnostics filters must be borderless full-radius pills");
            foreach (var pill in filterPills)
            {
                var label = (TextBlock)pill.Content!;
                var labelOrigin = label.TranslatePoint(default, pill) ?? throw new InvalidOperationException("Filter label not attached");
                var surface = pill.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_StateLayer");
                var surfaceOrigin = surface?.TranslatePoint(default, pill);
                TestAssert.True(surface is not null && surfaceOrigin.HasValue,
                    $"[{tag}] Filter pill must retain its Material state surface");
                var center = surfaceOrigin!.Value + new Vector(surface!.Bounds.Width / 2, surface.Bounds.Height / 2);
                var labelCenter = labelOrigin + new Vector(label.Bounds.Width / 2, label.Bounds.Height / 2);
                TestAssert.True(Math.Abs(center.X - labelCenter.X) <= 0.5 &&
                    Math.Abs(center.Y - labelCenter.Y) <= 0.1,
                    $"[{tag}] Filter '{label.Text}' label center {labelCenter} must match capsule center {center}");
            }
            var diagImplicitPanel = diagView.GetVisualDescendants().OfType<Panel>().FirstOrDefault(p => p is not VirtualizingStackPanel && M3CompositionBehaviors.GetEnableImplicitLayout(p));
            TestAssert.True(diagImplicitPanel is not null,
                $"[{tag}] Diagnostics must attach M3CompositionBehaviors.EnableImplicitLayout=True on body Grid");
            TestAssert.True(!diagHeadline.GetVisualAncestors().OfType<Panel>().Any(M3CompositionBehaviors.GetEnableImplicitLayout),
                $"[{tag}] Diagnostics header must stay outside EnableImplicitLayout so page transition matches other views");
            TestAssert.True(!diagView.GetVisualDescendants().OfType<VirtualizingStackPanel>().Any(M3CompositionBehaviors.GetEnableImplicitLayout),
                $"[{tag}] Diagnostics VirtualizingStackPanel must NOT set EnableImplicitLayout");
            TestAssert.True(!diagView.GetVisualDescendants().OfType<TextBlock>().Any(t => t.TemplatedParent is null && t.FontWeight is FontWeight.SemiBold or FontWeight.Bold),
                $"[{tag}] Diagnostics must not use SemiBold/Bold weights");

            // 4. [H5] Snackbar 0 horizontal collision with FunctionAreaOverlay primary action button
            shell.Navigate(NavSection.Resources);
            pageHost.Content = new ResourcesView { DataContext = converterVm };
            shell.Snackbar.ShowError(
                ErrorMapper.Map("CACHE_IO_CORRUPT", "Simulated long converter error message", localization: Loc.Instance),
                static () => { });
            LayoutPass(root, impl, width, height);

            var snackSurface = snackbarHost.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_SnackbarSurface");
            var primaryBtn = functionAreaOverlay.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("Filled"));
            var snackTopLeft = snackSurface.TranslatePoint(default, root) ?? default;
            var snackRect = new Rect(snackTopLeft, snackSurface.Bounds.Size);
            var dockBtnTopLeft = primaryBtn.TranslatePoint(default, root) ?? default;
            var dockBtnRect = new Rect(dockBtnTopLeft, primaryBtn.Bounds.Size);
            TestAssert.True(!snackRect.Intersects(dockBtnRect),
                $"[{tag}] Snackbar ({snackRect}) must NOT collide with FunctionArea primary button ({dockBtnRect})");

            // 5. [H6] FunctionAreaOverlay adaptive expand glides uniform-width actions cleanly above M3ContainerMorphHost
            var morphHost = functionAreaOverlay.GetVisualDescendants().OfType<M3ContainerMorphHost>().First();
            TestAssert.Equal(54.0, morphHost.CollapsedWidth, $"[{tag}] FunctionArea collapsed width must be 54px");
            TestAssert.Equal(54.0, morphHost.CollapsedHeight, $"[{tag}] FunctionArea collapsed height must be 54px");
            var collapsedInfoBtn = functionAreaOverlay.GetVisualDescendants().OfType<Button>()
                .First(b => ReferenceEquals(b.Command, shell.FunctionArea.ToggleExpandedCommand));
            TestAssert.True(collapsedInfoBtn.Bounds.X >= -0.01 && collapsedInfoBtn.Bounds.Y >= -0.01,
                $"[{tag}] Collapsed info button must not clip at negative bounds (got {collapsedInfoBtn.Bounds})");

            var btnYBeforeExpand = (primaryBtn.TranslatePoint(default, root) ?? default).Y;
            shell.FunctionArea.Expand();
            LayoutPass(root, impl, width, height);

            var morphTopLeft = morphHost.TranslatePoint(default, root) ?? default;
            var morphRect = new Rect(morphTopLeft, morphHost.Bounds.Size);
            TestAssert.True(morphRect.Height >= 155.0 && morphRect.Width >= 307.0,
                $"[{tag}] Expanded M3ContainerMorphHost must measure ~308x156 (got {morphRect.Size})");

            var visibleActions = functionAreaOverlay.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && !morphHost.IsVisualAncestorOf(b))
                .ToList();
            TestAssert.True(visibleActions.Count >= 3,
                $"[{tag}] Converter FunctionArea must show primary + 2 secondary action buttons (got {visibleActions.Count})");

            var firstActionTopLeft = visibleActions[0].TranslatePoint(default, root) ?? default;
            var firstActionWidth = visibleActions[0].Bounds.Width;
            foreach (var actionBtn in visibleActions)
            {
                TestAssert.Equal(16.0, actionBtn.CornerRadius.TopLeft,
                    $"[{tag}] Floating actions use the Material 3 large shape");
                TestAssert.Equal(actionBtn.Classes.Contains("Filled") ? 48.0 : 42.0, actionBtn.Bounds.Height,
                    $"[{tag}] Floating action height matches primary/secondary hierarchy");
                var topLeft = actionBtn.TranslatePoint(default, root) ?? default;
                var rect = new Rect(topLeft, actionBtn.Bounds.Size);
                TestAssert.True(rect.Bottom <= morphRect.Top + 0.5,
                    $"[{tag}] Expanded FunctionArea action ({rect}) must sit above M3ContainerMorphHost ({morphRect})");
                TestAssert.True(rect.Top >= 44.0 - 0.5 && rect.Left >= 168.0 - 0.5 && rect.Right <= width + 0.5,
                    $"[{tag}] Expanded FunctionArea action ({rect}) must stay inside page viewport without clipping");
                TestAssert.True(Math.Abs(rect.Width - firstActionWidth) < 0.5 && Math.Abs(rect.Left - firstActionTopLeft.X) < 0.5,
                    $"[{tag}] FunctionArea action buttons must share uniform width & left edge ({rect} vs x={firstActionTopLeft.X:F1}, w={firstActionWidth:F1})");
            }

            var btnYAfterExpand = (primaryBtn.TranslatePoint(default, root) ?? default).Y;
            TestAssert.True(btnYAfterExpand < btnYBeforeExpand - 90.0 && firstActionWidth < 250.0,
                $"[{tag}] Expanding FunctionArea must glide actions upward without stretching width (y: {btnYBeforeExpand:F1} -> {btnYAfterExpand:F1}, w={firstActionWidth:F1})");
            VerifyFunctionAreaDetail(root, impl, width, height, shell.FunctionArea, morphHost, tag);
            shell.FunctionArea.Collapse();
            LayoutPass(root, impl, width, height);

            // 6. [H4] Worst-case WgsSavesDialogView keeps Close button 100% inside PART_DialogSurface at 720x540
            var fakeWgsWorker = new LayoutWgsWorker();
            var wgsVm = new WgsSavesDialogViewModel(
                fakeWgsWorker, shell.Snackbar, @"C:\backups", isForgeRunning: false, cacheSnapshotId: "snap-1", localization: Loc.Instance);
            wgsVm.RefreshAsync().GetAwaiter().GetResult();
            wgsVm.UpdateForgeRunning(true);
            TestAssert.True(wgsVm.Backups.Count > 0 && wgsVm.HasStatusMessage, "WGS layout test must exercise populated rows and warnings");
            wgsVm.PendingRecoveries.Add(new WgsRecoveryItemViewModel("tx-1", "loc-1", "bk-safe", "Interrupted", "Interrupted · Safety backup bk-safe"));

            _ = shell.DialogService.ShowCustomAsync(new DialogRequest(
                Title: Loc.Instance["Launch.Wgs.Title"],
                ContentViewModel: wgsVm,
                CancelLabel: Loc.Instance["Dialog.Close"],
                AllowEscapeDismiss: true,
                AllowScrimDismiss: false));
            LayoutPass(root, impl, width, height);

            var dialogSurface = dialogOverlay.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_DialogSurface");
            var closeBtn = dialogSurface.GetVisualDescendants().OfType<Button>()
                .First(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, shell.DialogHost.ChooseCancelCommand));
            var closeBottomRight = closeBtn.TranslatePoint(new Point(closeBtn.Bounds.Width, closeBtn.Bounds.Height), dialogSurface) ?? default;
            TestAssert.True(dialogSurface.Bounds.Height <= height - 39.5,
                $"[{tag}] DialogSurface height ({dialogSurface.Bounds.Height:F1}) must fit inside window ({height:F0})");
            TestAssert.True(closeBottomRight.Y <= dialogSurface.Bounds.Height + 0.5 && closeBtn.Bounds.Height >= 30.0,
                $"[{tag}] WgsSavesDialog Close button (bounds={closeBtn.Bounds}, bottom={closeBottomRight.Y:F1}) must stay inside PART_DialogSurface ({dialogSurface.Bounds.Height:F1})");
            TestAssert.True(!wgsVm.Backups[0].BeginRestoreCommand.CanExecute(null) &&
                dialogSurface.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Hash mismatch"),
                $"[{tag}] Damaged backup must show its reason while restore is disabled");
            TestAssert.True(dialogSurface.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "Scan warning"),
                $"[{tag}] Discovery warning must be visible in the dialog");
            shell.DialogHost.ChooseCancel();
        }
        finally
        {
            chromeHost.ClearChild();
            ((ISetLogicalParent)decorations).SetParent(null);
            if (Directory.Exists(diagRoot))
            {
                File.Delete(diagPath);
                Directory.Delete(diagRoot);
            }
        }
    }

    private static EmbeddableControlRoot BuildShellLayoutTree(
        SkiaOffscreenTopLevelImpl impl,
        ShellViewModel shell,
        out NavigationRail rail,
        out StackPanel titleBarChips,
        out VisualOnlyHost chromeHost,
        out ContentControl pageHost,
        out FunctionAreaOverlay functionAreaOverlay,
        out SnackbarHost snackbarHost,
        out DialogOverlayHost dialogOverlay)
    {
        var grid = new Grid
        {
            DataContext = shell,
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            RowDefinitions = new RowDefinitions("44,*"),
        };

        rail = new NavigationRail { DataContext = shell };
        Grid.SetColumn(rail, 0);
        Grid.SetRowSpan(rail, 2);
        grid.Children.Add(rail);

        titleBarChips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            Margin = new Thickness(0, 0, 148, 0),
        };
        var langBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new MaterialIcon { Kind = MaterialIconKind.Translate, Width = 15, Height = 15 },
                    new TextBlock { Text = shell.LanguageButtonLabel, FontSize = 12, FontWeight = FontWeight.Medium },
                },
            },
        };
        langBtn.Classes.Add("TitleBarChip");
        var accentBtn = new Button { Content = new MaterialIcon { Kind = shell.AccentToggleIcon, Width = 16, Height = 16 } };
        accentBtn.Classes.Add("TitleBarChip");
        var themeBtn = new Button { Content = new MaterialIcon { Kind = shell.ThemeModeIcon, Width = 16, Height = 16 } };
        themeBtn.Classes.Add("TitleBarChip");
        titleBarChips.Children.Add(langBtn);
        titleBarChips.Children.Add(accentBtn);
        titleBarChips.Children.Add(themeBtn);

        var titleBarBorder = new Border { ZIndex = 1, Child = titleBarChips };
        Grid.SetColumn(titleBarBorder, 1);
        Grid.SetRow(titleBarBorder, 0);
        grid.Children.Add(titleBarBorder);

        pageHost = new ContentControl { ClipToBounds = true };
        Grid.SetColumn(pageHost, 1);
        Grid.SetRow(pageHost, 1);
        grid.Children.Add(pageHost);

        functionAreaOverlay = new FunctionAreaOverlay { DataContext = shell.FunctionArea };
        Grid.SetColumn(functionAreaOverlay, 1);
        Grid.SetRow(functionAreaOverlay, 1);
        grid.Children.Add(functionAreaOverlay);

        snackbarHost = new SnackbarHost { DataContext = shell.Snackbar };
        Grid.SetColumn(snackbarHost, 1);
        Grid.SetRow(snackbarHost, 1);
        grid.Children.Add(snackbarHost);

        dialogOverlay = new DialogOverlayHost { DataContext = shell.DialogHost, ZIndex = 20 };
        Grid.SetColumnSpan(dialogOverlay, 2);
        Grid.SetRowSpan(dialogOverlay, 2);
        grid.Children.Add(dialogOverlay);

        chromeHost = new VisualOnlyHost { ZIndex = 30, IsHitTestVisible = false };
        Grid.SetColumnSpan(chromeHost, 2);
        Grid.SetRowSpan(chromeHost, 2);
        grid.Children.Add(chromeHost);

        var root = new EmbeddableControlRoot(impl)
        {
            Template = new FuncControlTemplate<EmbeddableControlRoot>(static (parent, _) =>
                new ContentPresenter { [~ContentPresenter.ContentProperty] = parent[~ContentControl.ContentProperty] }),
            Content = grid,
        };
        root.DataTemplates.Add(new FuncDataTemplate<SpartanDialogViewModel>((_, _) => new SpartanDialogView()));
        root.DataTemplates.Add(new FuncDataTemplate<KeybindDialogViewModel>((_, _) => new KeybindDialogView()));
        root.DataTemplates.Add(new FuncDataTemplate<WgsSavesDialogViewModel>((_, _) => new WgsSavesDialogView()));
        return root;
    }

    private static void VerifyFunctionAreaDetail(
        EmbeddableControlRoot root, SkiaOffscreenTopLevelImpl impl, double width, double height,
        FunctionAreaViewModel viewModel, M3ContainerMorphHost morphHost, string tag)
    {
        const string pathTail = "campaign_variant.scnr";
        var cases = new[]
        {
            ("Ready", "Ready", (string?)null),
            ("已就绪", "已就绪", null),
            ("Verifying " + string.Concat(Enumerable.Repeat("campaign resources for each level ", 6)) + "final checksum confirmed.",
                "Verifying", "final checksum confirmed."),
            ("正在校验" + string.Concat(Enumerable.Repeat("各关卡的战役资源和缓存文件", 10)) + "校验结果已写入。",
                "正在校验", "校验结果已写入。"),
            (@"E:\Library\" + string.Concat(Enumerable.Repeat(@"Halo5\Standalone\payload\", 7)) + pathTail,
                @"E:\Library\", pathTail),
            ("Done", "Done", null),
        };
        var cancelCommand = new RelayCommand(static () => { });
        var detailText = morphHost.GetVisualDescendants().OfType<TextBlock>()
            .Single(block => block.Name == "StageDetail");
        var progress = morphHost.GetVisualDescendants().OfType<ProgressBar>().Single();
        var cancel = morphHost.GetVisualDescendants().OfType<Button>()
            .Single(button => ReferenceEquals(button.Command, viewModel.RequestCancelCommand));
        foreach (var (detail, head, tail) in cases)
        {
            viewModel.ReportProgress("Verifying", detail, 0.5, canCancel: true, cancelCommand: cancelCommand);
            LayoutPass(root, impl, width, height);

            var lines = detailText.TextLayout.TextLines;
            var displayed = string.Concat(lines.SelectMany(line => line.TextRuns)
                .OfType<ShapedTextRun>().Select(run => run.Text.ToString()));

            TestAssert.Equal(new Size(308, 156), morphHost.Bounds.Size, $"[{tag}] busy capsule retains its dimensions");
            TestAssert.Equal(detail, viewModel.CurrentStageDetail, $"[{tag}] raw detail is unchanged");
            TestAssert.True(ToolTip.GetTip(detailText) is TextBlock { TextWrapping: TextWrapping.Wrap } tip &&
                tip.Text == detail, $"[{tag}] tooltip wraps the full original detail");
            TestAssert.Equal(tail is null ? 1 : 2, lines.Count, $"[{tag}] detail uses its expected line count");
            TestAssert.True(detailText.TextLayout.Height <= detailText.Bounds.Height + 0.5,
                $"[{tag}] all detail lines fit vertically");
            if (tail is null)
            {
                TestAssert.Equal(detail, displayed, $"[{tag}] short detail is displayed in full");
            }
            else
            {
                TestAssert.True(displayed.StartsWith(head, StringComparison.Ordinal) &&
                    displayed.Count(ch => ch == '…') == 1 && displayed.EndsWith(tail, StringComparison.Ordinal),
                    $"[{tag}] detail displays the original beginning and end with one ellipsis (got '{displayed}')");
            }

            var detailBottom = detailText.TranslatePoint(new Point(0, detailText.Bounds.Height), morphHost)!.Value.Y;
            var progressTop = progress.TranslatePoint(default, morphHost)!.Value.Y;
            var cancelTop = cancel.TranslatePoint(default, morphHost)!.Value.Y;
            TestAssert.True(progress.IsEffectivelyVisible && cancel.IsEffectivelyVisible &&
                detailBottom <= progressTop && detailBottom <= cancelTop,
                $"[{tag}] detail does not overlap the visible progress bar or cancel button");
        }
        viewModel.ReportCompleted();
    }

    private static void LayoutPass(EmbeddableControlRoot root, SkiaOffscreenTopLevelImpl impl, double width, double height)
    {
        impl.ClientSize = new Size(width, height);
        root.Width = width;
        root.Height = height;
        root.ApplyTemplate();
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    internal static void EnsureOffscreenAvaloniaInitialized()
    {
        lock (AvaloniaInitLock)
        {
            if (avaloniaInitialized)
                return;
            AvaloniaSynchronizationContext.AutoInstall = false;
            if (Application.Current is null)
            {
                AsarNexus.Launcher.Program.BuildAvaloniaApp()
                    .SetupWithoutStarting();
            }
            avaloniaInitialized = true;
        }
    }

    private static void AssertCompleteOpaquePalette(IReadOnlyDictionary<string, Color> roles, string label)
    {
        TestAssert.Equal(46, roles.Count, $"{label} palette must expose 34 canonical + 12 status roles");

        foreach (var roleName in AppThemeService.CanonicalM3RoleNames)
        {
            TestAssert.True(roles.TryGetValue(roleName, out var color), $"{label} palette missing canonical role '{roleName}'");
            TestAssert.Equal((byte)255, color.A, $"{label} canonical role '{roleName}' must be opaque");
        }

        foreach (var statusName in ExpectedStatusRoles)
        {
            TestAssert.True(roles.TryGetValue(statusName, out var color), $"{label} palette missing status role '{statusName}'");
            TestAssert.Equal((byte)255, color.A, $"{label} status role '{statusName}' must be opaque");
        }
    }

    private static void AssertDistinctTonalLadder(IReadOnlyDictionary<string, Color> roles, bool descendingLuminance)
    {
        Color[] ladder =
        [
            roles["SurfaceContainerLowest"],
            roles["SurfaceContainerLow"],
            roles["SurfaceContainer"],
            roles["SurfaceContainerHigh"],
            roles["SurfaceContainerHighest"],
        ];

        TestAssert.True(ladder[0] != ladder[^1], "SurfaceContainerLowest and SurfaceContainerHighest must be distinct");
        TestAssert.Equal(5, ladder.Distinct().Count(), "All 5 M3 surface container levels must be distinct colors");

        for (var i = 0; i < ladder.Length - 1; i++)
        {
            var a = RelativeLuminance(ladder[i]);
            var b = RelativeLuminance(ladder[i + 1]);
            if (descendingLuminance)
                TestAssert.True(a > b, $"Light surface ladder must descend in luminance at step {i} ({a:F4} vs {b:F4})");
            else
                TestAssert.True(a < b, $"Dark surface ladder must ascend in luminance at step {i} ({a:F4} vs {b:F4})");
        }
    }

    private static double RelativeLuminance(Color c) =>
        0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private sealed class VisualOnlyHost : AvControl
    {
        private Layoutable? child;

        public void SetChild(Layoutable control)
        {
            ClearChild();
            child = control;
            VisualChildren.Add(control);
        }

        public void ClearChild()
        {
            if (child is null) return;
            VisualChildren.Remove(child);
            child = null;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            child?.Measure(availableSize);
            return default;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            child?.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }

    private sealed class SkiaOffscreenTopLevelImpl : OffscreenTopLevelImplBase
    {
        public override IMouseDevice MouseDevice => null!;
        public override IPlatformRenderSurface[] Surfaces => [];
    }

    private sealed class LayoutWgsWorker : IConversionWorkerClient
    {
        public bool IsRunning => false;
        public string? ActiveJobId => null;
        public event Action<ConversionProgressFrame>? ProgressReceived { add { } remove { } }
        public event Action<bool>? RunningChanged { add { } remove { } }
        public Task<bool> CancelActiveJobAsync(string? reason = null, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> StopActiveWorkerAsync(string? reason, CancellationToken ct) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<WorkerJobReply> RunJobAsync(WorkerJobRequest request, Action<ConversionProgressFrame>? onProgress = null, CancellationToken ct = default)
        {
            var now = DateTimeOffset.UtcNow;
            var result = new WgsSaveResult(
                WgsSaveAction.List,
                [
                    new SaveLocation("loc-1", @"C:\wgs\1", ["Chief"], true, 3, 4096),
                    new SaveLocation("loc-2", @"C:\wgs\2", ["Locke"], true, 3, 4096),
                ],
                Enumerable.Range(1, 6)
                    .Select(i => new BackupSummary($"bk-{i:D2}", "Campaign", $"Checkpoint Backup #{i}", now.AddMinutes(-i * 10), 4, 2097152L,
                        Error: i == 1 ? "Hash mismatch" : null))
                    .ToArray(),
                [],
                @"C:\backups",
                ["Scan warning"],
                SelectedLocationId: "loc-1");
            return Task.FromResult(new WorkerJobReply(request.JobId, Ok: true, WgsSave: result));
        }
    }
}
