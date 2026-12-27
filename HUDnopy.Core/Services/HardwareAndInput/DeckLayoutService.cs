// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/DeckLayoutService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Resolves customizable Control Deck tabs, Favorites tab, live
//              telemetry button states, per-button scaling (0.5x-4.0x),
//              auto-context matching, and JSON profile import/export.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Runtime-resolved Control Deck button ready for Desktop WPF and Web HUD rendering.
/// </summary>
public sealed record ResolvedDeckButton(
    string Id,
    string Label,
    string Icon,
    string ActionId,
    string FormattedBind,
    string AccentHex,
    bool IsFavorite,
    bool RequireConfirmation,
    double SizeScale,
    bool IsActive,
    bool IsAssigned);

/// <summary>
/// Runtime-resolved Control Deck tab (including the synthetic ★ FAVORITES tab).
/// </summary>
public sealed record ResolvedDeckTab(
    string Id,
    string Name,
    string Icon,
    string AutoContext,
    bool IsFavoritesTab,
    List<ResolvedDeckButton> Buttons);

/// <summary>
/// Manages customizable Control Deck layouts, default cloning from BindingsService,
/// live telemetry active-state evaluation, and JSON import/export.
/// </summary>
public static class DeckLayoutService
{
    public const string FavoritesTabId = "__favorites__";

    /// <summary>
    /// Shared synchronization root guarding AppConfig.DeckTabs and nested tab.Buttons
    /// across WPF Deck Editor mutations, Web HUD snapshot reads, and ConfigService serialization.
    /// </summary>
    public static readonly object DeckTabsSyncRoot = new();

    public static readonly double[] SizeScalePresets = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0];

    private static readonly FrozenDictionary<string, Func<ShipState, bool>> LiveActiveEvaluators =
        new Dictionary<string, Func<ShipState, bool>>(StringComparer.OrdinalIgnoreCase)
        {
            ["landinggeartoggle"] = static s => s.LandingGearDown,
            ["togglecargoscoop"] = static s => s.CargoScoopDeployed,
            ["togglecargoscoop_buggy"] = static s => s.CargoScoopDeployed,
            ["shipspotlighttoggle"] = static s => s.LightsOn,
            ["nightvisiontoggle"] = static s => s.NightVision,
            ["deployhardpointtoggle"] = static s => s.HardpointsDeployed,
            ["togglebuttonupinput"] = static s => s.SilentRunning,
            ["toggleflightassist"] = static s => s.FlightAssistOff,
            ["autobreakbuggybutton"] = static s => s.SrvHandbrake,
            ["headlightsbuggybutton"] = static s => s.SrvHighBeam,
            ["togglebuggyturretbutton"] = static s => s.SrvUsingTurretView,
            ["playerhudmodetoggle"] = static s => s.AnalysisMode
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool IsVirtualRadioAction(string? actionId) =>
        !string.IsNullOrWhiteSpace(actionId) && (
            actionId.Equals("RadioPlayStop", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("RadioNextStation", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("RadioPrevStation", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("RadioVolumeUp", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("RadioVolumeDown", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns a thread-safe deep snapshot of AppConfig.DeckTabs so background readers
    /// (Web HUD / Kestrel / broadcasts) never enumerate lists while the Desktop editor mutates them.
    /// </summary>
    public static List<DeckTabDefinition> SnapshotDeckTabs(AppConfig cfg)
    {
        lock (DeckTabsSyncRoot)
        {
            if (cfg.DeckTabs is null || cfg.DeckTabs.Count == 0)
                return new List<DeckTabDefinition>();

            var copy = new List<DeckTabDefinition>(cfg.DeckTabs.Count);
            foreach (var t in cfg.DeckTabs)
            {
                if (t is null) continue;
                var btns = new List<CustomDeckButtonItem>(t.Buttons?.Count ?? 0);
                if (t.Buttons is not null)
                {
                    foreach (var b in t.Buttons)
                    {
                        if (b is null) continue;
                        btns.Add(new CustomDeckButtonItem
                        {
                            Id = b.Id ?? "",
                            Label = b.Label ?? "",
                            Icon = b.Icon ?? "⚡",
                            ActionId = b.ActionId ?? "",
                            AccentHex = b.AccentHex ?? "",
                            Order = b.Order,
                            IsVisible = b.IsVisible,
                            IsFavorite = b.IsFavorite,
                            RequireConfirmation = b.RequireConfirmation,
                            SizeScale = b.SizeScale
                        });
                    }
                }

                copy.Add(new DeckTabDefinition
                {
                    Id = t.Id ?? "",
                    Name = t.Name ?? "",
                    Icon = t.Icon ?? "🎛",
                    AutoContext = t.AutoContext ?? "",
                    Order = t.Order,
                    IsVisible = t.IsVisible,
                    Buttons = btns
                });
            }
            return copy;
        }
    }

    private static readonly JsonSerializerOptions ProfileJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string GetFavoritesTabLabel(string uiLanguage) => uiLanguage switch
    {
        "es-ES" => "FAVORITOS",
        "fr-FR" => "FAVORIS",
        "de-DE" => "FAVORITEN",
        "ru-RU" => "ИЗБРАННОЕ",
        "pt-BR" => "FAVORITOS",
        _ => "FAVORITES"
    };

    private static readonly Lock LookupCacheLock = new();
    private static List<GameBinding>? _cachedBindingsRef;
    private static string _cachedUiLanguage = "";
    private static Dictionary<string, DeckBindingView>? _cachedLookup;

    private static Dictionary<string, DeckBindingView> GetPresentedLookup(BindingsService bindingsService, string uiLanguage)
    {
        var rawBindings = bindingsService.Bindings;
        string lang = uiLanguage ?? "en-GB";
        lock (LookupCacheLock)
        {
            if (ReferenceEquals(_cachedBindingsRef, rawBindings) &&
                string.Equals(_cachedUiLanguage, lang, StringComparison.OrdinalIgnoreCase) &&
                _cachedLookup is not null)
            {
                return _cachedLookup;
            }
        }

        var built = rawBindings
            .GroupBy(static b => b.ActionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, g => DeckTranslations.Present(g.First(), lang), StringComparer.OrdinalIgnoreCase);

        lock (LookupCacheLock)
        {
            _cachedBindingsRef = rawBindings;
            _cachedUiLanguage = lang;
            _cachedLookup = built;
        }
        return built;
    }

    /// <summary>
    /// Clones the standard BindingsService categories into editable DeckTabDefinition entries.
    /// </summary>
    public static List<DeckTabDefinition> CreateDefaultTabs(BindingsService bindingsService, string uiLanguage) =>
        CreateDefaultTabs(bindingsService, uiLanguage, GetPresentedLookup(bindingsService, uiLanguage));

    private static List<DeckTabDefinition> CreateDefaultTabs(
        BindingsService bindingsService,
        string uiLanguage,
        IReadOnlyDictionary<string, DeckBindingView> presentedLookup)
    {
        var tabs = new List<DeckTabDefinition>();
        var grouped = bindingsService.Bindings
            .Select(b => (Raw: b, View: presentedLookup.TryGetValue(b.ActionId, out var cachedView) ? cachedView : DeckTranslations.Present(b, uiLanguage)))
            .GroupBy(x => x.View.CategoryId, StringComparer.OrdinalIgnoreCase);

        int tabOrder = 0;
        foreach (var group in grouped)
        {
            string catId = group.Key;
            string catName = group.First().View.Category;
            string autoCtx = InferDefaultAutoContext(catId);
            string icon = InferDefaultTabIcon(catId);

            var buttons = new List<CustomDeckButtonItem>();
            int btnOrder = 0;
            foreach (var (raw, view) in group)
            {
                buttons.Add(new CustomDeckButtonItem
                {
                    Id = $"def_{raw.ActionId}",
                    Label = view.DisplayName,
                    Icon = string.IsNullOrWhiteSpace(raw.IconGlyph) ? "⚡" : raw.IconGlyph,
                    ActionId = raw.ActionId,
                    AccentHex = "",
                    Order = btnOrder++,
                    IsVisible = true,
                    IsFavorite = false,
                    RequireConfirmation = IsDangerousAction(raw.ActionId),
                    SizeScale = 1.0
                });
            }

            tabs.Add(new DeckTabDefinition
            {
                Id = catId,
                Name = catName,
                Icon = icon,
                AutoContext = autoCtx,
                Order = tabOrder++,
                IsVisible = true,
                Buttons = buttons
            });
        }

        return tabs;
    }

    /// <summary>
    /// Ensures AppConfig.DeckTabs is initialized from defaults (with zero favorites selected by default).
    /// </summary>
    public static List<DeckTabDefinition> EnsureEditableTabs(AppConfig cfg, BindingsService bindingsService)
    {
        string language;
        lock (ConfigService.StateSyncRoot)
            language = cfg.InterfaceLanguage;

        lock (DeckTabsSyncRoot)
        {
            if (cfg.DeckTabs is not null)
            {
                cfg.DeckTabs.RemoveAll(static t => t is null);
                for (int i = 0; i < cfg.DeckTabs.Count; i++)
                {
                    var tab = cfg.DeckTabs[i];
                    if (string.IsNullOrWhiteSpace(tab.Id))
                        tab.Id = $"tab_{i}";
                    tab.Buttons ??= new List<CustomDeckButtonItem>();
                    tab.Buttons.RemoveAll(static b => b is null);
                    for (int j = 0; j < tab.Buttons.Count; j++)
                    {
                        var btn = tab.Buttons[j];
                        if (string.IsNullOrWhiteSpace(btn.Id))
                            btn.Id = string.IsNullOrWhiteSpace(btn.ActionId) ? $"btn_{i}_{j}" : $"btn_{btn.ActionId}_{j}";
                    }
                }
            }

            if (cfg.DeckTabs is null || cfg.DeckTabs.Count == 0)
                cfg.DeckTabs = CreateDefaultTabs(bindingsService, language);
            return cfg.DeckTabs;
        }
    }

    /// <summary>
    /// Builds the final ordered tabs for Desktop and Web HUD, prepending ★ FAVORITES when any favorite exists.
    /// </summary>
    public static List<ResolvedDeckTab> BuildResolvedTabs(
        AppConfig cfg,
        BindingsService bindingsService,
        ShipState state,
        string uiLanguage,
        bool hideUnassigned,
        string? searchQuery = null)
    {
        bool useCustomDeckLayout;
        lock (ConfigService.StateSyncRoot)
            useCustomDeckLayout = cfg.UseCustomDeckLayout;

        var bindingLookup = GetPresentedLookup(bindingsService, uiLanguage);
        var savedTabsSnapshot = SnapshotDeckTabs(cfg);
        var sourceTabs = useCustomDeckLayout && savedTabsSnapshot.Count > 0
            ? savedTabsSnapshot.Where(static t => t.IsVisible).OrderBy(static t => t.Order).ToList()
            : CreateDefaultTabs(bindingsService, uiLanguage, bindingLookup);

        // If not yet using full custom layout, honor only explicit favorite flags saved in DeckTabs
        HashSet<string>? externalFavorites = null;
        if (!useCustomDeckLayout && savedTabsSnapshot.Count > 0)
        {
            externalFavorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in savedTabsSnapshot
                .SelectMany(static t => t.Buttons ?? Enumerable.Empty<CustomDeckButtonItem>())
                .Where(static b => b is not null && b.IsFavorite && !string.IsNullOrWhiteSpace(b.ActionId)))
            {
                externalFavorites.Add(b.ActionId);
            }
        }

        string q = (searchQuery ?? "").Trim();
        var resolvedTabs = new List<ResolvedDeckTab>();
        var favorites = new List<ResolvedDeckButton>();
        var favoriteSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tab in sourceTabs)
        {
            var resolvedButtons = new List<ResolvedDeckButton>();
            var tabButtons = tab.Buttons ?? new List<CustomDeckButtonItem>();
            foreach (var b in tabButtons.Where(static x => x is not null && x.IsVisible && !string.IsNullOrWhiteSpace(x.ActionId)).OrderBy(static x => x.Order))
            {
                bool isMacro = b.ActionId.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ||
                               b.ActionId.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ||
                               b.ActionId.Contains(',', StringComparison.Ordinal);
                bool isRadio = IsVirtualRadioAction(b.ActionId);

                bool hasBinding = bindingLookup.TryGetValue(b.ActionId, out var presented);
                bool isAssigned = isMacro || isRadio || (hasBinding && presented!.CanSimulate);
                if (hideUnassigned && !isAssigned)
                    continue;

                string formattedBind = isMacro ? "MACRO"
                    : isRadio ? "RADIO"
                    : (hasBinding ? presented!.FormattedBind : "—");
                string label = string.IsNullOrWhiteSpace(b.Label)
                    ? (hasBinding ? presented!.DisplayName : b.ActionId)
                    : b.Label;

                if (!string.IsNullOrEmpty(q) &&
                    !label.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !b.ActionId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !formattedBind.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !(tab.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isFav = b.IsFavorite || (externalFavorites is not null && externalFavorites.Contains(b.ActionId));
                string safeBtnId = string.IsNullOrWhiteSpace(b.Id) ? $"btn_{b.ActionId}" : b.Id;
                var rb = new ResolvedDeckButton(
                    Id: safeBtnId,
                    Label: label,
                    Icon: string.IsNullOrWhiteSpace(b.Icon) ? "⚡" : b.Icon,
                    ActionId: b.ActionId,
                    FormattedBind: formattedBind,
                    AccentHex: ConfigService.NormalizeHex6(b.AccentHex) ?? "",
                    IsFavorite: isFav,
                    RequireConfirmation: b.RequireConfirmation,
                    SizeScale: ClampSizeScale(b.SizeScale),
                    IsActive: EvaluateLiveActiveState(b.ActionId, state),
                    IsAssigned: isAssigned);

                resolvedButtons.Add(rb);
                if (isFav && favoriteSeen.Add(rb.ActionId + "|" + rb.Label))
                    favorites.Add(rb);
            }

            if (resolvedButtons.Count > 0 || string.IsNullOrEmpty(q))
            {
                resolvedTabs.Add(new ResolvedDeckTab(
                    Id: string.IsNullOrWhiteSpace(tab.Id) ? $"tab_{resolvedTabs.Count}" : tab.Id,
                    Name: string.IsNullOrWhiteSpace(tab.Name) ? "Deck" : tab.Name,
                    Icon: string.IsNullOrWhiteSpace(tab.Icon) ? "🎛" : tab.Icon,
                    AutoContext: tab.AutoContext ?? "",
                    IsFavoritesTab: false,
                    Buttons: resolvedButtons));
            }
        }

        if (favorites.Count > 0)
        {
            resolvedTabs.Insert(0, new ResolvedDeckTab(
                Id: FavoritesTabId,
                Name: GetFavoritesTabLabel(uiLanguage),
                Icon: "★",
                AutoContext: "",
                IsFavoritesTab: true,
                Buttons: favorites));
        }

        return resolvedTabs;
    }

    public static double ClampSizeScale(double scale) =>
        double.IsFinite(scale) && scale > 0 ? Math.Clamp(Math.Round(scale, 2), 0.5, 4.0) : 1.0;

    /// <summary>
    /// Evaluates whether a button's bound ship/SRV system is currently active in live Status.json telemetry.
    /// </summary>
    public static bool EvaluateLiveActiveState(string? actionId, ShipState s)
    {
        if (string.IsNullOrWhiteSpace(actionId) || s is null)
            return false;

        return LiveActiveEvaluators.TryGetValue(actionId, out var eval) && eval(s);
    }

    /// <summary>
    /// Resolves the best matching tab Id for the commander's live game context
    /// (on-foot, SRV, landing, mining, combat, or exploration).
    /// </summary>
    public static string? ResolveAutoContextTabId(IReadOnlyList<ResolvedDeckTab> tabs, ShipState s)
    {
        if (tabs is null || tabs.Count == 0 || s is null)
            return null;

        string? FindTabId(string ctx) =>
            tabs.FirstOrDefault(t => string.Equals(t.AutoContext, ctx, StringComparison.OrdinalIgnoreCase))?.Id;

        if (s.OnFoot)
            return FindTabId("onfoot");
        if (s.InSRV)
            return FindTabId("srv");
        if (s.LandingGearDown || s.Docked || s.Landed)
            return FindTabId("landing");

        if (s.HardpointsDeployed && s.AnalysisMode && !s.IsInDanger)
        {
            string? miningTab = FindTabId("mining");
            if (miningTab is not null)
                return miningTab;
        }

        if (s.HardpointsDeployed || s.IsInDanger)
            return FindTabId("combat");

        if (s.Supercruise && s.AnalysisMode)
            return FindTabId("exploration");

        return null;
    }

    public static string ExportTabsJson(IReadOnlyList<DeckTabDefinition> tabs) =>
        JsonSerializer.Serialize(tabs, ProfileJsonOptions);

    public static bool TryImportTabsJson(string json, out List<DeckTabDefinition> tabs, out string error)
    {
        tabs = new List<DeckTabDefinition>();
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Empty deck profile JSON.";
            return false;
        }
        if (json.Length > 512 * 1024)
        {
            error = "Deck profile JSON exceeds maximum size (512 KB).";
            return false;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<List<DeckTabDefinition>>(json, ProfileJsonOptions);
            if (parsed is null)
            {
                error = "No valid deck tabs found in JSON file.";
                return false;
            }

            const int MaxImportTabs = 32;
            const int MaxImportButtonsPerTab = 128;

            static string Clamp(string? raw, int maxLen)
            {
                string trimmed = (raw ?? "").Trim();
                if (trimmed.Length <= maxLen)
                    return trimmed;
                int end = maxLen;
                if (end > 0 && char.IsHighSurrogate(trimmed[end - 1]))
                    end--;
                return trimmed[..end];
            }

            var sanitizedTabs = new List<DeckTabDefinition>();
            var seenTabIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { FavoritesTabId };
            var seenBtnIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var t in parsed.Where(static p => p is not null).OrderBy(static p => p.Order))
            {
                if (sanitizedTabs.Count >= MaxImportTabs)
                    break;

                string tabId = Clamp(t.Id, 64);
                if (string.IsNullOrWhiteSpace(tabId) || !seenTabIds.Add(tabId))
                {
                    do { tabId = "tab_" + Guid.NewGuid().ToString("N")[..8]; }
                    while (!seenTabIds.Add(tabId));
                }

                t.Id = tabId;
                string tabName = Clamp(t.Name, 64);
                t.Name = string.IsNullOrWhiteSpace(tabName) ? $"Tab {sanitizedTabs.Count + 1}" : tabName;
                string tabIcon = Clamp(t.Icon, 16);
                t.Icon = string.IsNullOrWhiteSpace(tabIcon) ? "🎛" : tabIcon;
                string rawContext = (t.AutoContext ?? "").Trim().ToLowerInvariant();
                t.AutoContext = rawContext is "combat" or "srv" or "onfoot" or "landing" or "mining" or "exploration"
                    ? rawContext
                    : "";
                t.Order = sanitizedTabs.Count;

                var cleanButtons = new List<CustomDeckButtonItem>();
                if (t.Buttons is not null)
                {
                    foreach (var b in t.Buttons.Where(static btn => btn is not null).OrderBy(static btn => btn.Order))
                    {
                        if (cleanButtons.Count >= MaxImportButtonsPerTab)
                            break;

                        string actionId = Clamp(b.ActionId, 160);
                        if (string.IsNullOrWhiteSpace(actionId))
                            continue;

                        string btnId = Clamp(b.Id, 64);
                        if (string.IsNullOrWhiteSpace(btnId) || !seenBtnIds.Add(btnId))
                        {
                            do { btnId = "btn_" + Guid.NewGuid().ToString("N")[..8]; }
                            while (!seenBtnIds.Add(btnId));
                        }

                        b.Id = btnId;
                        b.ActionId = actionId;
                        b.Label = Clamp(b.Label, 80);
                        string btnIcon = Clamp(b.Icon, 16);
                        b.Icon = string.IsNullOrWhiteSpace(btnIcon) ? "⚡" : btnIcon;
                        b.AccentHex = ConfigService.NormalizeHex6(b.AccentHex) ?? "";
                        b.Order = cleanButtons.Count;
                        b.SizeScale = ClampSizeScale(b.SizeScale);
                        cleanButtons.Add(b);
                    }
                }
                t.Buttons = cleanButtons;
                sanitizedTabs.Add(t);
            }

            if (sanitizedTabs.Count == 0)
            {
                error = "No valid deck tabs found in JSON file.";
                return false;
            }

            if (!sanitizedTabs.Any(static t => t.IsVisible))
                sanitizedTabs[0].IsVisible = true;

            tabs = sanitizedTabs;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid deck JSON: {ex.Message}";
            return false;
        }
    }

    private static string InferDefaultAutoContext(string catId)
    {
        string c = (catId ?? "").ToLowerInvariant();
        if (c.Contains("pie") || c.Contains("foot") || c.Contains("odyssey")) return "onfoot";
        if (c.Contains("srv") || c.Contains("buggy") || c.Contains("vehic")) return "srv";
        if (c.Contains("combat") || c.Contains("arma") || c.Contains("weapon")) return "combat";
        return "";
    }

    private static string InferDefaultTabIcon(string catId)
    {
        string c = (catId ?? "").ToLowerInvariant();
        if (c.Contains("energ") || c.Contains("pip")) return "⚡";
        if (c.Contains("combat") || c.Contains("arma")) return "⚔";
        if (c.Contains("srv")) return "🚙";
        if (c.Contains("pie") || c.Contains("foot")) return "🥾";
        if (c.Contains("macro")) return "🤖";
        if (c.Contains("nav") || c.Contains("vuelo") || c.Contains("flight")) return "🚀";
        return "🎛";
    }

    private static bool IsDangerousAction(string actionId) =>
        actionId.Equals("EjectAllCargo", StringComparison.OrdinalIgnoreCase) ||
        actionId.Equals("ToggleButtonUpInput", StringComparison.OrdinalIgnoreCase);
}
