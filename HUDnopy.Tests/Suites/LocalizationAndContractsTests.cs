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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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

    private static IReadOnlyList<(string RelativeName, string Content)> LoadWebHudJsFiles()
    {
        string webDir = Path.Combine(FindRepoRoot(), "Web");
        var list = new List<(string RelativeName, string Content)>
        {
            ("Web/app.js", File.ReadAllText(Path.Combine(webDir, "app.js"), Encoding.UTF8))
        };
        foreach (string moduleFile in WebServerService.JsModuleFiles)
        {
            string modulePath = Path.Combine(webDir, "js", moduleFile);
            Assert(File.Exists(modulePath), $"Missing Web ES module: Web/js/{moduleFile}");
            list.Add(($"Web/js/{moduleFile}", File.ReadAllText(modulePath, Encoding.UTF8)));
        }
        return list;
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

        string html = File.ReadAllText(htmlPath);
        string css = File.ReadAllText(cssPath);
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
        string repo = FindRepoRoot();
        string webHtml = File.ReadAllText(Path.Combine(repo, "Web", "index.html"));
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

    private static IEnumerable<(string RelativeName, string Content)> LoadWpfXamlFiles()
    {
        string desktopRoot = Path.Combine(FindRepoRoot(), "HUDnopy.Desktop");
        yield return ("App.xaml", File.ReadAllText(Path.Combine(desktopRoot, "App.xaml"), Encoding.UTF8));
        yield return ("MainWindow.xaml", File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"), Encoding.UTF8));

        string viewsDir = Path.Combine(desktopRoot, "UI", "Views");
        if (Directory.Exists(viewsDir))
        {
            foreach (string path in Directory.GetFiles(viewsDir, "*.xaml").OrderBy(p => p, StringComparer.Ordinal))
                yield return ($"UI/Views/{Path.GetFileName(path)}", File.ReadAllText(path, Encoding.UTF8));
        }

        string themesDir = Path.Combine(desktopRoot, "UI", "Themes");
        if (Directory.Exists(themesDir))
        {
            foreach (string path in Directory.GetFiles(themesDir, "*.xaml").OrderBy(p => p, StringComparer.Ordinal))
                yield return ($"UI/Themes/{Path.GetFileName(path)}", File.ReadAllText(path, Encoding.UTF8));
        }
    }

    private static void TestWpfXamlContracts()
    {
        string desktopRoot = Path.Combine(FindRepoRoot(), "HUDnopy.Desktop");
        string locCsPath = Path.Combine(desktopRoot, "UI", "MainWindow", "MainWindow.Localization.cs");
        string enJsonPath = Path.Combine(GetLanguagesDirectory(), "en-GB.json");

        var xamlFiles = LoadWpfXamlFiles().ToList();
        string locCsText = File.ReadAllText(locCsPath, Encoding.UTF8);
        var xdocs = xamlFiles.Select(f => (f.RelativeName, Doc: XDocument.Parse(f.Content))).ToList();

        // 1. Never allow IsEditable="True" on custom-templated WPF ComboBox controls (AGENTS.md rule #5)
        foreach (var (relName, content) in xamlFiles)
        {
            Assert(!Regex.IsMatch(content, @"IsEditable\s*=\s*""True""", RegexOptions.IgnoreCase),
                $"{relName} must never set IsEditable=\"True\" on custom-templated ComboBox controls.");
        }

        // 2. Collect all valid localization keys from en-GB.json
        var allUiKeys = new HashSet<string>(StringComparer.Ordinal);
        using (var enDoc = JsonDocument.Parse(File.ReadAllText(enJsonPath, Encoding.UTF8)))
        {
            foreach (var section in enDoc.RootElement.EnumerateObject())
            {
                if (section.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in section.Value.EnumerateObject())
                        allUiKeys.Add(prop.Name);
                }
            }
        }

        // 3. Every local:UiText.Key="..." and local:UiText.TooltipKey="..." across MainWindow and extracted views must exist in en-GB.json
        foreach (var (relName, content) in xamlFiles)
        {
            foreach (Match m in Regex.Matches(content, @"local:UiText\.(?:Key|TooltipKey)=""([^""]+)"""))
            {
                string key = m.Groups[1].Value;
                Assert(allUiKeys.Contains(key), $"{relName} references missing UiText key/tooltip: '{key}'.");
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

        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace localNs = "clr-namespace:HUDnopy";
        foreach (var (_, xdoc) in xdocs)
        {
            foreach (var dg in xdoc.Descendants().Where(static e => e.Name.LocalName == "DataGrid"))
            {
                string? name = dg.Attribute(xNs + "Name")?.Value;
                if (string.IsNullOrWhiteSpace(name) || !registeredGrids.Contains(name))
                    continue;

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
        string repoRoot = FindRepoRoot();
        string dependabotYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "dependabot.yml"), Encoding.UTF8);
        string releaseYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"), Encoding.UTF8);
        string ciYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "ci.yml"), Encoding.UTF8);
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
            }
            else if (c == '(') parenDepth++;
            else if (c == ')') parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth--;

            if (!char.IsWhiteSpace(c))
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '$')
                    lastWord = "";
                lastNonWs = c;
            }
        }
        Assert(braceDepth == 0, $"Unbalanced braces in {relName} (depth={braceDepth}).");
        Assert(parenDepth == 0, $"Unbalanced parentheses in {relName} (depth={parenDepth}).");
        Assert(bracketDepth == 0, $"Unbalanced brackets in {relName} (depth={bracketDepth}).");
    }

    private static void TestWebHudContracts()
    {
        string repoRoot = FindRepoRoot();
        string html = File.ReadAllText(Path.Combine(repoRoot, "Web", "index.html"), Encoding.UTF8);
        var jsFiles = LoadWebHudJsFiles();
        string appJs = jsFiles[0].Content;
        string combinedWebSources = html + "\n" + string.Join("\n", jsFiles.Select(f => f.Content));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(GetLanguagesDirectory(), "en-GB.json"), Encoding.UTF8));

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
            Assert(enDoc.RootElement.TryGetProperty(jsonSection, out var secObj) && secObj.TryGetProperty(key, out _),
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
    }

    private static Task TestBlockHDesktopUiLocalizationAndDocsAsync()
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

        string callbackHtml = File.ReadAllText(Path.Combine(repoRoot, "docs", "callback.html"));
        string callbackJs = File.ReadAllText(Path.Combine(repoRoot, "docs", "callback.js"));
        Assert(callbackHtml.Contains("Content-Security-Policy", StringComparison.Ordinal) &&
               callbackHtml.Contains("<script src=\"callback.js\"></script>", StringComparison.Ordinal) &&
               callbackJs.Contains(@"^([1-9]\d{3,4})\.([A-Za-z0-9_-]{24,128})$", StringComparison.Ordinal) &&
               callbackJs.Contains("window.self !== window.top", StringComparison.Ordinal) &&
               callbackJs.Contains("hasOwnProperty.call(i18n", StringComparison.Ordinal) &&
               callbackJs.Contains("error_description", StringComparison.Ordinal),
            "docs/callback.html + callback.js must enforce CSP, anti-framing, strict state format, prototype guard, and allowlisted OAuth parameters.");

        string ciYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "ci.yml"));
        string relYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        Assert(ciYml.Contains("Web/sw.js", StringComparison.Ordinal) &&
               relYml.Contains("Web/sw.js", StringComparison.Ordinal),
            "Both ci.yml and release.yml must verify Web/sw.js JS syntax.");

        string iss = File.ReadAllText(Path.Combine(repoRoot, "installer", "HUDnopy.iss"));
        Assert(iss.Contains("[UninstallDelete]", StringComparison.Ordinal) &&
               iss.Contains("[InstallDelete]", StringComparison.Ordinal) &&
               iss.Contains("AppMutex=", StringComparison.Ordinal),
            "installer/HUDnopy.iss must declare AppMutex, [InstallDelete], and [UninstallDelete].");

        var wpfXamlFiles = LoadWpfXamlFiles().ToList();
        Assert(wpfXamlFiles.First(f => f.RelativeName == "MainWindow.xaml").Content.Contains("x:Name=\"ViewConfigHost\"", StringComparison.Ordinal),
            "MainWindow.xaml must host lazy-loaded SettingsView via ViewConfigHost.");
        string[] dynamicBrushes = ["HudAccentBrush", "HudSecondaryBrush", "HudAccentDimBrush", "HudBorderBrush", "HudGlowBrush"];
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

        string certFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web-certificate.dat");
        bool certExistedBefore = File.Exists(certFile);
        DateTime certWriteBefore = certExistedBefore ? File.GetLastWriteTimeUtc(certFile) : DateTime.MinValue;
        using (var probeCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating()) { }
        Assert(File.Exists(certFile) == certExistedBefore &&
               (!certExistedBefore || File.GetLastWriteTimeUtc(certFile) == certWriteBefore),
            "WebHttpsCertificate.TryLoadExistingWithoutRegenerating must not create or mutate web-certificate.dat.");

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
        int idxTradeCard = inventoryXaml.IndexOf("BtnPlotSpanshTrade", StringComparison.Ordinal);
        int idxArdentCard = inventoryXaml.IndexOf("ArdentMarketCard", StringComparison.Ordinal);
        int idxGridMarket = inventoryXaml.IndexOf("x:Name=\"GridMarket\"", StringComparison.Ordinal);
        Assert(idxTradeCard > 0 && idxArdentCard > idxTradeCard && idxGridMarket > idxArdentCard,
            "InventoryView.xaml must place DockPanel.Dock='Bottom' market cards before GridMarket (LastChildFill).");

        string locCsText = File.ReadAllText(Path.Combine(desktopRoot, "UI", "MainWindow", "MainWindow.Localization.cs"));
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

        return Task.CompletedTask;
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

        Assert(!string.IsNullOrWhiteSpace(HttpClientHeaderDefaults.ProductVersion) &&
               HttpClientHeaderDefaults.ProductVersion != "0.0.0" &&
               HttpClientHeaderDefaults.ProductVersion != "1.0.0",
            $"HttpClientHeaderDefaults.ProductVersion must reflect Directory.Build.props version, got '{HttpClientHeaderDefaults.ProductVersion}'.");
        Assert(string.Equals(HttpClientHeaderDefaults.ProductVersion, expectedDesktopVer, StringComparison.Ordinal),
            $"Version mismatch between HUDnopy.Core ('{HttpClientHeaderDefaults.ProductVersion}') and Desktop ('{expectedDesktopVer}').");

        var desktopRefs = desktopAsm.GetReferencedAssemblies()
            .Select(static a => a.Name ?? "")
            .ToArray();
        Assert(!desktopRefs.Any(r => string.Equals(r, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase)),
            "Desktop HUDnopy shell must stay free of System.Windows.Forms assembly references.");

        string spectrumJson = System.Text.Json.JsonSerializer.Serialize(
            new SpectrumBroadcastDto("radio_spectrum", [10, 50, 100]),
            CoreJsonContext.Default.SpectrumBroadcastDto);
        Assert(string.Equals(spectrumJson, "{\"type\":\"radio_spectrum\",\"bands\":[10,50,100]}", StringComparison.Ordinal),
            $"CoreJsonContext.SpectrumBroadcastDto serialization mismatch: {spectrumJson}");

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
            using var galStatus = new GalaxyStatusService();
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

        // 3. Single-instance Mutex + Installer script hardening parity
        string repoRoot = FindRepoRoot();
        string iss = File.ReadAllText(Path.Combine(repoRoot, "installer", "HUDnopy.iss"));
        Assert(HUDnopy.App.SingleInstanceMutexName.EndsWith("HUDnopy_8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108", StringComparison.Ordinal) &&
               iss.Contains("AppMutex=HUDnopy_8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108", StringComparison.Ordinal) &&
               iss.Contains("MinVersion=10.0.14393", StringComparison.Ordinal) &&
               iss.Contains("VersionInfoVersion=", StringComparison.Ordinal) &&
               iss.Contains("WorkingDir: \"{app}\"", StringComparison.Ordinal) &&
               iss.Contains("CurUninstallStepChanged", StringComparison.Ordinal) &&
               !iss.Contains("unhandled_events.jsonl", StringComparison.Ordinal),
            "installer/HUDnopy.iss must match App single-instance mutex and include MinVersion, VersionInfoVersion, WorkingDir, [InstallDelete], and post-uninstall prompt.");

        // 4. Docs OAuth callback & README/Wiki factual parity
        string docsIndex = File.ReadAllText(Path.Combine(repoRoot, "docs", "index.html"));
        string docsJs = File.ReadAllText(Path.Combine(repoRoot, "docs", "app.js"));
        string callbackJs = File.ReadAllText(Path.Combine(repoRoot, "docs", "callback.js"));
        Assert(docsIndex.Contains("Content-Security-Policy", StringComparison.Ordinal) &&
               docsJs.Contains("prefers-reduced-motion", StringComparison.Ordinal) &&
               callbackJs.Contains("history.replaceState", StringComparison.Ordinal),
            "docs/ site must enforce CSP, reduced-motion pause, and query history scrubbing.");

        string readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
        string wikiIntegrations = File.ReadAllText(Path.Combine(repoRoot, "wiki", "Frontier-cAPI-and-Integrations.md"));
        string wikiArch = File.ReadAllText(Path.Combine(repoRoot, "wiki", "Architecture-and-Testing.md"));
        Assert(!wikiIntegrations.Contains("../docs/callback.html", StringComparison.Ordinal),
            "wiki/Frontier-cAPI-and-Integrations.md must not use broken ../docs/callback.html relative link.");
        Assert(readme.Contains("hudnopy-shell-v1", StringComparison.Ordinal) &&
               !readme.Contains("hudnopy-shell-v0.6.0", StringComparison.Ordinal) &&
               wikiArch.Contains("hudnopy-shell-v1", StringComparison.Ordinal) &&
               !wikiArch.Contains("UseWindowsForms", StringComparison.Ordinal),
            "README.md and wiki/Architecture-and-Testing.md must reflect hudnopy-shell-v1 and zero WinForms.");

        // 5. Release version parity across Directory.Build.props, installer, docs, and single active .github/releases note
        var propsDoc = XDocument.Load(Path.Combine(repoRoot, "Directory.Build.props"));
        string? propsVersion = propsDoc.Descendants("Version").FirstOrDefault()?.Value.Trim();
        Assert(!string.IsNullOrWhiteSpace(propsVersion), "Directory.Build.props must declare <Version>.");
        string legacyReleasesDir = Path.Combine(repoRoot, "docs", "releases");
        string releasesDir = Path.Combine(repoRoot, ".github", "releases");
        string notesPath = Path.Combine(releasesDir, $"v{propsVersion}.md");
        string[] releaseFiles = Directory.Exists(releasesDir) ? Directory.GetFiles(releasesDir, "*.md") : Array.Empty<string>();
        Assert(!Directory.Exists(legacyReleasesDir) &&
               iss.Contains($"#define MyAppVersion \"{propsVersion}\"", StringComparison.Ordinal) &&
               docsIndex.Contains($"\"softwareVersion\": \"{propsVersion}\"", StringComparison.Ordinal) &&
               File.Exists(notesPath) &&
               releaseFiles.Length == 1,
            $"Release version parity mismatch or stale release notes across Directory.Build.props ({propsVersion}), installer/HUDnopy.iss, docs/index.html, and {notesPath} (count={releaseFiles.Length}).");
    }
}
