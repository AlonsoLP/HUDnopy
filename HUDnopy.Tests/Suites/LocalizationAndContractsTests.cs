// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/LocalizationAndContractsTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for 6-language localization parity, bindings, XAML/Web HUD
//              contracts, CI/docs/installer hygiene, and HUDnopy.Core architectural isolation.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestLocalizationParity()
    {
        string[] langs = ["en-GB", "es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR"];
        var baseline = LoadLanguageSections("en-GB");
        Assert(baseline.Count >= 5, "Expected at least 5 translation sections in en-GB.json.");

        foreach (string lang in langs)
        {
            var current = LoadLanguageSections(lang);
            Assert(current.Count == baseline.Count, $"Section count mismatch in {lang}.json");
            foreach (var (secName, baseEntries) in baseline)
            {
                Assert(current.TryGetValue(secName, out var curEntries), $"Missing section '{secName}' in {lang}.json");
                var missing = baseEntries.Keys.Except(curEntries!.Keys).ToList();
                var extra = curEntries.Keys.Except(baseEntries.Keys).ToList();
                Assert(missing.Count == 0, $"{lang}.json missing keys in '{secName}': {string.Join(", ", missing)}");
                Assert(extra.Count == 0, $"{lang}.json extra keys in '{secName}': {string.Join(", ", extra)}");
                foreach (var (k, v) in curEntries)
                {
                    if (!(secName == "languageSettings" && k == "partialWarning"))
                        Assert(!string.IsNullOrWhiteSpace(v), $"Empty value in {lang}.json -> {secName}.{k}");
                }
            }
        }
    }

    private static void TestLocalizationFormatPlaceholders()
    {
        string[] langs = ["es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR"];
        var baseline = LoadLanguageSections("en-GB");
        object[] dummyArgs = Enumerable.Range(0, 16).Cast<object>().ToArray();

        static string PlaceholderSignature(string text)
        {
            string stripped = DictionaryTranslationCatalog.StripEscapedBraces(text);
            var indices = FormatPlaceholderRegex.Matches(stripped)
                .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                .Distinct()
                .OrderBy(static i => i)
                .ToArray();
            return string.Join(",", indices);
        }

        static void ValidateFormatSyntax(string lang, string secName, string key, string value, object[] args)
        {
            if (value.Contains('{') || value.Contains('}'))
            {
                try { _ = string.Format(System.Globalization.CultureInfo.InvariantCulture, value, args); }
                catch (FormatException ex)
                {
                    throw new InvalidOperationException($"Invalid string.Format template in {lang}.json -> {secName}.{key}: '{value}'.", ex);
                }
            }
        }

        foreach (var (secName, baseEntries) in baseline)
        {
            foreach (var (k, baseVal) in baseEntries)
                ValidateFormatSyntax("en-GB", secName, k, baseVal, dummyArgs);
        }

        foreach (string lang in langs)
        {
            var current = LoadLanguageSections(lang);
            foreach (var (secName, baseEntries) in baseline)
            {
                var curEntries = current[secName];
                foreach (var (k, baseVal) in baseEntries)
                {
                    string curVal = curEntries[k];
                    ValidateFormatSyntax(lang, secName, k, curVal, dummyArgs);
                    string baseSig = PlaceholderSignature(baseVal);
                    string curSig = PlaceholderSignature(curVal);
                    Assert(baseSig == curSig,
                        $"Format placeholder mismatch in {lang}.json -> {secName}.{k}: en-GB has [{baseSig}], {lang} has [{curSig}]");
                }
            }
        }
    }

    private static void TestDefaultLanguageIsEnglish()
    {
        var cfg = new AppConfig();
        Assert(cfg.InterfaceLanguage == "en-GB", $"Expected default InterfaceLanguage to be en-GB, got '{cfg.InterfaceLanguage}'.");
        Assert(cfg.AiGeminiModel == "gemini-flash-lite-latest", $"Expected default Gemini model to be gemini-flash-lite-latest, got '{cfg.AiGeminiModel}'.");
    }

    private static void TestModuleDisplayCatalog()
    {
        Assert(ModuleDisplayCatalog.Format("hpt_plasmaaccelerator_fixed_huge", "en-GB") == "Class 4 Plasma Accelerator (Fixed)",
            "Unexpected en-GB Plasma Accelerator decode.");
        Assert(ModuleDisplayCatalog.Format("hpt_plasmaaccelerator_fixed_huge", "es-ES") == "Clase 4 Acelerador de plasma (Fijo)",
            "Unexpected es-ES Plasma Accelerator decode.");
        Assert(ModuleDisplayCatalog.Format("int_hyperdrive_overcharge_size5_class5", "es-ES") == "5A Motor de distorsión (SCO)",
            "Unexpected es-ES FSD SCO decode.");
        Assert(ModuleDisplayCatalog.Format("int_hyperdrive_overcharge_size5_class5", "fr-FR") == "5A Réacteur FSD (SCO)",
            "Unexpected fr-FR FSD SCO decode.");
        Assert(ModuleDisplayCatalog.Format("int_fuelscoop_size6_class5", "de-DE") == "6A Treibstoffsammler",
            "Unexpected de-DE Fuel Scoop decode.");
        Assert(ModuleDisplayCatalog.Format("int_fuelscoop_size6_class5", "ru-RU") == "6A Топливозаборник",
            "Unexpected ru-RU Fuel Scoop decode.");
        Assert(ModuleDisplayCatalog.Format("int_fuelscoop_size6_class5", "pt-BR") == "6A Coletor de Combustível",
            "Unexpected pt-BR Fuel Scoop decode.");
        Assert(ModuleDisplayCatalog.Format("anaconda_armour_grade3", "en-GB") == "Military Grade Composite (Anaconda)",
            "Unexpected en-GB Armour decode.");
    }

    private static readonly ConcurrentDictionary<string, string> CachedRepoTextFiles = new(StringComparer.OrdinalIgnoreCase);
    private static IReadOnlyList<(string RelativeName, string Content)>? _cachedWebHudJsFiles;
    private static IReadOnlyList<(string RelativeName, string Content)>? _cachedWpfXamlFiles;

    private static string ReadRepoTextCached(params string[] relativeParts)
    {
        string rel = Path.Combine(relativeParts);
        return CachedRepoTextFiles.GetOrAdd(rel, static path =>
            File.ReadAllText(Path.Combine(FindRepoRoot(), path), Encoding.UTF8));
    }

    private static string ReadRepoPathCached(string fullPath)
    {
        string repoRoot = FindRepoRoot();
        string rel = Path.GetRelativePath(repoRoot, fullPath);
        if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
            return CachedRepoTextFiles.GetOrAdd(rel, _ => File.ReadAllText(fullPath, Encoding.UTF8));
        return File.ReadAllText(fullPath, Encoding.UTF8);
    }

    private static IReadOnlyList<(string RelativeName, string Content)> LoadWebHudJsFiles()
    {
        if (_cachedWebHudJsFiles is not null)
            return _cachedWebHudJsFiles;

        var list = new List<(string RelativeName, string Content)>
        {
            ("Web/app.js", ReadRepoTextCached("Web", "app.js"))
        };
        foreach (string moduleFile in WebServerService.JsModuleFiles)
        {
            string modulePath = Path.Combine(FindRepoRoot(), "Web", "js", moduleFile);
            Assert(File.Exists(modulePath), $"Missing Web ES module: Web/js/{moduleFile}");
            list.Add(($"Web/js/{moduleFile}", ReadRepoTextCached("Web", "js", moduleFile)));
        }
        return _cachedWebHudJsFiles = list;
    }

    private static void TestWebAssetsIntegrity()
    {
        string webDir = Path.Combine(FindRepoRoot(), "Web");
        string htmlPath = Path.Combine(webDir, "index.html");
        string cssPath = Path.Combine(webDir, "styles.css");
        string jsPath = Path.Combine(webDir, "app.js");

        Assert(File.Exists(htmlPath), "Web/index.html missing.");
        Assert(File.Exists(cssPath), "Web/styles.css missing.");
        Assert(File.Exists(jsPath), "Web/app.js missing.");

        string html = ReadRepoTextCached("Web", "index.html");
        string css = ReadRepoTextCached("Web", "styles.css");
        var jsFiles = LoadWebHudJsFiles();
        string allJs = string.Join("\n", jsFiles.Select(f => f.Content));

        var diskModules = Directory.GetFiles(Path.Combine(webDir, "js"), "*.js")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var declaredModules = WebServerService.JsModuleFiles
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert(diskModules.SequenceEqual(declaredModules, StringComparer.Ordinal),
            $"Web/js/*.js files on disk must match WebServerService.JsModuleFiles 1:1. Disk=[{string.Join(",", diskModules)}], Declared=[{string.Join(",", declaredModules)}].");

        Assert(html.Contains("href=\"/styles.css\"", StringComparison.Ordinal), "index.html missing /styles.css link.");
        Assert(html.Contains("<script type=\"module\" src=\"/app.js\"></script>", StringComparison.Ordinal), "index.html missing type=\"module\" /app.js script.");
        Assert(html.Contains("rel=\"modulepreload\" href=\"/app.js\"", StringComparison.Ordinal), "index.html missing modulepreload for /app.js.");
        foreach (string moduleFile in WebServerService.JsModuleFiles)
            Assert(html.Contains($"rel=\"modulepreload\" href=\"/js/{moduleFile}\"", StringComparison.Ordinal), $"index.html missing modulepreload for /js/{moduleFile}.");
        Assert(!html.Contains("<style>", StringComparison.OrdinalIgnoreCase), "index.html should not contain inline <style>.");
        Assert(css.Length > 5_000, "Web/styles.css appears unexpectedly small.");
        Assert(allJs.Length > 20_000, "Web HUD JS modules appear unexpectedly small.");
        Assert(allJs.Contains("function escapeHtml(", StringComparison.Ordinal), "Web HUD JS modules missing escapeHtml helper.");

        // Ensure every getElementById(...) in Web HUD JS exists in Web/index.html so Web HUD never crashes before becoming visible
        var jsIds = Regex.Matches(allJs, @"getElementById\(['""]([^'""]+)['""]\)")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal);
        foreach (string id in jsIds)
        {
            Assert(html.Contains($"id=\"{id}\"", StringComparison.Ordinal), $"Web HUD JS references missing DOM id '{id}' not found in Web/index.html.");
        }

        // Verify zero inline HTML event handlers and verify every ES import resolves to a real file
        Regex inlineEventAttr = new(@"\bon(?:click|change|input|keydown|keyup|keypress|submit|focus|blur)=", RegexOptions.Compiled);
        Assert(!inlineEventAttr.IsMatch(html), "Web/index.html must not contain inline on*= event attributes.");
        foreach (var (relName, content) in jsFiles)
        {
            Assert(!inlineEventAttr.IsMatch(content), $"{relName} must not contain inline on*= HTML event attributes.");
            string fileDir = Path.GetDirectoryName(Path.Combine(FindRepoRoot(), relName.Replace('/', Path.DirectorySeparatorChar)))!;
            foreach (Match imp in Regex.Matches(content, @"from\s+['""](\./[^'""]+)['""]"))
            {
                string resolved = Path.GetFullPath(Path.Combine(fileDir, imp.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar)));
                Assert(File.Exists(resolved), $"{relName} imports missing module '{imp.Groups[1].Value}'.");
            }
        }

        // Verify every data-translation-key in Web/index.html exists in tableHeaders
        var thDict = TableHeaderTranslations.ForLanguage("en-GB");
        foreach (Match tm in Regex.Matches(html, @"data-translation-key=""([^""]+)"""))
        {
            string tk = tm.Groups[1].Value;
            Assert(thDict.ContainsKey(tk), $"Web/index.html references missing tableHeaders key: '{tk}'");
        }
    }

    private static void TestBindingsAndLanguageCatalog()
    {
        // LanguageCatalog ISO-639 base & regional variant normalization
        Assert(LanguageCatalog.TryNormalize("en", out string en) && en == "en-GB", $"Expected en -> en-GB, got '{en}'");
        Assert(LanguageCatalog.TryNormalize("en-US", out string enUs) && enUs == "en-GB", $"Expected en-US -> en-GB, got '{enUs}'");
        Assert(LanguageCatalog.TryNormalize("es", out string es) && es == "es-ES", $"Expected es -> es-ES, got '{es}'");
        Assert(LanguageCatalog.TryNormalize("es-MX", out string esMx) && esMx == "es-ES", $"Expected es-MX -> es-ES, got '{esMx}'");
        Assert(LanguageCatalog.TryNormalize("pt", out string pt) && pt == "pt-BR", $"Expected pt -> pt-BR, got '{pt}'");
        Assert(LanguageCatalog.TryNormalize("pt-PT", out string ptPt) && ptPt == "pt-BR", $"Expected pt-PT -> pt-BR, got '{ptPt}'");
        Assert(!LanguageCatalog.TryNormalize("zz-ZZ", out _), "Unknown language code should return false.");

        // BindingsService XML parsing
        using var tempScope = new TempTestDir("binds");
        string tempDir = tempScope.Path;
        {
            string bindsXml = """
                <?xml version="1.0" encoding="UTF-8" ?>
                <Root PresetName="HUDnopyTestPreset" MajorVersion="4" MinorVersion="0">
                  <LandingGearToggle>
                    <Primary Device="Keyboard" Key="Key_G">
                      <Modifier Device="Keyboard" Key="Key_LeftControl" />
                    </Primary>
                    <Secondary Device="{NoDevice}" Key="" />
                  </LandingGearToggle>
                </Root>
                """;
            File.WriteAllText(Path.Combine(tempDir, "Custom.4.0.binds"), bindsXml);
            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.BindingsFolderPath = tempDir;
            cfgSvc.Current.SelectedBindsFile = "Custom.4.0.binds";

            var bindings = new BindingsService(cfgSvc);
            Assert(!bindings.UsingDefaultBindings, "Expected BindingsService to load synthetic .binds file.");
            Assert(bindings.ActivePresetName == "HUDnopyTestPreset", $"Expected preset HUDnopyTestPreset, got '{bindings.ActivePresetName}'.");
            var gear = bindings.Bindings.FirstOrDefault(b => b.ActionId == "LandingGearToggle");
            Assert(gear is not null && gear.PrimaryKey == "Key_G", $"Expected LandingGearToggle -> Key_G, got '{gear?.PrimaryKey}'.");
            Assert(gear!.PrimaryModifiers.Contains("Key_LeftControl"), "Expected Key_LeftControl modifier on LandingGearToggle.");
        }
    }

    private static void TestDesktopWebSectionParity()
    {
        string webHtml = ReadRepoTextCached("Web", "index.html");
        var webSections = Regex.Matches(webHtml, @"data-section-key=""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert(webSections.Count >= 20, $"Expected at least 20 Web HUD sections, found {webSections.Count}.");

        var enSections = LoadLanguageSections("en-GB")["sections"];
        foreach (string secKey in webSections)
        {
            Assert(enSections.ContainsKey(secKey), $"Web HUD data-section-key='{secKey}' has no matching entry in en-GB.json -> sections.");
        }
    }

    private static IReadOnlyList<(string RelativeName, string Content)> LoadWpfXamlFiles()
    {
        if (_cachedWpfXamlFiles is not null)
            return _cachedWpfXamlFiles;

        string desktopRoot = Path.Combine(FindRepoRoot(), "HUDnopy.Desktop");
        var list = new List<(string RelativeName, string Content)>
        {
            ("App.xaml", ReadRepoTextCached("HUDnopy.Desktop", "App.xaml")),
            ("MainWindow.xaml", ReadRepoTextCached("HUDnopy.Desktop", "MainWindow.xaml"))
        };

        string viewsDir = Path.Combine(desktopRoot, "UI", "Views");
        if (Directory.Exists(viewsDir))
        {
            foreach (string path in Directory.GetFiles(viewsDir, "*.xaml").OrderBy(p => p, StringComparer.Ordinal))
            {
                string fileName = Path.GetFileName(path);
                list.Add(($"UI/Views/{fileName}", ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", fileName)));
            }
        }

        string themesDir = Path.Combine(desktopRoot, "UI", "Themes");
        if (Directory.Exists(themesDir))
        {
            foreach (string path in Directory.GetFiles(themesDir, "*.xaml").OrderBy(p => p, StringComparer.Ordinal))
            {
                string fileName = Path.GetFileName(path);
                list.Add(($"UI/Themes/{fileName}", ReadRepoTextCached("HUDnopy.Desktop", "UI", "Themes", fileName)));
            }
        }
        return _cachedWpfXamlFiles = list;
    }

    private static void TestWpfXamlContracts()
    {
        string desktopRoot = Path.Combine(FindRepoRoot(), "HUDnopy.Desktop");

        var xamlFiles = LoadWpfXamlFiles();
        string locCsText = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Localization.cs");
        var xdocs = xamlFiles.Select(f => (f.RelativeName, Doc: XDocument.Parse(f.Content))).ToList();

        // 1. Never allow IsEditable="True" on custom-templated WPF ComboBox controls (AGENTS.md rule #5)
        foreach (var (relName, content) in xamlFiles)
        {
            Assert(!Regex.IsMatch(content, @"IsEditable\s*=\s*""True""", RegexOptions.IgnoreCase),
                $"{relName} must never set IsEditable=\"True\" on custom-templated ComboBox controls.");
        }

        // 2. Collect localization keys by section from cached en-GB.json
        var enSections = LoadLanguageSections("en-GB");

        // 3. Every local:UiText.Key="..." and local:UiText.TooltipKey="..." across MainWindow and extracted views must exist
        //    in the exact localization section dictionary used at runtime by MainWindow.ApplyTextTree(...)
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace localNs = "clr-namespace:HUDnopy";
        static string ResolveUiTextSection(string relName, XElement el, XNamespace xNs)
        {
            if (relName == "UI/Views/NavigationView.xaml") return "flight";
            if (relName == "UI/Views/SettingsView.xaml") return "settings";
            if (relName is "UI/Views/InventoryView.xaml" or "UI/Views/ActivityView.xaml" or "UI/Views/OperationsView.xaml") return "operations";
            for (XElement? cur = el; cur is not null; cur = cur.Parent)
            {
                string? name = cur.Attribute(xNs + "Name")?.Value;
                if (name is "CockpitResourcesSection" or "CockpitSystemsSection" or "CockpitOnFootSection" or "CockpitModulesSection")
                    return "flight";
                if (name is "ViewOperations" or "OperationsCombatSection")
                    return "operations";
                if (name == "ViewControls")
                    return "deck";
            }
            return "";
        }
        foreach (var (relName, xdoc) in xdocs)
        {
            foreach (var el in xdoc.Descendants())
            {
                foreach (var attrName in new[] { localNs + "UiText.Key", localNs + "UiText.TooltipKey" })
                {
                    string? key = el.Attribute(attrName)?.Value;
                    if (key is null)
                        continue;
                    string section = ResolveUiTextSection(relName, el, xNs);
                    Assert(!string.IsNullOrEmpty(section) && enSections.TryGetValue(section, out var dict) && dict.ContainsKey(key),
                        $"{relName} references missing UiText key/tooltip '{key}' in runtime section '{section}'.");
                }
            }
        }

        // 4. Every DataGrid registered in InitializeTableHeaderKeys() or view GetTables() must have local:TableHeader.Key on every column
        //    (except intentional fixed "#" / "ID" columns) and every key must exist in TableHeaderTranslations.
        var tableHeaders = TableHeaderTranslations.ForLanguage("en-GB");
        Match initBlock = Regex.Match(locCsText, @"DataGrid\[\]\s*tables\s*=\s*\{(?<body>[^}]+)\}", RegexOptions.Singleline);
        Assert(initBlock.Success, "Could not locate InitializeTableHeaderKeys() tables array in MainWindow.Localization.cs.");

        var gridSources = new List<string> { initBlock.Groups["body"].Value };
        string viewsDir = Path.Combine(desktopRoot, "UI", "Views");
        if (Directory.Exists(viewsDir))
        {
            foreach (string viewCs in Directory.GetFiles(viewsDir, "*.xaml.cs"))
            {
                Match viewTables = Regex.Match(File.ReadAllText(viewCs, Encoding.UTF8), @"GetTables\(\)\s*=>\s*\[(?<body>[^\]]+)\]");
                if (viewTables.Success)
                    gridSources.Add(viewTables.Groups["body"].Value);
            }
        }

        var registeredGrids = gridSources
            .SelectMany(src => Regex.Matches(src, @"\b(Grid[A-Za-z0-9_]+)\b").Select(static m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        Assert(registeredGrids.Count >= 20, $"Expected >= 20 localized DataGrids, found {registeredGrids.Count}.");

        var customHeaderOnlyGrids = new HashSet<string>(StringComparer.Ordinal) { "GridCarrier", "GridSpanshStations" };
        foreach (var (relName, xdoc) in xdocs)
        {
            foreach (var dg in xdoc.Descendants().Where(static e => e.Name.LocalName == "DataGrid"))
            {
                string? name = dg.Attribute(xNs + "Name")?.Value;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                if (!registeredGrids.Contains(name))
                {
                    Assert(customHeaderOnlyGrids.Contains(name),
                        $"{relName} declares DataGrid '{name}' not registered in InitializeTableHeaderKeys() or view GetTables().");
                    continue;
                }

                foreach (var col in dg.Descendants().Where(static e => e.Name.LocalName.EndsWith("Column", StringComparison.Ordinal)))
                {
                    string? header = col.Attribute("Header")?.Value;
                    if (header is "#" or "ID" || string.IsNullOrWhiteSpace(header))
                        continue;

                    string? key = col.Attribute(localNs + "TableHeader.Key")?.Value;
                    Assert(!string.IsNullOrWhiteSpace(key),
                        $"DataGrid '{name}' column '{header}' is missing local:TableHeader.Key (would crash InitializeTableHeaderKeys).");
                    Assert(tableHeaders.ContainsKey(key!),
                        $"DataGrid '{name}' column '{header}' references unknown TableHeader key '{key}'.");
                }
            }
        }

        // 4b. Header Quick Tools popover contract in MainWindow.xaml
        string mainWindowXaml = xamlFiles.First(f => f.RelativeName == "MainWindow.xaml").Content;
        Assert(mainWindowXaml.Contains("x:Name=\"BtnQuickToolsMenu\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("x:Name=\"PopupQuickTools\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("x:Name=\"BtnNightMode\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("x:Name=\"BtnStreamerPrivacy\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("x:Name=\"BtnExitHeader\"", StringComparison.Ordinal),
            "MainWindow.xaml must expose the Quick Tools popover containing the header controls and contextual fullscreen exit button.");

        // 5. Centered CheckBox glyph host & shared tactile HudToggleSwitchStyle across App, Settings, and First-Run Wizard
        string appXaml = xamlFiles.First(f => f.RelativeName == "App.xaml").Content;
        Assert(appXaml.Contains("x:Name=\"CheckBoxGlyphHost\"", StringComparison.Ordinal) &&
               appXaml.Contains("x:Key=\"HudToggleSwitchStyle\"", StringComparison.Ordinal),
            "App.xaml must center CheckBox marks inside CheckBoxGlyphHost and expose shared HudToggleSwitchStyle.");

        string settingsStylesXaml = xamlFiles.First(f => f.RelativeName == "UI/Themes/SettingsStyles.xaml").Content;
        Assert(settingsStylesXaml.Contains("BasedOn=\"{StaticResource HudToggleSwitchStyle}\"", StringComparison.Ordinal),
            "UI/Themes/SettingsStyles.xaml CheckBox style must reuse HudToggleSwitchStyle.");

        string wizardCs = File.ReadAllText(Path.Combine(desktopRoot, "UI", "Windows", "FirstRunWizardWindow.cs"), Encoding.UTF8);
        Assert(wizardCs.Contains("\"HudToggleSwitchStyle\"", StringComparison.Ordinal),
            "FirstRunWizardWindow must style its toggles with HudToggleSwitchStyle.");

        // 6. Simplified Integrations Settings UI contracts (zero obsolete ClientID / manual CMDR / ghost EDDN buttons)
        string settingsViewXaml = xamlFiles.First(f => f.RelativeName == "UI/Views/SettingsView.xaml").Content;
        foreach (string removedId in new[] { "TxtFrontierClientId", "TxtFrontierCallbackPort", "TxtFrontierRedirectUri", "TxtEdsmCommander", "TxtInaraCommander", "CommunitySyncActionsPanel", "x:Name=\"BtnSaveCommunitySync\"" })
        {
            Assert(!settingsViewXaml.Contains(removedId, StringComparison.Ordinal),
                $"SettingsView.xaml must not reintroduce obsolete Integration control '{removedId}'.");
        }
        foreach (string requiredToken in new[]
        {
            "BadgeIntFrontier",
            "BadgeIntRavenColonial",
            "BtnTestEdsmCommunitySync",
            "BtnTestInaraCommunitySync",
            "Click=\"BtnSaveEdsm_Click\"",
            "Click=\"BtnSyncEdsm_Click\"",
            "Click=\"BtnSaveInara_Click\"",
            "Click=\"BtnSyncInara_Click\"",
            "TxtEliteBgsDeltaThreshold|-0.5|0.1|25.0"
        })
        {
            Assert(settingsViewXaml.Contains(requiredToken, StringComparison.Ordinal),
                $"SettingsView.xaml missing simplified Integration token '{requiredToken}'.");
        }
        Assert(!settingsViewXaml.Contains("BtnSaveCommunitySync_Click", StringComparison.Ordinal) &&
               !settingsViewXaml.Contains("BtnTestCommunitySync_Click", StringComparison.Ordinal),
            "SettingsView.xaml must not share Click handlers between EDSM and Inara.");

        // 7. GitHub workflows and Dependabot alignment after HUDnopy.Desktop move
        string dependabotYml = ReadRepoTextCached(".github", "dependabot.yml");
        string releaseYml = ReadRepoTextCached(".github", "workflows", "release.yml");
        string ciYml = ReadRepoTextCached(".github", "workflows", "ci.yml");
        Assert(dependabotYml.Contains("\"/HUDnopy.Desktop\"", StringComparison.Ordinal) &&
               !dependabotYml.Contains("      - \"/\"", StringComparison.Ordinal),
            ".github/dependabot.yml must target /HUDnopy.Desktop for NuGet updates.");
        Assert(releaseYml.Contains("HUDnopy.Desktop/HUDnopy.Desktop.csproj", StringComparison.Ordinal) &&
               ciYml.Contains("Web/obs-overlay.js", StringComparison.Ordinal) &&
               releaseYml.Contains("Web/obs-overlay.js", StringComparison.Ordinal),
            "GitHub CI/release workflows must target HUDnopy.Desktop.csproj and validate Web/obs-overlay.js.");
    }

    private static void AssertJsBalanced(string relName, string js)
    {
        int braceDepth = 0, parenDepth = 0, bracketDepth = 0;
        bool inSingle = false, inDouble = false, inTemplate = false, inLineComment = false, inBlockComment = false;
        bool inRegex = false, inRegexClass = false;
        var templateExprBraces = new Stack<int>();
        char lastNonWs = '\0';
        string lastWord = "";
        int wordStart = -1;
        for (int i = 0; i < js.Length; i++)
        {
            char c = js[i];
            char next = i + 1 < js.Length ? js[i + 1] : '\0';
            if (inLineComment) { if (c == '\n') inLineComment = false; continue; }
            if (inBlockComment) { if (c == '*' && next == '/') { inBlockComment = false; i++; } continue; }
            if (inSingle) { if (c == '\\') { i++; continue; } if (c == '\'') { inSingle = false; lastNonWs = '\''; } continue; }
            if (inDouble) { if (c == '\\') { i++; continue; } if (c == '"') { inDouble = false; lastNonWs = '"'; } continue; }
            if (inTemplate)
            {
                if (c == '\\') { i++; continue; }
                if (c == '$' && next == '{')
                {
                    braceDepth++;
                    templateExprBraces.Push(braceDepth);
                    inTemplate = false;
                    lastNonWs = '{';
                    i++;
                    continue;
                }
                if (c == '`') { inTemplate = false; lastNonWs = '`'; }
                continue;
            }
            if (inRegex)
            {
                if (c == '\\') { i++; continue; }
                if (c == '[') { inRegexClass = true; continue; }
                if (inRegexClass) { if (c == ']') inRegexClass = false; continue; }
                if (c == '/') { inRegex = false; lastNonWs = '/'; }
                continue;
            }

            if (char.IsLetterOrDigit(c) || c == '_' || c == '$')
            {
                if (wordStart < 0) wordStart = i;
            }
            else if (wordStart >= 0)
            {
                lastWord = js.Substring(wordStart, i - wordStart);
                wordStart = -1;
            }

            if (c == '/' && next == '/') { inLineComment = true; i++; continue; }
            if (c == '/' && next == '*') { inBlockComment = true; i++; continue; }
            if (c == '/' && (lastNonWs == '\0' ||
                             "([,{=:;!&|?+-*%~^<>".Contains(lastNonWs) ||
                             (char.IsLetterOrDigit(lastNonWs) &&
                              lastWord is "return" or "case" or "throw" or "typeof" or "in" or "of" or "else" or "await" or "yield")))
            {
                inRegex = true;
                inRegexClass = false;
                continue;
            }
            if (c == '\'') { inSingle = true; lastWord = ""; continue; }
            if (c == '"') { inDouble = true; lastWord = ""; continue; }
            if (c == '`') { inTemplate = true; lastWord = ""; continue; }

            if (c == '{') braceDepth++;
            else if (c == '}')
            {
                if (templateExprBraces.Count > 0 && templateExprBraces.Peek() == braceDepth)
                {
                    templateExprBraces.Pop();
                    braceDepth--;
                    inTemplate = true;
                    continue;
                }
                braceDepth--;
                Assert(braceDepth >= 0, $"Unexpected closing '}}' in {relName} at index {i}.");
            }
            else if (c == '(') parenDepth++;
            else if (c == ')')
            {
                parenDepth--;
                Assert(parenDepth >= 0, $"Unexpected closing ')' in {relName} at index {i}.");
            }
            else if (c == '[') bracketDepth++;
            else if (c == ']')
            {
                bracketDepth--;
                Assert(bracketDepth >= 0, $"Unexpected closing ']' in {relName} at index {i}.");
            }

            if (!char.IsWhiteSpace(c))
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '$')
                    lastWord = "";
                lastNonWs = c;
            }
        }
        Assert(!inSingle && !inDouble && !inTemplate && !inBlockComment && !inRegex,
            $"Unterminated literal/comment/regex in {relName} (single={inSingle}, double={inDouble}, template={inTemplate}, block={inBlockComment}, regex={inRegex}).");
        Assert(braceDepth == 0, $"Unbalanced braces in {relName} (depth={braceDepth}).");
        Assert(parenDepth == 0, $"Unbalanced parentheses in {relName} (depth={parenDepth}).");
        Assert(bracketDepth == 0, $"Unbalanced brackets in {relName} (depth={bracketDepth}).");
    }

    private static void TestWebHudContracts()
    {
        string html = ReadRepoTextCached("Web", "index.html");
        var jsFiles = LoadWebHudJsFiles();
        string appJs = jsFiles[0].Content;
        string combinedWebSources = html + "\n" + string.Join("\n", jsFiles.Select(f => f.Content));
        var enSections = LoadLanguageSections("en-GB");

        var sectionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["nav"] = "navigation",
            ["dashboard"] = "dashboard",
            ["flight"] = "flight",
            ["operations"] = "operations",
            ["translation"] = "tableHeaders",
            ["carrier"] = "carrier",
            ["input"] = "input",
            ["deck"] = "deck",
            ["spansh"] = "spansh",
            ["ui"] = "settings"
        };

        // 1. Every data-*-key / data-*-placeholder / data-*-tooltip-key in Web/index.html + Web JS must exist in en-GB.json
        foreach (Match m in Regex.Matches(combinedWebSources, @"data-(nav|dashboard|flight|operations|translation|carrier|input|deck|spansh|ui)-(?:tooltip-)?(?:key|placeholder)=[""']([^""']+)[""']"))
        {
            string attrSection = m.Groups[1].Value;
            string key = m.Groups[2].Value;
            string jsonSection = sectionMap[attrSection];
            Assert(enSections.TryGetValue(jsonSection, out var secDict) &&
                   (secDict.ContainsKey(key) || secDict.Keys.Any(k => k.StartsWith(key + ".", StringComparison.Ordinal))),
                $"Web HUD references missing localization key '{jsonSection}.{key}' (attr: data-{attrSection}-*).");
        }

        // 2. Every delegated data-*-action attribute must map to its exact handler table in Web/app.js
        var actionTableMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["action"] = "CLICK_ACTIONS",
            ["change-action"] = "CHANGE_ACTIONS",
            ["input-action"] = "INPUT_ACTIONS",
            ["enter-action"] = "ENTER_ACTIONS",
            ["keydown-action"] = "KEYDOWN_ACTIONS"
        };
        var extractedTables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string tableName in actionTableMap.Values)
        {
            Match tblMatch = Regex.Match(appJs, $@"const\s+{tableName}\s*=\s*\{{(?<body>.*?)\n\}};", RegexOptions.Singleline);
            Assert(tblMatch.Success, $"Could not locate {tableName} map in Web/app.js.");
            extractedTables[tableName] = tblMatch.Groups["body"].Value;
        }
        foreach (Match m in Regex.Matches(combinedWebSources, @"data-(action|change-action|input-action|enter-action|keydown-action)=[""']([^""']+)[""']"))
        {
            string attrKind = m.Groups[1].Value;
            string action = m.Groups[2].Value;
            string tableName = actionTableMap[attrKind];
            Assert(Regex.IsMatch(extractedTables[tableName], $@"['""]{Regex.Escape(action)}['""]\s*:"),
                $"Delegated {attrKind}='{action}' is not registered in {tableName} in Web/app.js.");
        }

        // 3. No legacy global window.* function shims or window._* mutable bags in Web ES modules
        foreach (var (relName, content) in jsFiles)
        {
            Assert(!Regex.IsMatch(content, @"\bwindow\.[_a-zA-Z0-9]+\s*=\s*[a-zA-Z0-9_]+;", RegexOptions.Multiline) &&
                   !content.Contains("window._", StringComparison.Ordinal),
                $"{relName} must not re-introduce legacy window.* shims or globals.");
            Assert(!content.Contains("eval(", StringComparison.Ordinal) &&
                   !content.Contains("new Function(", StringComparison.Ordinal),
                $"{relName} must not use dynamic eval/Function.");
            AssertJsBalanced(relName, content);
        }

        foreach (string extraJsRel in new[] { "Web/obs-overlay.js", "Web/sw.js", "docs/app.js", "docs/i18n.js", "docs/callback.js" })
        {
            string[] parts = extraJsRel.Split('/');
            string extraJsPath = Path.Combine(FindRepoRoot(), extraJsRel.Replace('/', Path.DirectorySeparatorChar));
            Assert(File.Exists(extraJsPath), $"Missing JS file '{extraJsRel}'.");
            AssertJsBalanced(extraJsRel, ReadRepoTextCached(parts));
        }

        Assert(html.Contains("id=\"btnWebQuickTools\"", StringComparison.Ordinal) &&
               html.Contains("id=\"webQuickToolsMenu\"", StringComparison.Ordinal) &&
               html.Contains("data-action=\"toggle-quick-tools\"", StringComparison.Ordinal) &&
               html.Contains("id=\"btnWebNightMode\"", StringComparison.Ordinal) &&
               html.Contains("id=\"btnWebStreamerPrivacy\"", StringComparison.Ordinal),
            "Web/index.html must expose the Quick Tools popover containing the header controls.");
    }

    private static void TestBlockHDesktopUiLocalizationAndDocs()
    {
        // 1. LanguageCatalog boundary normalization & ResolveOrDefault safety
        Assert(!LanguageCatalog.TryNormalize("default", out _), "LanguageCatalog must reject 'default' instead of matching 'de-DE'.");
        Assert(!LanguageCatalog.TryNormalize("debug", out _), "LanguageCatalog must reject 'debug'.");
        Assert(!LanguageCatalog.TryNormalize("est", out _), "LanguageCatalog must reject ISO-639-2 'est' instead of matching 'es-ES'.");
        Assert(!LanguageCatalog.TryNormalize("fry", out _), "LanguageCatalog must reject 'fry' instead of matching 'fr-FR'.");
        Assert(LanguageCatalog.TryNormalize("de", out string deNorm) && deNorm == "de-DE", $"Expected 'de' -> 'de-DE', got '{deNorm}'.");
        Assert(LanguageCatalog.TryNormalize("es_MX", out string esNorm) && esNorm == "es-ES", $"Expected 'es_MX' -> 'es-ES', got '{esNorm}'.");
        Assert(LanguageCatalog.ResolveOrDefault("not-a-locale") == "en-GB", "ResolveOrDefault must fall back to 'en-GB' on invalid tag.");
        Assert(LanguageCatalog.ResolveOrDefault(null) == "en-GB", "ResolveOrDefault must fall back to 'en-GB' on null.");

        // 2. Malformed/null language resilience across CultureInfo-using Localization formatters
        var journalSample = new JournalEntryItem
        {
            Timestamp = "12:00:00",
            EventType = "FSDJump",
            SummaryKey = "fssCount",
            SummaryArguments = new object?[] { 12L },
            Summary = "12 bodies"
        };
        _ = JournalTranslations.Summary(journalSample, "not-a-culture");
        _ = OperationsTranslations.Expiry(DateTimeOffset.UtcNow, "invalid-locale");
        _ = SpanshTranslations.Present(new SpanshSystemDataState(SpanshSystemDataStatus.Ready, null, false), "invalid-locale");
        Assert(AlertTranslations.GetName("non-existent-alert", "invalid-locale") == "non-existent-alert",
            "AlertTranslations.GetName must return alertId fallback for unknown alert/locale without throwing.");

        // 3. ExplorationTranslations: Earthlike body, SupermassiveBlackHole, Wolf-Rayet subtypes, and decimal Eccentricity
        var sgrA = new ExplorationBodyItem
        {
            BodyName = "Sagittarius A*",
            StarType = "SupermassiveBlackHole",
            Eccentricity = 0.042
        };
        var sgrAView = ExplorationTranslations.Present(sgrA, "invalid-locale");
        Assert(sgrAView.Orbital.Contains("0.042", StringComparison.Ordinal),
            $"Expected decimal Eccentricity '0.042', got Orbital='{sgrAView.Orbital}'.");
        string blackHoleLabel = ExplorationTranslations.ForLanguage("en-GB")["blackHole"];
        Assert(sgrAView.Interest.Contains(blackHoleLabel, StringComparison.Ordinal),
            $"Expected SupermassiveBlackHole to be labeled '{blackHoleLabel}', got '{sgrAView.Interest}'.");

        var elw = new ExplorationBodyItem { BodyName = "Sol 3", PlanetClass = "Earthlike body" };
        var elwView = ExplorationTranslations.Present(elw, "en-GB");
        string elwLabel = ExplorationTranslations.ForLanguage("en-GB")["earthLike"];
        Assert(elwView.Interest.Contains(elwLabel, StringComparison.Ordinal),
            $"Expected 'Earthlike body' to match '{elwLabel}', got '{elwView.Interest}'.");

        var wnStar = new ExplorationBodyItem { BodyName = "WR Test", StarType = "WN" };
        var wnView = ExplorationTranslations.Present(wnStar, "en-GB");
        string wrLabel = ExplorationTranslations.ForLanguage("en-GB")["wolfRayet"];
        Assert(wnView.Interest.Contains(wrLabel, StringComparison.Ordinal),
            $"Expected StarType 'WN' to match '{wrLabel}', got '{wnView.Interest}'.");

        // 4. MainWindow.ParseGlobalHotkey supports Ctrl+Alt+O distinct from Ctrl+Alt+V, lowercase F-keys, and rejects modifierless/unknown keys
        var (_, vkOverlay) = HUDnopy.MainWindow.ParseGlobalHotkey("Ctrl+Alt+O");
        var (modsPtt, vkPtt) = HUDnopy.MainWindow.ParseGlobalHotkey("Ctrl+Alt+V");
        var (_, vkLowerF13) = HUDnopy.MainWindow.ParseGlobalHotkey("f13");
        var (modsBareV, vkBareV) = HUDnopy.MainWindow.ParseGlobalHotkey("V");
        var (modsTypo, vkTypo) = HUDnopy.MainWindow.ParseGlobalHotkey("ctlr+V");
        var (_, vkSignedF) = HUDnopy.MainWindow.ParseGlobalHotkey("F+1");
        Assert(vkOverlay == 0x4F && vkPtt == 0x56 && vkOverlay != vkPtt,
            $"Expected Ctrl+Alt+O -> 0x4F and Ctrl+Alt+V -> 0x56, got 0x{vkOverlay:X} and 0x{vkPtt:X}.");
        Assert(vkLowerF13 == 0x7C && (modsBareV, vkBareV) == (modsPtt, vkPtt) && (modsTypo, vkTypo) == (modsPtt, vkPtt) && vkSignedF == vkPtt,
            "ParseGlobalHotkey must accept lowercase F13 and fall back to default Ctrl+Alt+V on modifierless/typo/F+1 specs.");

        // 5. Static contracts: docs/callback.html, CI/release workflows, installer & MainWindow safe tree walk
        string repoRoot = FindRepoRoot();

        string callbackHtml = ReadRepoTextCached("docs", "callback.html");
        string callbackJs = ReadRepoTextCached("docs", "callback.js");
        Assert(callbackHtml.Contains("Content-Security-Policy", StringComparison.Ordinal) &&
               callbackHtml.Contains("<script src=\"callback.js\"></script>", StringComparison.Ordinal) &&
               callbackJs.Contains(@"^([1-9]\d{3,4})\.([A-Za-z0-9_-]{24,128})$", StringComparison.Ordinal) &&
               callbackJs.Contains("window.self !== window.top", StringComparison.Ordinal) &&
               callbackJs.Contains("hasOwnProperty.call(i18n", StringComparison.Ordinal) &&
               callbackJs.Contains("error_description", StringComparison.Ordinal),
            "docs/callback.html + callback.js must enforce CSP, anti-framing, strict state format, prototype guard, and allowlisted OAuth parameters.");

        string ciYml = ReadRepoTextCached(".github", "workflows", "ci.yml");
        string relYml = ReadRepoTextCached(".github", "workflows", "release.yml");
        Assert(ciYml.Contains("Web/sw.js", StringComparison.Ordinal) &&
               relYml.Contains("Web/sw.js", StringComparison.Ordinal),
            "Both ci.yml and release.yml must verify Web/sw.js JS syntax.");

        string desktopCsproj = ReadRepoTextCached("HUDnopy.Desktop", "HUDnopy.Desktop.csproj");
        string programCs = ReadRepoTextCached("HUDnopy.Desktop", "Program.cs");
        Assert(!File.Exists(Path.Combine(repoRoot, "installer", "HUDnopy.iss")) &&
               desktopCsproj.Contains("Velopack", StringComparison.Ordinal) &&
               desktopCsproj.Contains("<StartupObject>HUDnopy.Program</StartupObject>", StringComparison.Ordinal) &&
               programCs.Contains("VelopackApp.Build().Run()", StringComparison.Ordinal) &&
               relYml.Contains("vpk pack", StringComparison.Ordinal) &&
               relYml.Contains("HUDnopyApp-win-Setup.exe", StringComparison.Ordinal),
            "Velopack packaging contracts must replace installer/HUDnopy.iss with VelopackApp.Build().Run() and vpk pack in release.yml.");

        var wpfXamlFiles = LoadWpfXamlFiles();
        Assert(wpfXamlFiles.First(f => f.RelativeName == "MainWindow.xaml").Content.Contains("x:Name=\"ViewConfigHost\"", StringComparison.Ordinal),
            "MainWindow.xaml must host lazy-loaded SettingsView via ViewConfigHost.");
        string[] dynamicBrushes =
        [
            "HudAccentBrush", "HudSecondaryBrush", "HudAccentDimBrush", "HudBorderBrush", "HudGlowBrush",
            "HudOkBrush", "HudDangerBrush", "HudBgBrush", "HudPanelBrush", "HudPanelAltBrush", "HudTextBrush", "HudMutedBrush"
        ];
        foreach (var (relName, content) in wpfXamlFiles)
        {
            foreach (string brushName in dynamicBrushes)
            {
                Assert(!content.Contains($"{{StaticResource {brushName}}}", StringComparison.Ordinal),
                    $"{relName} must use DynamicResource for {brushName}.");
            }
        }

        string desktopRoot = Path.Combine(repoRoot, "HUDnopy.Desktop");
        string detailCs = File.ReadAllText(Path.Combine(desktopRoot, "UI", "MainWindow", "MainWindow.DetailInspector.cs"));
        Assert(detailCs.Contains("GetParentSafe(", StringComparison.Ordinal) &&
               detailCs.Contains("LogicalTreeHelper.GetParent", StringComparison.Ordinal),
            "MainWindow.DetailInspector.cs must handle ContentElement nodes safely before VisualTreeHelper.GetParent.");

        // 6. Block 7 Desktop WPF contracts: OperationsValueConverter virtualized sentinels, read-only cert check,
        //    SecretInputBox masking, GridMarket DockPanel/column index, and touch ScrollViewer PanningMode.
        var opsConv = new HUDnopy.UI.Converters.OperationsValueConverter("en-GB", HUDnopy.Localization.OperationsValue.CargoState);
        foreach (object? sentinel in new object?[]
        {
            null,
            System.Windows.DependencyProperty.UnsetValue,
            System.Windows.Data.BindingOperations.DisconnectedSource,
            System.Windows.Data.CollectionView.NewItemPlaceholder
        })
        {
            object converted = opsConv.Convert(sentinel!, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture);
            Assert(converted is string s && s == "", $"OperationsValueConverter must return empty string for virtualized sentinel, got '{converted}'.");
        }

        string certFile = WebHttpsCertificate.GetResolvedCertificatePathForTest();
        bool certExistedBefore = File.Exists(certFile);
        DateTime certWriteBefore = certExistedBefore ? File.GetLastWriteTimeUtc(certFile) : DateTime.MinValue;
        using (var probeCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating()) { }
        Assert(File.Exists(certFile) == certExistedBefore &&
               (!certExistedBefore || File.GetLastWriteTimeUtc(certFile) == certWriteBefore),
            "WebHttpsCertificate.TryLoadExistingWithoutRegenerating must not mutate existing web-certificate.dat.");
        string certBackup = certFile + ".b10_bak";
        WebHttpsCertificate.DisposeCachedCertificate();
        if (certExistedBefore)
            File.Move(certFile, certBackup, overwrite: true);
        try
        {
            using var missingProbeCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
            Assert(missingProbeCert is null && !File.Exists(certFile),
                "WebHttpsCertificate.TryLoadExistingWithoutRegenerating must return null and never create a missing web-certificate.dat.");

            // v1.1.0 B5: Verify freshly generated local HTTPS certificate uses ECDSA P-256 (RFC 5480) + SKI.
            var freshCert = WebHttpsCertificate.LoadOrCreate([IPAddress.Loopback]);
            Assert(freshCert.HasPrivateKey, "Fresh ECDSA P-256 certificate must carry a private key.");
            using (var pubEcdsa = freshCert.GetECDsaPublicKey())
            {
                Assert(pubEcdsa is not null && pubEcdsa.KeySize == 256,
                    $"Expected ECDSA P-256 public key (256-bit), got {(pubEcdsa is null ? "null" : $"{pubEcdsa.KeySize}-bit")}.");
                string? curveOid = pubEcdsa!.ExportParameters(includePrivateParameters: false).Curve.Oid?.Value;
                Assert(string.Equals(curveOid, "1.2.840.10045.3.1.7", StringComparison.Ordinal),
                    $"Expected NIST P-256 / secp256r1 curve OID 1.2.840.10045.3.1.7, got '{curveOid}'.");
            }
            using (var pubRsa = freshCert.GetRSAPublicKey())
                Assert(pubRsa is null, "Fresh WebHttpsCertificate must not use RSA.");
            Assert(string.Equals(freshCert.SignatureAlgorithm.Value, "1.2.840.10045.4.3.2", StringComparison.Ordinal),
                $"Expected ecdsa-with-SHA256 signature OID 1.2.840.10045.4.3.2, got '{freshCert.SignatureAlgorithm.Value}'.");
            var kuExt = freshCert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
            Assert(kuExt is not null && kuExt.KeyUsages == X509KeyUsageFlags.DigitalSignature,
                $"Expected RFC 5480 DigitalSignature-only KeyUsage for ECDSA leaf cert, got '{kuExt?.KeyUsages}'.");
            var ekuExt = freshCert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
            Assert(ekuExt is not null && ekuExt.EnhancedKeyUsages.Cast<Oid>().Any(static o => o.Value == "1.3.6.1.5.5.7.3.1"),
                "Expected Server Authentication EKU (1.3.6.1.5.5.7.3.1) on ECDSA P-256 certificate.");
            var skiExt = freshCert.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault();
            Assert(skiExt is not null && !string.IsNullOrWhiteSpace(skiExt.SubjectKeyIdentifier),
                "Expected non-empty SubjectKeyIdentifier extension on ECDSA P-256 certificate.");

            using (var reloadedPublic = WebHttpsCertificate.TryLoadExistingWithoutRegenerating())
            {
                Assert(reloadedPublic is not null && !reloadedPublic.HasPrivateKey,
                    "TryLoadExistingWithoutRegenerating must return a public-only certificate.");
                using var reloadedEcdsa = reloadedPublic!.GetECDsaPublicKey();
                Assert(reloadedEcdsa is not null && reloadedEcdsa.KeySize == 256,
                    "Reloaded public-only certificate must expose ECDSA P-256 key.");
            }
        }
        finally
        {
            WebHttpsCertificate.DisposeCachedCertificate();
            try { if (File.Exists(certFile)) File.Delete(certFile); } catch { }
            if (certExistedBefore && File.Exists(certBackup))
                File.Move(certBackup, certFile, overwrite: true);
        }

        string settingsXaml = wpfXamlFiles.First(f => f.RelativeName == "UI/Views/SettingsView.xaml").Content;
        foreach (string secretName in new[] { "TxtEdsmApiKey", "TxtInaraApiKey", "TxtDiscordWebhookUrl", "TxtAiGeminiApiKey", "TxtAiOpenAiApiKey" })
        {
            Assert(settingsXaml.Contains($"<local:SecretInputBox x:Name=\"{secretName}\"", StringComparison.Ordinal),
                $"SettingsView.xaml must use masked SecretInputBox for '{secretName}'.");
        }
        Assert(settingsXaml.Contains("x:Name=\"SldDesktopFontScale\"", StringComparison.Ordinal) &&
               settingsXaml.Contains("Minimum=\"50\"", StringComparison.Ordinal),
            "SettingsView.xaml SldDesktopFontScale must align with 50..200% zoom range.");

        string inventoryXaml = wpfXamlFiles.First(f => f.RelativeName == "UI/Views/InventoryView.xaml").Content;
        Assert(inventoryXaml.Contains("x:Name=\"InvMarketDeckTabs\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"GridMarket\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"GridQuickFlips\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("BtnPlotSpanshTrade", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"GridSpanshTrade\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"ArdentMarketCard\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"GridArdentMarket\"", StringComparison.Ordinal),
            "InventoryView.xaml must organize market panels inside InvMarketDeckTabs.");

        string locCsText = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Localization.cs");
        Assert(locCsText.Contains("SetColumn(ViewInventory.GridMarket, 10, OperationsValue.MarketFlags);", StringComparison.Ordinal),
            "MainWindow.Localization.cs must bind OperationsValue.MarketFlags to GridMarket column index 10.");

        string mainXaml = wpfXamlFiles.First(f => f.RelativeName == "MainWindow.xaml").Content;
        string navXaml = wpfXamlFiles.First(f => f.RelativeName == "UI/Views/NavigationView.xaml").Content;
        string actXaml = wpfXamlFiles.First(f => f.RelativeName == "UI/Views/ActivityView.xaml").Content;
        Assert(mainXaml.Contains("x:Name=\"ViewDashboard\"", StringComparison.Ordinal) &&
               mainXaml.Contains("x:Name=\"ViewCockpit\"", StringComparison.Ordinal) &&
               mainXaml.Contains("x:Name=\"ViewOperations\"", StringComparison.Ordinal) &&
               mainXaml.Contains("PanningMode=\"Both\"", StringComparison.Ordinal) &&
               navXaml.Contains("x:Name=\"NavigationScrollViewer\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" PanningMode=\"VerticalOnly\"", StringComparison.Ordinal) &&
               inventoryXaml.Contains("x:Name=\"InventoryScrollViewer\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" PanningMode=\"VerticalOnly\"", StringComparison.Ordinal) &&
               actXaml.Contains("x:Name=\"ActivityScrollViewer\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" PanningMode=\"VerticalOnly\"", StringComparison.Ordinal) &&
               settingsXaml.Contains("x:Name=\"SettingsScrollViewer\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" PanningMode=\"VerticalOnly\"", StringComparison.Ordinal),
            "All primary Desktop WPF ScrollViewers must enable touch PanningMode and Auto scrollbar visibility.");
    }

    private static void TestCoreArchitectureIsolation()
    {
        var coreAsm = typeof(ApplicationServices).Assembly;
        Assert(string.Equals(coreAsm.GetName().Name, "HUDnopy.Core", StringComparison.Ordinal),
            $"Expected core assembly 'HUDnopy.Core', got '{coreAsm.GetName().Name}'.");

        var forbiddenDesktopAssemblies = new[]
        {
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase",
            "System.Windows.Forms",
            "System.Drawing",
            "System.Drawing.Common"
        };

        var coreRefs = coreAsm.GetReferencedAssemblies()
            .Select(static a => a.Name ?? "")
            .ToArray();

        foreach (string forbidden in forbiddenDesktopAssemblies)
        {
            Assert(!coreRefs.Any(r => string.Equals(r, forbidden, StringComparison.OrdinalIgnoreCase)),
                $"HUDnopy.Core must stay free of desktop UI framework reference '{forbidden}'.");
        }

        // Verify Directory.Build.props version parity between HUDnopy.Core and Desktop HUDnopy
        var desktopAsm = typeof(HUDnopy.App).Assembly;
        string? desktopInfo = desktopAsm
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        string expectedDesktopVer = string.IsNullOrWhiteSpace(desktopInfo)
            ? "0.0.0"
            : (desktopInfo.IndexOf('+') is int plus && plus >= 0 ? desktopInfo[..plus] : desktopInfo).Trim();

        // Compare against the real Directory.Build.props <Version> instead of a hardcoded SDK-default sentinel
        // (the .NET SDK falls back to "1.0.0" when <Version> is missing, which collides with the real v1.0.0 release).
        string propsVersionForCore = (System.Xml.Linq.XDocument.Load(Path.Combine(FindRepoRoot(), "Directory.Build.props"))
            .Descendants("Version").FirstOrDefault()?.Value ?? "").Trim();
        Assert(!string.IsNullOrWhiteSpace(propsVersionForCore) &&
               !string.IsNullOrWhiteSpace(HttpClientHeaderDefaults.ProductVersion) &&
               HttpClientHeaderDefaults.ProductVersion != "0.0.0" &&
               string.Equals(HttpClientHeaderDefaults.ProductVersion, propsVersionForCore, StringComparison.Ordinal),
            $"HttpClientHeaderDefaults.ProductVersion must reflect Directory.Build.props version '{propsVersionForCore}', got '{HttpClientHeaderDefaults.ProductVersion}'.");
        Assert(string.Equals(HttpClientHeaderDefaults.ProductVersion, expectedDesktopVer, StringComparison.Ordinal),
            $"Version mismatch between HUDnopy.Core ('{HttpClientHeaderDefaults.ProductVersion}') and Desktop ('{expectedDesktopVer}').");

        var desktopRefs = desktopAsm.GetReferencedAssemblies()
            .Select(static a => a.Name ?? "")
            .ToArray();
        Assert(!desktopRefs.Any(r => string.Equals(r, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase)),
            "Desktop HUDnopy shell must stay free of System.Windows.Forms assembly references.");

        string fieldNotesJson = System.Text.Json.JsonSerializer.Serialize(
            new FieldNotesPersistenceDto
            {
                Notes = [new FieldNotePersistedItem { Id = "fn-1", StarSystem = "Sol", NoteText = "Beacon" }]
            },
            CoreJsonContext.Default.FieldNotesPersistenceDto);
        Assert(fieldNotesJson.Contains("\"starSystem\":\"Sol\"", StringComparison.Ordinal) &&
               fieldNotesJson.Contains("\"noteText\":\"Beacon\"", StringComparison.Ordinal),
            $"CoreJsonContext.FieldNotesPersistenceDto serialization mismatch: {fieldNotesJson}");

        using (var wavStream = new MemoryStream())
        {
            using (var wavWriter = new BinaryWriter(wavStream, System.Text.Encoding.UTF8, leaveOpen: true))
                AudioPlaybackHelper.WritePcm16WavHeader(wavWriter, 16000, 320);
            byte[] wavHeader = wavStream.ToArray();
            Assert(wavHeader.Length == 44 &&
                   wavHeader[0] == 'R' && wavHeader[1] == 'I' && wavHeader[2] == 'F' && wavHeader[3] == 'F' &&
                   wavHeader[8] == 'W' && wavHeader[9] == 'A' && wavHeader[10] == 'V' && wavHeader[11] == 'E' &&
                   BitConverter.ToInt32(wavHeader, 4) == 36 + 320 &&
                   BitConverter.ToInt32(wavHeader, 40) == 320,
                "AudioPlaybackHelper.WritePcm16WavHeader must produce a valid 44-byte RIFF/WAVE header.");
        }

        // Verify Web HUD favicon is embedded directly in HUDnopy.Core without WPF Application.GetResourceStream
        using (var icoStream = coreAsm.GetManifestResourceStream("HUDnopy.HUDnopy.ico"))
        {
            Assert(icoStream is not null, "HUDnopy.Core must embed HUDnopy.HUDnopy.ico for headless /favicon.ico serving.");
            byte[] header = new byte[4];
            int read = icoStream!.Read(header, 0, 4);
            Assert(read == 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00,
                "Embedded HUDnopy.HUDnopy.ico stream must start with a valid ICO header.");
        }

        // Verify IHudThemeApplier & IScreenCaptureProvider ports decouple Core from WPF/WinForms
        using var tempScope = new TempTestDir("arch");
        string tempDir = tempScope.Path;
        {
            var themeApplier = new RecordingThemeApplier();
            var cfgSvc = new ConfigService(Path.Combine(tempDir, "config.json"), themeApplier);
            cfgSvc.ApplyThemeToApplication();
            Assert(themeApplier.CallCount == 1 &&
                   string.Equals(themeApplier.AccentHex, cfgSvc.Current.ThemeAccentHex, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(themeApplier.SecondaryHex, cfgSvc.Current.ThemeSecondaryHex, StringComparison.OrdinalIgnoreCase),
                "ConfigService.ApplyThemeToApplication() must delegate to injected IHudThemeApplier.");

            byte[] stubJpeg = { 0xFF, 0xD8, 0xFF, 0xE0 };
            var captureStub = new StubScreenCaptureProvider(stubJpeg);
            var hub = new GameEventHub();
            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
            using var comm = new CommunitySyncService(cfgSvc, watcher, hub);
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService(autoStart: false);
            using var alerts = new AlertService(cfgSvc, watcher, hub);
            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfgSvc, piper);
            using var ai = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, comm, galnet, galStatus, speech, hub)
            {
                ScreenCaptureProvider = captureStub
            };

            byte[]? captured = ai.CapturePrimaryScreenJpeg(640, 75);
            Assert(captured is not null && captured.SequenceEqual(stubJpeg) &&
                   captureStub.LastMaxWidth == 640 && captureStub.LastJpegQuality == 75,
                "AiCopilotService.CapturePrimaryScreenJpeg() must delegate cleanly to IScreenCaptureProvider.");
        }
    }

    private static void TestBlock9LocalizationContractsInstallerAndDocsHardening()
    {
        // 1. LanguageCatalog.GetCulture caching & fallback + DictionaryTranslationCatalog.StripEscapedBraces
        Assert(LanguageCatalog.GetCulture("es-MX").Name == "es-ES" &&
               LanguageCatalog.GetCulture("invalid-locale").Name == "en-GB",
            "LanguageCatalog.GetCulture must normalize and return cached CultureInfo.");
        Assert(DictionaryTranslationCatalog.StripEscapedBraces("{{0}} -> {1}") == "0 -> {1}",
            "StripEscapedBraces must ignore escaped literal braces cleanly.");

        // 2. JournalTranslations.Summary safety on unknown SummaryKey, boxed int arg, and missing args
        string unknownSum = JournalTranslations.Summary(new JournalEntryItem
        {
            SummaryKey = "does_not_exist",
            Summary = "Safe Fallback"
        }, "en-GB");
        Assert(unknownSum == "Safe Fallback", $"Expected fallback summary on unknown SummaryKey, got '{unknownSum}'.");

        string intArgSum = JournalTranslations.Summary(new JournalEntryItem
        {
            SummaryKey = "fssCount",
            SummaryArguments = new object?[] { 42 },
            Summary = "42"
        }, "en-GB");
        Assert(intArgSum.Contains("42", StringComparison.Ordinal), $"Expected boxed int formatted safely in fssCount, got '{intArgSum}'.");

        string missingArgSum = JournalTranslations.Summary(new JournalEntryItem
        {
            SummaryKey = "fssCount",
            SummaryArguments = Array.Empty<object?>(),
            Summary = "missing fallback"
        }, "en-GB");
        Assert(missingArgSum == "missing fallback", $"Expected safe fallback when SummaryArguments short, got '{missingArgSum}'.");

        // 3. Single-instance Mutex + Velopack packaging & entry-point contracts
        string repoRoot = FindRepoRoot();
        string desktopCsproj = ReadRepoTextCached("HUDnopy.Desktop", "HUDnopy.Desktop.csproj");
        string programCs = ReadRepoTextCached("HUDnopy.Desktop", "Program.cs");
        string relYml = ReadRepoTextCached(".github", "workflows", "release.yml");
        int vpkHookIdx = programCs.IndexOf("VelopackApp.Build()", StringComparison.Ordinal);
        int appCtorIdx = programCs.IndexOf("new App()", StringComparison.Ordinal);
        Assert(HUDnopy.App.SingleInstanceMutexName.EndsWith("HUDnopy_8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108", StringComparison.Ordinal) &&
               !File.Exists(Path.Combine(repoRoot, "installer", "HUDnopy.iss")) &&
               desktopCsproj.Contains("Velopack", StringComparison.Ordinal) &&
               vpkHookIdx >= 0 && appCtorIdx > vpkHookIdx &&
               relYml.Contains("vpk download github", StringComparison.Ordinal) &&
               relYml.Contains("--packId HUDnopyApp", StringComparison.Ordinal) &&
               relYml.Contains("releases.win.json", StringComparison.Ordinal) &&
               relYml.Contains("HUDnopyApp-win-Setup.exe", StringComparison.Ordinal),
            "Velopack packaging must invoke VelopackApp.Build() before new App() and produce delta feeds in release.yml.");

        // 4. Docs OAuth callback & README/Wiki factual parity
        string docsIndex = ReadRepoTextCached("docs", "index.html");
        string docsJs = ReadRepoTextCached("docs", "app.js");
        string callbackJs = ReadRepoTextCached("docs", "callback.js");
        Assert(docsIndex.Contains("Content-Security-Policy", StringComparison.Ordinal) &&
               !docsIndex.Contains("'unsafe-inline'", StringComparison.Ordinal) &&
               !Regex.IsMatch(docsIndex, @"\bstyle\s*=", RegexOptions.IgnoreCase) &&
               docsIndex.Contains("summary_large_image", StringComparison.Ordinal) &&
               docsIndex.Contains("og-preview.png", StringComparison.Ordinal) &&
               File.Exists(Path.Combine(repoRoot, "docs", "og-preview.png")) &&
               docsJs.Contains("prefers-reduced-motion", StringComparison.Ordinal) &&
               callbackJs.Contains("history.replaceState", StringComparison.Ordinal),
            "docs/ site must enforce strict CSP without unsafe-inline or inline style attributes, ship og-preview.png with summary_large_image, reduced-motion pause, and query history scrubbing.");

        string readme = ReadRepoTextCached("README.md");
        string wikiIntegrations = ReadRepoTextCached("wiki", "Frontier-cAPI-and-Integrations.md");
        string wikiArch = ReadRepoTextCached("wiki", "Architecture-and-Testing.md");
        Assert(!wikiIntegrations.Contains("../docs/callback.html", StringComparison.Ordinal),
            "wiki/Frontier-cAPI-and-Integrations.md must not use broken ../docs/callback.html relative link.");
        Assert(readme.Contains("hudnopy-shell-v2", StringComparison.Ordinal) &&
               !readme.Contains("hudnopy-shell-v1", StringComparison.Ordinal) &&
               !readme.Contains("hudnopy-shell-v0.6.0", StringComparison.Ordinal) &&
               wikiArch.Contains("hudnopy-shell-v2", StringComparison.Ordinal) &&
               !wikiArch.Contains("hudnopy-shell-v1", StringComparison.Ordinal) &&
               !wikiArch.Contains("UseWindowsForms", StringComparison.Ordinal),
            "README.md and wiki/Architecture-and-Testing.md must reflect hudnopy-shell-v2 and zero WinForms.");

        // 5. Release version parity across Directory.Build.props, SettingsView.xaml, installer, docs, and single active .github/releases note
        var propsDoc = XDocument.Load(Path.Combine(repoRoot, "Directory.Build.props"));
        string? propsVersion = propsDoc.Descendants("Version").FirstOrDefault()?.Value.Trim();
        Assert(!string.IsNullOrWhiteSpace(propsVersion), "Directory.Build.props must declare <Version>.");
        string settingsViewXaml = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", "SettingsView.xaml");
        string legacyReleasesDir = Path.Combine(repoRoot, "docs", "releases");
        string releasesDir = Path.Combine(repoRoot, ".github", "releases");
        string notesPath = Path.Combine(releasesDir, $"v{propsVersion}.md");
        string[] releaseFiles = Directory.Exists(releasesDir) ? Directory.GetFiles(releasesDir, "*.md") : Array.Empty<string>();
        Assert(!Directory.Exists(legacyReleasesDir) &&
               docsIndex.Contains($"\"softwareVersion\": \"{propsVersion}\"", StringComparison.Ordinal) &&
               settingsViewXaml.Contains($"x:Name=\"TxtAboutVersion\" Text=\"v{propsVersion}\"", StringComparison.Ordinal) &&
               File.Exists(notesPath) &&
               releaseFiles.Length == 1,
            $"Release version parity mismatch or stale release notes across Directory.Build.props ({propsVersion}), SettingsView.xaml, docs/index.html, and {notesPath} (count={releaseFiles.Length}).");

        // 6. Block 9 localization resilience & v0.8.0 speech previews
        var nullNanBody = new ExplorationBodyItem
        {
            BodyName = "Corrupt Body",
            StarType = null!,
            PlanetClass = null!,
            TerraformState = null!,
            RadiusMeters = double.NaN,
            SurfaceGravity = double.PositiveInfinity,
            SurfaceTemperatureKelvin = double.NegativeInfinity,
            Eccentricity = double.NaN,
            AxialTilt = double.NaN,
            SurfacePressure = double.PositiveInfinity,
            Materials = null!,
            AtmosphereComposition = null!,
            Composition = null!,
            Anomalies = null!
        };
        var nullNanView = ExplorationTranslations.Present(nullNanBody, "en-GB");
        Assert(nullNanView.Radius == "---" && nullNanView.Gravity == "---" && nullNanView.Temperature == "---" &&
               !nullNanView.Orbital.Contains("NaN", StringComparison.Ordinal) && !nullNanView.Orbital.Contains("∞", StringComparison.Ordinal),
            "ExplorationTranslations.Present must handle null collections/strings and non-finite numbers cleanly.");

        string nullArgsSummary = JournalTranslations.Summary(new JournalEntryItem
        {
            SummaryKey = "fssCount",
            SummaryArguments = null!,
            Summary = "Safe NullArgs Fallback"
        }, "en-GB");
        Assert(nullArgsSummary == "Safe NullArgs Fallback",
            $"JournalTranslations.Summary must fall back safely when SummaryArguments is null (got '{nullArgsSummary}').");

        var groupedProfile = ProfileTranslations.Present(new ProfileValueItem
        {
            CategoryKey = "Statistics",
            Name = "Total Credits",
            Value = "1,234.56",
            IsNumber = true
        }, "es-ES");
        Assert(!groupedProfile.Value.Contains("1,234,56", StringComparison.Ordinal) &&
               groupedProfile.Value.Contains(",56", StringComparison.Ordinal),
            $"ProfileTranslations.Present must preserve thousand separators when formatting in es-ES (got '{groupedProfile.Value}').");

        Assert(ActivityAlertTranslations.Format("en-GB", "nonExistentKey") == "nonExistentKey",
            "ActivityAlertTranslations.Format must degrade gracefully on unknown keys.");
        string badCoreSpeech = AlertSpeechTranslations.FormatAlert(
            new AlertNotification("n1", "fuel-low", "Low Fuel", "Safe fallback", AlertSeverity.Warning, DateTimeOffset.UtcNow)
            {
                Localization = new AlertLocalization("fuelLow", "a", "b", "not-a-number", 0)
            },
            "en-GB");
        Assert(!string.IsNullOrWhiteSpace(badCoreSpeech),
            "AlertSpeechTranslations.FormatAlert must not throw on non-numeric CoreAlert arguments.");

        var previewCfg = new AppConfig();
        foreach (string alertId in new[]
        {
            "exploration-anomaly", "hge-candidate", "exobio-radius-reentry", "pip-advisor",
            "target-massacre", "target-known-pilot", "plugin-alert", "bgs-watchlist-change",
            "outfitting-match", "rebuy-risk", "bulk-sales-tax", "ship-integrity-wear"
        })
        {
            var def = new AlertDefinition(alertId, "GenericTitle", "GenericDesc");
            string spoken = AlertSpeechTranslations.FormatPreview(def, previewCfg, "en-GB");
            Assert(spoken != "GenericTitle. GenericDesc" && !string.IsNullOrWhiteSpace(spoken),
                $"AlertSpeechTranslations.FormatPreview must return a dedicated speech sample for '{alertId}' (got '{spoken}').");
        }

        // 7. Block 9 docs/i18n.js alert-count parity contracts
        int alertCount = AlertDefinitions.ForLanguage("en-GB").Count;
        string docsI18n = ReadRepoTextCached("docs", "i18n.js");
        Assert(docsIndex.Contains($"{alertCount} Alerts", StringComparison.Ordinal) &&
               !docsIndex.Contains("69 Alerts", StringComparison.Ordinal) &&
               !docsIndex.Contains("69 native alerts", StringComparison.Ordinal),
            $"docs/index.html must report {alertCount} alerts rather than stale 69 alerts.");

        var expectedI18nAlerts = new (string Lang, string Phrase)[]
        {
            ("en", $"{alertCount} Alerts"),
            ("es", $"{alertCount} Alertas"),
            ("fr", $"{alertCount} Alertes"),
            ("de", $"{alertCount} Alarme"),
            ("ru", $"{alertCount} оповещение"),
            ("pt", $"{alertCount} Alertas")
        };
        foreach (var (lang, phrase) in expectedI18nAlerts)
        {
            var blockMatch = Regex.Match(docsI18n, $@"\b{lang}:\s*\{{(.*?)\n  \}},?", RegexOptions.Singleline);
            Assert(blockMatch.Success &&
                   blockMatch.Groups[1].Value.Contains(phrase, StringComparison.Ordinal) &&
                   !Regex.IsMatch(blockMatch.Groups[1].Value, @"\b(69|79|80)\s+(?:native\s+)?(?:Alerts|Alertas|Alertes|Alarme|оповещений|alertas|alerta|Alarmen)\b", RegexOptions.IgnoreCase),
                $"docs/i18n.js section '{lang}' must list '{phrase}' without stale 69/79/80 alert counts.");
        }

        // Alert sound library parity: every alert ID & target profile ID resolves cleanly
        string soundLibPath = Path.Combine(repoRoot, "HUDnopy.Core", "Audio", "alert-sound-library.json");
        using (var soundDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(soundLibPath, Encoding.UTF8)))
        {
            var profilesEl = soundDoc.RootElement.GetProperty("profiles");
            var soundProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in profilesEl.EnumerateArray())
                soundProfileIds.Add(p.GetProperty("id").GetString() ?? "");

            var autoProfile = profilesEl.EnumerateArray().First(p => string.Equals(p.GetProperty("id").GetString(), "Auto", StringComparison.OrdinalIgnoreCase));
            var autoRulesEl = autoProfile.GetProperty("automaticRules");
            var allAlertIds = AlertDefinitions.ForLanguage("en-GB").Select(static a => a.Id).ToHashSet(StringComparer.Ordinal);
            var mappedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in autoRulesEl.EnumerateObject())
            {
                Assert(allAlertIds.Contains(prop.Name), $"alert-sound-library.json Auto.automaticRules contains unknown alert ID '{prop.Name}'.");
                string targetProfile = prop.Value.GetString() ?? "";
                Assert(soundProfileIds.Contains(targetProfile) && !string.Equals(targetProfile, "Auto", StringComparison.OrdinalIgnoreCase),
                    $"alert-sound-library.json Auto rule '{prop.Name}' points to invalid target profile '{targetProfile}'.");
                mappedIds.Add(prop.Name);
            }
            Assert(mappedIds.SetEquals(allAlertIds),
                $"alert-sound-library.json Auto.automaticRules must cover all {allAlertIds.Count} AlertDefinitions (mapped {mappedIds.Count}).");
        }

        // CarrierTranslations normalization parity for short/regional/unknown language tags
        foreach (string carrierLang in new[] { "en", "es-MX", "zz-ZZ", "" })
        {
            var carrierDisp = CarrierTranslations.Present(null, carrierLang);
            Assert(!string.IsNullOrWhiteSpace(carrierDisp.Title),
                $"CarrierTranslations.Present must normalize language '{carrierLang}' without throwing.");
        }

        // 8. Block 10 Web JS runtime translation key references & comma-decimal culture parity smoke-check
        var jsSectionMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nav"] = "navigation",
            ["flight"] = "flight",
            ["dashboard"] = "dashboard",
            ["input"] = "input",
            ["deck"] = "deck",
            ["operations"] = "operations",
            ["spansh"] = "spansh",
            ["settings"] = "settings",
            ["carrier"] = "carrier"
        };
        var enSectionsB10 = LoadLanguageSections("en-GB");
        foreach (var (relName, jsContent) in LoadWebHudJsFiles())
        {
            foreach (Match m in Regex.Matches(jsContent, @"\bstate\.(nav|flight|dashboard|input|deck|operations|spansh|settings|carrier)Translations\??\.([A-Za-z0-9_]+)"))
            {
                string targetSec = jsSectionMap[m.Groups[1].Value];
                string targetKey = m.Groups[2].Value;
                Assert(enSectionsB10.TryGetValue(targetSec, out var secDict) &&
                       (secDict.ContainsKey(targetKey) || secDict.Keys.Any(k => k.StartsWith(targetKey + ".", StringComparison.Ordinal))),
                    $"{relName} references missing runtime key state.{m.Groups[1].Value}Translations.{targetKey} (expected {targetSec}.{targetKey} in en-GB.json).");
            }
        }

        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
            var esProfile = ProfileTranslations.Present(new ProfileValueItem
            {
                CategoryKey = "Statistics",
                Name = "Total Credits",
                Value = "9,876.50",
                IsNumber = true
            }, "en-GB");
            Assert(esProfile.Value.Contains(".50", StringComparison.Ordinal),
                $"ProfileTranslations.Present with en-GB target must not corrupt digits under es-ES CurrentCulture (got '{esProfile.Value}').");
            var routeParsed = RouteFeederService.ParseRouteText("\"System\",\"Dist\"\n\"Sol\",\"1,234.56\"");
            Assert(routeParsed.Count == 1 && Math.Abs(routeParsed[0].DistanceLy - 1234.56) < 0.01,
                "RouteFeederService.ParseRouteText must parse invariant/dot distances accurately under es-ES CurrentCulture.");
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }

        // 9. Anti-mojibake contract across Core, Desktop, Web, and Tests sources
        string[] mojibakeSequences =
        [
            "\u00E2\u20AC",
            "\u00C2\u00B7",
            "\u00E2\u0161",
            "\u00E2\u0153",
            "\u00C3\u2014",
            "\u00E2\u2020",
            "\u00F0\u0178"
        ];
        string[] scanRoots = ["HUDnopy.Core", "HUDnopy.Desktop", "Web", "HUDnopy.Tests"];
        var mojibakeHits = new List<string>();
        foreach (string rootRel in scanRoots)
        {
            string rootAbs = Path.Combine(repoRoot, rootRel);
            foreach (string filePath in Directory.EnumerateFiles(rootAbs, "*.*", SearchOption.AllDirectories))
            {
                if (filePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    filePath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                string ext = Path.GetExtension(filePath);
                if (ext is not (".cs" or ".xaml" or ".js" or ".html" or ".css" or ".json"))
                    continue;
                string text = File.ReadAllText(filePath, Encoding.UTF8);
                if (mojibakeSequences.Any(seq => text.Contains(seq, StringComparison.Ordinal)))
                    mojibakeHits.Add(Path.GetRelativePath(repoRoot, filePath));
            }
        }
        Assert(mojibakeHits.Count == 0,
            $"UTF-8 mojibake sequence(s) detected in: {string.Join(", ", mojibakeHits.Take(10))}");

        string renderExpJs = ReadRepoTextCached("Web", "js", "render-exploration.js");
        string opsImmJs = ReadRepoTextCached("Web", "js", "ops-immersion.js");
        Assert(renderExpJs.Contains("calcSingle(rem)", StringComparison.Ordinal) &&
               !renderExpJs.Contains("const step = calcSingle(maxPerJump)", StringComparison.Ordinal) &&
               opsImmJs.Contains("Discovery Card failed", StringComparison.Ordinal),
            "Web Jump Sandbox must use remaining tank fuel (calcSingle(rem)) and generateWebDiscoveryCard must surface error toasts.");

        // 10. Block 12 Localization resilience & Wiki documentation-only contracts
        var badSpanshState = new SpanshSystemDataState(
            SpanshSystemDataStatus.Ready,
            new SpanshSystemSnapshot
            {
                Name = "Test",
                BodyCount = 1,
                StationCount = 1,
                FetchedAtUtc = DateTimeOffset.UtcNow,
                Bodies = [new SpanshBodySummary("A 1", "Planet", double.NaN, true)],
                Stations = [new SpanshStationSummary("Orbital", "Coriolis", "A 1", double.PositiveInfinity, "Faction")]
            },
            IsStale: false);
        var badSpanshDisp = SpanshTranslations.Present(badSpanshState, "en-GB");
        Assert(badSpanshDisp.Bodies[0].ArrivalDistance == "—" && badSpanshDisp.Stations[0].ArrivalDistance == "—",
            "SpanshTranslations.Present must render '—' for NaN/Infinity DistanceToArrival.");

        Assert(OperationsTranslations.BackpackType(new BackpackItem { Type = null! }, "en-GB") == "",
            "OperationsTranslations.BackpackType must return empty string safely when Type is null.");

        string badActivitySpeech = AlertSpeechTranslations.FormatAlert(
            new AlertNotification("n2", "jump-arrival", "Arrival", "Safe", AlertSeverity.Information, DateTimeOffset.UtcNow)
            {
                Localization = new ActivityAlertLocalization("expiryWarningTitle", ["Mission X"], "expiryRemaining", [new AlertRemainingTime(TimeSpan.FromMinutes(90))])
            },
            "en-GB");
        Assert(!string.IsNullOrWhiteSpace(badActivitySpeech),
            "AlertSpeechTranslations.FormatAlert must format ActivityAlertLocalization cleanly via SafeFormat.");

        string wikiRootDir = Path.Combine(repoRoot, "wiki");
        var wikiFiles = Directory.GetFiles(wikiRootDir, "*.md");
        var wikiNames = wikiFiles.Select(f => Path.GetFileNameWithoutExtension(f)!).ToHashSet(StringComparer.Ordinal);
        foreach (string wikiFile in wikiFiles)
        {
            string wikiText = File.ReadAllText(wikiFile, Encoding.UTF8);
            string wikiName = Path.GetFileName(wikiFile);
            Assert(!wikiText.Contains("## Highlights in v", StringComparison.OrdinalIgnoreCase) &&
                   !wikiText.Contains("## What's New", StringComparison.OrdinalIgnoreCase) &&
                   !wikiText.Contains("## Release Notes", StringComparison.OrdinalIgnoreCase) &&
                   !wikiText.Contains("Current Version:", StringComparison.OrdinalIgnoreCase),
                $"Wiki page '{wikiName}' must focus exclusively on feature documentation without embedded release notes.");

            foreach (Match linkMatch in Regex.Matches(wikiText, @"\]\(([A-Za-z0-9_-]+)\.md(?:#[^)]*)?\)"))
            {
                string target = linkMatch.Groups[1].Value;
                Assert(wikiNames.Contains(target),
                    $"Wiki page '{wikiName}' contains broken internal link to '{target}.md'.");
            }
        }

        // 11. Block 12 second-pass re-audit contracts (no double %%, NaN guard, JSON-LD, localStorage isolation, retry cleanup)
        foreach (string lang in LanguageCatalog.Languages)
        {
            foreach (var def in AlertDefinitions.ForLanguage(lang))
            {
                string spoken = AlertSpeechTranslations.FormatPreview(def, previewCfg, lang);
                Assert(!string.IsNullOrWhiteSpace(spoken) && !spoken.Contains("%%", StringComparison.Ordinal),
                    $"AlertSpeechTranslations.FormatPreview('{def.Id}', '{lang}') must be non-empty and free of '%%' (got '{spoken}').");
            }
        }
        var nanGravCfg = new AppConfig { HighGravityThresholdG = double.NaN };
        string nanGravPreview = AlertSpeechTranslations.FormatPreview(
            new AlertDefinition("high-gravity", "High G", "Desc"), nanGravCfg, "en-GB");
        Assert(!nanGravPreview.Contains("NaN", StringComparison.OrdinalIgnoreCase),
            $"AlertSpeechTranslations.FormatPreview('high-gravity') must guard NaN HighGravityThresholdG (got '{nanGravPreview}').");

        string alertTelemetryRulesCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Alerts", "AlertService.TelemetryRules.cs");
        int shipIntegrityArgIdx = alertTelemetryRulesCs.IndexOf("\"shipIntegrityWearBody\",", StringComparison.Ordinal);
        Assert(shipIntegrityArgIdx > 0, "Could not locate shipIntegrityWearBody call in AlertService.TelemetryRules.cs.");
        string shipIntegrityArgsSlice = alertTelemetryRulesCs.Substring(shipIntegrityArgIdx, Math.Min(320, alertTelemetryRulesCs.Length - shipIntegrityArgIdx));
        Assert(!shipIntegrityArgsSlice.Contains("EstimatedIntegrityPercent:0}%", StringComparison.Ordinal) &&
               !shipIntegrityArgsSlice.Contains("EffectiveHullResistancePercent:0}%", StringComparison.Ordinal),
            "AlertService.TelemetryRules.cs must pass numeric values without '%' to shipIntegrityWearBody.");

        Match jsonLdMatch = Regex.Match(docsIndex, @"<script type=""application/ld\+json"">(?<body>.*?)</script>", RegexOptions.Singleline);
        Assert(jsonLdMatch.Success &&
               jsonLdMatch.Groups["body"].Value.Contains("2D Orrery & 3D Route Projector", StringComparison.Ordinal) &&
               !jsonLdMatch.Groups["body"].Value.Contains("&amp;", StringComparison.Ordinal),
            "docs/index.html JSON-LD block must use raw '&' instead of HTML entity '&amp;'.");

        Assert(Regex.IsMatch(docsJs, @"try\s*\{\s*saved\s*=\s*localStorage\.getItem\('hudnopy_lang'\)\s*\|\|\s*'';\s*\}\s*catch"),
            "docs/app.js must isolate localStorage.getItem('hudnopy_lang') inside its own try/catch.");

        string testDoublesCs = ReadRepoTextCached("HUDnopy.Tests", "Suites", "TestDoubles.cs");
        Assert(!testDoublesCs.Contains("catch when (attempt < 3)", StringComparison.Ordinal),
            "TestDoubles.cs must dispose retry resources unconditionally on final failed attempt.");

        // 12. Block 12 pass-3 fixes: docs simulator bugs & i18n, CI/CD fail-fast tool install, .gitignore & wiki Whisper.net parity (B12-P3.1 .. B12-P3.4)
        Assert(docsJs.Contains("const wasNight = currentTheme === 'night';", StringComparison.Ordinal) &&
               docsJs.Contains("else if (wasNight) setStatusText(dict.simNightOff", StringComparison.Ordinal) &&
               docsJs.Contains("dict.simResumeAutoRotate", StringComparison.Ordinal) &&
               docsJs.Contains("dict.simPauseAutoRotate", StringComparison.Ordinal) &&
               !docsJs.Contains("'v1.0.1", StringComparison.Ordinal),
            "B12-P3.1a: docs/app.js must check wasNight before setHudTheme, localize pause/resume labels, and drop stale v1.0.1 fallback.");

        foreach (string lang in new[] { "en", "es", "fr", "de", "ru", "pt" })
        {
            var blockMatch = Regex.Match(docsI18n, $@"\b{lang}:\s*\{{(.*?)\n  \}},?", RegexOptions.Singleline);
            Assert(blockMatch.Success &&
                   blockMatch.Groups[1].Value.Contains("simPauseAutoRotate:", StringComparison.Ordinal) &&
                   blockMatch.Groups[1].Value.Contains("simResumeAutoRotate:", StringComparison.Ordinal),
                $"B12-P3.1b: docs/i18n.js section '{lang}' must define simPauseAutoRotate and simResumeAutoRotate.");
        }

        string ciYml = ReadRepoTextCached(".github", "workflows", "ci.yml");
        int vpkInstallIdx = relYml.IndexOf("dotnet tool install -g vpk", StringComparison.Ordinal);
        int vpkPrefTrueIdx = relYml.IndexOf("$PSNativeCommandUseErrorActionPreference = $true", Math.Max(0, vpkInstallIdx - 320), StringComparison.Ordinal);
        int vpkDownloadIdx = relYml.IndexOf("vpk download github", StringComparison.Ordinal);
        int vpkPrefFalseIdx = relYml.IndexOf("$PSNativeCommandUseErrorActionPreference = $false", Math.Max(0, vpkInstallIdx), StringComparison.Ordinal);
        Assert(vpkInstallIdx > 0 &&
               vpkPrefTrueIdx >= 0 && vpkPrefTrueIdx < vpkInstallIdx &&
               vpkPrefFalseIdx > vpkInstallIdx && vpkPrefFalseIdx < vpkDownloadIdx &&
               !relYml.Contains("83 Automated CI Suites", StringComparison.Ordinal) &&
               ciYml.Contains("$PSNativeCommandUseErrorActionPreference = $true", StringComparison.Ordinal) &&
               ciYml.Contains("Get-Command dotnet-coverage -ErrorAction SilentlyContinue", StringComparison.Ordinal),
            "B12-P3.2: release.yml must fail fast on vpk install (not suppress exit code) and not report stale 83 suites; ci.yml must guard dotnet-coverage install.");

        string gitignore = ReadRepoTextCached(".gitignore");
        Assert(gitignore.Contains("velopack-out/", StringComparison.Ordinal) &&
               !gitignore.Contains("installer/Output/", StringComparison.Ordinal),
            "B12-P3.3: .gitignore must ignore velopack-out/ instead of legacy installer/Output/.");

        string wikiCovas = ReadRepoTextCached("wiki", "COVAS-AI-and-Voice.md");
        Assert(wikiCovas.Contains("Whisper.net", StringComparison.Ordinal) &&
               wikiCovas.Contains("ggml-small-q5_1.bin", StringComparison.Ordinal) &&
               !wikiCovas.Contains("whisper-server.exe", StringComparison.Ordinal),
            "B12-P3.4: wiki/COVAS-AI-and-Voice.md must document in-process Whisper.net and small-q5_1 model without legacy whisper-server.exe.");

        // 13. Phase 1 Viewport-Fit & MFD Deck Sub-Tabs (Desktop WPF + Web HUD parity)
        string appXaml = ReadRepoTextCached("HUDnopy.Desktop", "App.xaml");
        Assert(appXaml.Contains("x:Key=\"HudDeckTabControlStyle\"", StringComparison.Ordinal) &&
               appXaml.Contains("x:Key=\"HudDeckTabItemStyle\"", StringComparison.Ordinal) &&
               appXaml.Contains("x:Key=\"HudDeckBadgeBorderStyle\"", StringComparison.Ordinal) &&
               appXaml.Contains("<Setter Property=\"MinHeight\" Value=\"38\" />", StringComparison.Ordinal),
            "App.xaml must define HudDeckTabControlStyle, HudDeckTabItemStyle (MinHeight=38), and HudDeckBadgeBorderStyle.");

        string mainXamlP1 = ReadRepoTextCached("HUDnopy.Desktop", "MainWindow.xaml");
        Assert(mainXamlP1.Contains("x:Name=\"FlightResourcesDeckTabs\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabFlightTactical\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabFlightChecklist\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabFlightIntegrityRescue\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"CombatDeckTabs\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabCombatFactions\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabCombatWatchlist\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabCombatAxGcz\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabCombatSlfSecurity\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("x:Name=\"TabCombatPostMortemCqc\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("Tag=\"420|fill\"", StringComparison.Ordinal),
            "MainWindow.xaml must define FlightResourcesDeckTabs (3 tabs), CombatDeckTabs (5 tabs), and viewport-fill split grid.");

        string webHtmlP1 = ReadRepoTextCached("Web", "index.html");
        string webCssP1 = ReadRepoTextCached("Web", "styles.css");
        Assert(webHtmlP1.Contains("<body class=\"viewport-fit\">", StringComparison.Ordinal) &&
               webHtmlP1.Contains("rel=\"modulepreload\" href=\"/js/subtabs.js\"", StringComparison.Ordinal) &&
               Regex.Matches(webHtmlP1, @"data-subtab-group=""flight-resources""\s+data-subtab=""[^""]+""").Count == 3 &&
               Regex.Matches(webHtmlP1, @"data-subtab-group=""combat""\s+data-subtab=""[^""]+""").Count == 5 &&
               !Regex.IsMatch(webHtmlP1, @"\bon[a-z]+\s*=", RegexOptions.IgnoreCase) &&
               webCssP1.Contains(".hud-subtab-btn", StringComparison.Ordinal) &&
               webCssP1.Contains("min-height: 38px;", StringComparison.Ordinal) &&
               webCssP1.Contains("@media (min-width: 960px) and (min-height: 640px)", StringComparison.Ordinal),
            "Web HUD must enable viewport-fit, preload /js/subtabs.js, define 3 flight-resources + 5 combat sub-tabs with touch sizing and strict CSP.");

        // 14. Phase 2 Navigation Viewport-Fit & MFD Deck Sub-Tabs (Desktop WPF + Web HUD parity)
        string navXamlP2 = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", "NavigationView.xaml");
        var navDeckSpecs = new (string DesktopName, string WebGroup, int ExpectedCount)[]
        {
            ("NavSystemDeckTabs", "nav-system", 3),
            ("NavRouteDeckTabs", "nav-route", 4),
            ("NavExplorationDeckTabs", "nav-exploration", 4),
            ("NavSurfaceDeckTabs", "nav-surface", 3),
            ("NavCarrierDeckTabs", "nav-carrier", 4),
            ("NavSpanshDeckTabs", "nav-spansh", 2)
        };
        var navXdocP2 = XDocument.Parse(navXamlP2);
        XNamespace xNsP2 = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var (desktopName, webGroup, expectedCount) in navDeckSpecs)
        {
            var tc = navXdocP2.Descendants().FirstOrDefault(e => e.Name.LocalName == "TabControl" && e.Attribute(xNsP2 + "Name")?.Value == desktopName);
            Assert(tc is not null && tc.Elements().Count(e => e.Name.LocalName == "TabItem") == expectedCount,
                $"NavigationView.xaml must define TabControl '{desktopName}' with exactly {expectedCount} TabItems.");
            int webCount = Regex.Matches(webHtmlP1, $@"data-subtab-group=""{Regex.Escape(webGroup)}""\s+data-subtab=""[^""]+""").Count;
            Assert(webCount == expectedCount,
                $"Web/index.html must define sub-tab group '{webGroup}' with exactly {expectedCount} buttons (found {webCount}).");
        }
        Match tabNavBlock = Regex.Match(webHtmlP1, @"<section id=""tab-nav""[\s\S]*?</section>");
        Assert(tabNavBlock.Success && Regex.Matches(tabNavBlock.Value, @"module-section vp-locked").Count == 6,
            "Web/index.html #tab-nav must mark all 6 module sections as vp-locked.");

        // 15. Phase 3 Inventory Viewport-Fit & MFD Deck Sub-Tabs (Desktop WPF + Web HUD parity)
        string invXamlP3 = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", "InventoryView.xaml");
        var invDeckSpecs = new (string DesktopName, string WebGroup, int ExpectedCount)[]
        {
            ("InvCargoDeckTabs", "inv-cargo", 3),
            ("InvMaterialsDeckTabs", "inv-materials", 3),
            ("InvEngineersDeckTabs", "inv-engineers", 3),
            ("InvMarketDeckTabs", "inv-market", 4),
            ("InvOutfittingDeckTabs", "inv-outfitting", 3),
            ("InvShipyardDeckTabs", "inv-shipyard", 2)
        };
        var invXdocP3 = XDocument.Parse(invXamlP3);
        foreach (var (desktopName, webGroup, expectedCount) in invDeckSpecs)
        {
            var tc = invXdocP3.Descendants().FirstOrDefault(e => e.Name.LocalName == "TabControl" && e.Attribute(xNsP2 + "Name")?.Value == desktopName);
            Assert(tc is not null && tc.Elements().Count(e => e.Name.LocalName == "TabItem") == expectedCount,
                $"InventoryView.xaml must define TabControl '{desktopName}' with exactly {expectedCount} TabItems.");
            int webCount = Regex.Matches(webHtmlP1, $@"data-subtab-group=""{Regex.Escape(webGroup)}""\s+data-subtab=""[^""]+""").Count;
            Assert(webCount == expectedCount,
                $"Web/index.html must define sub-tab group '{webGroup}' with exactly {expectedCount} buttons (found {webCount}).");
        }
        Match tabInvBlock = Regex.Match(webHtmlP1, @"<section id=""tab-inventory""[\s\S]*?</section>");
        Assert(tabInvBlock.Success && Regex.Matches(tabInvBlock.Value, @"module-section vp-locked").Count == 7,
            "Web/index.html #tab-inventory must mark all 7 module sections as vp-locked.");

        // 16. Phase 4 Operations, Activity & Controls Viewport-Fit & MFD Deck Sub-Tabs
        string opsXamlP4 = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", "OperationsView.xaml");
        var opsXdocP4 = XDocument.Parse(opsXamlP4);
        var opsDeckSpecs = new (string DesktopName, string WebGroup, int ExpectedCount)[]
        {
            ("OpsMissionsDeckTabs", "ops-missions", 2),
            ("OpsPassengersDeckTabs", "ops-passengers", 2),
            ("OpsMiningDeckTabs", "ops-mining", 3),
            ("OpsColonisationDeckTabs", "ops-colonisation", 2)
        };
        foreach (var (desktopName, webGroup, expectedCount) in opsDeckSpecs)
        {
            var tc = opsXdocP4.Descendants().FirstOrDefault(e => e.Name.LocalName == "TabControl" && e.Attribute(xNsP2 + "Name")?.Value == desktopName);
            Assert(tc is not null && tc.Elements().Count(e => e.Name.LocalName == "TabItem") == expectedCount,
                $"OperationsView.xaml must define TabControl '{desktopName}' with exactly {expectedCount} TabItems.");
            int webCount = Regex.Matches(webHtmlP1, $@"data-subtab-group=""{Regex.Escape(webGroup)}""\s+data-subtab=""[^""]+""").Count;
            Assert(webCount == expectedCount,
                $"Web/index.html must define sub-tab group '{webGroup}' with exactly {expectedCount} buttons (found {webCount}).");
        }
        Match tabOpsBlock = Regex.Match(webHtmlP1, @"<section id=""tab-operations""[\s\S]*?</section>");
        Assert(tabOpsBlock.Success && Regex.Matches(tabOpsBlock.Value, @"module-section vp-locked").Count == 4,
            "Web/index.html #tab-operations must mark all 4 module sections as vp-locked.");

        string actXamlP4 = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Views", "ActivityView.xaml");
        var actXdocP4 = XDocument.Parse(actXamlP4);
        var actDeckSpecs = new (string DesktopName, string WebGroup, int ExpectedCount)[]
        {
            ("ActAiDeckTabs", "act-ai", 4),
            ("ActRadioDeckTabs", "act-radio", 2),
            ("ActLogbookDeckTabs", "act-logbook", 2),
            ("ActJournalDeckTabs", "act-journal", 2),
            ("ActProfileDeckTabs", "act-profile", 2)
        };
        foreach (var (desktopName, webGroup, expectedCount) in actDeckSpecs)
        {
            var tc = actXdocP4.Descendants().FirstOrDefault(e => e.Name.LocalName == "TabControl" && e.Attribute(xNsP2 + "Name")?.Value == desktopName);
            Assert(tc is not null && tc.Elements().Count(e => e.Name.LocalName == "TabItem") == expectedCount,
                $"ActivityView.xaml must define TabControl '{desktopName}' with exactly {expectedCount} TabItems.");
            int webCount = Regex.Matches(webHtmlP1, $@"data-subtab-group=""{Regex.Escape(webGroup)}""\s+data-subtab=""[^""]+""").Count;
            Assert(webCount == expectedCount,
                $"Web/index.html must define sub-tab group '{webGroup}' with exactly {expectedCount} buttons (found {webCount}).");
        }
        Match tabActBlock = Regex.Match(webHtmlP1, @"<section id=""tab-activity""[\s\S]*?</section>");
        Assert(tabActBlock.Success && Regex.Matches(tabActBlock.Value, @"module-section vp-locked").Count == 7,
            "Web/index.html #tab-activity must mark all 7 module sections as vp-locked.");

        var mainXdocP4 = XDocument.Parse(mainXamlP1);
        var controlsTc = mainXdocP4.Descendants().FirstOrDefault(e => e.Name.LocalName == "TabControl" && e.Attribute(xNsP2 + "Name")?.Value == "ControlsDeckTabs");
        Assert(controlsTc is not null && controlsTc.Elements().Count(e => e.Name.LocalName == "TabItem") == 2,
            "MainWindow.xaml must define TabControl 'ControlsDeckTabs' with exactly 2 TabItems.");
        Assert(Regex.Matches(webHtmlP1, @"data-subtab-group=""controls-deck""\s+data-subtab=""[^""]+""").Count == 3,
            "Web/index.html must define sub-tab group 'controls-deck' with exactly 3 buttons.");

        // 17. Phase 5 Viewport-Fit & MFD Deck Sub-Tabs Holistic Invariants
        int totalDesktopTabControls = 0;
        int totalDesktopTabItems = 0;
        foreach (var xdocP5 in new[] { XDocument.Parse(mainXamlP1), navXdocP2, invXdocP3, opsXdocP4, actXdocP4 })
        {
            foreach (var tc in xdocP5.Descendants().Where(e => e.Name.LocalName == "TabControl" && (e.Attribute("Style")?.Value?.Contains("HudDeckTabControlStyle", StringComparison.Ordinal) == true)))
            {
                totalDesktopTabControls++;
                totalDesktopTabItems += tc.Elements().Count(e => e.Name.LocalName == "TabItem");
            }
        }
        Assert(totalDesktopTabControls == 24 && totalDesktopTabItems == 69,
            $"Desktop WPF must define 24 HudDeckTabControlStyle TabControls and 69 TabItems (found {totalDesktopTabControls} / {totalDesktopTabItems}).");

        var webBtnsP5 = Regex.Matches(webHtmlP1, @"data-subtab-group=""([^""]+)""\s+data-subtab=""([^""]+)""")
            .Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")
            .ToArray();
        var webPanelsP5 = Regex.Matches(webHtmlP1, @"data-subtab-group=""([^""]+)""\s+data-subtab-panel=""([^""]+)""")
            .Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")
            .ToArray();
        Assert(webBtnsP5.Length == 70 && webPanelsP5.Length == 70 && webBtnsP5.ToHashSet(StringComparer.Ordinal).SetEquals(webPanelsP5),
            $"Web/index.html must have exact 1:1 parity for all 70 sub-tab buttons and panels (found {webBtnsP5.Length} buttons, {webPanelsP5.Length} panels).");

        var webBadgesP5 = Regex.Matches(webHtmlP1, @"data-subtab-badge=""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        string webJsAllP5 = ReadRepoTextCached("Web", "app.js") + "\n" +
            string.Join("\n", Directory.EnumerateFiles(Path.Combine(FindRepoRoot(), "Web", "js"), "*.js")
                .Select(p => ReadRepoTextCached("Web", "js", Path.GetFileName(p))));
        var jsSetBadgesP5 = Regex.Matches(webJsAllP5, @"setSubTabBadge\(\s*'([^']+)'\s*,\s*'([^']+)'")
            .Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")
            .ToHashSet(StringComparer.Ordinal);
        var deadBadgesP5 = webBadgesP5.Except(jsSetBadgesP5, StringComparer.Ordinal).ToArray();
        Assert(webBadgesP5.Count == 62 && deadBadgesP5.Length == 0,
            $"All 62 Web data-subtab-badge elements must be driven by setSubTabBadge in JS (dead: [{string.Join(", ", deadBadgesP5)}]).");

        var modSectionsP5 = Regex.Matches(webHtmlP1, @"<div[^>]*class=""([^""]*module-section[^""]*)""[^>]*data-section-key=""([^""]+)""");
        var unlockedSectionsP5 = modSectionsP5
            .Where(m => !m.Groups[1].Value.Contains("vp-locked", StringComparison.Ordinal))
            .Select(m => m.Groups[2].Value)
            .ToArray();
        Assert(modSectionsP5.Count == 30 && unlockedSectionsP5.Length == 1 && unlockedSectionsP5[0] == "summary",
            $"All 29 non-dashboard Web .module-section panels must be vp-locked (total={modSectionsP5.Count}, unlocked=[{string.Join(", ", unlockedSectionsP5)}]).");

        string subtabsJsP5 = ReadRepoTextCached("Web", "js", "subtabs.js");
        Assert(!Regex.IsMatch(subtabsJsP5, @"^\s*import\s", RegexOptions.Multiline) &&
               subtabsJsP5.Contains("!b.hidden", StringComparison.Ordinal) &&
               subtabsJsP5.Contains("ArrowLeft", StringComparison.Ordinal) &&
               subtabsJsP5.Contains("ArrowRight", StringComparison.Ordinal) &&
               subtabsJsP5.Contains("Home", StringComparison.Ordinal) &&
               subtabsJsP5.Contains("End", StringComparison.Ordinal),
            "Web/js/subtabs.js must stay zero-import, guard hidden buttons, and support WAI-ARIA Arrow/Home/End navigation.");

        Assert(appXaml.Contains("<Trigger Property=\"IsKeyboardFocused\" Value=\"True\">", StringComparison.Ordinal) &&
               webCssP1.Contains(".hud-subtab-btn:focus-visible", StringComparison.Ordinal) &&
               webCssP1.Contains("overflow-x: auto;", StringComparison.Ordinal) &&
               webCssP1.Contains("body.night-red-shift .hud-subtab-btn.active", StringComparison.Ordinal),
            "Phase 5 keyboard focus, Red Shift contrast, and mobile horizontal sub-tab strip styles must be present.");

        // 18. Bloque A Audit Regression Contracts (Web HUD CSS/JS + Desktop WPF UI)
        Assert(webCssP1.Contains("body.viewport-fit .tab-view.active > .grid-dashboard > .module-section.active.vp-locked", StringComparison.Ordinal) &&
               webCssP1.Contains("grid-template-rows: minmax(0, 1fr);", StringComparison.Ordinal) &&
               webCssP1.Contains(".vp-split-2 > :not(.vp-scroll)", StringComparison.Ordinal) &&
               webCssP1.Contains(".hud-subtab-panel.active:not(.vp-scroll)", StringComparison.Ordinal),
            "Bloque A: Web/styles.css must preserve display:flex on .vp-locked sections, stretch .vp-split-2 rows, and never clobber .vp-scroll overflow.");

        string detailPopupJs = ReadRepoTextCached("Web", "js", "detail-popup.js");
        string obsOverlayJs = ReadRepoTextCached("Web", "obs-overlay.js");
        Assert(subtabsJsP5.Contains("if (cur.hidden) return 0;", StringComparison.Ordinal) &&
               detailPopupJs.Contains("selectSubTab('act-ai', 'chat');", StringComparison.Ordinal) &&
               obsOverlayJs.Contains("_pollInFlight", StringComparison.Ordinal),
            "Bloque A: subtabs.js hidden-ancestor badge guard, detail-popup COVAS sub-tab focus, and obs-overlay _pollInFlight guard must be present.");

        string mainWinCs = ReadRepoTextCached("HUDnopy.Desktop", "MainWindow.xaml.cs");
        string integrationsCs = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Integrations.cs");
        Assert(!appXaml.Contains("x:Name=\"hoverOverlay\" Background=\"#FFFFFF\"", StringComparison.Ordinal) &&
               mainXamlP1.Contains("PreviewKeyDown=\"PopupQuickTools_PreviewKeyDown\"", StringComparison.Ordinal) &&
               mainWinCs.Contains("OnDeckTabControlSelectionChanged", StringComparison.Ordinal) &&
               Regex.Matches(integrationsCs, @"when \(!AppDiagnosticsLogger\.IsCorruptedStateException\(ex\)\)").Count >= 3,
            "Bloque A: App.xaml hover overlay must be theme-aware, PopupQuickTools must handle Escape/F11, TabControls must scale fonts on selection, and RunUi/RunUiAsync/ObserveBackgroundTask must filter corrupted-state exceptions.");

        // 19. Pass-2 Audit Regression Contracts (Red Shift CSS vars, OBS visibility abort, Quick Tools Escape focus)
        string webAppJs = ReadRepoTextCached("Web", "app.js");
        Assert(!webHtmlP1.Contains("background:#0A0E14", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#080A0E", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#0D080A", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#070A0F", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#080B10", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#090D14", StringComparison.OrdinalIgnoreCase) &&
               !webHtmlP1.Contains("background:#141920", StringComparison.OrdinalIgnoreCase) &&
               !Regex.IsMatch(webCssP1, @"\.web-ai-chat-log\s*\{[^}]*background\s*:\s*#080A0E", RegexOptions.IgnoreCase) &&
               obsOverlayJs.Contains("_abortedByVisibility", StringComparison.Ordinal) &&
               webAppJs.Contains("document.getElementById('btnWebQuickTools')?.focus();", StringComparison.Ordinal),
            "Pass-2: Web HUD panels/inputs/canvases must use theme variables for Red Shift, obs-overlay.js must track _abortedByVisibility, and Escape must restore focus to btnWebQuickTools.");
    }
}
