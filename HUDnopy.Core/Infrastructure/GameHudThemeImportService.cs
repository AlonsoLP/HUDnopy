// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/GameHudThemeImportService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Imports cockpit HUD colors from Elite Dangerous GraphicsConfigurationOverride.xml
//              or EDHM UI theme files and maps them to HUDnopy Accent/Secondary HEX colors.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace HUDnopy.Services;

/// <summary>
/// Reads Elite Dangerous HUD color matrices (GraphicsConfigurationOverride.xml) or EDHM UI themes
/// to synchronize HUDnopy's primary and secondary HEX colors with the player's cockpit.
/// </summary>
public static class GameHudThemeImportService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Attempts to detect and import cockpit HUD colors from EDHM UI or Elite Dangerous XML overrides.
    /// </summary>
    public static bool TryImportGameTheme(out string accentHex, out string secondaryHex, out string sourceLabel)
    {
        // 1. Check Elite Dangerous GraphicsConfigurationOverride.xml (standard Frontier path)
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string overrideXmlPath = Path.Combine(
            localAppData, "Frontier Developments", "Elite Dangerous", "Options", "Graphics", "GraphicsConfigurationOverride.xml");

        bool hasDefaultXmlFallback = false;
        string fallbackAccent = "#FF7100";
        string fallbackSecondary = "#FFB300";

        if (File.Exists(overrideXmlPath))
        {
            try
            {
                string xml = ReadBoundedTextFile(overrideXmlPath, 256 * 1024);
                if (TryParseGraphicsOverrideXml(xml, out accentHex, out secondaryHex))
                {
                    // If the XML evaluates to the default identity orange matrix, prefer EDHM UI if present
                    bool isDefaultIdentity =
                        string.Equals(accentHex, "#FF7100", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(secondaryHex, "#FFB300", StringComparison.OrdinalIgnoreCase);

                    if (!isDefaultIdentity)
                    {
                        sourceLabel = "GraphicsConfigurationOverride.xml";
                        return true;
                    }

                    hasDefaultXmlFallback = true;
                    fallbackAccent = accentHex;
                    fallbackSecondary = secondaryHex;
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ThemeImport", $"Failed reading GraphicsConfigurationOverride.xml: {ex.Message}");
            }
        }

        // 2. Check common EDHM UI theme folders (CurrentTheme / ThemeSettings.json)
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] edhmCandidates =
        [
            Path.Combine(localAppData, "EDHM_UI", "ODYSS", "Themes", "CurrentSettings.json"),
            Path.Combine(userProfile, "EDHM_UI", "ODYSS", "Themes", "CurrentSettings.json"),
            Path.Combine(localAppData, "EDHM_UI", "CurrentSettings.json")
        ];

        foreach (string path in edhmCandidates)
        {
            if (!File.Exists(path))
                continue;
            try
            {
                string json = ReadBoundedTextFile(path, 2 * 1024 * 1024);
                if (TryParseEdhmThemeJson(json, out accentHex, out secondaryHex))
                {
                    sourceLabel = "EDHM UI";
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ThemeImport", $"Failed reading EDHM theme '{Path.GetFileName(path)}': {ex.Message}");
            }
        }

        if (hasDefaultXmlFallback)
        {
            accentHex = fallbackAccent;
            secondaryHex = fallbackSecondary;
            sourceLabel = "GraphicsConfigurationOverride.xml";
            return true;
        }

        accentHex = "#FF7100";
        secondaryHex = "#FFB300";
        sourceLabel = "";
        return false;
    }

    /// <summary>
    /// Parses an Elite Dangerous GraphicsConfigurationOverride.xml payload and applies its 3x3
    /// MatrixRed/MatrixGreen/MatrixBlue transform to the default Elite orange (#FF7100) and amber (#FFB300).
    /// </summary>
    public static bool TryParseGraphicsOverrideXml(string xmlContent, out string accentHex, out string secondaryHex)
    {
        accentHex = "#FF7100";
        secondaryHex = "#FFB300";
        if (string.IsNullOrWhiteSpace(xmlContent))
            return false;

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 262_144
            };
            using var sr = new StringReader(xmlContent);
            using var xr = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(xr);

            static XElement? FindDescendantIgnoreCase(XContainer container, string localName) =>
                container.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

            static XElement? FindElementIgnoreCase(XContainer container, string localName) =>
                container.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

            var guiColourNode = FindDescendantIgnoreCase(doc, "GUIColour");
            var guiNode = (guiColourNode is not null ? FindElementIgnoreCase(guiColourNode, "Default") : null)
                          ?? guiColourNode
                          ?? FindDescendantIgnoreCase(doc, "Default");
            if (guiNode is null)
                return false;

            if (!TryParseVector3(FindElementIgnoreCase(guiNode, "MatrixRed")?.Value, out var mR) ||
                !TryParseVector3(FindElementIgnoreCase(guiNode, "MatrixGreen")?.Value, out var mG) ||
                !TryParseVector3(FindElementIgnoreCase(guiNode, "MatrixBlue")?.Value, out var mB))
            {
                return false;
            }

            accentHex = ApplyColorMatrix(1.0, 0.443, 0.0, mR, mG, mB);      // #FF7100
            secondaryHex = ApplyColorMatrix(1.0, 0.702, 0.0, mR, mG, mB);   // #FFB300
            return true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ThemeImport", $"Failed parsing GraphicsConfigurationOverride XML: {ex.Message}");
            return false;
        }
    }

    private static string ReadBoundedTextFile(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes)
            throw new IOException($"File exceeds maximum allowed size ({maxBytes} bytes).");
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    /// <summary>
    /// Parses an EDHM UI JSON theme snippet looking for primary/accent HEX color properties.
    /// </summary>
    public static bool TryParseEdhmThemeJson(string jsonContent, out string accentHex, out string secondaryHex)
    {
        accentHex = "#FF7100";
        secondaryHex = "#FFB300";
        if (string.IsNullOrWhiteSpace(jsonContent))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            string? foundPrimary = FindHexByKeyHint(doc.RootElement, "accent", "primary", "hud", "orange", "main");
            if (string.IsNullOrWhiteSpace(foundPrimary))
                return false;

            string? foundSecondary = FindHexByKeyHint(doc.RootElement, "secondary", "highlight", "radar", "amber");
            accentHex = EnsureMinimumLuminance(foundPrimary);
            secondaryHex = !string.IsNullOrWhiteSpace(foundSecondary)
                ? EnsureMinimumLuminance(foundSecondary)
                : "";
            if (string.IsNullOrWhiteSpace(secondaryHex) || string.Equals(secondaryHex, accentHex, StringComparison.OrdinalIgnoreCase))
                secondaryHex = LightenHex(accentHex, 0.28);
            return true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ThemeImport", $"Failed parsing EDHM theme JSON: {ex.Message}");
            return false;
        }
    }

    private static bool TryParseVector3(string? raw, out (double X, double Y, double Z) vec)
    {
        vec = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string[] parts = raw.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
            return false;

        if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            vec = (x, y, z);
            return true;
        }
        return false;
    }

    private static string EnsureMinimumLuminance(double clR, double clG, double clB)
    {
        // Enforce minimum perceptual luminance so extreme matrices stay legible on HUD elements
        double lum = 0.2126 * clR + 0.7152 * clG + 0.0722 * clB;
        if (lum < 0.14)
        {
            if (lum > 1e-4)
            {
                double scale = 0.14 / lum;
                clR = Math.Min(1.0, clR * scale);
                clG = Math.Min(1.0, clG * scale);
                clB = Math.Min(1.0, clB * scale);
            }
            else
            {
                clR = 0.14;
                clG = 0.14;
                clB = 0.14;
            }
        }

        int cr = (int)Math.Round(clR * 255.0);
        int cg = (int)Math.Round(clG * 255.0);
        int cb = (int)Math.Round(clB * 255.0);
        return $"#{cr:X2}{cg:X2}{cb:X2}";
    }

    private static string EnsureMinimumLuminance(string hex)
    {
        if (!IsValidHex6(hex))
            return hex;
        double r = Convert.ToInt32(hex.Substring(1, 2), 16) / 255.0;
        double g = Convert.ToInt32(hex.Substring(3, 2), 16) / 255.0;
        double b = Convert.ToInt32(hex.Substring(5, 2), 16) / 255.0;
        return EnsureMinimumLuminance(r, g, b);
    }

    private static string ApplyColorMatrix(
        double r, double g, double b,
        (double X, double Y, double Z) mR,
        (double X, double Y, double Z) mG,
        (double X, double Y, double Z) mB)
    {
        // Elite Dangerous row-vector color matrix: [R', G', B'] = [R, G, B] * [mR; mG; mB]
        double outR = r * mR.X + g * mG.X + b * mB.X;
        double outG = r * mR.Y + g * mG.Y + b * mB.Y;
        double outB = r * mR.Z + g * mG.Z + b * mB.Z;

        double clR = Math.Clamp(outR, 0.0, 1.0);
        double clG = Math.Clamp(outG, 0.0, 1.0);
        double clB = Math.Clamp(outB, 0.0, 1.0);
        return EnsureMinimumLuminance(clR, clG, clB);
    }

    private const int MaxSearchDepth = 32;

    private static string? FindHexByKeyHint(JsonElement el, params string[] hints)
    {
        int bestPriority = int.MaxValue;
        string? bestHex = null;
        SearchBestHex(el, hints, depth: 0, ref bestPriority, ref bestHex);
        return bestHex;
    }

    private static void SearchBestHex(JsonElement el, string[] hints, int depth, ref int bestPriority, ref string? bestHex)
    {
        if (depth >= MaxSearchDepth)
            return;

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    if (IsBackgroundLikeKey(prop.Name))
                        continue;
                    if (!TryNormalizeHex6Or8(prop.Value.GetString(), out string? normalizedHex))
                        continue;

                    for (int p = 0; p < hints.Length; p++)
                    {
                        if (prop.Name.Contains(hints[p], StringComparison.OrdinalIgnoreCase))
                        {
                            if (p < bestPriority)
                            {
                                bestPriority = p;
                                bestHex = normalizedHex;
                                if (bestPriority == 0)
                                    return;
                            }
                            break;
                        }
                    }
                }
                else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    SearchBestHex(prop.Value, hints, depth + 1, ref bestPriority, ref bestHex);
                    if (bestPriority == 0)
                        return;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                SearchBestHex(item, hints, depth + 1, ref bestPriority, ref bestHex);
                if (bestPriority == 0)
                    return;
            }
        }
    }

    private static bool IsBackgroundLikeKey(string name) =>
        name.Contains("bg", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("back", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("dark", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("shadow", StringComparison.OrdinalIgnoreCase);

    private static bool TryNormalizeHex6Or8(string? raw, out string? normalizedHex)
    {
        normalizedHex = null;
        if (!ConfigService.IsValidHexColor(raw, allowAlpha: true))
            return false;
        string trimmed = raw!.Trim();
        normalizedHex = trimmed.Length == 9
            ? "#" + trimmed[3..].ToUpperInvariant()
            : trimmed.ToUpperInvariant();
        return true;
    }

    private static bool IsValidHex6(string value) => ConfigService.IsValidHexColor(value, allowAlpha: false);

    private static string LightenHex(string hex, double amount)
    {
        if (!IsValidHex6(hex))
            return "#FFB300";
        int r = Convert.ToInt32(hex.Substring(1, 2), 16);
        int g = Convert.ToInt32(hex.Substring(3, 2), 16);
        int b = Convert.ToInt32(hex.Substring(5, 2), 16);
        r = (int)Math.Clamp(r + (255 - r) * amount, 0, 255);
        g = (int)Math.Clamp(g + (255 - g) * amount, 0, 255);
        b = (int)Math.Clamp(b + (255 - b) * amount, 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>
    /// Portrait-safe community-calibrated 3x3 HUD color matrix preset matching HUDnopy themes.
    /// </summary>
    public sealed record HudColorMatrixPreset(
        string Id,
        string AccentHex,
        string MatrixRed,
        string MatrixGreen,
        string MatrixBlue);

    public static readonly IReadOnlyList<HudColorMatrixPreset> CalibratedPresets =
    [
        new("classic-orange", "#FF7100", "1, 0, 0", "0, 1, 0", "0, 0, 1"),
        new("deep-amber", "#FF9800", "1, 0.25, 0", "0, 1, 0", "0, 0, 1"),
        new("imperial-cyan", "#00E5FF", "0.15, 0.25, 0.9", "0.62, 1, 0.32", "0.48, 0, 0.42"),
        new("federation-blue", "#2979FF", "0, 0.35, 1", "0.2, 0.75, 0.35", "0.85, 0.1, 0"),
        new("alliance-green", "#00E676", "0.2, 0.85, 0.15", "0.1, 0.9, 0.3", "0.65, 0.05, 0.75"),
        new("tactical-red", "#FF1744", "1, 0, 0", "0, 0.35, 0.25", "0, 0.25, 0.8"),
        new("guardian-violet", "#D500F9", "0.55, 0, 0.75", "0.15, 0.65, 0.55", "0.8, 0, 0.45")
    ];

    public static string GetGraphicsOverrideXmlPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Frontier Developments", "Elite Dangerous", "Options", "Graphics", "GraphicsConfigurationOverride.xml");
    }

    public static string GetGraphicsOverrideBackupPath(string? overrideXmlPath = null)
    {
        string target = string.IsNullOrWhiteSpace(overrideXmlPath) ? GetGraphicsOverrideXmlPath() : overrideXmlPath;
        return target + ".hudnopy.bak";
    }

    public static bool HasBackup(string? overrideXmlPath = null) =>
        File.Exists(GetGraphicsOverrideBackupPath(overrideXmlPath));

    /// <summary>
    /// Detects whether EDHM UI theme configuration files are present on this machine.
    /// </summary>
    public static bool IsEdhmInstalled()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return File.Exists(Path.Combine(localAppData, "EDHM_UI", "ODYSS", "Themes", "CurrentSettings.json")) ||
               File.Exists(Path.Combine(userProfile, "EDHM_UI", "ODYSS", "Themes", "CurrentSettings.json")) ||
               File.Exists(Path.Combine(localAppData, "EDHM_UI", "CurrentSettings.json"));
    }

    /// <summary>
    /// Resolves the closest portrait-safe calibrated 3x3 cockpit matrix for an active HUDnopy accent HEX color.
    /// </summary>
    public static HudColorMatrixPreset ResolveBestMatrixForHex(string? accentHex)
    {
        string? normalized = ConfigService.NormalizeHex6(accentHex);
        if (normalized is null)
            return CalibratedPresets[0];

        (int tr, int tg, int tb) = ParseRgb(normalized);
        HudColorMatrixPreset best = CalibratedPresets[0];
        long bestDist = long.MaxValue;
        foreach (var preset in CalibratedPresets)
        {
            (int pr, int pg, int pb) = ParseRgb(preset.AccentHex);
            long dr = tr - pr;
            long dg = tg - pg;
            long db = tb - pb;
            long dist = dr * dr + dg * dg + db * db;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = preset;
            }
        }
        return best;
    }

    /// <summary>
    /// Applies the closest portrait-safe calibrated HUD matrix to Elite Dangerous's
    /// GraphicsConfigurationOverride.xml, preserving a permanent one-time backup of the original file.
    /// </summary>
    public static bool TryApplyThemeToGameXml(
        string? accentHex,
        out string message,
        out bool edhmDetected,
        string? overrideXmlPath = null)
    {
        edhmDetected = IsEdhmInstalled();
        string targetPath = string.IsNullOrWhiteSpace(overrideXmlPath) ? GetGraphicsOverrideXmlPath() : overrideXmlPath;
        string backupPath = GetGraphicsOverrideBackupPath(targetPath);

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(targetPath) ||
                JournalEventHelpers.HasReparsePointInPath(backupPath))
            {
                message = "Refusing to modify GraphicsConfigurationOverride.xml through a symbolic link or reparse point.";
                return false;
            }

            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(targetPath) && !File.Exists(backupPath))
            {
                string tmpBackup = $"{backupPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var src = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var dst = new FileStream(tmpBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst);
                        dst.Flush(flushToDisk: true);
                    }
                    File.Move(tmpBackup, backupPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(backupPath))
                {
                    // Another writer created the permanent backup first.
                }
                finally
                {
                    try { if (File.Exists(tmpBackup)) File.Delete(tmpBackup); } catch { }
                }
            }

            var preset = ResolveBestMatrixForHex(accentHex);
            XDocument doc;
            if (File.Exists(targetPath))
            {
                try
                {
                    string existing = ReadBoundedTextFile(targetPath, 256 * 1024);
                    var readerSettings = new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersInDocument = 262_144
                    };
                    using var sr = new StringReader(existing);
                    using var xr = XmlReader.Create(sr, readerSettings);
                    doc = XDocument.Load(xr, LoadOptions.PreserveWhitespace);
                }
                catch
                {
                    doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("GraphicsConfig"));
                }
            }
            else
            {
                doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("GraphicsConfig"));
            }

            XElement root = doc.Root ?? new XElement("GraphicsConfig");
            if (doc.Root is null)
                doc.Add(root);

            static XElement GetOrCreateElement(XElement parent, string name)
            {
                var found = parent.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                    return found;
                var created = new XElement(name);
                parent.Add(created);
                return created;
            }

            var guiColour = GetOrCreateElement(root, "GUIColour");
            var defNode = GetOrCreateElement(guiColour, "Default");
            GetOrCreateElement(defNode, "LocalisationName").Value = "Standard";
            GetOrCreateElement(defNode, "MatrixRed").Value = $" {preset.MatrixRed} ";
            GetOrCreateElement(defNode, "MatrixGreen").Value = $" {preset.MatrixGreen} ";
            GetOrCreateElement(defNode, "MatrixBlue").Value = $" {preset.MatrixBlue} ";

            WriteXmlAtomically(targetPath, doc);
            message = $"Applied calibrated matrix '{preset.Id}' ({preset.AccentHex}) to GraphicsConfigurationOverride.xml.";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to update GraphicsConfigurationOverride.xml: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
            AppDiagnosticsLogger.Warn("ThemeSync", message);
            return false;
        }
    }

    /// <summary>
    /// Restores the original GraphicsConfigurationOverride.xml from HUDnopy's permanent backup
    /// (or resets GUIColour to the default identity matrix if no original file existed).
    /// </summary>
    public static bool TryRestoreGameXmlBackup(out string message, string? overrideXmlPath = null)
    {
        string targetPath = string.IsNullOrWhiteSpace(overrideXmlPath) ? GetGraphicsOverrideXmlPath() : overrideXmlPath;
        string backupPath = GetGraphicsOverrideBackupPath(targetPath);

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(backupPath) ||
                JournalEventHelpers.HasReparsePointInPath(targetPath))
            {
                message = "Refusing to restore GraphicsConfigurationOverride.xml through a symbolic link or reparse point.";
                return false;
            }

            if (File.Exists(backupPath))
            {
                string? targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                    Directory.CreateDirectory(targetDir);

                string tmp = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var src = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst);
                        dst.Flush(flushToDisk: true);
                    }
                    File.Move(tmp, targetPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
                message = "Restored original GraphicsConfigurationOverride.xml from backup.";
                return true;
            }

            if (TryApplyThemeToGameXml("#FF7100", out _, out _, targetPath))
            {
                message = "Reset GraphicsConfigurationOverride.xml to Elite Dangerous default orange matrix.";
                return true;
            }

            message = "Could not restore GraphicsConfigurationOverride.xml.";
            return false;
        }
        catch (Exception ex)
        {
            message = $"Failed restoring GraphicsConfigurationOverride.xml: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
            return false;
        }
    }

    private static (int R, int G, int B) ParseRgb(string hex) =>
    (
        Convert.ToInt32(hex.Substring(1, 2), 16),
        Convert.ToInt32(hex.Substring(3, 2), 16),
        Convert.ToInt32(hex.Substring(5, 2), 16)
    );

    private static void WriteXmlAtomically(string targetPath, XDocument doc)
    {
        if (JournalEventHelpers.HasReparsePointInPath(targetPath))
            throw new IOException($"Refusing to overwrite XML through a symbolic link or reparse point '{targetPath}'.");

        string? targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(targetDir))
            Directory.CreateDirectory(targetDir);

        string tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = Utf8NoBom
        };
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var xw = XmlWriter.Create(fs, settings))
            {
                doc.Save(xw);
                xw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }
}
