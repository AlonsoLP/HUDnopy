// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.ExplorationAndLore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Exploration UI for astrophoto, Galactic Codex, Lore Radar,
//              Buckyball splits, jump sandbox, pad guard, discovery cards, and surface nav.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy;

/// <summary>
/// Exploration, navigation, lore radar, and discovery cards UI logic for MainWindow.
/// </summary>
public partial class MainWindow
{
    private JumpSandboxTelemetrySnapshot? _lastSandboxTel;
    private string _lastSandboxLang = "";
    private string _lastAstroUiSig = "";
    private string _lastCodexUiSig = "";
    private string _lastLoreUiSig = "";
    private string _lastBuckyballUiSig = "";
    private string _lastPadGuardUiSig = "";

    private (IReadOnlyList<ExplorationBodyItem> Bodies, long Bucket30s, bool HideLoc, string Lang)? _lastAstroInputKey;
    private CodexTrackerSnapshot? _lastCodexSnap;
    private string _lastCodexLang = "";
    private bool _lastCodexHideLoc;
    private LoreRadarSnapshot? _lastLoreSnap;
    private string _lastLoreLang = "";
    private bool _lastLoreHideLoc;
    private BuckyballTimerSnapshot? _lastBuckyballSnap;
    private string _lastBuckyballLang = "";
    private bool _lastBuckyballHideLoc;
    private (string ShipType, string ShipTypeInternal, string DestName, string DestSys, string AssignedStation, string AssignedStationType, string CurSys, IReadOnlyList<MissionItem> Missions, SpanshSystemSnapshot? SpanshSnap, bool HideLoc, string Lang)? _lastPadGuardInputKey;
    private (bool HasLatLong, string Body, string Sys, double Lat, double Lon, double Alt, double Hdg, string Lang)? _lastSurfaceCoordsKey;
    private (PlanetaryNavigationSnapshot Snap, bool HasLatLong, double Heading, bool HideLoc, bool TargetFocused, string Lang)? _lastPlanetaryNavUiKey;

    private void UpdateAstrophotographyUi(ShipState state)
    {
        if (ViewNavigation.AstrophotographyCard is null || ViewNavigation.GridAstrophotography is null || ViewNavigation.TxtAstrophotographySummary is null)
            return;

        bool privacyHide = GetDesktopPrivacyFlags().HideLocation;
        long astroBucket30s = state.ExplorationBodies.Count > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 : 0;
        if (_lastAstroInputKey is { } prevAstro &&
            ReferenceEquals(prevAstro.Bodies, state.ExplorationBodies) &&
            prevAstro.Bucket30s == astroBucket30s &&
            prevAstro.HideLoc == privacyHide &&
            string.Equals(prevAstro.Lang, _uiLanguage, StringComparison.Ordinal))
        {
            return;
        }
        _lastAstroInputKey = (state.ExplorationBodies, astroBucket30s, privacyHide, _uiLanguage);

        var snap = AstrophotographyService.Evaluate(state, language: _uiLanguage, hideLocation: privacyHide);
        bool visible = snap.OpportunityCount > 0;
        ViewNavigation.AstrophotographyCard.Visibility = Visibility.Visible;
        if (!visible)
        {
            if (_lastAstroUiSig.Length > 0)
            {
                _lastAstroUiSig = "";
                if (ViewNavigation.TxtAstrophotographySummary is not null)
                    ViewNavigation.TxtAstrophotographySummary.Text = "";
                ViewNavigation.GridAstrophotography.ItemsSource = null;
                RefreshNavigationDeckBadges();
            }
            return;
        }

        string sig = $"{_uiLanguage}|{privacyHide}|{snap.Summary}|{snap.OpportunityCount}|{(snap.Opportunities.Count > 0 ? snap.Opportunities[0].Summary : "")}";
        if (string.Equals(sig, _lastAstroUiSig, StringComparison.Ordinal))
            return;
        _lastAstroUiSig = sig;
        ViewNavigation.TxtAstrophotographySummary.Text = snap.Summary;
        ViewNavigation.GridAstrophotography.ItemsSource = snap.Opportunities;
    }

    private void UpdateCodexTrackerUi()
    {
        if (ViewNavigation.TxtCodexSummary is null || ViewNavigation.GridCodexRegions is null)
            return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        var snap = _codexTracker.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
        if (ReferenceEquals(snap, _lastCodexSnap) &&
            string.Equals(_uiLanguage, _lastCodexLang, StringComparison.Ordinal) &&
            hideLocation == _lastCodexHideLoc)
            return;
        _lastCodexSnap = snap;
        _lastCodexLang = _uiLanguage;
        _lastCodexHideLoc = hideLocation;
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{snap.Summary}|" +
            string.Join('|', snap.Regions.Select(static r => $"{r.RegionName}:{r.DiscoveredCount}:{r.TargetChecklistCount}:{r.MissingHighlights}"));
        if (string.Equals(sig, _lastCodexUiSig, StringComparison.Ordinal))
            return;
        _lastCodexUiSig = sig;
        ViewNavigation.TxtCodexSummary.Text = snap.Summary;
        ViewNavigation.GridCodexRegions.ItemsSource = snap.Regions;
        RefreshNavigationDeckBadges();
    }

    private void UpdateLoreRadarUi()
    {
        if (ViewNavigation.TxtLoreSummary is null || ViewNavigation.GridLoreRadar is null)
            return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        var snap = _loreRadar.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
        if (ReferenceEquals(snap, _lastLoreSnap) &&
            string.Equals(_uiLanguage, _lastLoreLang, StringComparison.Ordinal) &&
            hideLocation == _lastLoreHideLoc)
            return;
        _lastLoreSnap = snap;
        _lastLoreLang = _uiLanguage;
        _lastLoreHideLoc = hideLocation;
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{snap.Summary}|{snap.AlertBanner}|" +
            string.Join('|', snap.NearestLandmarks.Select(static l => $"{l.Id}:{l.IsVisited}:{l.DistanceDisplay}:{l.SystemName}"));
        if (string.Equals(sig, _lastLoreUiSig, StringComparison.Ordinal))
            return;
        _lastLoreUiSig = sig;
        ViewNavigation.TxtLoreSummary.Text = snap.Summary;
        if (ViewNavigation.TxtLoreAlertBanner is not null)
        {
            bool hasAlert = !string.IsNullOrWhiteSpace(snap.AlertBanner);
            ViewNavigation.TxtLoreAlertBanner.Text = snap.AlertBanner;
            ViewNavigation.TxtLoreAlertBanner.Visibility = hasAlert ? Visibility.Visible : Visibility.Collapsed;
        }
        ViewNavigation.GridLoreRadar.ItemsSource = snap.NearestLandmarks;
        RefreshNavigationDeckBadges();
    }

    internal async void BtnScanCodexHistory_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Scan Codex History", async () =>
        {
            if (ViewNavigation.BtnScanCodexHistory is not null)
                ViewNavigation.BtnScanCodexHistory.IsEnabled = false;
            try
            {
                string startFid = _commanderProfiles.ActiveFid;
                await _codexTracker.ScanHistoricalCodexAsync(
                    _configService.Current.JournalFolderPath,
                    startFid,
                    _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                    !string.Equals(startFid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _lastCodexSnap = null;
                _lastCodexUiSig = "";
                UpdateCodexTrackerUi();
                SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["codexScanDoneToast"]);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewNavigation.BtnScanCodexHistory is not null)
                    ViewNavigation.BtnScanCodexHistory.IsEnabled = true;
            }
        });

    internal void BtnMarkLoreVisited_Click(object sender, RoutedEventArgs e)
    {
        var target = ViewNavigation.GridLoreRadar?.SelectedItem as LoreLandmarkRow ??
                     (ViewNavigation.GridLoreRadar?.ItemsSource as IEnumerable<LoreLandmarkRow>)?.FirstOrDefault(r => !r.IsVisited);
        if (target is null)
            return;

        _loreRadar.MarkVisited(target.Id, !target.IsVisited);
        UpdateLoreRadarUi();
        SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["loreVisitedToast"]);
    }

    private void UpdateBuckyballTimerUi()
    {
        if (ViewNavigation.TxtBuckyballSummary is null)
            return;

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        var snap = _buckyballTimer.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
        if (ReferenceEquals(snap, _lastBuckyballSnap) &&
            string.Equals(_uiLanguage, _lastBuckyballLang, StringComparison.Ordinal) &&
            hideLocation == _lastBuckyballHideLoc)
            return;
        _lastBuckyballSnap = snap;
        _lastBuckyballLang = _uiLanguage;
        _lastBuckyballHideLoc = hideLocation;
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{snap.RunStatusBadge}|{snap.Summary}|{snap.CurrentShipType}|{snap.ActiveStationTarget}|{snap.CurrentDockingDisplay}|{snap.CurrentSplits.Count}|{snap.PersonalBests.Count}";
        if (string.Equals(sig, _lastBuckyballUiSig, StringComparison.Ordinal))
            return;
        _lastBuckyballUiSig = sig;

        if (ViewNavigation.TxtBuckyballBadge is not null)
            ViewNavigation.TxtBuckyballBadge.Text = snap.RunStatusBadge;
        ViewNavigation.TxtBuckyballSummary.Text = snap.Summary;
        if (ViewNavigation.TxtBuckyballDockingInfo is not null)
            ViewNavigation.TxtBuckyballDockingInfo.Text = string.Format(
                UiCulture,
                FlightTranslations.ForLanguage(_uiLanguage)["buckyballDockMetaFmt"],
                snap.CurrentShipType,
                snap.ActiveStationTarget,
                snap.CurrentDockingDisplay);
        if (ViewNavigation.GridBuckyballSplits is not null)
            ViewNavigation.GridBuckyballSplits.ItemsSource = snap.CurrentSplits;
        RefreshNavigationDeckBadges();
        if (ViewNavigation.GridDockingPbs is not null)
            ViewNavigation.GridDockingPbs.ItemsSource = snap.PersonalBests;
    }

    internal void BtnBuckyballStart_Click(object sender, RoutedEventArgs e)
    {
        _buckyballTimer.StartManualRun();
        _lastBuckyballSnap = null;
        _lastBuckyballUiSig = "";
        UpdateBuckyballTimerUi();
    }

    internal void BtnBuckyballReset_Click(object sender, RoutedEventArgs e)
    {
        _buckyballTimer.ResetRun();
        _lastBuckyballSnap = null;
        _lastBuckyballUiSig = "";
        UpdateBuckyballTimerUi();
    }

    internal void BtnBuckyballExportCsv_Click(object sender, RoutedEventArgs e) =>
        RunUi("Export Buckyball CSV", () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                FileName = $"buckyball-splits-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv",
                DefaultExt = ".csv"
            };
            if (dlg.ShowDialog(this) != true)
                return;

            if (JournalEventHelpers.HasReparsePointInPath(dlg.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
            string csv = _buckyballTimer.ExportSplitsCsv(hideSensitiveLocation: hideLocation);
            // Preserve a single UTF-8 BOM for spreadsheet compatibility.
            JournalEventHelpers.AtomicWriteUtf8File(dlg.FileName, csv.StartsWith('\uFEFF') ? csv : "\uFEFF" + csv);
            SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["buckyballCsvSavedToast"]);
        });

    private void UpdateJumpSandboxUi(ShipState state)
    {
        if (ViewNavigation.SldJumpSandboxCargo is null || ViewNavigation.SldJumpSandboxFuel is null)
            return;

        var tel = ShipAutonomyService.BuildJumpSandboxTelemetry(state);
        if (_lastSandboxTel == tel && string.Equals(_lastSandboxLang, _uiLanguage, StringComparison.Ordinal))
            return;
        bool firstInit = _lastSandboxTel is null ||
                         _lastSandboxTel.CargoCapacityTons != tel.CargoCapacityTons ||
                         Math.Abs(_lastSandboxTel.FuelMaxTons - tel.FuelMaxTons) > 0.1;
        _lastSandboxTel = tel;
        _lastSandboxLang = _uiLanguage;

        _updatingSandboxControls = true;
        try
        {
            ViewNavigation.SldJumpSandboxCargo.Maximum = Math.Max(1, tel.CargoCapacityTons);
            ViewNavigation.SldJumpSandboxFuel.Maximum = Math.Max(1.0, tel.FuelMaxTons > 0 ? tel.FuelMaxTons : 32.0);
            if (firstInit)
            {
                ViewNavigation.SldJumpSandboxCargo.Value = Math.Clamp(tel.CurrentCargoTons, 0, ViewNavigation.SldJumpSandboxCargo.Maximum);
                ViewNavigation.SldJumpSandboxFuel.Value = Math.Clamp(tel.FuelMainTons > 0 ? tel.FuelMainTons : 8.0, 0, ViewNavigation.SldJumpSandboxFuel.Maximum);
            }
        }
        finally
        {
            _updatingSandboxControls = false;
        }

        RecalculateJumpSandboxDisplay();
    }

    internal void JumpSandbox_Changed(object sender, EventArgs e)
    {
        if (_updatingSandboxControls)
            return;
        RecalculateJumpSandboxDisplay();
    }

    internal void BtnJumpSandboxPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string preset } ||
            ViewNavigation.SldJumpSandboxCargo is null ||
            ViewNavigation.SldJumpSandboxFuel is null)
        {
            return;
        }

        var tel = _lastSandboxTel ?? ShipAutonomyService.BuildJumpSandboxTelemetry(_fileWatcher.State);
        _updatingSandboxControls = true;
        try
        {
            double maxFuel = ViewNavigation.SldJumpSandboxFuel.Maximum;
            switch (preset)
            {
                case "empty":
                    ViewNavigation.SldJumpSandboxCargo.Value = 0;
                    ViewNavigation.SldJumpSandboxFuel.Value = maxFuel;
                    break;
                case "full":
                    ViewNavigation.SldJumpSandboxCargo.Value = tel.CargoCapacityTons;
                    ViewNavigation.SldJumpSandboxFuel.Value = maxFuel;
                    break;
                case "half":
                    ViewNavigation.SldJumpSandboxFuel.Value = Math.Round(maxFuel * 0.5, 1);
                    break;
                case "fume":
                    ViewNavigation.SldJumpSandboxFuel.Value = Math.Min(maxFuel, Math.Max(0.5, tel.FsdMaxFuelPerJumpTons));
                    break;
                default:
                    ViewNavigation.SldJumpSandboxCargo.Value = Math.Clamp(tel.CurrentCargoTons, 0, tel.CargoCapacityTons);
                    ViewNavigation.SldJumpSandboxFuel.Value = Math.Clamp(tel.FuelMainTons, 0, maxFuel);
                    break;
            }
        }
        finally
        {
            _updatingSandboxControls = false;
        }
        RecalculateJumpSandboxDisplay();
    }

    private void RecalculateJumpSandboxDisplay()
    {
        if (ViewNavigation.TxtJumpSandboxResult is null ||
            ViewNavigation.SldJumpSandboxCargo is null ||
            ViewNavigation.SldJumpSandboxFuel is null)
        {
            return;
        }

        var tel = _lastSandboxTel ?? ShipAutonomyService.BuildJumpSandboxTelemetry(_fileWatcher.State);
        int simCargo = (int)Math.Round(ViewNavigation.SldJumpSandboxCargo.Value);
        double simFuel = Math.Round(ViewNavigation.SldJumpSandboxFuel.Value, 2);
        string boost = (ViewNavigation.CmbJumpSandboxBoost?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "none";

        if (ViewNavigation.TxtJumpSandboxCargoVal is not null)
            ViewNavigation.TxtJumpSandboxCargoVal.Text = $"{simCargo} t";
        if (ViewNavigation.TxtJumpSandboxFuelVal is not null)
            ViewNavigation.TxtJumpSandboxFuelVal.Text = $"{simFuel.ToString("0.0", UiCulture)} t";

        var sim = ShipAutonomyService.SimulateJumpSandbox(tel, simCargo, simFuel, boost);
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        string lyUnit = DashboardTranslations.ForLanguage(_uiLanguage)["lightYears"];
        string routePart = tel.NextRouteJumpLy > 0
            ? (sim.ReachesNextRouteJump
                ? $" · ✓ >= {tel.NextRouteJumpLy.ToString("0.1", UiCulture)} {lyUnit}"
                : $" · ⚠ < {tel.NextRouteJumpLy.ToString("0.1", UiCulture)} {lyUnit}")
            : "";
        ViewNavigation.TxtJumpSandboxResult.Text = string.Format(
            UiCulture,
            flight["jumpSandboxResultFmt"],
            sim.SingleJumpLy.ToString("0.00", UiCulture),
            sim.MaxJumpsRemaining,
            sim.TotalRangeLy.ToString("0.0", UiCulture),
            routePart);
        ViewNavigation.TxtJumpSandboxResult.SetResourceReference(
            TextBlock.ForegroundProperty,
            sim.ReachesNextRouteJump ? "HudSecondaryBrush" : "HudDangerBrush");
    }

    private void UpdatePadSizeGuardUi(ShipState state)
    {
        if (ViewNavigation.TxtPadGuardSummary is null || ViewNavigation.TxtPadGuardBadge is null)
            return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        var spanshSnap = _spanshSystemDataService.State.Snapshot;
        var inputKey = (
            ShipType: state.ShipType ?? "",
            ShipTypeInternal: state.ShipTypeInternal ?? "",
            DestName: state.DestinationName ?? "",
            DestSys: state.DestinationSystem ?? "",
            AssignedStation: state.AssignedLandingStation ?? "",
            AssignedStationType: state.AssignedLandingStationType ?? "",
            CurSys: state.CurrentSystem ?? "",
            Missions: state.ActiveMissions,
            SpanshSnap: spanshSnap,
            HideLoc: hideLocation,
            Lang: _uiLanguage);
        if (_lastPadGuardInputKey is { } prev &&
            string.Equals(prev.ShipType, inputKey.ShipType, StringComparison.Ordinal) &&
            string.Equals(prev.ShipTypeInternal, inputKey.ShipTypeInternal, StringComparison.Ordinal) &&
            string.Equals(prev.DestName, inputKey.DestName, StringComparison.Ordinal) &&
            string.Equals(prev.DestSys, inputKey.DestSys, StringComparison.Ordinal) &&
            string.Equals(prev.AssignedStation, inputKey.AssignedStation, StringComparison.Ordinal) &&
            string.Equals(prev.AssignedStationType, inputKey.AssignedStationType, StringComparison.Ordinal) &&
            string.Equals(prev.CurSys, inputKey.CurSys, StringComparison.Ordinal) &&
            ReferenceEquals(prev.Missions, inputKey.Missions) &&
            ReferenceEquals(prev.SpanshSnap, inputKey.SpanshSnap) &&
            prev.HideLoc == inputKey.HideLoc &&
            string.Equals(prev.Lang, inputKey.Lang, StringComparison.Ordinal))
        {
            return;
        }
        _lastPadGuardInputKey = inputKey;
        var snap = PadSizeGuardEvaluator.Evaluate(state, _uiLanguage, spanshSnap, hideLocation);
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{snap.StatusBadge}|{snap.Summary}|{snap.HasConflicts}|{snap.Conflicts.Count}";
        if (string.Equals(sig, _lastPadGuardUiSig, StringComparison.Ordinal))
            return;
        _lastPadGuardUiSig = sig;
        ViewNavigation.TxtPadGuardBadge.Text = snap.StatusBadge;
        ViewNavigation.TxtPadGuardBadge.SetResourceReference(
            TextBlock.ForegroundProperty,
            snap.HasConflicts ? "HudDangerBrush" : "HudOkBrush");
        ViewNavigation.TxtPadGuardSummary.Text = snap.Summary;
        if (ViewNavigation.GridPadConflicts is not null)
        {
            ViewNavigation.GridPadConflicts.ItemsSource = snap.Conflicts;
            ViewNavigation.GridPadConflicts.Visibility = snap.HasConflicts ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal async void BtnGenerateDiscoveryCard_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Generate Discovery Card", async () =>
        {
            if (_screenshotManager is null)
                return;
            if (ViewActivity.BtnGenerateDiscoveryCard is not null)
                ViewActivity.BtnGenerateDiscoveryCard.IsEnabled = false;
            try
            {
                bool hideInfo = _streamerPrivacy.IsActiveForSurface("desktop");
                var res = await _screenshotManager.GenerateDiscoveryCardAsync(
                    sourceImagePath: null,
                    hideSensitiveInfo: hideInfo,
                    accentHex: _configService.ResolveActiveColorPalette().AccentHex,
                    shareToDiscord: false,
                    ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (ViewActivity.BtnOpenLastDiscoveryCard is not null)
                    ViewActivity.BtnOpenLastDiscoveryCard.Visibility = res.Success ? Visibility.Visible : Visibility.Collapsed;
                SetStatusBarMessage(res.Message);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.BtnGenerateDiscoveryCard is not null)
                    ViewActivity.BtnGenerateDiscoveryCard.IsEnabled = true;
            }
        });

    internal void BtnOpenLastDiscoveryCard_Click(object sender, RoutedEventArgs e)
    {
        var priv = GetDesktopPrivacyFlags();
        if (priv.Active &&
            ((priv.HideLocation && _screenshotManager?.LastDiscoveryCardHiddenLocation != true) ||
             (priv.HideTargetsAndCmdr && _screenshotManager?.LastDiscoveryCardHiddenCmdr != true)))
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusDiscoveryCardHidden"]}");
            return;
        }
        string path = _screenshotManager?.LastDiscoveryCardPath ?? "";
        if (!string.IsNullOrWhiteSpace(path) &&
            File.Exists(path) &&
            !JournalEventHelpers.HasReparsePointInPath(path) &&
            string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed to open Discovery Card: {ex.Message}");
                SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    private void UpdateSurfaceNavigationUi(ShipState s)
    {
        if (ViewNavigation.TxtSurfaceLiveCoords is null || ViewNavigation.TxtSurfaceGuidance is null || ViewNavigation.GridSurfaceEvents is null)
            return;

        var coordsKey = (s.HasLatLong, s.BodyName ?? "", s.CurrentSystem ?? "", s.Latitude, s.Longitude, s.Altitude, s.Heading, _uiLanguage);
        if (_lastSurfaceCoordsKey is not { } prevCoords ||
            prevCoords.HasLatLong != coordsKey.Item1 ||
            !string.Equals(prevCoords.Body, coordsKey.Item2, StringComparison.Ordinal) ||
            !string.Equals(prevCoords.Sys, coordsKey.Item3, StringComparison.Ordinal) ||
            !prevCoords.Lat.Equals(coordsKey.Item4) ||
            !prevCoords.Lon.Equals(coordsKey.Item5) ||
            !prevCoords.Alt.Equals(coordsKey.Item6) ||
            !prevCoords.Hdg.Equals(coordsKey.Item7) ||
            !string.Equals(prevCoords.Lang, coordsKey.Item8, StringComparison.Ordinal))
        {
            _lastSurfaceCoordsKey = coordsKey;
            var flight = FlightTranslations.ForLanguage(_uiLanguage);
            var culture = UiCulture;
            ViewNavigation.TxtSurfaceLiveCoords.Text = s.HasLatLong
                ? $"{(string.IsNullOrWhiteSpace(s.BodyName) ? s.CurrentSystem : s.BodyName)} · LAT: {s.Latitude.ToString("0.0000", culture)}° · LON: {s.Longitude.ToString("0.0000", culture)}° · ALT: {s.Altitude.ToString("0.0", culture)} m · {flight["heading"]}: {s.Heading.ToString("0", culture)}°"
                : flight["noSurface"];
        }

        if (GetDesktopPrivacyFlags().HideLocation)
        {
            if (ViewNavigation.GridSurfaceEvents.ItemsSource is not IReadOnlyList<SurfaceEventItem> { Count: 0 })
                ViewNavigation.GridSurfaceEvents.ItemsSource = Array.Empty<SurfaceEventItem>();
        }
        else if (!ReferenceEquals(ViewNavigation.GridSurfaceEvents.ItemsSource, s.RecentSurfaceEvents))
        {
            ViewNavigation.GridSurfaceEvents.ItemsSource = s.RecentSurfaceEvents;
        }

        UpdateSurfaceGuidance(s);
    }

    private void UpdateSurfaceGuidance(ShipState s)
    {
        if (ViewNavigation.TxtSurfaceGuidance is null || ViewNavigation.TxtTargetLat is null || ViewNavigation.TxtTargetLon is null)
            return;

        if (!_syncingSurfaceTargetUi && !GetDesktopPrivacyFlags().HideLocation)
        {
            if (double.TryParse(ViewNavigation.TxtTargetLat.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double targetLat) &&
                double.TryParse(ViewNavigation.TxtTargetLon.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double targetLon) &&
                double.IsFinite(targetLat) && targetLat >= -90.0 && targetLat <= 90.0 &&
                double.IsFinite(targetLon) && targetLon >= -180.0 && targetLon <= 180.0)
            {
                if (_planetaryNav.Current.TargetLatitude != Math.Round(targetLat, 4) ||
                    _planetaryNav.Current.TargetLongitude != Math.Round(targetLon, 4))
                {
                    _planetaryNav.SetTarget(targetLat, targetLon);
                    return;
                }
            }
            else if (string.IsNullOrWhiteSpace(ViewNavigation.TxtTargetLat.Text) &&
                     string.IsNullOrWhiteSpace(ViewNavigation.TxtTargetLon.Text) &&
                     _planetaryNav.Current.HasTarget)
            {
                _planetaryNav.ClearTarget();
                return;
            }
        }

        ApplyPlanetaryNavToUi(_planetaryNav.Current, s);
    }

    internal void ApplyPlanetaryNavToUi(PlanetaryNavigationSnapshot snap, ShipState? stateOverride = null)
    {
        if (ViewNavigation.TxtSurfaceGuidance is null || ViewNavigation.TxtTargetLat is null || ViewNavigation.TxtTargetLon is null)
            return;

        var s = stateOverride ?? GetDesktopSanitizedState();
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        bool targetFocused = ViewNavigation.TxtTargetLat.IsKeyboardFocusWithin || ViewNavigation.TxtTargetLon.IsKeyboardFocusWithin;
        var navUiKey = (snap, s.HasLatLong, s.Heading, hideLocation, targetFocused, _uiLanguage);
        if (_lastPlanetaryNavUiKey is { } prevNavUi &&
            ReferenceEquals(prevNavUi.Snap, navUiKey.Item1) &&
            prevNavUi.HasLatLong == navUiKey.Item2 &&
            prevNavUi.Heading.Equals(navUiKey.Item3) &&
            prevNavUi.HideLoc == navUiKey.Item4 &&
            prevNavUi.TargetFocused == navUiKey.Item5 &&
            string.Equals(prevNavUi.Lang, navUiKey.Item6, StringComparison.Ordinal))
        {
            return;
        }
        _lastPlanetaryNavUiKey = navUiKey;
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        if (ViewNavigation.ChkSurfaceVoiceGuidance is not null &&
            ViewNavigation.ChkSurfaceVoiceGuidance.IsChecked != snap.VoiceGuidanceEnabled)
        {
            ViewNavigation.ChkSurfaceVoiceGuidance.IsChecked = snap.VoiceGuidanceEnabled;
        }
        if (ViewNavigation.ChkGlideHelperAudio is not null &&
            ViewNavigation.ChkGlideHelperAudio.IsChecked != snap.GlideAudioEnabled)
        {
            ViewNavigation.ChkGlideHelperAudio.IsChecked = snap.GlideAudioEnabled;
        }

        if (!ViewNavigation.TxtTargetLat.IsKeyboardFocusWithin &&
            !ViewNavigation.TxtTargetLon.IsKeyboardFocusWithin)
        {
            _syncingSurfaceTargetUi = true;
            try
            {
                if (!hideLocation && snap.HasTarget && snap.TargetLatitude is double tLat && snap.TargetLongitude is double tLon)
                {
                    string latStr = tLat.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
                    string lonStr = tLon.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(ViewNavigation.TxtTargetLat.Text, latStr, StringComparison.Ordinal))
                        ViewNavigation.TxtTargetLat.Text = latStr;
                    if (!string.Equals(ViewNavigation.TxtTargetLon.Text, lonStr, StringComparison.Ordinal))
                        ViewNavigation.TxtTargetLon.Text = lonStr;
                }
                else
                {
                    if (!string.IsNullOrEmpty(ViewNavigation.TxtTargetLat.Text))
                        ViewNavigation.TxtTargetLat.Text = "";
                    if (!string.IsNullOrEmpty(ViewNavigation.TxtTargetLon.Text))
                        ViewNavigation.TxtTargetLon.Text = "";
                }
            }
            finally
            {
                _syncingSurfaceTargetUi = false;
            }
        }

        if (!snap.HasTarget || snap.TargetLatitude is null || snap.TargetLongitude is null)
        {
            if (ViewNavigation.TxtSurfaceCompassTape is not null)
                ViewNavigation.TxtSurfaceCompassTape.Visibility = Visibility.Collapsed;
            ViewNavigation.SurfaceHsiCompass?.Update(s.HasLatLong ? s.Heading : null, null, "", flight);
            ViewNavigation.TxtSurfaceGuidance.Text = flight["surfaceGuidancePrompt"];
        }
        else if (!s.HasLatLong)
        {
            if (ViewNavigation.TxtSurfaceCompassTape is not null)
                ViewNavigation.TxtSurfaceCompassTape.Visibility = Visibility.Collapsed;
            ViewNavigation.SurfaceHsiCompass?.Update(null, null, "", flight);
            ViewNavigation.TxtSurfaceGuidance.Text = flight["noSurface"];
        }
        else if (snap.BearingDegrees is double brg)
        {
            if (ViewNavigation.TxtSurfaceCompassTape is not null)
            {
                ViewNavigation.TxtSurfaceCompassTape.Text = $"{snap.SteeringArrow}  {snap.CompassTape}";
                ViewNavigation.TxtSurfaceCompassTape.Visibility = Visibility.Visible;
            }
            ViewNavigation.SurfaceHsiCompass?.Update(s.Heading, brg, snap.DistanceDisplay, flight);
            ViewNavigation.TxtSurfaceGuidance.Text = $"{snap.SteeringArrow} " +
                string.Format(culture, flight["surfaceGuidanceResult"], brg.ToString("0", culture), snap.DistanceDisplay);
        }

        if (ViewNavigation.TxtGlideStatusBadge is not null &&
            ViewNavigation.TxtGlideMetrics is not null &&
            ViewNavigation.PbGlideAngle is not null)
        {
            if (hideLocation)
            {
                ViewNavigation.TxtGlideStatusBadge.Text = StreamerPrivacyService.RedactedTag;
                ViewNavigation.TxtGlideStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudSecondaryBrush");
                ViewNavigation.TxtGlideMetrics.Text = StreamerPrivacyService.RedactedTag;
                ViewNavigation.PbGlideAngle.Value = 0;
            }
            else
            {
                ViewNavigation.TxtGlideStatusBadge.Text = snap.GlideAdvice;
                string glideBrush = snap.GlideStatus switch
                {
                    "steep" or "sink-rate" => "HudDangerBrush",
                    "shallow" => "HudAccentBrush",
                    "optimal" or "glide-active" => "HudOkBrush",
                    _ => "HudSecondaryBrush"
                };
                ViewNavigation.TxtGlideStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, glideBrush);
                ViewNavigation.TxtGlideMetrics.Text =
                    $"V/S {snap.VerticalSpeedMps.ToString("0", culture)} m/s · FPA {snap.FlightPathAngleDeg.ToString("0.0", culture)}°" +
                    (snap.RequiredGlideAngleDeg is double reqA ? $" · Req {reqA.ToString("0.0", culture)}°" : "");
                ViewNavigation.PbGlideAngle.Value = Math.Clamp(snap.FlightPathAngleDeg, 0.0, 90.0);
            }
        }
    }

    internal void BtnTargetLastExoSample_Click(object sender, RoutedEventArgs e)
    {
        var tracker = _fileWatcher.State.ExobiologyTracker;
        if (tracker?.LastSampleLatitude is double lat && tracker.LastSampleLongitude is double lon)
        {
            _planetaryNav.SetTarget(lat, lon, "Last Exo Sample");
            return;
        }
        SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["noExoSampleCoords"]);
    }

    internal void BtnClearSurfaceTarget_Click(object sender, RoutedEventArgs e) =>
        _planetaryNav.ClearTarget();

    internal void ChkSurfaceVoiceGuidance_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = ViewNavigation.ChkSurfaceVoiceGuidance?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableSurfaceVoiceGuidance = on;
        TrySaveConfig("Surface Voice Guidance");
        _planetaryNav.RefreshConfig();
    }

    internal void ChkGlideHelperAudio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = ViewNavigation.ChkGlideHelperAudio?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableGlideHelperAudio = on;
        TrySaveConfig("Glide Helper Audio");
        _planetaryNav.RefreshConfig();
    }

    internal void SurfaceTarget_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdateSurfaceGuidance(GetDesktopSanitizedState());

    private void RefreshSurfaceBookmarksUi()
    {
        if (ViewNavigation.GridSurfaceBookmarks is null)
            return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        List<SurfaceBookmarkItem>? snapshot;
        lock (ConfigService.StateSyncRoot)
        {
            snapshot = _configService.Current.SurfaceBookmarks?.ToList();
        }
        if (hideLocation && snapshot is not null)
        {
            snapshot = snapshot.Select(static b => new SurfaceBookmarkItem
            {
                SystemName = StreamerPrivacyService.RedactedTag,
                BodyName = StreamerPrivacyService.RedactedTag,
                Label = StreamerPrivacyService.RedactedTag,
                Latitude = 0,
                Longitude = 0,
                CreatedAt = b.CreatedAt
            }).ToList();
        }
        ViewNavigation.GridSurfaceBookmarks.ItemsSource = snapshot;
    }

    internal void BtnSaveSurfaceBookmark_Click(object sender, RoutedEventArgs e)
    {
        var s = _fileWatcher.State;
        if (!s.HasLatLong)
            return;

        string label = ViewNavigation.TxtBookmarkLabel.Text.Trim();
        if (string.IsNullOrWhiteSpace(label))
            label = string.IsNullOrWhiteSpace(s.BodyName) ? s.CurrentSystem : s.BodyName;

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
            _configService.Current.SurfaceBookmarks.Insert(0, new SurfaceBookmarkItem
            {
                SystemName = s.CurrentSystem,
                BodyName = s.BodyName,
                Label = label,
                Latitude = s.Latitude,
                Longitude = s.Longitude,
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            });
        }
        TrySaveConfig("Save Surface Bookmark");
        ViewNavigation.TxtBookmarkLabel.Text = "";
        RefreshSurfaceBookmarksUi();
    }

    internal void BtnNavigateBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.GridSurfaceBookmarks.SelectedItem is not SurfaceBookmarkItem bookmark)
            return;

        SurfaceBookmarkItem target = bookmark;
        if (GetDesktopPrivacyFlags().HideLocation)
        {
            int idx = ViewNavigation.GridSurfaceBookmarks.SelectedIndex;
            SurfaceBookmarkItem? resolved = null;
            lock (ConfigService.StateSyncRoot)
            {
                var list = _configService.Current.SurfaceBookmarks;
                if (list is not null && idx >= 0 && idx < list.Count &&
                    (string.Equals(bookmark.Label, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) ||
                     string.Equals(list[idx].Label, bookmark.Label, StringComparison.Ordinal)) &&
                    string.Equals(list[idx].CreatedAt, bookmark.CreatedAt, StringComparison.Ordinal))
                {
                    resolved = list[idx];
                }
            }
            if (resolved is null)
                return;
            target = resolved;
        }

        _planetaryNav.SetTarget(target.Latitude, target.Longitude, target.Label);
    }

    internal void BtnDeleteSurfaceBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.GridSurfaceBookmarks.SelectedItem is not SurfaceBookmarkItem bookmark)
            return;

        int idx = ViewNavigation.GridSurfaceBookmarks.SelectedIndex;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        bool removed;
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.SurfaceBookmarks;
            removed = list?.Remove(bookmark) ?? false;
            if (!removed && list is not null && idx >= 0 && idx < list.Count &&
                ((hideLocation && string.Equals(bookmark.Label, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal)) ||
                 string.Equals(list[idx].Label, bookmark.Label, StringComparison.Ordinal)) &&
                string.Equals(list[idx].CreatedAt, bookmark.CreatedAt, StringComparison.Ordinal))
            {
                list.RemoveAt(idx);
                removed = true;
            }
        }
        if (removed)
            TrySaveConfig("Delete Surface Bookmark");
        RefreshSurfaceBookmarksUi();
    }
}
