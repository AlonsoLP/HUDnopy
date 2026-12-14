// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow/MainWindow.ExplorationAndLore.cs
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

    private void UpdateAstrophotographyUi(ShipState state)
    {
        if (ViewNavigation.AstrophotographyCard is null || ViewNavigation.GridAstrophotography is null || ViewNavigation.TxtAstrophotographySummary is null)
            return;

        var snap = AstrophotographyService.Evaluate(state, language: _uiLanguage);
        bool visible = snap.OpportunityCount > 0;
        ViewNavigation.AstrophotographyCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            ViewNavigation.GridAstrophotography.ItemsSource = null;
            return;
        }

        bool privacyHide = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        if (privacyHide)
        {
            ViewNavigation.TxtAstrophotographySummary.Text = _streamerPrivacy.RedactFreeText(snap.Summary, state, "desktop");
            ViewNavigation.GridAstrophotography.ItemsSource = snap.Opportunities
                .Select(o => o with
                {
                    PrimaryBody = StreamerPrivacyService.RedactedTag,
                    SecondaryBody = StreamerPrivacyService.RedactedTag,
                    Summary = _streamerPrivacy.RedactFreeText(o.Summary, state, "desktop")
                })
                .ToList();
        }
        else
        {
            ViewNavigation.TxtAstrophotographySummary.Text = snap.Summary;
            ViewNavigation.GridAstrophotography.ItemsSource = snap.Opportunities;
        }
    }

    private void UpdateCodexTrackerUi()
    {
        if (ViewNavigation.TxtCodexSummary is null || ViewNavigation.GridCodexRegions is null)
            return;
        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        var snap = _codexTracker.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
        ViewNavigation.TxtCodexSummary.Text = snap.Summary;
        ViewNavigation.GridCodexRegions.ItemsSource = snap.Regions;
    }

    private void UpdateLoreRadarUi()
    {
        if (ViewNavigation.TxtLoreSummary is null || ViewNavigation.GridLoreRadar is null)
            return;
        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        var snap = _loreRadar.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
        ViewNavigation.TxtLoreSummary.Text = snap.Summary;
        if (ViewNavigation.TxtLoreAlertBanner is not null)
        {
            bool hasAlert = !string.IsNullOrWhiteSpace(snap.AlertBanner);
            ViewNavigation.TxtLoreAlertBanner.Text = snap.AlertBanner;
            ViewNavigation.TxtLoreAlertBanner.Visibility = hasAlert ? Visibility.Visible : Visibility.Collapsed;
        }
        ViewNavigation.GridLoreRadar.ItemsSource = snap.NearestLandmarks;
    }

    internal async void BtnScanCodexHistory_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.BtnScanCodexHistory is not null)
            ViewNavigation.BtnScanCodexHistory.IsEnabled = false;
        try
        {
            bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
            await _codexTracker.ScanHistoricalCodexAsync(
                _configService.Current.JournalFolderPath,
                _commanderProfiles.ActiveFid,
                CancellationToken.None);
            _ = _codexTracker.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);
            UpdateCodexTrackerUi();
            SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["codexScanDoneToast"]);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CodexTracker", $"Codex history scan failed: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
        finally
        {
            if (ViewNavigation.BtnScanCodexHistory is not null)
                ViewNavigation.BtnScanCodexHistory.IsEnabled = true;
        }
    }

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

        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") &&
                            _streamerPrivacy.GetSettings().HideLocation;
        var snap = _buckyballTimer.GetSnapshot(hideSensitiveLocation: hideLocation, language: _uiLanguage);

        if (ViewNavigation.TxtBuckyballBadge is not null)
            ViewNavigation.TxtBuckyballBadge.Text = snap.RunStatusBadge;
        ViewNavigation.TxtBuckyballSummary.Text = snap.Summary;
        if (ViewNavigation.TxtBuckyballDockingInfo is not null)
            ViewNavigation.TxtBuckyballDockingInfo.Text = $"{snap.CurrentShipType} · {snap.ActiveStationTarget} · Dock: {snap.CurrentDockingDisplay}";
        if (ViewNavigation.GridBuckyballSplits is not null)
            ViewNavigation.GridBuckyballSplits.ItemsSource = snap.CurrentSplits;
        if (ViewNavigation.GridDockingPbs is not null)
            ViewNavigation.GridDockingPbs.ItemsSource = snap.PersonalBests;
    }

    internal void BtnBuckyballStart_Click(object sender, RoutedEventArgs e)
    {
        _buckyballTimer.StartManualRun();
        UpdateBuckyballTimerUi();
    }

    internal void BtnBuckyballReset_Click(object sender, RoutedEventArgs e)
    {
        _buckyballTimer.ResetRun();
        UpdateBuckyballTimerUi();
    }

    internal void BtnBuckyballExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"buckyball-splits-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv",
            DefaultExt = ".csv"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") &&
                            _streamerPrivacy.GetSettings().HideLocation;
        string csv = _buckyballTimer.ExportSplitsCsv(hideSensitiveLocation: hideLocation);
        File.WriteAllText(dlg.FileName, csv, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["buckyballCsvSavedToast"]);
    }

    private void UpdateJumpSandboxUi(ShipState state)
    {
        if (ViewNavigation.SldJumpSandboxCargo is null || ViewNavigation.SldJumpSandboxFuel is null)
            return;

        var tel = ShipAutonomyService.BuildJumpSandboxTelemetry(state);
        bool firstInit = _lastSandboxTel is null ||
                         _lastSandboxTel.CargoCapacityTons != tel.CargoCapacityTons ||
                         Math.Abs(_lastSandboxTel.FuelMaxTons - tel.FuelMaxTons) > 0.1;
        _lastSandboxTel = tel;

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
        double simFuel = Math.Round(ViewNavigation.SldJumpSandboxFuel.Value, 1);
        string boost = (ViewNavigation.CmbJumpSandboxBoost?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "none";

        if (ViewNavigation.TxtJumpSandboxCargoVal is not null)
            ViewNavigation.TxtJumpSandboxCargoVal.Text = $"{simCargo} t";
        if (ViewNavigation.TxtJumpSandboxFuelVal is not null)
            ViewNavigation.TxtJumpSandboxFuelVal.Text = $"{simFuel:0.0} t";

        var sim = ShipAutonomyService.SimulateJumpSandbox(tel, simCargo, simFuel, boost);
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        string routePart = tel.NextRouteJumpLy > 0
            ? (sim.ReachesNextRouteJump ? $" · ✓ >= {tel.NextRouteJumpLy:0.1} AL" : $" · ⚠ < {tel.NextRouteJumpLy:0.1} AL")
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
        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        var snap = PadSizeGuardEvaluator.Evaluate(state, _uiLanguage, _spanshSystemDataService.State.Snapshot, hideLocation);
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

    internal async void BtnGenerateDiscoveryCard_Click(object sender, RoutedEventArgs e)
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
                shareToDiscord: false);
            if (ViewActivity.BtnOpenLastDiscoveryCard is not null)
                ViewActivity.BtnOpenLastDiscoveryCard.Visibility = res.Success ? Visibility.Visible : Visibility.Collapsed;
            SetStatusBarMessage(res.Message);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Discovery Card generation failed: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
        finally
        {
            if (ViewActivity.BtnGenerateDiscoveryCard is not null)
                ViewActivity.BtnGenerateDiscoveryCard.IsEnabled = true;
        }
    }

    internal void BtnOpenLastDiscoveryCard_Click(object sender, RoutedEventArgs e)
    {
        string path = _screenshotManager?.LastDiscoveryCardPath ?? "";
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true }); }
            catch { }
        }
    }

    private void UpdateSurfaceNavigationUi(ShipState s)
    {
        if (ViewNavigation.TxtSurfaceLiveCoords is null || ViewNavigation.TxtSurfaceGuidance is null || ViewNavigation.GridSurfaceEvents is null)
            return;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        ViewNavigation.TxtSurfaceLiveCoords.Text = s.HasLatLong
            ? $"{(string.IsNullOrWhiteSpace(s.BodyName) ? s.CurrentSystem : s.BodyName)} · LAT: {s.Latitude.ToString("0.0000", culture)}° · LON: {s.Longitude.ToString("0.0000", culture)}° · ALT: {s.Altitude.ToString("0.0", culture)} m · {flight["heading"]}: {s.Heading.ToString("0", culture)}°"
            : flight["noSurface"];

        if (!ReferenceEquals(ViewNavigation.GridSurfaceEvents.ItemsSource, s.RecentSurfaceEvents))
            ViewNavigation.GridSurfaceEvents.ItemsSource = s.RecentSurfaceEvents;

        UpdateSurfaceGuidance(s);
    }

    private void UpdateSurfaceGuidance(ShipState s)
    {
        if (ViewNavigation.TxtSurfaceGuidance is null || ViewNavigation.TxtTargetLat is null || ViewNavigation.TxtTargetLon is null)
            return;

        if (!_syncingSurfaceTargetUi)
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

        var s = stateOverride ?? _fileWatcher.State;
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
                if (snap.HasTarget && snap.TargetLatitude is double tLat && snap.TargetLongitude is double tLon)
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
        UpdateSurfaceGuidance(_fileWatcher.State);

    private void RefreshSurfaceBookmarksUi()
    {
        if (ViewNavigation.GridSurfaceBookmarks is null)
            return;
        List<SurfaceBookmarkItem>? snapshot;
        lock (ConfigService.StateSyncRoot)
        {
            snapshot = _configService.Current.SurfaceBookmarks?.ToList();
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

        _planetaryNav.SetTarget(bookmark.Latitude, bookmark.Longitude, bookmark.Label);
    }

    internal void BtnDeleteSurfaceBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.GridSurfaceBookmarks.SelectedItem is not SurfaceBookmarkItem bookmark)
            return;

        bool removed;
        lock (ConfigService.StateSyncRoot)
        {
            removed = _configService.Current.SurfaceBookmarks?.Remove(bookmark) ?? false;
        }
        if (removed)
            TrySaveConfig("Delete Surface Bookmark");
        RefreshSurfaceBookmarksUi();
    }
}
