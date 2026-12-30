// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Telemetry.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI updates for dashboard, flight instruments, Fleet Carrier, tritium calculator, BGS, and session stats.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// UI updates for dashboard, flight instruments, Fleet Carrier, tritium calculator, BGS, and session stats.
/// </summary>
public partial class MainWindow
{
    private IReadOnlyList<JournalEntryItem>? _lastDashActivitySource;
    private string _lastDashActivityLang = "";
    private IReadOnlyList<CarrierMaterialItem>? _lastCarrierMaterialsSource;
    private string _lastCarrierMaterialsStation = "";
    private string _lastCarrierMaterialsLang = "";
    private IReadOnlyList<EliteBgsFactionWatchItem>? _lastBgsDeltaItemsRef;
    private IReadOnlyList<BgsWatchChangeEvent>? _lastBgsDeltaChangesRef;
    private bool _lastBgsDeltaEnabled;
    private bool _lastBgsDeltaHideLoc;
    private string _lastBgsDeltaLang = "";
    private (int Pad, string StationType, string Station, string RawStation, string Lang)? _lastLandingPadUiKey;

    private string _lastSpanshStationsSignature = "";
    private string _lastPowerplaySummaryText = "";
    private (string UiLang, long NetCredits, double CreditsPerHour, int SystemsVisited, double TotalDistanceLy, int BodiesScanned, int OrganicsAnalysed, int MissionsCompleted)? _lastSessionStatsKey;
    private (long? Balance, string UiLang)? _lastCarrierRunwayKey;
    private long _journalHistorySeq;
    private IReadOnlyList<JournalEntryItem>? _lastHistoricalJournalEntries;

    private void OnSpanshDataChanged(SpanshSystemDataState state) =>
        BeginUiDispatch(() => UpdateSpanshUi(state));

    private (bool HasLatLong, double Lat, double Lon, double Alt, double Hdg, string Lang)? _lastNavSurfaceKey;
    private (uint RawFlags2, double? Oxygen, double? Health, double? Temp, double? Grav, string Weapon, string Suit, string Loadout, string Lang)? _lastOnFootUiKey;
    private (IReadOnlyList<RouteWaypoint> Route, bool NoFuel, int? NextFuel, string Lang)? _lastRouteSummaryKey;

    private static int FindCurrentWaypointIndex(IReadOnlyList<RouteWaypoint> route)
    {
        for (int i = 0; i < route.Count; i++)
        {
            if (route[i].IsCurrentSystem)
                return i;
        }
        return -1;
    }

    internal static RouteWaypoint? ResolveNextNavWaypoint(IReadOnlyList<RouteWaypoint> navRoute, int currentWaypointIndex)
    {
        if (navRoute.Count == 0)
            return null;
        if (currentWaypointIndex >= 0)
            return currentWaypointIndex + 1 < navRoute.Count ? navRoute[currentWaypointIndex + 1] : null;
        return navRoute.FirstOrDefault(static waypoint => !waypoint.IsCurrentSystem);
    }

    private void UpdateSpanshUi(SpanshSystemDataState state)
    {
        var privacy = GetDesktopPrivacyFlags();
        var desktopState = GetDesktopSanitizedState();
        var unifiedStations = privacy.HideLocation
            ? new List<UnifiedStationRow>()
            : UnifiedDataMerger.BuildUnifiedStations(desktopState, state.Snapshot);
        ViewNavigation.SpanshSection.Visibility = Visibility.Visible;
        SpanshSystemDisplay display = SpanshTranslations.Present(state, _uiLanguage);
        ViewNavigation.TxtSpanshTitle.Text = privacy.HideLocation ? StreamerPrivacyService.RedactedTag : display.Title;
        ViewNavigation.TxtSpanshStatus.Text = privacy.HideLocation ? StreamerPrivacyService.RedactedTag : display.Status;
        ViewNavigation.TxtSpanshSummary.Text = privacy.HideLocation ? StreamerPrivacyService.RedactedTag : display.Summary;
        ViewNavigation.TxtSpanshUpdated.Text = display.Updated;
        ViewNavigation.TxtSpanshUpdated.Visibility = string.IsNullOrEmpty(display.Updated) ? Visibility.Collapsed : Visibility.Visible;
        ViewNavigation.TxtSpanshSourceNote.Text = display.SourceNote;
        ViewNavigation.TxtSpanshStationsTitle.Text = display.StationsTitle;
        ViewNavigation.TxtSpanshStationsEmpty.Text = privacy.HideLocation ? StreamerPrivacyService.RedactedTag : display.EmptyStations;
        ViewNavigation.TxtSpanshStationsEmpty.Visibility = unifiedStations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewNavigation.GridSpanshStations.Columns[0].Header = display.StationHeader;
        ViewNavigation.GridSpanshStations.Columns[1].Header = display.TypeHeader;
        ViewNavigation.GridSpanshStations.Columns[2].Header = display.StationBodyHeader;
        ViewNavigation.GridSpanshStations.Columns[3].Header = display.ArrivalHeader;
        ViewNavigation.GridSpanshStations.Columns[4].Header = display.FactionHeader;
        var tableHeaders = TableHeaderTranslations.ForLanguage(_uiLanguage);
        ViewNavigation.GridSpanshStations.Columns[5].Header = tableHeaders["economy"];
        ViewNavigation.GridSpanshStations.Columns[6].Header = tableHeaders["details"];
        ViewNavigation.GridSpanshStations.Columns[7].Header = tableHeaders["source"];
        string stationsSig = $"{(privacy.HideLocation ? 1 : 0)}|" + (unifiedStations.Count == 0
            ? ""
            : string.Join('|', unifiedStations.Select(static r => $"{r.Name}:{r.Type}:{r.BodyName}:{r.ArrivalDistance}:{r.ControllingFaction}:{r.Economy}:{r.Services}:{r.IsDocked}:{r.DataSource}")));
        if (!string.Equals(stationsSig, _lastSpanshStationsSignature, StringComparison.Ordinal))
        {
            _lastSpanshStationsSignature = stationsSig;
            ViewNavigation.GridSpanshStations.ItemsSource = unifiedStations;
        RefreshNavigationDeckBadges();
        }
        ViewNavigation.GridSpanshStations.Visibility = unifiedStations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePadSizeGuardUi(desktopState);
        RefreshServiceHealthUi();
        RefreshSpanshCacheUi();
    }

    private void UpdateCarrierUi(ShipState state)
    {
        _lastCarrierState = (state.Carrier, _uiLanguage);
        var display = CarrierTranslations.Present(state.Carrier, _uiLanguage);
        ViewNavigation.TxtCarrierTitle.Text = display.Title;
        ViewNavigation.TxtCarrierStatus.Text = display.Status;
        ViewNavigation.TxtCarrierStatus.Visibility = display.HasCarrier ? Visibility.Collapsed : Visibility.Visible;
        ViewNavigation.TxtCarrierJumpTitle.Text = display.JumpTitle;
        void SetMetric(CarrierMetric metric, TextBlock title, TextBlock value, System.Windows.Controls.ProgressBar progress)
        {
            title.Text = metric.Title;
            value.Text = $"{metric.Left.Value} / {metric.Right.Value}";
            value.ToolTip = $"{metric.Left.Label}: {metric.Left.Value}; {metric.Right.Label}: {metric.Right.Value}";
            System.Windows.Automation.AutomationProperties.SetName(value, (string)value.ToolTip);
            System.Windows.Automation.AutomationProperties.SetName(progress, metric.Title);
            progress.Visibility = metric.Percent.HasValue ? Visibility.Visible : Visibility.Collapsed;
            progress.Value = metric.Percent is double pct && double.IsFinite(pct)
                ? Math.Clamp(pct, 0, 100)
                : 0;
        }
        SetMetric(display.Space, ViewNavigation.TxtCarrierSpaceTitle, ViewNavigation.TxtCarrierSpaceValue, ViewNavigation.CarrierSpaceProgress);
        SetMetric(display.Finance, ViewNavigation.TxtCarrierFinanceTitle, ViewNavigation.TxtCarrierFinanceValue, ViewNavigation.CarrierFinanceProgress);
        SetMetric(display.Fuel, ViewNavigation.TxtCarrierFuelTitle, ViewNavigation.TxtCarrierFuelValue, ViewNavigation.CarrierFuelProgress);
        ViewNavigation.CarrierJumpRows.ItemsSource = display.Jump;
        ViewNavigation.CarrierCards.Visibility = display.HasCarrier ? Visibility.Visible : Visibility.Collapsed;
        ViewNavigation.CarrierJumpCard.Visibility = display.HasJump ? Visibility.Visible : Visibility.Collapsed;
        ViewNavigation.GridCarrier.Columns[0].Header = display.FieldHeader;
        ViewNavigation.GridCarrier.Columns[1].Header = display.ValueHeader;
        if (ViewNavigation.GridCarrier.ItemsSource is not IReadOnlyList<CarrierRow> currentRows || !currentRows.SequenceEqual(display.Rows))
            ViewNavigation.GridCarrier.ItemsSource = display.Rows;
        ViewNavigation.GridCarrier.Visibility = display.Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ChkEnableSpanshSystemData_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableSpanshSystemData = sv.ChkEnableSpanshSystemData.IsChecked == true;
        TrySaveConfig("Spansh System Data Toggle");
        UpdateV3IntegrationsVisibility();
        RefreshServiceHealthUi();
    }


    private void UpdateDashboardUi(ShipState s)
    {
        var text = DashboardTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        bool hasSessionData = s.CommanderName != "CMDR DESCONOCIDO";
        string shipName = !hasSessionData && s.ShipName == "SIN SEÑAL" ? text["noSignal"] : s.ShipName;
        TxtModeBadge.Text = s.IsGameDetected ? text["online"] : text["inactive"];
        TxtShipTitle.Text = $"{shipName} [{s.ShipIdent}]";
        TxtShipSubHeader.Text = s.ShipType;
        TxtDashboardCommander.Text = hasSessionData ? s.CommanderName : text["unknownCommander"];
        RefreshServiceHealthUi(sanitizedStateOverride: s);
        TxtDashboardShip.Text = $"{shipName} [{s.ShipIdent}] · {s.ShipType}";
        TxtDashboardSystem.Text = s.CurrentSystem;
        TxtDashboardLocation.Text = !string.IsNullOrEmpty(s.DestinationName)
            ? $"{text["destination"]}: {s.DestinationName}"
            : !string.IsNullOrEmpty(s.StationName)
                ? $"{text["station"]}: {s.StationName}"
                : !string.IsNullOrEmpty(s.BodyName)
                    ? $"{text["body"]}: {s.BodyName}"
                    : hasSessionData ? text["deepSpace"] : "---";
        var currentWaypointIndex = FindCurrentWaypointIndex(s.NavRoute);
        var nextWaypoint = ResolveNextNavWaypoint(s.NavRoute, currentWaypointIndex);
        string routeText = nextWaypoint == null
            ? text["noNextJump"]
            : $"{nextWaypoint.StarSystem} · {nextWaypoint.StepDistanceLy.ToString("0.0", culture)} {text["lightYears"]} · {text["remainingJumps"]}: {Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, currentWaypointIndex))}";
        if (!string.Equals(TxtDashboardRoute.Text, routeText, StringComparison.Ordinal))
            TxtDashboardRoute.Text = routeText;
        RefreshHeaderModules(s);

        if (!ReferenceEquals(s.RecentEvents, _lastDashActivitySource) ||
            !string.Equals(_uiLanguage, _lastDashActivityLang, StringComparison.Ordinal))
        {
            _lastDashActivitySource = s.RecentEvents;
            _lastDashActivityLang = _uiLanguage;
            var entry = s.RecentEvents.Count > 0 ? JournalTranslations.Present(s.RecentEvents[0], _uiLanguage) : null;
            string activityText = entry is null
                ? text["waitingEvents"]
                : $"{entry.Timestamp} · {entry.EventType}: {entry.Summary}";
            if (!string.Equals(TxtDashboardActivity.Text, activityText, StringComparison.Ordinal))
                TxtDashboardActivity.Text = activityText;
        }
    }


    private void UpdateFlightUi(ShipState s)
    {
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        // Pips
        TxtPipSys.Text = s.HasStatusTelemetry ? s.PipsSys.ToString("0.0", culture) : "---";
        TxtPipEng.Text = s.HasStatusTelemetry ? s.PipsEng.ToString("0.0", culture) : "---";
        TxtPipWep.Text = s.HasStatusTelemetry ? s.PipsWep.ToString("0.0", culture) : "---";

        // Cockpit ship systems matrix
        RenderCockpitSystemCards(s);

        // Navigation
        ViewNavigation.TxtNavSystem.Text = s.CurrentSystem;
        ViewNavigation.TxtNavSecurity.Text = s.SecurityLevel;
        ViewNavigation.TxtNavEconomy.Text = s.Economy;
        ViewNavigation.TxtNavAllegiance.Text = s.AllegianceIsFallback ? flight["independent"] : s.Allegiance;
        ViewNavigation.TxtNavBody.Text = !string.IsNullOrEmpty(s.StationName)
            ? $"{s.StationName} ({flight["docked"]})"
            : string.IsNullOrEmpty(s.BodyName) ? "---" : s.BodyName;
        var navSurfKey = (s.HasLatLong, s.Latitude, s.Longitude, s.Altitude, s.Heading, _uiLanguage);
        if (_lastNavSurfaceKey != navSurfKey)
        {
            _lastNavSurfaceKey = navSurfKey;
            ViewNavigation.TxtNavSurface.Text = s.HasLatLong
                ? $"LAT: {s.Latitude.ToString("0.0000", culture)}°  |  LON: {s.Longitude.ToString("0.0000", culture)}°\nALT: {s.Altitude.ToString("0.0", culture)} m  |  {flight["heading"]}: {s.Heading.ToString("0", culture)}°"
                : flight["noSurface"];
        }
        var onFootKey = (s.RawFlags2, s.Oxygen, s.Health, s.TemperatureKelvin, s.Gravity, s.SelectedWeapon ?? "", s.ActiveSuit ?? "", s.ActiveSuitLoadout ?? "", _uiLanguage);
        if (_lastOnFootUiKey != onFootKey)
        {
            _lastOnFootUiKey = onFootKey;
            TxtOnFootStatus.Text = FlightTranslations.OnFootStatus(s, _uiLanguage);
            TxtOnFootOxygen.Text = s.Oxygen.HasValue ? $"{(s.Oxygen.Value * 100).ToString("0.#", culture)}%" : "---";
            TxtOnFootHealth.Text = s.Health.HasValue ? $"{(s.Health.Value * 100).ToString("0.#", culture)}%" : "---";
            TxtOnFootTemperature.Text = s.TemperatureKelvin.HasValue ? $"{s.TemperatureKelvin.Value.ToString("0.##", culture)} K" : "---";
            TxtOnFootGravity.Text = s.Gravity.HasValue ? $"{s.Gravity.Value.ToString("0.##", culture)} G" : "---";
            TxtOnFootWeapon.Text = string.IsNullOrWhiteSpace(s.SelectedWeapon) ? "---" : s.SelectedWeapon;
            TxtActiveSuit.Text = $"{flight["suit"]}: {(string.IsNullOrWhiteSpace(s.ActiveSuit) ? "---" : s.ActiveSuit)} · {flight["loadout"]}: {(string.IsNullOrWhiteSpace(s.ActiveSuitLoadout) ? "---" : s.ActiveSuitLoadout)}";
        }

        if (_lastRouteSummaryKey is not { } prevRouteKey ||
            !ReferenceEquals(prevRouteKey.Route, s.NavRoute) ||
            prevRouteKey.NoFuel != s.RouteHasNoFuelStar ||
            prevRouteKey.NextFuel != s.JumpsToNextFuelStar ||
            !string.Equals(prevRouteKey.Lang, _uiLanguage, StringComparison.Ordinal))
        {
            _lastRouteSummaryKey = (s.NavRoute, s.RouteHasNoFuelStar, s.JumpsToNextFuelStar, _uiLanguage);
            int curRouteIdx = FindCurrentWaypointIndex(s.NavRoute);
            int remRouteJumps = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curRouteIdx));
            string routeSummary = s.NavRoute.Count > 0
                ? string.Format(culture, flight["remaining"], remRouteJumps)
                : flight["noRoute"];
            if (s.NavRoute.Count > 1)
            {
                if (s.RouteHasNoFuelStar)
                    routeSummary += "  ·  ⚠ " + flight["routeNoFuelStar"];
                else if (s.JumpsToNextFuelStar is int nextFuel && nextFuel > 1)
                    routeSummary += "  ·  " + string.Format(culture, flight["routeNextFuelStar"], nextFuel);
            }
            ViewNavigation.TxtRouteSummary.Text = routeSummary;
        }

        UpdateCopilotTacticalUi(s, flight, culture);
        UpdateShipModulesAndVehiclesUi(s, flight, culture);
        UpdateExplorationProgressAndTracker(s);
        RefreshActiveCovasProfileUi();
    }

    private IReadOnlyList<ShipModuleItem>? _lastShipModulesSource;
    private string? _lastShipModulesLoadoutJson;
    private string? _lastShipModulesLang;
    private IReadOnlyList<MaterialItem>? _lastTraderMaterialsSource;
    private string? _lastTraderMaterialsLang;

    private void UpdateShipModulesAndVehiclesUi(
        ShipState s,
        IReadOnlyDictionary<string, string> flight,
        System.Globalization.CultureInfo culture)
    {
        if (s.InSRV || s.InFighter)
        {
            var vParts = new List<string>();
            if (s.InSRV)
            {
                vParts.Add(flight["vehicleSrv"]);
                vParts.Add($"{flight["srvHandbrake"]}: {flight[s.SrvHandbrake ? "active" : "inactive"]}");
                vParts.Add($"{flight["srvDriveAssist"]}: {flight[s.SrvDriveAssist ? "active" : "inactive"]}");
                vParts.Add($"{flight["srvTurret"]}: {flight[s.SrvUsingTurretView ? "active" : s.SrvTurretRetracted ? "srvRetracted" : "inactive"]}");
                if (s.SrvHighBeam)
                    vParts.Add(flight["srvHighBeam"]);
            }
            if (s.InFighter)
                vParts.Add(flight["vehicleFighter"]);
            TxtVehicleStatus.Text = string.Join("  ·  ", vParts);
            VehicleTelemetryCard.Visibility = Visibility.Visible;
        }
        else
        {
            VehicleTelemetryCard.Visibility = Visibility.Collapsed;
        }

        if (ReferenceEquals(_lastShipModulesSource, s.ShipModules) &&
            string.Equals(_lastShipModulesLoadoutJson, s.LastLoadoutJson, StringComparison.Ordinal) &&
            string.Equals(_lastShipModulesLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastShipModulesSource = s.ShipModules;
        _lastShipModulesLoadoutJson = s.LastLoadoutJson;
        _lastShipModulesLang = _uiLanguage;

        if (!ReferenceEquals(GridShipModules.ItemsSource, s.ShipModules))
            GridShipModules.ItemsSource = s.ShipModules;

        bool hasLoadout = !string.IsNullOrWhiteSpace(s.LastLoadoutJson);
        if (BtnExportEdsy is not null) BtnExportEdsy.IsEnabled = hasLoadout;
        if (BtnExportCoriolis is not null) BtnExportCoriolis.IsEnabled = hasLoadout;

        if (s.ShipModules.Count == 0)
        {
            TxtModulesPowerSummary.Text = flight["modulesWaiting"];
            TxtModulesAmmoSummary.Text = "";
            return;
        }

        double totalPower = 0;
        Span<double> powerByPriority = stackalloc double[6];
        List<string>? ammoItems = null;
        foreach (var m in s.ShipModules)
        {
            if (m.On && m.PowerDrawMw > 0)
            {
                totalPower += m.PowerDrawMw;
                if (m.Priority is >= 1 and <= 5)
                    powerByPriority[m.Priority] += m.PowerDrawMw;
            }
            if ((m.AmmoInClip.HasValue || m.AmmoInHopper.HasValue) && (ammoItems is null || ammoItems.Count < 8))
            {
                ammoItems ??= new List<string>(8);
                ammoItems.Add($"{m.DisplayName}: {m.AmmoDisplay}");
            }
        }

        var byPriority = new List<string>(5);
        for (int p = 1; p <= 5; p++)
        {
            double power = powerByPriority[p];
            if (power <= 0)
                continue;
            byPriority.Add(totalPower > 0
                ? $"P{p}: {power.ToString("0.00", culture)} MW ({Math.Round(power / totalPower * 100)}%)"
                : $"P{p}: {power.ToString("0.00", culture)} MW");
        }
        TxtModulesPowerSummary.Text = byPriority.Count > 0
            ? string.Format(culture, flight["modulesPowerSummary"], totalPower.ToString("0.00", culture), string.Join(" · ", byPriority))
            : string.Format(culture, flight["modulesCount"], s.ShipModules.Count);

        TxtModulesAmmoSummary.Text = ammoItems is { Count: > 0 }
            ? string.Format(culture, flight["modulesAmmoSummary"], string.Join(" · ", ammoItems))
            : "";
    }

    private void UpdateMaterialTraderSummary(ShipState s)
    {
        if (ViewInventory.TxtMaterialTraderSummary is null)
            return;

        if (ReferenceEquals(_lastTraderMaterialsSource, s.MaterialsInventory) &&
            string.Equals(_lastTraderMaterialsLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastTraderMaterialsSource = s.MaterialsInventory;
        _lastTraderMaterialsLang = _uiLanguage;

        var text = MaterialTranslations.ForLanguage(_uiLanguage);
        var parts = new List<string>();
        var fullHighGrade = s.MaterialsInventory
            .Where(static m => m.Grade is >= 4 && m.Count >= m.MaxCapacity)
            .Select(static m => $"{m.DisplayName} (G{m.Grade})")
            .Take(5)
            .ToList();
        if (fullHighGrade.Count > 0)
            parts.Add(string.Format(text["traderFullSummary"], string.Join(", ", fullHighGrade)));

        var wishlist = s.MaterialsInventory.Where(static m => m.WishlistTarget > 0).ToList();
        if (wishlist.Count > 0)
        {
            int met = wishlist.Count(static m => m.Count >= m.WishlistTarget);
            parts.Add(string.Format(text["wishlistSummary"], wishlist.Count, met));
        }

        ViewInventory.TxtMaterialTraderSummary.Text = string.Join("  ·  ", parts);
        ViewInventory.TxtMaterialTraderSummary.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void BtnToggleWishlist_Click(object sender, RoutedEventArgs e)
    {
        if (ViewInventory.GridMaterials.SelectedItem is not MaterialItem selected)
            return;

        lock (ConfigService.StateSyncRoot)
        {
            var wishlist = _configService.Current.MaterialWishlist ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (wishlist.ContainsKey(selected.Id))
            {
                wishlist.Remove(selected.Id);
            }
            else
            {
                int target = int.TryParse(ViewInventory.TxtWishlistTarget.Text.Trim(), out int parsed) && parsed > 0
                    ? Math.Min(parsed, selected.MaxCapacity)
                    : Math.Min(50, selected.MaxCapacity);
                wishlist[selected.Id] = target;
            }
        }

        TrySaveConfig("Toggle Wishlist");
    }


    private void UpdateCarrierAdvancedUi(ShipState s)
    {
        UpdateCarrierTritiumCalc(s);
        if (ViewNavigation.TxtCarrierMaterialsStatus is null || ViewNavigation.GridCarrierMaterials is null)
            return;

        string stationRaw = s.CarrierMaterialsStation ?? "";
        if (ReferenceEquals(s.CarrierMaterials, _lastCarrierMaterialsSource) &&
            string.Equals(stationRaw, _lastCarrierMaterialsStation, StringComparison.Ordinal) &&
            string.Equals(_uiLanguage, _lastCarrierMaterialsLang, StringComparison.Ordinal))
            return;
        _lastCarrierMaterialsSource = s.CarrierMaterials;
        _lastCarrierMaterialsStation = stationRaw;
        _lastCarrierMaterialsLang = _uiLanguage;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        if (s.CarrierMaterials.Count == 0)
        {
            ViewNavigation.TxtCarrierMaterialsStatus.Text = flight["fcMaterialsWaiting"];
        }
        else
        {
            string station = string.IsNullOrWhiteSpace(stationRaw) ? flight["fcFallbackName"] : stationRaw;
            ViewNavigation.TxtCarrierMaterialsStatus.Text = string.Format(culture, flight["fcMaterialsCount"], station, s.CarrierMaterials.Count);
        }

        if (!ReferenceEquals(ViewNavigation.GridCarrierMaterials.ItemsSource, s.CarrierMaterials))
            ViewNavigation.GridCarrierMaterials.ItemsSource = s.CarrierMaterials;
    }

    internal void TxtCarrierRouteLy_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_fileWatcher is null)
            return;
        UpdateCarrierTritiumCalc(GetDesktopSanitizedState());
    }

    private (long Fuel, long Used, string RouteText, string Language)? _lastTritiumCalcKey;

    private void UpdateCarrierTritiumCalc(ShipState s)
    {
        if (ViewNavigation.TxtCarrierTritiumResult is null || ViewNavigation.TxtCarrierRouteLy is null)
            return;

        long usedCapacity = s.Carrier?.Capacity is long cap && s.Carrier?.FreeSpace is long free
            ? Math.Max(0, cap - free)
            : Math.Max(0, s.Carrier?.Cargo ?? 0);
        long fuel = Math.Max(0, s.Carrier?.Fuel ?? 0);
        string routeText = ViewNavigation.TxtCarrierRouteLy.Text.Trim();
        var key = (fuel, usedCapacity, routeText, _uiLanguage);
        if (_lastTritiumCalcKey == key)
            return;
        _lastTritiumCalcKey = key;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        if (!(double.TryParse(routeText, System.Globalization.NumberStyles.Float, culture, out double totalLy) ||
              double.TryParse(routeText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out totalLy)) ||
            !double.IsFinite(totalLy) || totalLy <= 0)
        {
            ViewNavigation.TxtCarrierTritiumResult.Text = flight["tritiumPrompt"];
            return;
        }

        totalLy = Math.Min(totalLy, 100_000.0);
        long initialExtraMass = usedCapacity + fuel;

        int jumps = (int)Math.Ceiling(totalLy / 500.0);
        double remaining = totalLy;
        long totalTritium = 0;
        long simFuel = fuel;
        for (int i = 0; i < jumps; i++)
        {
            double leg = Math.Min(500.0, remaining);
            remaining -= leg;
            long stepCost = (long)Math.Round(5.0 + (leg / 8.0) * (1.0 + (usedCapacity + simFuel) / 25000.0));
            totalTritium += stepCost;
            simFuel = Math.Max(0, simFuel - stepCost);
        }

        int depotJumps = 0;
        long depotSimFuel = fuel;
        while (depotSimFuel > 0)
        {
            long legCost = (long)Math.Round(5.0 + (500.0 / 8.0) * (1.0 + (usedCapacity + depotSimFuel) / 25000.0));
            if (legCost <= 0 || depotSimFuel < legCost)
                break;
            depotSimFuel -= legCost;
            depotJumps++;
        }

        ViewNavigation.TxtCarrierTritiumResult.Text = string.Format(
            culture,
            flight["tritiumResult"],
            jumps,
            totalTritium,
            fuel,
            depotJumps,
            initialExtraMass);
    }

    private string _lastFactionsSignature = "";
    private IReadOnlyList<SystemFactionItem>? _lastUnifiedFactionsSysRef;
    private IReadOnlyList<EliteBgsFactionWatchItem>? _lastUnifiedFactionsWatchRef;
    private PowerplayTacticalSnapshot? _lastPpSnap;
    private string _lastPpLang = "";
    private WingSyncSnapshot? _lastWingSnap;
    private string _lastWingLang = "";
    private FuelAutonomySnapshot? _lastAutonomySnap;
    private RebuyAuditSnapshot? _lastRebuySnap;
    private string _lastAutonomyLang = "";
    private OutfittingComparatorSnapshot? _lastOutfittingCompSnap;
    private string _lastOutfittingCompLang = "";
    private (string System, string Body, double FuelMain, double FuelMax, double Hull, bool HasHull, CanopyBreachSnapshot Canopy, string Lang)? _lastRescueUiKey;
    private GroundConflictZoneSnapshot? _lastGczSnap;
    private string _lastGczLang = "";
    private FlightChecklistSnapshot? _lastChecklistSnap;

    private void UpdateBgsAndSystemNoteUi(ShipState s, ShipState? rawStateOverride = null)
    {
        var privacy = GetDesktopPrivacyFlags();
        var rawState = rawStateOverride ?? _fileWatcher.State;
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewNavigation.TxtPowerplaySummary is not null)
        {
            string ppText = string.IsNullOrWhiteSpace(s.PowerplaySummary)
                ? flight["bgsNoPowerplay"]
                : string.Format(flight["bgsPowerplay"], s.PowerplaySummary);
            if (!string.Equals(ppText, _lastPowerplaySummaryText, StringComparison.Ordinal))
            {
                _lastPowerplaySummaryText = ppText;
                ViewNavigation.TxtPowerplaySummary.Text = ppText;
            }
        }

        if (ViewNavigation.GridSystemFactions is not null &&
            (!ReferenceEquals(s.SystemFactions, _lastUnifiedFactionsSysRef) ||
             !ReferenceEquals(s.WatchedBgsFactions, _lastUnifiedFactionsWatchRef)))
        {
            _lastUnifiedFactionsSysRef = s.SystemFactions;
            _lastUnifiedFactionsWatchRef = s.WatchedBgsFactions;
            var unifiedFactions = UnifiedDataMerger.BuildUnifiedFactions(s, s.WatchedBgsFactions, includeRemoteWatchlist: true);
            string sig = string.Join('|', unifiedFactions.Select(static f => $"{f.Name}:{f.InfluenceDisplay}:{f.FactionState}:{f.SystemName}:{f.DataSource}"));
            if (!string.Equals(sig, _lastFactionsSignature, StringComparison.Ordinal))
            {
                _lastFactionsSignature = sig;
                ViewNavigation.GridSystemFactions.ItemsSource = unifiedFactions;
            }
        }

        UpdateBgsWatchlistDeltasUi(s.WatchedBgsFactions);

        bool validRawSystem = !string.IsNullOrWhiteSpace(rawState.CurrentSystem) &&
                              !string.Equals(rawState.CurrentSystem.Trim(), "---", StringComparison.Ordinal);

        if (ViewNavigation.TxtSystemNote is not null)
        {
            string noteKey = privacy.HideLocation ? StreamerPrivacyService.RedactedTag : rawState.CurrentSystem;
            if (!string.Equals(_lastSystemNoteLoaded, noteKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastSystemNoteLoaded = noteKey;
                ViewNavigation.TxtSystemNote.Text = privacy.HideLocation || !validRawSystem ? "" : (rawState.CurrentSystemNote ?? "");
            }
        }

        if (validRawSystem && !privacy.HideLocation && _configService.Current.EnableEdsmSync)
        {
            if (!string.Equals(_lastEdsmIntelSystem, rawState.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            {
                _lastEdsmIntelSystem = rawState.CurrentSystem;
                if (ViewNavigation.TxtEdsmSystemIntel is not null)
                {
                    ViewNavigation.TxtEdsmSystemIntel.Text = "";
                    ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
                }
                ObserveBackgroundTask("EDSM System Intel", FetchAndApplyEdsmIntelForSystemAsync(rawState.CurrentSystem));
            }
        }
        else if (ViewNavigation.TxtEdsmSystemIntel is not null &&
                 ViewNavigation.TxtEdsmSystemIntel.Visibility == Visibility.Visible)
        {
            ViewNavigation.TxtEdsmSystemIntel.Text = "";
            ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
        }

        if (validRawSystem &&
            !string.Equals(_lastEdsmDiscoverySystem, rawState.CurrentSystem, StringComparison.OrdinalIgnoreCase) &&
            _configService.Current.EnableEdsmSync)
        {
            _lastEdsmDiscoverySystem = rawState.CurrentSystem;
            ObserveBackgroundTask("EDSM Discovery Sync", _communitySync.FetchEdsmDiscoveryAndFactionsAsync(rawState.CurrentSystem));
        }
    }

    private string _lastBgsDeltaSignature = "";
    private string _lastPpTacticalSignature = "";
    private string _lastWingSyncUiSignature = "";

    private void UpdateBgsWatchlistDeltasUi(IReadOnlyList<EliteBgsFactionWatchItem> items)
    {
        if (ViewNavigation.BgsWatchlistDeltaPanel is null)
            return;

        var changes = _eliteBgsWatchlist.RecentChanges;
        bool bgsWatchEnabled = _configService.Current.EnableEliteBgsWatchlist;
        bool visible = bgsWatchEnabled || items.Count > 0 || changes.Count > 0;
        var privacy = GetDesktopPrivacyFlags();
        if (ReferenceEquals(items, _lastBgsDeltaItemsRef) &&
            ReferenceEquals(changes, _lastBgsDeltaChangesRef) &&
            bgsWatchEnabled == _lastBgsDeltaEnabled &&
            privacy.HideLocation == _lastBgsDeltaHideLoc &&
            string.Equals(_uiLanguage, _lastBgsDeltaLang, StringComparison.Ordinal))
        {
            return;
        }
        _lastBgsDeltaItemsRef = items;
        _lastBgsDeltaChangesRef = changes;
        _lastBgsDeltaEnabled = bgsWatchEnabled;
        _lastBgsDeltaHideLoc = privacy.HideLocation;
        _lastBgsDeltaLang = _uiLanguage;

        ViewNavigation.BgsWatchlistDeltaPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            return;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewNavigation.TxtBgsRecentChanges is not null)
        {
            if (changes.Count == 0)
            {
                ViewNavigation.TxtBgsRecentChanges.Text = flight["bgsWatchNoChanges"];
            }
            else
            {
                var latest = changes[0];
                string deltaStr = latest.DeltaPercent > 0
                    ? $"+{latest.DeltaPercent.ToString("0.0", UiCulture)}%"
                    : $"{latest.DeltaPercent.ToString("0.0", UiCulture)}%";
                ViewNavigation.TxtBgsRecentChanges.Text = string.Format(
                    flight["bgsWatchLatestChange"],
                    latest.FactionName,
                    privacy.HideLocation ? StreamerPrivacyService.RedactedTag : latest.SystemName,
                    deltaStr,
                    string.IsNullOrWhiteSpace(latest.CurrentState) ? "None" : latest.CurrentState);
            }
        }

        if (ViewNavigation.GridBgsWatchDeltas is not null)
        {
            string sig = $"{(privacy.HideLocation ? 1 : 0)}|" + string.Join('|', items.Select(static i => $"{i.FactionName}:{i.SystemName}:{i.InfluenceDisplay}:{i.InfluenceDeltaDisplay}:{i.StateTransitionDisplay}"));
            if (!string.Equals(sig, _lastBgsDeltaSignature, StringComparison.Ordinal))
            {
                _lastBgsDeltaSignature = sig;
                ViewNavigation.GridBgsWatchDeltas.ItemsSource = privacy.HideLocation
                    ? items.Select(static i => new EliteBgsFactionWatchItem
                    {
                        FactionName = i.FactionName,
                        SystemName = StreamerPrivacyService.RedactedTag,
                        InfluencePercent = i.InfluencePercent,
                        PreviousInfluencePercent = i.PreviousInfluencePercent,
                        State = i.State,
                        PreviousState = i.PreviousState,
                        ActiveStates = i.ActiveStates,
                        PendingStates = i.PendingStates,
                        DataSource = i.DataSource,
                        UpdatedAtUtc = i.UpdatedAtUtc
                    }).ToList()
                    : items.ToList();
                RefreshNavigationDeckBadges();
            }
        }
    }


    private void UpdatePowerplayTacticalUi(PowerplayTacticalSnapshot pp)
    {
        if (ViewNavigation.PowerplayTacticalCard is null)
            return;
        if (ReferenceEquals(pp, _lastPpSnap) && string.Equals(_uiLanguage, _lastPpLang, StringComparison.Ordinal))
            return;
        _lastPpSnap = pp;
        _lastPpLang = _uiLanguage;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewNavigation.TxtPowerplayRankSummary is not null)
        {
            ViewNavigation.TxtPowerplayRankSummary.Text = string.IsNullOrWhiteSpace(pp.PledgedPower)
                ? flight["ppUnpledged"]
                : string.Format(flight["ppRankSummary"], pp.PledgedPower, pp.Rank, pp.TotalMerits, pp.NextRankMerits, pp.RankProgressPercent);
        }

        if (ViewNavigation.BarPowerplayRank is not null)
            ViewNavigation.BarPowerplayRank.Value = double.IsFinite(pp.RankProgressPercent)
                ? Math.Clamp(pp.RankProgressPercent, 0, 100)
                : 0;

        if (ViewNavigation.TxtPowerplayMeritsRate is not null)
        {
            ViewNavigation.TxtPowerplayMeritsRate.Text = string.Format(
                flight["ppMeritsRate"],
                pp.SessionMerits,
                pp.MeritsPerHour,
                pp.WeeklyCycleMerits,
                pp.MeritsToNextRank);
        }

        if (ViewNavigation.TxtPowerplaySystemRole is not null)
        {
            var sys = pp.CurrentSystem;
            string ctrlPct = sys.ControlProgressPercent.HasValue
                ? $"{sys.ControlProgressPercent.Value.ToString("0.0", UiCulture)}%"
                : "—";
            ViewNavigation.TxtPowerplaySystemRole.Text = string.IsNullOrWhiteSpace(sys.ControllingPower) && string.IsNullOrWhiteSpace(sys.PowerplayState)
                ? flight["ppSystemNeutral"]
                : string.Format(flight["ppSystemStatusLine"], sys.SystemName, sys.TacticalRole.ToUpperInvariant(), string.IsNullOrWhiteSpace(sys.ControllingPower) ? "—" : sys.ControllingPower, string.IsNullOrWhiteSpace(sys.PowerplayState) ? "—" : sys.PowerplayState, ctrlPct);
        }

        if (ViewNavigation.GridPowerplaySuggestions is not null)
        {
            string sig = string.Join('|', pp.SuggestedActivities.Select(static a => $"{a.Priority}:{a.Activity}:{a.Reason}"));
            if (!string.Equals(sig, _lastPpTacticalSignature, StringComparison.Ordinal))
            {
                _lastPpTacticalSignature = sig;
                ViewNavigation.GridPowerplaySuggestions.ItemsSource = pp.SuggestedActivities;
        RefreshNavigationDeckBadges();
            }
        }
    }


    private void UpdateWingSyncUi(WingSyncSnapshot wing)
    {
        if (ViewNavigation.WingSyncCard is null)
            return;
        if (ReferenceEquals(wing, _lastWingSnap) && string.Equals(_uiLanguage, _lastWingLang, StringComparison.Ordinal))
            return;
        _lastWingSnap = wing;
        _lastWingLang = _uiLanguage;

        bool visible = wing.Enabled || wing.Members.Count > 0;
        ViewNavigation.WingSyncCard.Visibility = Visibility.Visible;
        RefreshWingSyncStatusUi(wing);
        if (!visible)
        {
            if (ViewNavigation.TxtWingCardStatus is not null)
                ViewNavigation.TxtWingCardStatus.Text = "";
            if (ViewNavigation.GridWingMembers is not null)
            {
                _lastWingSyncUiSignature = "";
                ViewNavigation.GridWingMembers.ItemsSource = null;
            }
            RefreshNavigationDeckBadges();
            return;
        }

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewNavigation.TxtWingCardStatus is not null)
        {
            ViewNavigation.TxtWingCardStatus.Text = string.Format(
                flight["wingCardStatusLine"],
                wing.Mode.ToUpperInvariant(),
                string.IsNullOrWhiteSpace(wing.RoomId) ? "—" : wing.RoomId,
                wing.StatusText,
                wing.PeerCount);
        }

        if (ViewNavigation.GridWingMembers is not null)
        {
            string sig = string.Join('|', wing.Members.Select(static m => $"{m.Commander}:{m.DisplayLocation}:{m.VitalsDisplay}:{m.TargetOrAlertDisplay}:{m.ExobioDisplay}"));
            if (!string.Equals(sig, _lastWingSyncUiSignature, StringComparison.Ordinal))
            {
                _lastWingSyncUiSignature = sig;
                ViewNavigation.GridWingMembers.ItemsSource = wing.Members;
                RefreshNavigationDeckBadges();
            }
        }
    }


    private string _lastOutfittingMatchSignature = "";

    private bool _lastAutonomyHideCredits;

    private void UpdateAutonomyAndRebuyUi(FuelAutonomySnapshot autonomy, RebuyAuditSnapshot rebuy)
    {
        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        if (ReferenceEquals(autonomy, _lastAutonomySnap) &&
            ReferenceEquals(rebuy, _lastRebuySnap) &&
            hideCredits == _lastAutonomyHideCredits &&
            string.Equals(_uiLanguage, _lastAutonomyLang, StringComparison.Ordinal))
        {
            return;
        }
        _lastAutonomySnap = autonomy;
        _lastRebuySnap = rebuy;
        _lastAutonomyHideCredits = hideCredits;
        _lastAutonomyLang = _uiLanguage;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        if (TxtAutonomySummary is not null)
        {
            TxtAutonomySummary.Text = string.Format(
                culture,
                flight["autonomySummaryLine"],
                autonomy.AutonomyDisplay,
                autonomy.BurnRateTonsPerHour.ToString("0.00", culture),
                autonomy.CurrentJumpRangeLy.ToString("0.0", culture),
                autonomy.MaxJumpsRemaining,
                autonomy.TotalRangeRemainingLy.ToString("0", culture),
                autonomy.ActivePowerMw.ToString("0.0", culture),
                autonomy.ThermalState);
        }

        if (TxtRebuyAuditBadge is not null)
        {
            if (hideCredits)
            {
                TxtRebuyAuditBadge.Text = StreamerPrivacyService.RedactedTag;
                TxtRebuyAuditBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            }
            else if (rebuy.RebuyCost <= 0)
            {
                TxtRebuyAuditBadge.Text = flight["rebuyUnknownLine"];
                TxtRebuyAuditBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            }
            else
            {
                TxtRebuyAuditBadge.Text = string.Format(
                    culture,
                    flight["rebuyAuditLine"],
                    rebuy.RebuyCost.ToString("N0", culture),
                    rebuy.CoverageRatio.ToString("0.0", culture),
                    rebuy.MinimumSafeMultiplier,
                    rebuy.CargoValueAtRisk.ToString("N0", culture));
                string brushKey = rebuy.RiskLevel switch
                {
                    "critical" => "HudDangerBrush",
                    "warning" => "HudSecondaryBrush",
                    _ => "HudAccentBrush"
                };
                TxtRebuyAuditBadge.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            }
        }

        if (TxtAtRiskCapitalBanner is not null)
        {
            if (hideCredits)
            {
                TxtAtRiskCapitalBanner.Text = StreamerPrivacyService.RedactedTag;
                TxtAtRiskCapitalBanner.Visibility = Visibility.Visible;
                TxtAtRiskCapitalBanner.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            }
            else if (rebuy.TotalAtRiskCredits > 0)
            {
                TxtAtRiskCapitalBanner.Text = rebuy.AtRiskSummary;
                TxtAtRiskCapitalBanner.Visibility = Visibility.Visible;
                TxtAtRiskCapitalBanner.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    rebuy.HighGravityRiskWarning || rebuy.TotalAtRiskCredits >= 50_000_000 ? "HudDangerBrush" : "HudSecondaryBrush");
            }
            else
            {
                TxtAtRiskCapitalBanner.Text = "";
                TxtAtRiskCapitalBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    private ShipIntegritySnapshot? _lastShipIntegritySnap;
    private string _lastShipIntegrityLang = "";
    private bool _lastShipIntegrityHidden;

    private void UpdateShipIntegrityUi(ShipIntegritySnapshot snap)
    {
        var privacySettings = _streamerPrivacy.GetSettingsSnapshot();
        bool hideTargets = StreamerPrivacyService.ShouldRedact(privacySettings, "desktop") && privacySettings.HideTargetsAndCmdr;
        if (ReferenceEquals(snap, _lastShipIntegritySnap) &&
            string.Equals(_uiLanguage, _lastShipIntegrityLang, StringComparison.Ordinal) &&
            hideTargets == _lastShipIntegrityHidden)
        {
            return;
        }
        _lastShipIntegritySnap = snap;
        _lastShipIntegrityLang = _uiLanguage;
        _lastShipIntegrityHidden = hideTargets;

        var masked = StreamerPrivacyService.MaskShipIntegrity(snap, _fileWatcher.State, privacySettings, hideTargets, "desktop");
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        if (TxtShipIntegritySummary is not null)
            TxtShipIntegritySummary.Text = string.Format(UiCulture, flight["shipIntegrityLastRepairFmt"], masked.StatusSummary, masked.LastRepairedDisplay);

        if (TxtShipIntegrityBadge is not null)
        {
            TxtShipIntegrityBadge.Text = masked.DockedReminderActive
                ? flight["shipIntegrityDockedBadge"]
                : masked.NeedsAdvancedMaintenance
                    ? string.Format(UiCulture, flight["shipIntegrityWearBadge"], masked.EstimatedIntegrityPercent.ToString("0", UiCulture), masked.EffectiveHullResistancePercent.ToString("0", UiCulture))
                    : string.Format(UiCulture, flight["shipIntegrityOkBadge"], masked.EstimatedIntegrityPercent.ToString("0", UiCulture), masked.EffectiveHullResistancePercent.ToString("0", UiCulture));
            string brushKey = masked.DockedReminderActive ? "HudDangerBrush" : (masked.NeedsAdvancedMaintenance ? "HudSecondaryBrush" : "HudAccentBrush");
            TxtShipIntegrityBadge.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }

        if (BtnTogglePaintGuard is not null)
            BtnTogglePaintGuard.Opacity = masked.ProtectZeroPaintjob ? 1.0 : 0.72;
        if (TxtPaintGuardWarning is not null)
        {
            TxtPaintGuardWarning.Text = masked.PaintGuardMessage;
            TxtPaintGuardWarning.Visibility = !string.IsNullOrWhiteSpace(masked.PaintGuardMessage) ? Visibility.Visible : Visibility.Collapsed;
            TxtPaintGuardWarning.SetResourceReference(
                TextBlock.ForegroundProperty,
                masked.PaintGuardDockedWarningActive ? "HudDangerBrush" : "HudOkBrush");
        }
    }

    private void BtnTogglePaintGuard_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_shipIntegrity.Current.ProtectZeroPaintjob;
        var snap = _shipIntegrity.SetProtectZeroPaintjob(next);
        UpdateShipIntegrityUi(snap);
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(next ? flight["paintGuardOnToast"] : flight["paintGuardOffToast"]);
    }

    private void BtnShipIntegrityReset_Click(object sender, RoutedEventArgs e)
    {
        var snap = _shipIntegrity.MarkRepaired();
        UpdateShipIntegrityUi(snap);
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(flight["shipIntegrityRepairedToast"]);
    }


    private void UpdateOutfittingComparatorUi(OutfittingComparatorSnapshot snap)
    {
        if (ReferenceEquals(snap, _lastOutfittingCompSnap) &&
            string.Equals(_uiLanguage, _lastOutfittingCompLang, StringComparison.Ordinal))
        {
            return;
        }
        _lastOutfittingCompSnap = snap;
        _lastOutfittingCompLang = _uiLanguage;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (ViewInventory.TxtOutfittingCompareSummary is not null)
        {
            ViewInventory.TxtOutfittingCompareSummary.Text = snap.TargetModuleCount == 0 && snap.StationMatches.Count == 0
                ? ops["outfittingCompareEmpty"]
                : string.Format(
                    ops["outfittingCompareSummary"],
                    string.IsNullOrWhiteSpace(snap.TargetBuildName) ? "Live" : snap.TargetBuildName,
                    snap.MissingTargetCount,
                    snap.StationMatches.Count);
        }

        if (ViewInventory.GridOutfittingMatches is not null)
        {
            ViewInventory.GridOutfittingMatches.Visibility = snap.StationMatches.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            string sig = string.Join('|', snap.StationMatches.Select(static m => $"{m.MatchKind}:{m.ItemInternal}:{m.BuyPrice}"));
            if (!string.Equals(sig, _lastOutfittingMatchSignature, StringComparison.Ordinal))
            {
                _lastOutfittingMatchSignature = sig;
                ViewInventory.GridOutfittingMatches.ItemsSource = snap.StationMatches;
        RefreshInventoryDeckBadges();
            }
        }
    }


    internal void BtnSaveSystemNote_Click(object sender, RoutedEventArgs e)
    {
        string sys = _fileWatcher.State.CurrentSystem;
        if (string.IsNullOrWhiteSpace(sys) || string.Equals(sys.Trim(), "---", StringComparison.Ordinal))
        {
            SetStatusBarMessage($"⚠ {FlightTranslations.ForLanguage(_uiLanguage)["noteSystemUnknown"]}");
            return;
        }

        string note = ViewNavigation.TxtSystemNote.Text.Trim();
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(note))
                _configService.Current.SystemNotes.Remove(sys);
            else
                _configService.Current.SystemNotes[sys] = note;
        }
        TrySaveConfig("Save System Note");
        _fileWatcher.SyncCurrentSystemNote();
        if (_configService.Current.EnableEdsmSync)
            ObserveBackgroundTask("EDSM System Comment", _communitySync.SetEdsmSystemCommentAsync(sys, note));
        SetStatusBarMessage(string.Format(
            FlightTranslations.ForLanguage(_uiLanguage)["noteSaved"],
            GetDesktopPrivacyFlags().HideLocation ? StreamerPrivacyService.RedactedTag : sys));
    }

    internal async void BtnFetchEdsmIntel_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EDSM Intel", async () =>
        {
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                if (ViewNavigation.TxtEdsmSystemIntel is not null)
                {
                    ViewNavigation.TxtEdsmSystemIntel.Text = StreamerPrivacyService.RedactedTag;
                    ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Visible;
                }
                return;
            }
            string sys = _fileWatcher.State.CurrentSystem;
            if (string.IsNullOrWhiteSpace(sys) || string.Equals(sys.Trim(), "---", StringComparison.Ordinal))
                return;
            _lastEdsmIntelSystem = sys;
            await FetchAndApplyEdsmIntelForSystemAsync(sys);
        });

    private async Task FetchAndApplyEdsmIntelForSystemAsync(string systemName)
    {
        var intel = await _communitySync.FetchEdsmSystemIntelAsync(systemName);
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        if (intel is not null)
        {
            ApplyEdsmSystemIntel(intel);
        }
        else if (string.Equals(systemName, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase) &&
                 ViewNavigation.TxtEdsmSystemIntel is not null)
        {
            ViewNavigation.TxtEdsmSystemIntel.Text = "";
            ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyEdsmSystemIntel(EdsmSystemIntel intel)
    {
        if (ViewNavigation.TxtEdsmSystemIntel is null)
            return;
        if (!string.Equals(intel.SystemName, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            return;

        if (GetDesktopPrivacyFlags().HideLocation)
        {
            ViewNavigation.TxtEdsmSystemIntel.Text = "";
            ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
            return;
        }

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        ViewNavigation.TxtEdsmSystemIntel.Text = string.Format(
            culture,
            flight["edsmIntelSummary"],
            intel.TrafficDay,
            intel.TrafficWeek,
            intel.DeathsDay,
            intel.DeathsWeek);
        ViewNavigation.TxtEdsmSystemIntel.SetResourceReference(
            TextBlock.ForegroundProperty,
            intel.DeathsDay > 0 ? "HudDangerBrush" : "HudSecondaryBrush");
        ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(intel.RemoteComment) &&
            ViewNavigation.TxtSystemNote is not null &&
            string.IsNullOrWhiteSpace(ViewNavigation.TxtSystemNote.Text))
        {
            ViewNavigation.TxtSystemNote.Text = intel.RemoteComment;
            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _configService.Current.SystemNotes[intel.SystemName] = intel.RemoteComment;
            }
            TrySaveConfig("EDSM Intel Note");
            _fileWatcher.SyncCurrentSystemNote();
        }
    }


    private void UpdateSessionStatsUi(ShipState s)
    {
        if (TxtSessionStatsSummary is null)
            return;

        var st = s.SessionStats;
        var key = (_uiLanguage, st.NetCredits, st.CreditsPerHour, st.SystemsVisited, st.TotalDistanceLy, st.BodiesScanned, st.OrganicsAnalysed, st.MissionsCompleted);
        if (_lastSessionStatsKey == key)
            return;
        _lastSessionStatsKey = key;

        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        string sign = st.NetCredits >= 0 ? "+" : "";
        TxtSessionStatsSummary.Text = string.Format(
            culture,
            dash["sessionStatsSummary"],
            $"{sign}{st.NetCredits.ToString("N0", culture)}",
            st.CreditsPerHour.ToString("N0", culture),
            st.SystemsVisited,
            st.TotalDistanceLy.ToString("0.0", culture),
            st.BodiesScanned,
            st.OrganicsAnalysed,
            st.MissionsCompleted);
    }

    private void BtnResetSessionStats_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ResetSessionStats();
    }

    private void RefreshSessionLedgerUi()
    {
        if (GridSessionLedger is null)
            return;

        bool hideCredits = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideCredits;
        var snap = _sessionLedger.GetSnapshot(hideCredits);
        var culture = UiCulture;
        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        GridSessionLedger.ItemsSource = snap.Activities;

        if (TxtSessionLedgerComparison is not null)
        {
            string deltaVal = $"{(snap.DeltaVsAveragePercent >= 0 ? "+" : "")}{(snap.DeltaVsAveragePercent ?? 0).ToString("0.0", culture)}";
            string deltaStr = snap.DeltaVsAveragePercent.HasValue
                ? string.Format(culture, dash["ledgerDeltaAvg"], deltaVal, snap.HistoricalAvgCreditsPerHour.ToString("N0", culture))
                : "";
            string archivedText = string.Format(culture, dash["ledgerArchivedCount"], snap.RecentSessions.Count);
            TxtSessionLedgerComparison.Text =
                $"{snap.TotalNetCredits.ToString("N0", culture)} CR · {snap.TotalCreditsPerHour.ToString("N0", culture)} CR/h{deltaStr} · {archivedText}";
        }

        if (TxtSessionLedgerRareMats is not null)
        {
            if (snap.RareMaterialsCollected > 0 || snap.TopRareMaterials.Count > 0)
            {
                TxtSessionLedgerRareMats.Text = string.Format(culture, dash["ledgerRareMats"], snap.RareMaterialsCollected, string.Join(", ", snap.TopRareMaterials));
                TxtSessionLedgerRareMats.Visibility = Visibility.Visible;
            }
            else
            {
                TxtSessionLedgerRareMats.Visibility = Visibility.Collapsed;
            }
        }
    }


    private void BtnArchiveSessionLedger_Click(object sender, RoutedEventArgs e)
    {
        bool archived = _sessionLedger.ArchiveAndResetSession();
        RefreshSessionLedgerUi();
        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(dash[archived ? "ledgerArchivedOk" : "ledgerResetOk"]);
    }

    private void BtnExportSessionLedgerCsv_Click(object sender, RoutedEventArgs e) =>
        RunUi("Export Session Ledger", () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"hudnopy-session-ledger-{DateTime.Now:yyyyMMdd-HHmm}.csv",
                Filter = "CSV (*.csv)|*.csv|Markdown (*.md)|*.md"
            };
            if (dlg.ShowDialog(this) != true)
                return;
            if (JournalEventHelpers.HasReparsePointInPath(dlg.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
            string content = dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? _sessionLedger.ExportMarkdown(hideCredits)
                : _sessionLedger.ExportCsv(hideCredits);
            JournalEventHelpers.AtomicWriteUtf8File(dlg.FileName, content);
            SetStatusBarMessage($"⬇ {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusExportedFileFmt"], Path.GetFileName(dlg.FileName))}");
        });

    private void RefreshJournalHistoryList()
    {
        if (ViewActivity.CmbJournalHistoryFiles is null)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        var options = new List<FilterOption> { new("", ops["journalLiveSession"]) };
        string folder = _configService.Current.JournalFolderPath;
        if (Directory.Exists(folder))
        {
            try
            {
                foreach (var entry in JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true).Take(40))
                {
                    string timeStr = entry.LastWriteUtc.ToLocalTime().ToString("g", culture);
                    string label = entry.IsArchived
                        ? $"{entry.FileName} ({timeStr}) [ZIP]"
                        : $"{entry.FileName} ({timeStr})";
                    options.Add(new FilterOption(entry.FileName, label));
                }
            }
            catch
            {
                // Ignore directory access errors
            }
        }

        string current = ViewActivity.CmbJournalHistoryFiles.SelectedValue as string ?? "";
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            ViewActivity.CmbJournalHistoryFiles.ItemsSource = options;
            ViewActivity.CmbJournalHistoryFiles.SelectedValue = options.Any(o => o.Key == current) ? current : "";
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
    }

    internal void BtnRefreshJournalHistory_Click(object sender, RoutedEventArgs e)
    {
        RefreshJournalHistoryList();
    }

    internal async void CmbJournalHistoryFiles_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Load Historical Journal", async () =>
        {
            if (_suppressEvents || _fileWatcher is null || ViewActivity.CmbJournalHistoryFiles is null || ViewActivity.GridJournal is null)
                return;

            long seq = Interlocked.Increment(ref _journalHistorySeq);
            string selectedName = ViewActivity.CmbJournalHistoryFiles.SelectedValue as string ?? "";
            if (string.IsNullOrWhiteSpace(selectedName))
            {
                _viewingHistoricalJournal = false;
                _lastHistoricalJournalEntries = null;
                UpdateJournalUi(GetDesktopSanitizedState());
                return;
            }

            ViewActivity.CmbJournalHistoryFiles.IsEnabled = false;
            try
            {
                string folder = _configService.Current.JournalFolderPath;
                var entrySource = JournalArchiverService.TryFindJournalByName(folder, selectedName, includeArchives: true);
                var entries = await Task.Run(
                    () => entrySource is not null ? EliteFileWatcherService.LoadHistoricalJournal(entrySource) : new List<JournalEntryItem>(),
                    _windowLifetimeCts.Token);
                if (seq != Volatile.Read(ref _journalHistorySeq) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;

                _viewingHistoricalJournal = true;
                _lastHistoricalJournalEntries = entries;
                RefreshHistoricalJournalPrivacyUi();
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.CmbJournalHistoryFiles is not null)
                    ViewActivity.CmbJournalHistoryFiles.IsEnabled = true;
            }
        });

    private void RefreshHistoricalJournalPrivacyUi()
    {
        if (!_viewingHistoricalJournal || _lastHistoricalJournalEntries is null || ViewActivity.GridJournal is null)
            return;
        var privacy = GetDesktopPrivacyFlags();
        var rawState = _fileWatcher.State;
        bool redactHist = privacy.Active && (privacy.HideLocation || privacy.HideTargetsAndCmdr || privacy.HideCarrier || privacy.HideCredits);
        var presented = _lastHistoricalJournalEntries.Select(entry =>
        {
            if (!redactHist)
                return JournalTranslations.Present(entry, _uiLanguage);

            var item = entry.Snapshot();
            item.Summary = _streamerPrivacy.RedactFreeText(item.Summary, rawState, "desktop");
            if (item.SummaryArguments.Length > 0)
            {
                var argsCopy = new object?[item.SummaryArguments.Length];
                for (int idx = 0; idx < item.SummaryArguments.Length; idx++)
                {
                    argsCopy[idx] = item.SummaryArguments[idx] is string strArg
                        ? _streamerPrivacy.RedactFreeText(strArg, rawState, "desktop")
                        : item.SummaryArguments[idx];
                }
                item.SummaryArguments = argsCopy;
            }
            return JournalTranslations.Present(item, _uiLanguage);
        }).ToList();
        ViewActivity.GridJournal.ItemsSource = presented;
    }

    internal void BtnExportJournalCsv_Click(object sender, RoutedEventArgs e)
    {
        ExportJournalCurrentView(asJson: false);
    }

    internal void BtnExportJournalJson_Click(object sender, RoutedEventArgs e)
    {
        ExportJournalCurrentView(asJson: true);
    }

    internal void BtnExportUniversalCsv_Click(object sender, RoutedEventArgs e)
    {
        string dataset = (ViewActivity.CmbUniversalCsvDataset?.SelectedValue as string) ?? UniversalCsvExportService.DatasetJumps;
        var privacy = GetDesktopPrivacyFlags();
        var (ok, defaultName, csv) = UniversalCsvExportService.TryExport(
            dataset, _fileWatcher.State, privacy.HideLocation, privacy.HideCarrier, privacy.HideCredits);
        if (!ok)
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusUnsupportedCsvDataset"]}");
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = defaultName,
            DefaultExt = ".csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(dialog.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            // UniversalCsvExportService already prepends the single UTF-8 BOM required by Excel.
            JournalEventHelpers.AtomicWriteUtf8File(dialog.FileName, csv);
            SetStatusBarMessage($"✓ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["exportSuccess"], Path.GetFileName(dialog.FileName))}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CsvExport", $"Failed to export dataset '{dataset}': {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    private void ExportJournalCurrentView(bool asJson)
    {
        var rows = (ViewActivity.GridJournal.ItemsSource as IEnumerable<JournalEntryView>)?.ToList() ?? new List<JournalEntryView>();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"HUDnopy_Journal_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExt = asJson ? ".json" : ".csv",
            Filter = asJson ? "JSON (*.json)|*.json" : "CSV (*.csv)|*.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(dialog.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            if (asJson)
            {
                var payload = rows.Select(static r => new { r.Timestamp, r.EventType, r.Summary }).ToList();
                string json = System.Text.Json.JsonSerializer.Serialize(payload, HttpClientHeaderDefaults.IndentedJsonOptions);
                JournalEventHelpers.AtomicWriteUtf8File(dialog.FileName, json);
            }
            else
            {
                static string Csv(string v)
                {
                    string safe = v ?? "";
                    string trimmed = safe.TrimStart(' ');
                    if (safe.Length > 0 && (safe[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' ||
                        (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')))
                    {
                        safe = "'" + safe;
                    }
                    return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                }
                var lines = new List<string> { "Timestamp,EventType,Summary" };
                lines.AddRange(rows.Select(r => $"{Csv(r.Timestamp)},{Csv(r.EventType)},{Csv(r.Summary)}"));
                JournalEventHelpers.AtomicWriteUtf8File(dialog.FileName, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            }
            SetStatusBarMessage($"✓ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["exportSuccess"], Path.GetFileName(dialog.FileName))}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Journal.Export", $"Failed to export journal view: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    // =========================================================================
    // Galaxy Status (EDSM Server Status + EliteBGS Tick) & EDSY/Coriolis Export
    // =========================================================================

    /// <summary>
    /// Updates Dashboard and BGS panels with the latest Elite server status and galaxy BGS tick.
    /// </summary>
    private void UpdateGalaxyStatusUi(GalaxyStatusSnapshot snap)
    {
        var flight = FlightTranslations.ForLanguage(_uiLanguage);

        string serverText = string.IsNullOrWhiteSpace(snap.ServerMessage) ? "---" : snap.ServerMessage;
        string tickShort = "---";
        string tickFull = flight["bgsTickUnavailable"];

        if (snap.LastBgsTickUtc is DateTimeOffset tickUtc)
        {
            TimeSpan age = DateTimeOffset.UtcNow - tickUtc;
            string elapsed = age.TotalHours >= 1
                ? $"{(int)age.TotalHours}h {age.Minutes:D2}m"
                : $"{Math.Max(0, (int)age.TotalMinutes)}m";

            string utcStr = tickUtc.ToString("yyyy-MM-dd HH:mm", UiCulture);
            string localStr = tickUtc.ToLocalTime().ToString("t", UiCulture);
            tickShort = $"{localStr} ({elapsed})";
            tickFull = string.Format(flight["bgsTickInfo"], utcStr, localStr, elapsed);
        }

        if (TxtGalaxyStatusSummary is not null)
            TxtGalaxyStatusSummary.Text = string.Format(flight["galaxyServerStatus"], serverText, tickShort);

        if (ViewNavigation.TxtBgsTickInfo is not null)
            ViewNavigation.TxtBgsTickInfo.Text = tickFull;
    }

    private async void BtnRefreshGalaxyStatus_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Refresh Galaxy Status", async () =>
        {
            if (BtnRefreshGalaxyStatus is not null)
                BtnRefreshGalaxyStatus.IsEnabled = false;
            try
            {
                var snap = await _galaxyStatus.RefreshAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                UpdateGalaxyStatusUi(snap);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && BtnRefreshGalaxyStatus is not null)
                    BtnRefreshGalaxyStatus.IsEnabled = true;
            }
        });

    private void BtnExportEdsy_Click(object sender, RoutedEventArgs e)
    {
        var privacy = GetDesktopPrivacyFlags();
        if (privacy.HideTargetsAndCmdr || privacy.HideCredits)
        {
            SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
            return;
        }
        string? url = ShipLoadoutExportService.BuildEdsyUrl(_fileWatcher.State.LastLoadoutJson);
        OpenExternalLoadoutUrl(url);
    }

    private void BtnExportCoriolis_Click(object sender, RoutedEventArgs e)
    {
        var privacy = GetDesktopPrivacyFlags();
        if (privacy.HideTargetsAndCmdr || privacy.HideCredits)
        {
            SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
            return;
        }
        string? url = ShipLoadoutExportService.BuildCoriolisUrl(_fileWatcher.State.LastLoadoutJson);
        OpenExternalLoadoutUrl(url);
    }

    private int? _lastAnnouncedLandingPad;
    private string _lastAnnouncedLandingStation = "";
    private int _lastCarrierCountdownStage;
    private DateTimeOffset? _lastCarrierDepartureTime;

    /// <summary>
    /// Shows starport landing pad spatial guidance on DockingGranted and announces it via TTS.
    /// </summary>
    private void UpdateLandingPadUi(ShipState s)
    {
        if (LandingPadCard is null || TxtLandingPadStation is null || TxtLandingPadGuidance is null || TxtLandingPadDiagram is null)
            return;

        if (s.AssignedLandingPad is not int pad || pad <= 0)
        {
            _lastLandingPadUiKey = null;
            LandingPadCard.Visibility = Visibility.Collapsed;
            _lastAnnouncedLandingPad = null;
            _lastAnnouncedLandingStation = "";
            return;
        }

        string rawStation = string.IsNullOrWhiteSpace(_fileWatcher.State.AssignedLandingStation)
            ? _fileWatcher.State.CurrentSystem
            : _fileWatcher.State.AssignedLandingStation;
        string station = string.IsNullOrWhiteSpace(s.AssignedLandingStation) ? s.CurrentSystem : s.AssignedLandingStation;
        var padKey = (pad, s.AssignedLandingStationType ?? "", station, rawStation, _uiLanguage);
        if (_lastLandingPadUiKey == padKey)
            return;
        _lastLandingPadUiKey = padKey;

        var info = LandingPadLocatorService.Resolve(pad, s.AssignedLandingStationType);
        string guidance = info.FormatGuidance(_uiLanguage);

        TxtLandingPadStation.Text = $"🛬 {station.ToUpperInvariant()}";
        TxtLandingPadGuidance.Text = guidance;
        TxtLandingPadDiagram.Text = info.BuildBayIndicator();
        LandingPadCard.Visibility = Visibility.Visible;

        if (_lastAnnouncedLandingPad != pad || !string.Equals(_lastAnnouncedLandingStation, rawStation, StringComparison.OrdinalIgnoreCase))
        {
            _lastAnnouncedLandingPad = pad;
            _lastAnnouncedLandingStation = rawStation;
            _alertSpeechService.SpeakCustomText(guidance);
        }
    }

    /// <summary>
    /// Updates live Fleet Carrier jump countdown (with voice alerts at 10m, 3m lockdown, and 1m)
    /// and estimates financial upkeep runway in weeks and months.
    /// </summary>
    private void UpdateCarrierCountdownAndRunway(ShipState s)
    {
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        if (ViewNavigation.TxtCarrierUpkeepRunway is not null)
        {
            var runwayKey = (s.Carrier?.Balance, _uiLanguage);
            if (_lastCarrierRunwayKey != runwayKey)
            {
                _lastCarrierRunwayKey = runwayKey;
                if (s.Carrier?.Balance is long bal && bal > 0)
                {
                    // Base Fleet Carrier upkeep is 5,000,000 CR/week (core hull); typical equipped carriers range 10-25M/week.
                    const double baseWeeklyUpkeep = 5_000_000.0;
                    const double typicalWeeklyUpkeep = 15_000_000.0;
                    double weeksBase = bal / baseWeeklyUpkeep;
                    double weeksTypical = bal / typicalWeeklyUpkeep;
                    double monthsTypical = weeksTypical / 4.345;
                    ViewNavigation.TxtCarrierUpkeepRunway.Text = string.Format(
                        culture,
                        flight["carrierUpkeepRunway"],
                        Math.Floor(weeksBase).ToString("N0", culture),
                        Math.Floor(weeksTypical).ToString("N0", culture),
                        monthsTypical.ToString("0.0", culture));
                }
                else
                {
                    ViewNavigation.TxtCarrierUpkeepRunway.Text = "";
                }
            }
        }

        if (ViewNavigation.TxtCarrierJumpCountdown is null)
            return;

        if (s.Carrier?.DepartureTime is DateTimeOffset dep)
        {
            if (_lastCarrierDepartureTime != dep)
            {
                _lastCarrierDepartureTime = dep;
                _lastCarrierCountdownStage = 0;
            }

            TimeSpan rem = dep - DateTimeOffset.UtcNow;
            if (rem > TimeSpan.Zero)
            {
                ViewNavigation.TxtCarrierJumpCountdown.Text = $"⏱ T-{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
                ViewNavigation.TxtCarrierJumpCountdown.Visibility = Visibility.Visible;

                int stage = rem.TotalMinutes <= 1.0 ? 3 : rem.TotalMinutes <= 3.3 ? 2 : rem.TotalMinutes <= 10.0 ? 1 : 0;
                if (stage > _lastCarrierCountdownStage)
                {
                    _lastCarrierCountdownStage = stage;
                    string key = stage == 3 ? "carrierJumpVoice1m" : stage == 2 ? "carrierJumpVoiceLockdown" : "carrierJumpVoice10m";
                    _alertSpeechService.SpeakCustomText(flight[key]);
                }
                return;
            }
        }

        ViewNavigation.TxtCarrierJumpCountdown.Visibility = Visibility.Collapsed;
    }

    private ExpeditionStatsSnapshot? _lastExpeditionStats;

    /// <summary>
    /// Dispatches live telemetry updates to the floating Click-Through Overlay and active desktop deck tiles.
    /// </summary>
    private void UpdateOverlayAndDeckLiveUi(ShipState s)
    {
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
            _overlayWindow.UpdateTelemetry(s, _uiLanguage, GetDesktopPrivacyFlags().HideCredits);
        RefreshDesktopDeckLiveStatesIfVisible(s);
    }

    private void ResetCommanderScopedUiCaches()
    {
        _lastSystemNoteLoaded = "";
        _lastEdsmIntelSystem = "";
        _lastEdsmDiscoverySystem = "";
        _lastExpeditionStats = null;

        var state = _fileWatcher.State;
        bool validSystem = !string.IsNullOrWhiteSpace(state.CurrentSystem) &&
                           !string.Equals(state.CurrentSystem.Trim(), "---", StringComparison.Ordinal);
        if (ViewNavigation.TxtSystemNote is not null)
        {
            bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
            if (hideLocation)
            {
                _lastSystemNoteLoaded = "";
                ViewNavigation.TxtSystemNote.Text = "";
            }
            else
            {
                _lastSystemNoteLoaded = state.CurrentSystem ?? "";
                ViewNavigation.TxtSystemNote.Text = validSystem ? (state.CurrentSystemNote ?? "") : "";
            }
        }
        if (ViewNavigation.TxtEdsmSystemIntel is not null)
        {
            ViewNavigation.TxtEdsmSystemIntel.Text = "";
            ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
        }
        if (ViewActivity.TxtExpeditionSummary is not null)
        {
            ViewActivity.TxtExpeditionSummary.Text = "";
            ViewActivity.TxtExpeditionSummary.Visibility = Visibility.Collapsed;
        }
        if (ViewActivity.BtnExportExpeditionMarkdown is not null)
            ViewActivity.BtnExportExpeditionMarkdown.IsEnabled = false;
        if (ViewActivity.GridCareerTrophies is not null)
            ViewActivity.GridCareerTrophies.ItemsSource = null;
        ViewActivity.GalaxyHeatmapView?.SetHeatmap(null);
        if (ViewActivity.CareerTrophyHeatmapPanel is not null)
            ViewActivity.CareerTrophyHeatmapPanel.Visibility = Visibility.Visible;
        RefreshOperationsAndActivityDeckBadges();

        ApplyMultiCmdrToUi();
    }

    internal async void BtnAnalyzeExpeditionHistory_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Analyze Expedition History", async () =>
        {
            if (ViewActivity.BtnAnalyzeExpeditionHistory is null || ViewActivity.TxtExpeditionSummary is null)
                return;

            ViewActivity.BtnAnalyzeExpeditionHistory.IsEnabled = false;
            try
            {
                string folder = _configService.Current.JournalFolderPath;
                string startFid = _commanderProfiles.ActiveFid;
                var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(folder, commanderFidFilter: startFid, ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                    !string.Equals(startFid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _lastExpeditionStats = stats;

                ViewActivity.TxtExpeditionSummary.Text = FormatExpeditionSummary(stats);
                ViewActivity.TxtExpeditionSummary.Visibility = Visibility.Visible;
                if (ViewActivity.BtnExportExpeditionMarkdown is not null)
                    ViewActivity.BtnExportExpeditionMarkdown.IsEnabled = stats.JournalsScanned > 0;
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.BtnAnalyzeExpeditionHistory is not null)
                    ViewActivity.BtnAnalyzeExpeditionHistory.IsEnabled = true;
            }
        });

    private string FormatExpeditionSummary(ExpeditionStatsSnapshot stats)
    {
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        return string.Format(
            culture,
            ops["expeditionSummary"],
            stats.JournalsScanned,
            stats.TotalJumps.ToString("N0", culture),
            stats.TotalDistanceLy.ToString("N1", culture),
            stats.UniqueSystems.ToString("N0", culture),
            stats.EarthLikeWorlds,
            stats.WaterWorlds,
            stats.AmmoniaWorlds,
            stats.OrganicsAnalysed,
            stats.MissionsCompleted,
            GetDesktopPrivacyFlags().HideCredits
                ? StreamerPrivacyService.RedactedTag
                : stats.TotalBountiesAndSalesCredits.ToString("N0", culture));
    }

    internal void BtnExportExpeditionMarkdown_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExpeditionStats is null)
            return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md",
            FileName = $"HUDnopy-Expedition-{DateTime.Now:yyyyMMdd}.md"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(dialog.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            var privacy = GetDesktopPrivacyFlags();
            string cmdrName = privacy.HideTargetsAndCmdr
                ? StreamerPrivacyService.RedactedTag
                : _fileWatcher.State.CommanderName;
            string md = _lastExpeditionStats.ToMarkdownReport(cmdrName);
            if (privacy.HideCredits)
            {
                string rawCredits = _lastExpeditionStats.TotalBountiesAndSalesCredits.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
                md = md.Replace($"{rawCredits} CR", StreamerPrivacyService.RedactedTag, StringComparison.Ordinal);
            }
            JournalEventHelpers.AtomicWriteUtf8File(dialog.FileName, md);
            SetStatusBarMessage($"✓ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["exportSuccess"], Path.GetFileName(dialog.FileName))}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Expedition.Export", $"Failed to export expedition Markdown report: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    private void OpenExternalLoadoutUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            SetStatusBarMessage($"⚠ {FlightTranslations.ForLanguage(_uiLanguage)["loadoutExportUnavailable"]}");
            return;
        }

        if (url.Length > 2000)
        {
            if (TrySetClipboardText(url))
                SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["loadoutUrlCopied"]);
            else
                SetStatusBarMessage($"⚠ {FlightTranslations.ForLanguage(_uiLanguage)["loadoutExportUnavailable"]}");
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            SetStatusBarMessage($"⚠ {FlightTranslations.ForLanguage(_uiLanguage)["loadoutExportUnavailable"]}");
            return;
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Loadout.Export", $"Failed to open external loadout URL: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    private void UpdateEmergencyRescueAndCanopyUi(ShipState state, CanopyBreachSnapshot canopy)
    {
        var rescueKey = (state.CurrentSystem ?? "", state.BodyName ?? "", state.FuelMain, state.FuelMax, state.HullHealth, state.HasHullTelemetry, canopy, _uiLanguage);
        if (_lastRescueUiKey is { } prevKey &&
            ReferenceEquals(prevKey.Canopy, canopy) &&
            string.Equals(prevKey.System, rescueKey.Item1, StringComparison.Ordinal) &&
            string.Equals(prevKey.Body, rescueKey.Item2, StringComparison.Ordinal) &&
            prevKey.FuelMain.Equals(rescueKey.Item3) &&
            prevKey.FuelMax.Equals(rescueKey.Item4) &&
            prevKey.Hull.Equals(rescueKey.Item5) &&
            prevKey.HasHull == rescueKey.Item6 &&
            string.Equals(prevKey.Lang, rescueKey.Item8, StringComparison.Ordinal))
        {
            return;
        }
        _lastRescueUiKey = rescueKey;

        _overlayWindow?.UpdateCanopyProtocol(canopy);
        if (TxtEmergencyStatus is null || TxtCanopyProtocol is null)
            return;

        var rescue = EmergencyRescueService.BuildSnapshot(state, canopy, _uiLanguage);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        TxtEmergencyStatus.Text = rescue.IsDistress
            ? $"⚠ {rescue.DistressReason} · {rescue.StarSystem} ({rescue.NearestBody})"
            : string.Format(culture, fl["rescueStatusLine"], rescue.StarSystem, rescue.NearestBody, rescue.FuelPercent.ToString("0.#", culture), rescue.HullPercent.ToString("0.#", culture));
        TxtEmergencyStatus.SetResourceReference(
            TextBlock.ForegroundProperty,
            rescue.IsCodeRed ? "HudDangerBrush" : (rescue.IsDistress ? "HudSecondaryBrush" : "HudMutedBrush"));

        TxtCanopyProtocol.Text = canopy.GuidanceText;
        TxtCanopyProtocol.SetResourceReference(
            TextBlock.ForegroundProperty,
            canopy.Active ? "HudDangerBrush" : "HudSecondaryBrush");

        if (BtnCopyRepairStation is not null)
        {
            BtnCopyRepairStation.Visibility = string.IsNullOrWhiteSpace(canopy.NearestRepairSystem)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        bool isDistress = rescue.IsDistress || canopy.Active;
        UpdateDeckTabBadge(BadgeFlightRescue, TxtBadgeFlightRescue, isDistress ? 1 : 0, isAlert: isDistress, customText: isDistress ? "!" : null);
        if (isDistress && !_wasFlightDistressActive && FlightResourcesDeckTabs is not null && TabFlightIntegrityRescue is not null)
            FlightResourcesDeckTabs.SelectedItem = TabFlightIntegrityRescue;
        _wasFlightDistressActive = isDistress;
    }

    private void UpdateGroundCzUi(GroundConflictZoneSnapshot gcz)
    {
        if (TxtGczStatus is null || TxtGczStats is null)
            return;
        if (ReferenceEquals(gcz, _lastGczSnap) && string.Equals(_uiLanguage, _lastGczLang, StringComparison.Ordinal))
            return;
        _lastGczSnap = gcz;
        _lastGczLang = _uiLanguage;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        TxtGczStatus.Text = gcz.StatusText;
        TxtGczStats.Text = string.Format(
            culture,
            ops["gczStatsLine"],
            gcz.SessionRounds,
            gcz.Wins,
            gcz.Losses,
            gcz.SessionKills,
            gcz.SessionBondCredits.ToString("N0", culture),
            gcz.CreditsPerHour.ToString("N0", culture));
        TxtGczStatus.SetResourceReference(
            TextBlock.ForegroundProperty,
            gcz.Active ? "HudAccentBrush" : "HudSecondaryBrush");
        _badgeGczActive = gcz.Active;
        RefreshCombatCompositeBadges();
    }

    private bool _lastChecklistHiddenCredits;

    private void UpdateFlightChecklistUi(FlightChecklistSnapshot snap)
    {
        if (LstFlightChecklist is null || TxtChecklistSummary is null)
            return;
        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        if (ReferenceEquals(snap, _lastChecklistSnap) && hideCredits == _lastChecklistHiddenCredits)
            return;
        _lastChecklistSnap = snap;
        _lastChecklistHiddenCredits = hideCredits;
        snap = StreamerPrivacyService.MaskFlightChecklist(snap, hideCredits);

        if (CmbChecklistProfile is not null)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try { CmbChecklistProfile.SelectedValue = snap.ProfileId; }
            finally { _suppressEvents = prev; }
        }

        TxtChecklistSummary.Text = snap.StatusSummary;
        TxtChecklistSummary.SetResourceReference(
            TextBlock.ForegroundProperty,
            snap.AutoWarningCount > 0 ? "HudDangerBrush" : (snap.CompletedCount == snap.TotalCount ? "HudOkBrush" : "HudSecondaryBrush"));
        LstFlightChecklist.ItemsSource = snap.Items;
        int incompleteCount = Math.Max(0, snap.TotalCount - snap.CompletedCount);
        UpdateDeckTabBadge(BadgeFlightChecklist, TxtBadgeFlightChecklist, incompleteCount, isAlert: snap.AutoWarningCount > 0);
    }

    internal void CmbChecklistProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || CmbChecklistProfile?.SelectedValue is not string profileId)
            return;
        _flightChecklist.SelectProfile(profileId);
    }

    internal void BtnChecklistCheckNext_Click(object sender, RoutedEventArgs e) =>
        RunUi("Checklist Check Next", () => _flightChecklist.CheckNextPending());

    internal void BtnChecklistReset_Click(object sender, RoutedEventArgs e) =>
        RunUi("Checklist Reset", () => _flightChecklist.ResetChecks());

    internal void BtnChecklistAddCustom_Click(object sender, RoutedEventArgs e) =>
        RunUi("Checklist Add Custom", () =>
        {
            if (TxtChecklistCustomItem is null)
                return;
            string label = TxtChecklistCustomItem.Text.Trim();
            if (_flightChecklist.AddCustomItem(label))
                TxtChecklistCustomItem.Text = "";
        });

    internal void ChecklistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { Tag: string id })
            _flightChecklist.ToggleItem(id);
    }

    internal async void BtnAnalyzeTrophies_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Analyze Career Trophies & Heatmap", async () =>
        {
            if (ViewActivity.BtnAnalyzeTrophies is null || ViewActivity.CareerTrophyHeatmapPanel is null)
                return;
            if (ViewActivity.ActJournalDeckTabs is not null)
                ViewActivity.ActJournalDeckTabs.SelectedIndex = 1;

            ViewActivity.BtnAnalyzeTrophies.IsEnabled = false;
            try
            {
                string folder = _configService.Current.JournalFolderPath;
                string startFid = _commanderProfiles.ActiveFid;
                var snap = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(folder, commanderFidFilter: startFid, ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                    !string.Equals(startFid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                var privacy = GetDesktopPrivacyFlags();
                bool hideLocation = privacy.HideLocation;
                bool hideCredits = privacy.HideCredits;
                ViewActivity.CareerTrophyHeatmapPanel.Visibility = Visibility.Visible;
                ViewActivity.GridCareerTrophies.ItemsSource = (hideLocation || hideCredits)
                    ? snap.Trophies.Select(t =>
                    {
                        bool maskLoc = hideLocation && !string.IsNullOrWhiteSpace(t.LocationDisplay);
                        bool maskCred = hideCredits && (t.Key.Contains("payout", StringComparison.OrdinalIgnoreCase) || t.Key.Contains("credit", StringComparison.OrdinalIgnoreCase) || t.ValueDisplay.Contains("CR", StringComparison.OrdinalIgnoreCase));
                        return (maskLoc || maskCred)
                            ? t with
                            {
                                ValueDisplay = maskCred ? StreamerPrivacyService.RedactedTag : t.ValueDisplay,
                                LocationDisplay = maskLoc ? StreamerPrivacyService.RedactedTag : t.LocationDisplay
                            }
                            : t;
                    }).ToList()
                    : snap.Trophies;
                ViewActivity.GalaxyHeatmapView.SetHeatmap(hideLocation ? null : snap);
                SetStatusBarMessage(string.Format(
                    UiCulture,
                    OperationsTranslations.ForLanguage(_uiLanguage)["trophiesSummaryStatus"],
                    snap.Trophies.Count,
                    snap.HeatmapCells.Count,
                    snap.JournalsScanned));
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.BtnAnalyzeTrophies is not null)
                    ViewActivity.BtnAnalyzeTrophies.IsEnabled = true;
                RefreshOperationsAndActivityDeckBadges();
            }
        });
}

