// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.DetailInspector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Universal touchscreen detail overlay inspector for DataGrid rows,
//              Dashboard KPI cards, Header Telemetry modules, Status bar, and inline Ask COVAS.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.UI;
using HUDnopy.UI.Controls;

namespace HUDnopy;

public partial class MainWindow
{
    private string _currentRowDetailClipboardText = "";
    private string _currentRowDetailArdentCommodity = "";
    private string _lastDetailCovasPrompt = "";
    private string _lastDetailCovasReply = "";
    private long _rowDetailOverlaySeq;
    private bool _rowDetailBackdropMouseDown;
    private System.Threading.CancellationTokenSource? _routeDetailEnrichCts;
    private System.Windows.Controls.DataGrid? _currentRowDetailGrid;
    private int _currentRowDetailIndex = -1;
    private long _lastRowDetailClosedTick;

    internal static ExplorationBodyItem? UnwrapExplorationBody(object? item) =>
        item as ExplorationBodyItem ?? (item as ExplorationBodyView)?.Body;

    internal static string? UnwrapStationName(object? item) => item switch
    {
        SpanshStationDisplay st => st.Name,
        UnifiedStationRow unified => unified.Name,
        _ => null
    };

    private static DependencyObject? GetParentSafe(DependencyObject cur) =>
        cur is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(cur)
            : LogicalTreeHelper.GetParent(cur) ?? (cur is ContentElement ce ? ContentOperations.GetParent(ce) : null);

    private void OnAnyDataGridRowTapped(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailOverlay?.Visibility == Visibility.Visible)
            return;
        if (Environment.TickCount64 - _lastRowDetailClosedTick < 250)
            return;
        if (e.OriginalSource is not DependencyObject source)
            return;

        // Ignore clicks on interactive controls embedded inside cells or headers or inside the overlay itself
        DependencyObject? cur = source;
        DataGridRow? row = null;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, RowDetailOverlay))
                return;
            if (cur is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.ScrollBar)
                return;
            if (cur is System.Windows.Controls.Primitives.DataGridColumnHeader)
                return;
            if (row is null && cur is DataGridRow dgr)
                row = dgr;
            if (cur is System.Windows.Controls.DataGrid grid && row is not null)
            {
                int idx = grid.Items.IndexOf(row.Item);
                ShowDataGridRowDetailOverlay(grid, row.Item, idx);
                return;
            }
            cur = GetParentSafe(cur);
        }
    }

    private void ShowDataGridRowDetailOverlay(System.Windows.Controls.DataGrid grid, object? item, int itemIndex = -1)
    {
        if (item is null || RowDetailOverlay is null || RowDetailFieldsPanel is null)
            return;

        int totalItems = grid.Items.Count;
        int resolvedIndex = itemIndex >= 0 ? itemIndex : grid.Items.IndexOf(item);
        if (resolvedIndex < 0)
            resolvedIndex = 0;

        var fields = new List<(string Label, string Value)>();
        foreach (var col in grid.Columns)
        {
            string header = col.Header?.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(header))
                continue;

            string val = ExtractColumnDisplayValue(col, item);
            if (string.IsNullOrWhiteSpace(val))
                val = "—";
            fields.Add((header, val));
        }

        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var contextActions = new List<(string Label, Action OnClick)>();

        void AddFieldIfNew(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (fields.Any(f => string.Equals(f.Label, label, StringComparison.OrdinalIgnoreCase))) return;
            fields.Add((label, value.Trim()));
        }

        // Append extra rich detail fields & 1-tap contextual touch actions per model
        if (EvaluatePropertyPath(item, "Body") is string bodyText && !string.IsNullOrWhiteSpace(bodyText))
        {
            AddFieldIfNew(dp["content"], bodyText);
            string? spokenHeader = item is GalnetArticle galnetArticle && !string.IsNullOrWhiteSpace(galnetArticle.Title)
                ? galnetArticle.Title.Trim()
                : fields.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.Value) && !string.Equals(f.Value, bodyText.Trim(), StringComparison.Ordinal)).Value;
            string speakPayload = !string.IsNullOrWhiteSpace(spokenHeader)
                ? $"{spokenHeader}. {bodyText.Trim()}"
                : bodyText.Trim();
            contextActions.Add((dp["readAloud"], () => _alertSpeechService.SpeakCustomText(speakPayload)));
        }
        if (item is DiagnosticIssueEntry diagIssue)
        {
            AddFieldIfNew(dp["fullTrace"], diagIssue.Details);
            contextActions.Add((dp["report"], () =>
            {
                CloseRowDetailOverlay();
                var ex = diagIssue.ExceptionObject ?? new InvalidOperationException($"[{diagIssue.Level}] {diagIssue.Category}: {diagIssue.Message}\n\n{diagIssue.Details}");
                App.ShowExceptionDialog(ex, diagIssue.Category, _configService.Current, isFatal: false);
            }));
        }
        if (item is MissionItem mission)
        {
            AddFieldIfNew(dp["faction"], mission.Faction);
            AddFieldIfNew(dp["destStation"], mission.DestinationStation);
            AddFieldIfNew(dp["expiry"], mission.ExpiryDisplay);
            if (mission.Reward is long rew && rew > 0) AddFieldIfNew(dp["reward"], $"{rew:N0} CR");
            if (!IsRedactedText(mission.DestinationSystem))
            {
                string sys = mission.DestinationSystem.Trim();
                contextActions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
            }
        }
        if (UnwrapExplorationBody(item) is { } bodyItem)
        {
            if (bodyItem.Landable.HasValue) AddFieldIfNew(dp["landable"], bodyItem.Landable.Value ? dp["yes"] : dp["no"]);
            if (bodyItem.SurfaceGravity is double gMs2 && double.IsFinite(gMs2)) AddFieldIfNew(dp["gravity"], $"{gMs2 / 9.80665:F2} G");
            if (bodyItem.SurfaceTemperatureKelvin is double k) AddFieldIfNew(dp["temperature"], $"{k:F0} K");
            AddFieldIfNew(dp["atmosphere"], bodyItem.Atmosphere);
            AddFieldIfNew(dp["volcanism"], bodyItem.Volcanism);
            AddFieldIfNew(dp["terraforming"], bodyItem.TerraformState);
            if (bodyItem.BiologicalSignalCount > 0 || bodyItem.GeologicalSignalCount > 0)
                AddFieldIfNew(dp["signals"], $"Bio: {bodyItem.BiologicalSignalCount} · Geo: {bodyItem.GeologicalSignalCount}");
            if (bodyItem.Genuses.Count > 0)
                AddFieldIfNew(dp["bioGenuses"], string.Join(", ", bodyItem.Genuses));
            if (bodyItem.AnalysedSpecies.Count > 0)
                AddFieldIfNew(dp["analysedSpecies"], string.Join(", ", bodyItem.AnalysedSpecies));
            AddFieldIfNew(dp["predictedExo"], bodyItem.PredictedExobiology);
            if (bodyItem.EstimatedExobiologyCredits is long exoCr && exoCr > 0)
                AddFieldIfNew(dp["exoValue"], $"{exoCr:N0} CR");
            if (bodyItem.Rings.Count > 0)
                AddFieldIfNew(dp["rings"], string.Join(Environment.NewLine, bodyItem.Rings.Select(r => $"{r.Name} ({r.RingClass})")));
            if (bodyItem.Materials.Count > 0)
                AddFieldIfNew(dp["materials"], string.Join(", ", bodyItem.Materials.OrderByDescending(m => m.Percent).Take(8).Select(m => $"{m.Name} {m.Percent:F1}%")));
            if (bodyItem.Stations.Count > 0)
                AddFieldIfNew(dp["stations"], string.Join(", ", bodyItem.Stations));
            if (bodyItem.WasDiscovered.HasValue)
                AddFieldIfNew(dp["previouslyDiscovered"], bodyItem.WasDiscovered.Value ? dp["yes"] : dp["firstDiscovery"]);
            AddFieldIfNew(dp["dataSource"], bodyItem.DataSource);
            if (!IsRedactedText(bodyItem.BodyName))
            {
                string bName = bodyItem.BodyName.Trim();
                contextActions.Add(($"📋 {bName}", () => CopyQuickDetailValue(bName)));
            }
        }
        if (item is ShipModuleItem modItem)
        {
            AddFieldIfNew(dp["slot"], modItem.Slot);
            AddFieldIfNew(dp["state"], modItem.On ? dp["active"] : dp["off"]);
            AddFieldIfNew(dp["priority"], modItem.Priority.ToString());
            if (modItem.PowerDrawMw > 0) AddFieldIfNew(dp["powerDraw"], $"{modItem.PowerDrawMw:F2} MW");
            AddFieldIfNew(dp["health"], $"{modItem.HealthPercent:F0}%");
            if (modItem.AmmoInClip.HasValue || modItem.AmmoInHopper.HasValue)
                AddFieldIfNew(dp["ammo"], $"{modItem.AmmoInClip ?? 0} / {modItem.AmmoInHopper ?? 0}");
            AddFieldIfNew(dp["engineering"], modItem.Engineering);
            if (modItem.IsVital) AddFieldIfNew(dp["criticality"], dp["vitalModule"]);
        }
        if (item is MaterialItem matItem)
        {
            AddFieldIfNew(dp["capacity"], matItem.CountWithCapacityDisplay);
            var matTrans = MaterialTranslations.ForLanguage(_uiLanguage);
            string localizedRarity = matItem.Grade switch
            {
                1 => matTrans["veryCommon"],
                2 => matTrans["common"],
                3 => matTrans["standard"],
                4 => matTrans["rare"],
                5 => matTrans["veryRare"],
                _ => matTrans["unclassified"]
            };
            AddFieldIfNew(dp["rarity"], matItem.Grade.HasValue ? $"G{matItem.Grade.Value} · {localizedRarity}" : localizedRarity);
            if (matItem.WishlistTarget > 0)
                AddFieldIfNew(dp["wishlist"], matItem.WishlistDisplay);
            string matName = string.IsNullOrWhiteSpace(matItem.DisplayName) ? matItem.Name : matItem.DisplayName;
            if (!string.IsNullOrWhiteSpace(matName))
                contextActions.Add(($"📋 {matName}", () => CopyQuickDetailValue(matName)));
        }
        if (item is CargoItem cargoItem)
        {
            AddFieldIfNew(dp["state"], cargoItem.Stolen > 0 ? dp["stolen"] : dp["legal"]);
            AddFieldIfNew(dp["vessel"], cargoItem.Vessel);
            if (!string.IsNullOrWhiteSpace(cargoItem.MissionId))
                AddFieldIfNew(dp["mission"], dp["missionCargo"]);
        }
        if (item is EngineerProgressItem engItem && !string.IsNullOrWhiteSpace(engItem.Name))
        {
            string eName = engItem.Name.Trim();
            contextActions.Add(($"📋 {eName}", () => CopyQuickDetailValue(eName)));
        }
        if (item is StoredShipItem storedShip && !IsRedactedText(storedShip.StarSystem))
        {
            string sSys = storedShip.StarSystem.Trim();
            contextActions.Add(($"📋 {sSys}", () => CopyQuickDetailValue(sSys)));
        }
        if (item is StoredModuleItem storedMod && !IsRedactedText(storedMod.StarSystem))
        {
            string smSys = storedMod.StarSystem.Trim();
            contextActions.Add(($"📋 {smSys}", () => CopyQuickDetailValue(smSys)));
        }
        else if (item is StoredModuleRow storedModRow && !IsRedactedText(storedModRow.StarSystem))
        {
            string smSys = storedModRow.StarSystem.Trim();
            contextActions.Add(($"📋 {smSys}", () => CopyQuickDetailValue(smSys)));
        }
        if (item is CommunityGoalItem cgItem && !IsRedactedText(cgItem.StarSystem))
        {
            string cgSys = cgItem.StarSystem.Trim();
            contextActions.Add(($"📋 {cgSys}", () => CopyQuickDetailValue(cgSys)));
        }
        if (UnwrapStationName(item) is { } rawStationName && !IsRedactedText(rawStationName))
        {
            string stName = rawStationName.Trim();
            contextActions.Add(($"📋 {stName}", () => CopyQuickDetailValue(stName)));
        }
        if (item is UnhandledGameMessageItem unhandledItem && !string.IsNullOrWhiteSpace(unhandledItem.RawJson))
        {
            string rawJson = GetDesktopPrivacyFlags().Active
                ? _streamerPrivacy.RedactFreeText(unhandledItem.RawJson, _fileWatcher.State, "desktop")
                : unhandledItem.RawJson;
            contextActions.Add(("📋 JSON", () => CopyQuickDetailValue(rawJson)));
        }
        if (DetailGrid.GetKind(grid) == DetailGridKind.JournalEvent)
        {
            string spoken = string.Join(". ", fields
                .Where(f => !string.IsNullOrWhiteSpace(f.Value) && f.Value != "—")
                .Select(f => f.Value));
            if (!string.IsNullOrWhiteSpace(spoken))
                contextActions.Add(($"🗣 {dp["readAloud"]}", () => _alertSpeechService.SpeakCustomText(spoken)));
        }
        RouteWaypoint? activeRouteWp = null;
        List<string>? routeSources = null;
        List<(string Label, string Value)>? routeBaseFields = null;

        if (item is RouteWaypoint routeWp && !IsRedactedText(routeWp.StarSystem))
        {
            string rSys = routeWp.StarSystem.Trim();
            contextActions.Add(($"📋 {rSys}", () => CopyQuickDetailValue(rSys)));
            activeRouteWp = routeWp;
            var (localFields, localSources) = UnifiedDataMerger.BuildRouteSystemLocalFields(
                routeWp.StarSystem,
                GetDesktopSanitizedState(),
                _configService.Current,
                _spanshRouteWaypoints);
            fields.AddRange(localFields);
            routeSources = localSources;
            routeBaseFields = new List<(string Label, string Value)>(fields);

            bool canEnrichRemote = _configService.Current.EnableSpanshSystemData || _configService.Current.EnableEdsmSync;
            if (canEnrichRemote)
                fields.Add((dp["externalIntelLabel"], dp["externalIntelLoading"]));
            fields.Add((dp["source"], string.Join(" + ", localSources)));
        }

        if (fields.Count == 0)
            return;

        _routeDetailEnrichCts?.Cancel();
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;

        long overlaySeq = Interlocked.Increment(ref _rowDetailOverlaySeq);
        _currentRowDetailGrid = grid;
        _currentRowDetailIndex = resolvedIndex;

        if (TxtRowDetailCounter is not null)
        {
            TxtRowDetailCounter.Visibility = Visibility.Visible;
            TxtRowDetailCounter.Text = totalItems > 0 ? $"{_currentRowDetailIndex + 1} / {totalItems}" : "1 / 1";
        }
        if (BtnPrevRowDetail is not null)
        {
            BtnPrevRowDetail.Visibility = Visibility.Visible;
            BtnPrevRowDetail.IsEnabled = _currentRowDetailIndex > 0;
        }
        if (BtnNextRowDetail is not null)
        {
            BtnNextRowDetail.Visibility = Visibility.Visible;
            BtnNextRowDetail.IsEnabled = _currentRowDetailIndex + 1 < totalItems;
        }

        _currentRowDetailArdentCommodity = "";
        if (BtnRowDetailArdent is not null)
        {
            string? ardentName = item switch
            {
                MarketCommodityItem mktItem => mktItem.DisplayName,
                CargoItem cItem => string.IsNullOrWhiteSpace(cItem.DisplayName) ? cItem.Name : cItem.DisplayName,
                _ => null
            };
            if (_configService.Current.EnableArdentMarketApi && !string.IsNullOrWhiteSpace(ardentName))
            {
                _currentRowDetailArdentCommodity = ardentName;
                BtnRowDetailArdent.Visibility = Visibility.Visible;
            }
            else
            {
                BtnRowDetailArdent.Visibility = Visibility.Collapsed;
            }
        }

        // Pick primary title (skip purely numeric '#' index column if there's a second column)
        string title = fields[0].Value;
        if (fields.Count > 1 && (fields[0].Label == "#" || int.TryParse(fields[0].Value, out _)))
            title = $"{fields[0].Label}{fields[0].Value} · {fields[1].Value}";

        string category = TxtActiveSectionTitle?.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(TxtActiveSectionTitle.Text)
            ? TxtActiveSectionTitle.Text.ToUpper(UiCulture)
            : dp["recordDetailCategory"];

        string covasKind = ResolveCovasPromptKind(item, grid);
        _currentRowDetailCovasPrompt = BuildCovasDetailPrompt(covasKind, category, title, fields);
        if (RowDetailCovasBox is not null)
        {
            if (string.Equals(_lastDetailCovasPrompt, _currentRowDetailCovasPrompt, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(_lastDetailCovasReply))
            {
                if (TxtRowDetailCovasReply is not null)
                    TxtRowDetailCovasReply.Text = _lastDetailCovasReply;
                RowDetailCovasBox.Visibility = Visibility.Visible;
            }
            else
            {
                _lastDetailCovasReply = "";
                RowDetailCovasBox.Visibility = Visibility.Collapsed;
            }
        }

        RenderRowDetailFields(category, title, fields);
        RenderRowDetailContextActions(contextActions);
        RowDetailOverlay.Visibility = Visibility.Visible;
        FocusRowDetailOverlay();

        if (activeRouteWp is not null && routeBaseFields is not null && routeSources is not null &&
            (_configService.Current.EnableSpanshSystemData || _configService.Current.EnableEdsmSync))
        {
            var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(_windowLifetimeCts.Token);
            _routeDetailEnrichCts = cts;
            ObserveBackgroundTask("Route Row Enrich", EnrichRouteRowDetailAsync(activeRouteWp.StarSystem, category, title, routeBaseFields, routeSources, overlaySeq, cts.Token));
        }
    }

    private void RenderRowDetailFields(string category, string title, List<(string Label, string Value)> fields)
    {
        if (RowDetailFieldsPanel is null)
            return;

        TxtRowDetailCategory.Text = category;
        TxtRowDetailTitle.Text = title;
        RowDetailFieldsPanel.Children.Clear();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{category}: {title}");

        for (int i = 0; i < fields.Count; i++)
        {
            var (label, value) = fields[i];
            sb.AppendLine($"{label}: {value}");

            bool isLong = value.Length > 48 || value.Contains('\n');
            if (!isLong && i + 1 < fields.Count && fields[i + 1].Value.Length <= 48 && !fields[i + 1].Value.Contains('\n'))
            {
                var pairGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var card1 = BuildRowDetailFieldCard(label, value);
                Grid.SetColumn(card1, 0);
                pairGrid.Children.Add(card1);

                var (label2, value2) = fields[i + 1];
                sb.AppendLine($"{label2}: {value2}");
                var card2 = BuildRowDetailFieldCard(label2, value2);
                Grid.SetColumn(card2, 2);
                pairGrid.Children.Add(card2);

                RowDetailFieldsPanel.Children.Add(pairGrid);
                i++;
            }
            else
            {
                var card = BuildRowDetailFieldCard(label, value);
                card.Margin = new Thickness(0, 0, 0, 8);
                RowDetailFieldsPanel.Children.Add(card);
            }
        }

        _currentRowDetailClipboardText = sb.ToString().Trim();
    }

    private async Task EnrichRouteRowDetailAsync(
        string systemName,
        string category,
        string title,
        List<(string Label, string Value)> baseFields,
        List<string> baseSources,
        long overlaySeq,
        System.Threading.CancellationToken ct)
    {
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        try
        {
            var spanshTask = _spanshSystemDataService.LookupRouteSystemSpanshAsync(systemName, ct);
            var edsmTask = _communitySync.LookupRouteSystemEdsmAsync(systemName, ct);
            await Task.WhenAll(spanshTask, edsmTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _isExplicitExit)
                return;

            var (remoteFields, remoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(await spanshTask, await edsmTask, _uiLanguage);
            var mergedFields = new List<(string Label, string Value)>(baseFields);
            mergedFields.AddRange(remoteFields);

            var allSources = new List<string>(baseSources);
            foreach (var src in remoteSources)
            {
                if (!allSources.Contains(src, StringComparer.OrdinalIgnoreCase))
                    allSources.Add(src);
            }
            mergedFields.Add((dp["source"], string.Join(" + ", allSources)));

            BeginUiDispatch(() =>
            {
                if (ct.IsCancellationRequested ||
                    RowDetailOverlay?.Visibility != Visibility.Visible ||
                    Volatile.Read(ref _rowDetailOverlaySeq) != overlaySeq)
                {
                    return;
                }
                RenderRowDetailFields(category, title, mergedFields);
                _currentRowDetailCovasPrompt = BuildCovasDetailPrompt("system", category, title, mergedFields);
                RefreshRowDetailCovasButtonState();
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly when switching rows or closing the overlay
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("RouteDetail", $"External route enrichment failed for '{systemName}': {ex.Message}");
            BeginUiDispatch(() =>
            {
                if (ct.IsCancellationRequested ||
                    RowDetailOverlay?.Visibility != Visibility.Visible ||
                    Volatile.Read(ref _rowDetailOverlaySeq) != overlaySeq)
                {
                    return;
                }
                var fallbackFields = new List<(string Label, string Value)>(baseFields)
                {
                    (dp["externalIntelLabel"], dp["externalIntelUnavailable"]),
                    (dp["source"], string.Join(" + ", baseSources))
                };
                RenderRowDetailFields(category, title, fallbackFields);
                _currentRowDetailCovasPrompt = BuildCovasDetailPrompt("system", category, title, fallbackFields);
                RefreshRowDetailCovasButtonState();
            });
        }
    }

    private Border BuildRowDetailFieldCard(string label, string value)
    {
        var labelTb = new TextBlock
        {
            Text = label.ToUpper(UiCulture),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 3)
        };
        labelTb.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");

        var valueTb = new TextBlock
        {
            Text = value,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        valueTb.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");

        var stack = new StackPanel();
        stack.Children.Add(labelTb);
        stack.Children.Add(valueTb);

        var card = new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 9, 12, 9),
            Child = stack
        };
        card.SetResourceReference(Border.BackgroundProperty, "HudPanelAltBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
        return card;
    }

    private static string ExtractColumnDisplayValue(DataGridColumn column, object item)
    {
        if (column is DataGridBoundColumn boundCol && boundCol.Binding is System.Windows.Data.Binding binding && binding.Path is not null)
        {
            object? raw = EvaluatePropertyPath(item, binding.Path.Path);
            if (raw is null)
                return "";
            if (!string.IsNullOrWhiteSpace(binding.StringFormat))
            {
                try
                {
                    return string.Format(System.Globalization.CultureInfo.CurrentCulture, binding.StringFormat, raw);
                }
                catch
                {
                    return raw.ToString() ?? "";
                }
            }
            return raw.ToString() ?? "";
        }

        // Handle template columns (scoopable, discovered, mapped)
        string? key = TableHeader.GetKey(column);
        if (key == "scoopable")
            return EvaluatePropertyPath(item, "FuelStarIndicator")?.ToString() ?? "";
        if (key == "discovered")
            return EvaluatePropertyPath(item, "Discovery")?.ToString() ?? EvaluatePropertyPath(item, "Body.DiscoveryIndicator")?.ToString() ?? "";
        if (key == "mapped")
            return EvaluatePropertyPath(item, "Mapping")?.ToString() ?? EvaluatePropertyPath(item, "Body.MappingIndicator")?.ToString() ?? "";

        return "";
    }

    private static readonly ConcurrentDictionary<(Type Type, string Path), System.Reflection.PropertyInfo[]> PropertyPathCache = new();

    private static object? EvaluatePropertyPath(object? target, string? path)
    {
        if (target is null || string.IsNullOrWhiteSpace(path))
            return null;

        object? current = target;
        Type rootType = target.GetType();
        if (!path.Contains('.', StringComparison.Ordinal))
        {
            var singleProps = PropertyPathCache.GetOrAdd((rootType, path), static key =>
            {
                var prop = key.Type.GetProperty(key.Path, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                return prop is not null ? [prop] : [];
            });
            return singleProps.Length == 1 ? singleProps[0].GetValue(current) : null;
        }

        string[] parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (current is null)
                return null;
            var props = PropertyPathCache.GetOrAdd((current.GetType(), part), static key =>
            {
                var prop = key.Type.GetProperty(key.Path, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                return prop is not null ? [prop] : [];
            });
            if (props.Length != 1)
                return null;
            current = props[0].GetValue(current);
        }
        return current;
    }

    private string? _currentDashboardCardId;
    private static readonly string[] DashboardCardIds = ["commander", "location", "vitals", "session", "alerts", "route", "activity"];

    private List<string> GetInspectableDashboardCardIds()
    {
        var visible = GetVisibleDesktopCardOrder()
            .Where(id => DashboardCardIds.Contains(id, StringComparer.Ordinal))
            .ToList();
        return visible.Count > 0 ? visible : DashboardCardIds.ToList();
    }

    internal void StepRowDetail(int delta)
    {
        if (_currentDashboardCardId is not null)
        {
            var visibleIds = GetInspectableDashboardCardIds();
            int curIdx = visibleIds.IndexOf(_currentDashboardCardId);
            if (curIdx < 0)
                curIdx = 0;
            int nextIdx = Math.Clamp(curIdx + delta, 0, visibleIds.Count - 1);
            if (nextIdx != curIdx)
                ShowDashboardCardDetail(visibleIds[nextIdx]);
            return;
        }
        if (_currentRowDetailGrid is null || _currentRowDetailGrid.Items.Count == 0)
            return;

        int targetIndex = _currentRowDetailIndex + delta;
        if (targetIndex < 0 || targetIndex >= _currentRowDetailGrid.Items.Count)
            return;

        object? nextItem = _currentRowDetailGrid.Items[targetIndex];
        if (nextItem is null)
            return;

        _currentRowDetailGrid.SelectedIndex = targetIndex;
        if (DetailGrid.GetKind(_currentRowDetailGrid) != DetailGridKind.ExplorationBodies)
            _currentRowDetailGrid.ScrollIntoView(nextItem);
        ShowDataGridRowDetailOverlay(_currentRowDetailGrid, nextItem, targetIndex);
    }

    private void BtnPrevRowDetail_Click(object sender, RoutedEventArgs e) => StepRowDetail(-1);

    private void BtnNextRowDetail_Click(object sender, RoutedEventArgs e) => StepRowDetail(1);

    private string _currentRowDetailCovasPrompt = "";
    private System.Windows.Controls.Button? _rowDetailCovasButton;

    private string ResolveCovasPromptKind(object? item, System.Windows.Controls.DataGrid? grid)
    {
        if (item is ExplorationBodyView or ExplorationBodyItem)
            return "body";
        if (item is RouteWaypoint or SpanshStationDisplay or UnifiedStationRow)
            return "system";
        if (item is MissionItem or CommunityGoalItem)
            return "mission";
        if (item is ShipModuleItem or EngineerProgressItem or StoredShipItem or StoredModuleItem or StoredModuleRow)
            return "module";
        if (item is CargoItem or MaterialItem or MarketCommodityItem)
            return "cargo";
        if (item is GalnetArticle)
            return "galnet";
        if (item is UnhandledGameMessageItem)
            return "diagnostic";
        if (grid is not null && DetailGrid.GetKind(grid) == DetailGridKind.GalnetArticles)
            return "galnet";
        if (grid is not null && DetailGrid.GetKind(grid) == DetailGridKind.Diagnostic)
            return "diagnostic";
        return "generic";
    }

    private string BuildCovasDetailPrompt(string kind, string category, string title, IReadOnlyList<(string Label, string Value)> fields)
    {
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(title))
            sb.Append(title.Trim());
        foreach (var (label, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "—")
                continue;
            string piece = $"; {label}: {value.Replace("\r", " ").Replace("\n", " ").Trim()}";
            if (sb.Length + piece.Length > 950)
            {
                int remaining = Math.Max(0, 950 - sb.Length);
                if (remaining > 16)
                    sb.Append(piece.AsSpan(0, remaining)).Append('…');
                break;
            }
            sb.Append(piece);
        }

        string key = kind switch
        {
            "body" => "covasPromptBody",
            "system" => "covasPromptSystem",
            "mission" => "covasPromptMission",
            "module" => "covasPromptModule",
            "cargo" => "covasPromptCargo",
            "galnet" => "covasPromptGalnet",
            "diagnostic" => "covasPromptDiagnostic",
            _ => "covasPromptGeneric"
        };

        string summary = sb.Length > 0 ? sb.ToString() : $"{category}: {title}";
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, dp[key], summary);
    }

    internal void RefreshRowDetailCovasButtonState()
    {
        if (_rowDetailCovasButton is null || _configService is null)
            return;

        bool canShow = _configService.Current.EnableAiCopilot && !_aiHandsFreeActive && !string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt);
        if (!canShow)
        {
            _rowDetailCovasButton.Visibility = Visibility.Collapsed;
            return;
        }

        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        _rowDetailCovasButton.Visibility = Visibility.Visible;
        _rowDetailCovasButton.IsEnabled = !_isAiBusy;
        _rowDetailCovasButton.Content = _isAiBusy
            ? $"⏳ {dp["covasThinking"]}"
            : $"🤖 {dp["askCovas"]}";
    }

    private async Task AskCovasFromRowDetailAsync()
    {
        if (_isAiBusy || string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt) || _configService is null || !_configService.Current.EnableAiCopilot)
            return;

        string prompt = _currentRowDetailCovasPrompt;
        long overlaySeq = Volatile.Read(ref _rowDetailOverlaySeq);
        long chatGen = Volatile.Read(ref _chatGeneration);
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        if (RowDetailCovasBox is not null)
            RowDetailCovasBox.Visibility = Visibility.Visible;
        if (TxtRowDetailCovasReply is not null)
            TxtRowDetailCovasReply.Text = $"⏳ {dp["covasThinking"]}";
        if (BtnOpenRowDetailInCovas is not null)
            BtnOpenRowDetailInCovas.Content = $"💬 {dp["openInCovas"]}";

        long turnGen = SetAiBusy(true);
        Volatile.Write(ref _activeStreamChatGen, chatGen);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _pendingVoiceCmdrBubble = false;
        using var turnCts = CreateLinkedAiTurnCts();
        try
        {
            AppendAiChatLine("CMDR", prompt);
            var (_, reply) = await _aiCopilot.AskAsync(prompt, externalCt: turnCts.Token);
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
            {
                CollapseRowDetailThinkingIfStillOpen(overlaySeq, dp);
                return;
            }
            await FlushPendingAiStreamChunksAsync();
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
            {
                CollapseRowDetailThinkingIfStillOpen(overlaySeq, dp);
                return;
            }
            if (!string.IsNullOrWhiteSpace(reply))
            {
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
                UpdateAiLatencyStatusBar();
                _lastDetailCovasPrompt = prompt;
                _lastDetailCovasReply = reply;
                if (TxtRowDetailCovasReply is not null &&
                    RowDetailOverlay?.Visibility == Visibility.Visible &&
                    Volatile.Read(ref _rowDetailOverlaySeq) == overlaySeq)
                {
                    TxtRowDetailCovasReply.Text = reply;
                }
            }
            else
            {
                if (_aiStreamLineOpen)
                    CloseAiStreamLine();
                CollapseRowDetailThinkingIfStillOpen(overlaySeq, dp);
            }
        }
        catch (OperationCanceledException)
        {
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
            CollapseRowDetailThinkingIfStillOpen(overlaySeq, dp);
        }
        catch (Exception ex)
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            AppDiagnosticsLogger.Error("AI", "Unexpected error asking COVAS from touch detail popup.", ex);
            string safeMsg = AppDiagnosticsLogger.SanitizeText(ex.Message);
            if (TxtRowDetailCovasReply is not null &&
                RowDetailOverlay?.Visibility == Visibility.Visible &&
                Volatile.Read(ref _rowDetailOverlaySeq) == overlaySeq)
            {
                TxtRowDetailCovasReply.Text = $"⚠ {safeMsg}";
            }
            SetStatusBarMessage($"⚠ COVAS: {safeMsg}");
        }
        finally
        {
            ClearLinkedAiTurnCts(turnCts);
            if (_aiTurnGeneration == turnGen)
            {
                if (_aiStreamLineOpen && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    CloseAiStreamLine();
                SetAiBusy(false);
            }
        }
    }

    private void CollapseRowDetailThinkingIfStillOpen(long overlaySeq, IReadOnlyDictionary<string, string> dp)
    {
        if (RowDetailCovasBox is not null &&
            Volatile.Read(ref _rowDetailOverlaySeq) == overlaySeq &&
            string.Equals(TxtRowDetailCovasReply?.Text, $"⏳ {dp["covasThinking"]}", StringComparison.Ordinal))
        {
            RowDetailCovasBox.Visibility = Visibility.Collapsed;
        }
    }

    private void FocusRowDetailOverlay()
    {
        if (BtnCloseRowDetail is { IsVisible: true } btn && btn.Focus())
            return;
        if (RowDetailOverlay is not null)
        {
            RowDetailOverlay.Focusable = true;
            RowDetailOverlay.Focus();
        }
    }

    private void BtnOpenRowDetailInCovas_Click(object sender, RoutedEventArgs e)
    {
        CloseRowDetailOverlay();
        bool wasActive = NavActivity?.IsChecked == true;
        if (NavActivity is not null && !wasActive)
            NavActivity.IsChecked = true;
        else
            BuildSectionNavigation(5, preserveSelection: false);
        ViewActivity.TxtAiPrompt?.Focus();
    }

    private void RenderRowDetailContextActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        if (RowDetailContextActions is null)
            return;
        RowDetailContextActions.Children.Clear();
        _rowDetailCovasButton = null;
        if (actions is not null)
        {
            foreach (var (label, onClick) in actions)
            {
                var btn = new System.Windows.Controls.Button
                {
                    Content = label,
                    MinHeight = 40,
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 0, 8, 4)
                };
                btn.SetResourceReference(StyleProperty, "HudButtonStyle");
                btn.Click += (_, _) => onClick();
                RowDetailContextActions.Children.Add(btn);
            }
        }

        if (_configService is not null && _configService.Current.EnableAiCopilot && !_aiHandsFreeActive && !string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt))
        {
            var covasBtn = new System.Windows.Controls.Button
            {
                MinHeight = 40,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 4)
            };
            covasBtn.SetResourceReference(StyleProperty, "HudButtonStyle");
            covasBtn.Click += (_, _) => ObserveBackgroundTask("COVAS Detail Prompt", AskCovasFromRowDetailAsync());
            _rowDetailCovasButton = covasBtn;
            RowDetailContextActions.Children.Add(covasBtn);
            RefreshRowDetailCovasButtonState();
        }

        RowDetailContextActions.Visibility = RowDetailContextActions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CopyQuickDetailValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        if (TrySetClipboardText(value))
            SetStatusBarMessage($"✓ 📋 {value}");
    }

    private void ShowStandaloneDetailOverlay(
        string category,
        string title,
        IReadOnlyList<(string Label, string Value)> fields,
        IReadOnlyList<(string Label, Action OnClick)>? contextActions = null,
        string covasKind = "generic")
    {
        if (RowDetailOverlay is null || RowDetailFieldsPanel is null || fields.Count == 0)
            return;

        _routeDetailEnrichCts?.Cancel();
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;
        Interlocked.Increment(ref _rowDetailOverlaySeq);
        _currentRowDetailGrid = null;
        _currentDashboardCardId = null;
        _currentRowDetailArdentCommodity = "";

        if (BtnPrevRowDetail is not null) BtnPrevRowDetail.Visibility = Visibility.Collapsed;
        if (TxtRowDetailCounter is not null) TxtRowDetailCounter.Visibility = Visibility.Collapsed;
        if (BtnNextRowDetail is not null) BtnNextRowDetail.Visibility = Visibility.Collapsed;
        if (BtnRowDetailArdent is not null) BtnRowDetailArdent.Visibility = Visibility.Collapsed;

        var renderedFields = fields is List<(string Label, string Value)> list ? list : fields.ToList();
        _currentRowDetailCovasPrompt = BuildCovasDetailPrompt(covasKind, category, title, renderedFields);
        if (RowDetailCovasBox is not null)
        {
            if (string.Equals(_lastDetailCovasPrompt, _currentRowDetailCovasPrompt, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(_lastDetailCovasReply))
            {
                if (TxtRowDetailCovasReply is not null)
                    TxtRowDetailCovasReply.Text = _lastDetailCovasReply;
                RowDetailCovasBox.Visibility = Visibility.Visible;
            }
            else
            {
                _lastDetailCovasReply = "";
                RowDetailCovasBox.Visibility = Visibility.Collapsed;
            }
        }

        RenderRowDetailFields(category, title, renderedFields);
        RenderRowDetailContextActions(contextActions);
        RowDetailOverlay.Visibility = Visibility.Visible;
        FocusRowDetailOverlay();
    }

    private void HeaderModulePill_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HeaderModule module } || _fileWatcher is null)
            return;

        e.Handled = true;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var state = GetDesktopSanitizedState();
        var fields = new List<(string Label, string Value)>();
        var actions = new List<(string Label, Action OnClick)>();
        string title = string.IsNullOrWhiteSpace(module.Value) ? module.Label : module.Value;

        switch (module.Id)
        {
            case "system":
            case "location":
                title = string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---" ? module.Value : state.CurrentSystem;
                fields.Add((dp["system"], state.CurrentSystem));
                if (!string.IsNullOrWhiteSpace(state.BodyName)) fields.Add((dp["body"], state.BodyName));
                if (!string.IsNullOrWhiteSpace(state.StationName)) fields.Add((dp["station"], state.StationName));
                fields.Add((dp["allegiance"], state.Allegiance));
                fields.Add((dp["economy"], state.Economy));
                fields.Add((dp["security"], state.SecurityLevel));
                if (!string.IsNullOrWhiteSpace(state.CurrentSystemNote)) fields.Add((dp["note"], state.CurrentSystemNote));
                if (!IsRedactedText(state.CurrentSystem))
                {
                    string sys = state.CurrentSystem;
                    actions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
                }
                break;

            case "route":
            case "jumps":
                string dest = state.NavRoute.Count > 0 ? state.NavRoute[^1].StarSystem : state.JumpTargetSystem;
                title = string.IsNullOrWhiteSpace(dest) ? module.Value : dest;
                fields.Add((dp["destination"], string.IsNullOrWhiteSpace(dest) ? "—" : dest));
                int curRouteIdx = state.NavRoute.FindIndex(static w => w.IsCurrentSystem);
                int remainingJumps = state.NavRoute.Count > 0 ? Math.Max(0, state.NavRoute.Count - 1 - Math.Max(0, curRouteIdx)) : 0;
                fields.Add((dp["jumpsRemaining"], remainingJumps.ToString()));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetSystem))
                    fields.Add((dp["nextJump"], $"{state.JumpTargetSystem} ({state.JumpTargetStarClass})"));
                if (state.JumpsToNextFuelStar is int fuelJumps)
                    fields.Add((dp["nextFuelStar"], fuelJumps.ToString()));
                if (state.RouteHasNoFuelStar)
                    fields.Add((dp["fuelWarning"], dp["noFuelStarWarning"]));
                if (!IsRedactedText(dest))
                    actions.Add(($"📋 {dest}", () => CopyQuickDetailValue(dest)));
                break;

            case "hullShield":
                title = $"{state.ShipName} ({state.ShipType})";
                fields.Add((dp["hull"], $"{state.HullHealth.ToString("0.#", UiCulture)}%"));
                fields.Add((dp["shields"], state.ShieldsUp ? dp["shieldsUp"] : dp["shieldsDown"]));
                fields.Add((dp["hardpoints"], state.HardpointsDeployed ? dp["yes"] : dp["no"]));
                fields.Add((dp["silentRunning"], state.SilentRunning ? dp["yes"] : dp["no"]));
                fields.Add((dp["overheating"], state.OverHeating ? dp["yes"] : dp["no"]));
                var damaged = state.ShipModules
                    .Where(m => m.HealthPercent < 99.5)
                    .OrderBy(m => m.HealthPercent)
                    .Take(6)
                    .Select(m => $"{m.DisplayName}: {Math.Round(m.HealthPercent):0}%")
                    .ToList();
                fields.Add((dp["damagedModules"], damaged.Count > 0 ? string.Join(Environment.NewLine, damaged) : dp["allModulesOk"]));
                break;

            case "fuel":
                double pct = state.FuelMax > 0 ? (state.FuelMain / state.FuelMax) * 100.0 : 0;
                title = $"{state.FuelMain:F1} / {state.FuelMax:F1} t ({pct:F0}%)";
                fields.Add((dp["mainTank"], $"{state.FuelMain:F2} / {state.FuelMax:F2} t ({pct:F1}%)"));
                fields.Add((dp["reservoir"], $"{state.FuelReservoir:F2} t"));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetStarClass))
                    fields.Add((dp["targetStar"], $"{state.JumpTargetStarClass} ({(state.JumpTargetIsScoopable ? dp["scoopable"] : dp["notScoopable"])})"));
                if (state.JumpsToNextFuelStar is int fj)
                    fields.Add((dp["nextFuelStar"], fj.ToString()));
                break;

            case "cargo":
                title = $"{state.CargoUsed} / {state.CargoCapacity} t";
                fields.Add((dp["occupancy"], $"{state.CargoUsed} / {state.CargoCapacity} t"));
                var topCargo = state.CargoInventory
                    .OrderByDescending(c => c.Count)
                    .Take(8)
                    .Select(c => $"{(string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName)}: {c.Count} t")
                    .ToList();
                fields.Add((dp["content"], topCargo.Count > 0 ? string.Join(Environment.NewLine, topCargo) : dp["cargoEmpty"]));
                break;

            case "target":
                var tgt = state.CurrentTarget;
                if (tgt is not null && (!string.IsNullOrWhiteSpace(tgt.PilotName) || !string.IsNullOrWhiteSpace(tgt.Ship)))
                {
                    title = !string.IsNullOrWhiteSpace(tgt.PilotName) ? tgt.PilotName : tgt.Ship;
                    if (!string.IsNullOrWhiteSpace(tgt.Ship)) fields.Add((dp["ship"], tgt.Ship));
                    if (!string.IsNullOrWhiteSpace(tgt.Faction)) fields.Add((dp["faction"], tgt.Faction));
                    if (!string.IsNullOrWhiteSpace(tgt.LegalStatus)) fields.Add((dp["legalStatus"], tgt.LegalStatus));
                    if (tgt.Bounty > 0) fields.Add((dp["bounty"], $"{tgt.Bounty:N0} CR"));
                    if (tgt.HullHealth is double th) fields.Add((dp["targetHull"], $"{th:F0}%"));
                    if (tgt.ShieldHealth is double ts) fields.Add((dp["targetShield"], $"{ts:F0}%"));
                    if (!string.IsNullOrWhiteSpace(tgt.Subsystem)) fields.Add((dp["subsystem"], tgt.Subsystem));
                }
                else
                {
                    fields.Add((module.Label, module.Value));
                }
                break;

            case "missions":
                title = state.ActiveMissions.Count.ToString();
                fields.Add((dp["activeCount"], state.ActiveMissions.Count.ToString()));
                long totalRew = state.ActiveMissions.Sum(m => m.Reward ?? 0);
                if (totalRew > 0) fields.Add((dp["totalReward"], $"{totalRew:N0} CR"));
                var missionLines = state.ActiveMissions
                    .Take(6)
                    .Select(m => $"{m.Name} → {(string.IsNullOrWhiteSpace(m.DestinationSystem) ? "—" : m.DestinationSystem)}")
                    .ToList();
                if (missionLines.Count > 0)
                    fields.Add((dp["summary"], string.Join(Environment.NewLine, missionLines)));
                break;

            case "unsold":
                bool hideUnsoldCredits = GetDesktopPrivacyFlags().HideCredits;
                long totalUnsold = state.UnsoldCartographyCredits + state.UnsoldExobiologyCredits;
                title = hideUnsoldCredits ? StreamerPrivacyService.RedactedTag : $"{totalUnsold:N0} CR";
                fields.Add((dp["unsoldCarto"], hideUnsoldCredits ? StreamerPrivacyService.RedactedTag : $"{state.UnsoldCartographyCredits:N0} CR"));
                fields.Add((dp["unsoldExo"], hideUnsoldCredits ? StreamerPrivacyService.RedactedTag : $"{state.UnsoldExobiologyCredits:N0} CR"));
                fields.Add((dp["bodiesInSystem"], state.ExplorationBodies.Count.ToString()));
                break;

            case "pips":
                title = $"SYS {state.PipsSys:0.#} · ENG {state.PipsEng:0.#} · WEP {state.PipsWep:0.#}";
                fields.Add(("SYS", state.PipsSys.ToString("0.#")));
                fields.Add(("ENG", state.PipsEng.ToString("0.#")));
                fields.Add(("WEP", state.PipsWep.ToString("0.#")));
                break;

            default:
                fields.Add((module.Label, module.Value));
                if (module.Id == "credits")
                {
                    fields.Add((dp["currentShip"], $"{state.ShipName} ({state.ShipType})"));
                }
                break;
        }

        ShowStandaloneDetailOverlay(module.Label.ToUpper(UiCulture), title, fields, actions);
    }

    private void DashboardCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_isDesktopLayoutEditMode)
            return;
        if (sender is not FrameworkElement { Tag: string cardId })
            return;
        // Do not intercept clicks on nested interactive buttons, DataGrid rows/headers, or scrollbars
        DependencyObject? src = e.OriginalSource as DependencyObject;
        while (src is not null && !ReferenceEquals(src, sender))
        {
            if (src is System.Windows.Controls.Primitives.ButtonBase
                or DataGridRow
                or System.Windows.Controls.Primitives.DataGridColumnHeader
                or System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.Primitives.Thumb)
                return;
            src = GetParentSafe(src);
        }
        if (!GetInspectableDashboardCardIds().Contains(cardId, StringComparer.Ordinal))
            return;
        e.Handled = true;
        ShowDashboardCardDetail(cardId);
    }

    private void ShowDashboardCardDetail(string cardId)
    {
        if (_fileWatcher is null || RowDetailOverlay is null || RowDetailFieldsPanel is null)
            return;

        var visibleIds = GetInspectableDashboardCardIds();
        int idx = visibleIds.IndexOf(cardId);
        if (idx < 0)
        {
            idx = 0;
            cardId = visibleIds[0];
        }
        var privacy = GetDesktopPrivacyFlags();
        var state = GetDesktopSanitizedState();
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);

        string category;
        string title;
        string covasKind = "generic";
        var fields = new List<(string Label, string Value)>();
        var actions = new List<(string Label, Action OnClick)>();

        var culture = UiCulture;
        switch (cardId)
        {
            case "commander":
                category = dash["commanderAndShip"].ToUpper(culture);
                title = string.IsNullOrWhiteSpace(state.CommanderName) ? "CMDR" : state.CommanderName;
                covasKind = "module";
                fields.Add((dp["currentShip"], $"{state.ShipName} ({state.ShipType} · {state.ShipIdent})"));
                fields.Add(("CR", privacy.HideCredits ? StreamerPrivacyService.RedactedTag : $"{state.Credits.ToString("N0", culture)} CR"));
                fields.Add((dp["legalStatus"], string.IsNullOrWhiteSpace(state.LegalState) ? "—" : state.LegalState));
                if (!string.IsNullOrWhiteSpace(state.PowerplaySummary))
                    fields.Add(("Powerplay", state.PowerplaySummary));
                if (state.InaraProfile is { } inara && !string.IsNullOrWhiteSpace(inara.SquadronName))
                    fields.Add(("Squadron", $"{inara.SquadronName}{(string.IsNullOrWhiteSpace(inara.SquadronRank) ? "" : $" ({inara.SquadronRank})")}"));
                if (state.Carrier is { } fc && !string.IsNullOrWhiteSpace(fc.Name))
                    fields.Add(("Fleet Carrier", $"{fc.Name} ({fc.Callsign}) · {fc.System}"));
                if (state.CommanderProfile.Count > 0)
                {
                    string ranks = string.Join(Environment.NewLine, state.CommanderProfile.Take(8).Select(r => $"{r.Name}: {r.Value}"));
                    fields.Add((dp["summary"], ranks));
                }
                if (!privacy.HideTargetsAndCmdr && !privacy.HideCredits && !string.IsNullOrWhiteSpace(state.LastLoadoutJson))
                {
                    var (edsyUrl, coriolisUrl) = ShipLoadoutExportService.BuildExportUrls(state.LastLoadoutJson);
                    if (!string.IsNullOrWhiteSpace(edsyUrl))
                        actions.Add((fl["exportEdsy"], () => OpenExternalLoadoutUrl(edsyUrl)));
                    if (!string.IsNullOrWhiteSpace(coriolisUrl))
                        actions.Add((fl["exportCoriolis"], () => OpenExternalLoadoutUrl(coriolisUrl)));
                }
                break;

            case "location":
                category = dash["currentLocation"].ToUpper(UiCulture);
                title = string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---" ? "—" : state.CurrentSystem;
                covasKind = "system";
                fields.Add((dp["system"], title));
                if (!string.IsNullOrWhiteSpace(state.StationName)) fields.Add((dp["station"], state.StationName));
                if (!string.IsNullOrWhiteSpace(state.BodyName)) fields.Add((dp["body"], state.BodyName));
                fields.Add((dp["security"], string.IsNullOrWhiteSpace(state.SecurityLevel) ? "—" : state.SecurityLevel));
                fields.Add((dp["economy"], string.IsNullOrWhiteSpace(state.Economy) ? "—" : state.Economy));
                fields.Add((dp["allegiance"], string.IsNullOrWhiteSpace(state.Allegiance) ? "—" : state.Allegiance));
                if (state.HasLatLong)
                    fields.Add((fl["surface"], $"{state.Latitude.ToString("F4", culture)}°, {state.Longitude.ToString("F4", culture)}° · {state.Altitude.ToString("N0", culture)} m · {state.Heading.ToString("F0", culture)}°"));
                if (state.SystemFactions.Count > 0)
                {
                    string facs = string.Join(Environment.NewLine, state.SystemFactions.OrderByDescending(f => f.InfluencePercent).Take(5).Select(f => $"{f.Name}: {f.InfluencePercent.ToString("F1", culture)}% ({f.FactionState})"));
                    fields.Add((dp["faction"], facs));
                }
                if (!string.IsNullOrWhiteSpace(state.CurrentSystemNote))
                    fields.Add((dp["note"], state.CurrentSystemNote));
                if (!IsRedactedText(title))
                {
                    string sys = title;
                    actions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
                    actions.Add(("🌐 Inara", () => OpenSafeExternalUrl($"https://inara.cz/elite/starsystem/?search={Uri.EscapeDataString(sys)}")));
                }
                break;

            case "vitals":
                category = fl["resources"].ToUpper(UiCulture);
                title = $"{state.ShipName} ({state.ShipType})";
                covasKind = "module";
                double fuelPct = state.FuelMax > 0 ? (state.FuelMain / state.FuelMax) * 100.0 : 0;
                fields.Add((dp["hull"], $"{state.HullHealth.ToString("0.#", UiCulture)}%"));
                fields.Add((dp["shields"], state.ShieldsUp ? dp["shieldsUp"] : dp["shieldsDown"]));
                fields.Add((dp["mainTank"], $"{state.FuelMain.ToString("F2", culture)} / {state.FuelMax.ToString("F2", culture)} t ({fuelPct.ToString("F1", culture)}%)"));
                fields.Add((dp["reservoir"], $"{state.FuelReservoir.ToString("F2", culture)} t"));
                fields.Add((dp["occupancy"], $"{state.CargoUsed} / {state.CargoCapacity} t"));
                fields.Add(("PIPS", $"SYS {state.PipsSys.ToString("0.#", culture)} · ENG {state.PipsEng.ToString("0.#", culture)} · WEP {state.PipsWep.ToString("0.#", culture)}"));
                fields.Add((dp["hardpoints"], state.HardpointsDeployed ? dp["yes"] : dp["no"]));
                fields.Add((dp["overheating"], state.OverHeating ? dp["yes"] : dp["no"]));
                var damaged = state.ShipModules.Where(m => m.HealthPercent < 99.5).OrderBy(m => m.HealthPercent).Take(6)
                    .Select(m => $"{m.DisplayName}: {Math.Round(m.HealthPercent).ToString("0", culture)}%").ToList();
                fields.Add((dp["damagedModules"], damaged.Count > 0 ? string.Join(Environment.NewLine, damaged) : dp["allModulesOk"]));
                break;

            case "session":
                category = dash["sessionStatsTitle"].ToUpper(culture);
                long net = state.SessionStats.NetCredits;
                title = privacy.HideCredits ? StreamerPrivacyService.RedactedTag : $"{(net >= 0 ? "+" : "")}{net.ToString("N0", culture)} CR";
                fields.Add((dp["summary"], TxtSessionStatsSummary?.Text ?? "—"));
                fields.Add((dp["unsoldCarto"], privacy.HideCredits ? StreamerPrivacyService.RedactedTag : $"{state.UnsoldCartographyCredits.ToString("N0", culture)} CR"));
                fields.Add((dp["unsoldExo"], privacy.HideCredits ? StreamerPrivacyService.RedactedTag : $"{state.UnsoldExobiologyCredits.ToString("N0", culture)} CR"));
                if (!string.IsNullOrWhiteSpace(TxtGalaxyStatusSummary?.Text))
                    fields.Add(("BGS / Galaxy", TxtGalaxyStatusSummary.Text));
                actions.Add((dp["syncNow"], () => BtnRefreshGalaxyStatus_Click(this, new RoutedEventArgs())));
                break;

            case "alerts":
                category = dash["visualAlerts"].ToUpper(UiCulture);
                var activeAlerts = _alertService.ActiveAlerts;
                bool redactAlerts = privacy.HideLocation || privacy.HideTargetsAndCmdr || privacy.HideCarrier || privacy.RedactAlertsAndTts;
                ShipState? rawAlertState = redactAlerts ? _fileWatcher.State : null;
                title = activeAlerts.Count > 0 ? $"{activeAlerts.Count}" : "OK";
                if (activeAlerts.Count > 0)
                {
                    foreach (var al in activeAlerts.Take(8))
                    {
                        string alTitle = redactAlerts ? _streamerPrivacy.RedactFreeText(al.Title, rawAlertState, "desktop") : al.Title;
                        string alMsg = redactAlerts ? _streamerPrivacy.RedactFreeText(al.Message, rawAlertState, "desktop") : al.Message;
                        fields.Add((alTitle, alMsg));
                    }
                    actions.Add((dp["detailClearAlerts"], () => { _alertService.DismissAllActiveAlerts(); CloseRowDetailOverlay(); }));
                }
                else
                {
                    fields.Add((dp["state"], TxtDashboardAlerts?.Text ?? "—"));
                }
                break;

            case "route":
                category = dash["nextRoute"].ToUpper(UiCulture);
                string dest = state.NavRoute.Count > 0 ? state.NavRoute[^1].StarSystem : state.JumpTargetSystem;
                title = string.IsNullOrWhiteSpace(dest) ? "—" : dest;
                covasKind = "system";
                fields.Add((dp["destination"], title));
                int curCardRouteIdx = state.NavRoute.FindIndex(static w => w.IsCurrentSystem);
                int cardRemainingJumps = state.NavRoute.Count > 0 ? Math.Max(0, state.NavRoute.Count - 1 - Math.Max(0, curCardRouteIdx)) : 0;
                fields.Add((dp["jumpsRemaining"], cardRemainingJumps.ToString()));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetSystem))
                    fields.Add((dp["nextJump"], $"{state.JumpTargetSystem} ({state.JumpTargetStarClass} · {(state.JumpTargetIsScoopable ? dp["scoopable"] : dp["notScoopable"])})"));
                if (state.JumpsToNextFuelStar is int fj)
                    fields.Add((dp["nextFuelStar"], fj.ToString()));
                if (state.RouteHasNoFuelStar)
                    fields.Add((dp["fuelWarning"], dp["noFuelStarWarning"]));
                if (!string.IsNullOrWhiteSpace(TxtDashboardRoute?.Text))
                    fields.Add((dp["details"], TxtDashboardRoute.Text));
                string copyTarget = !string.IsNullOrWhiteSpace(state.JumpTargetSystem) ? state.JumpTargetSystem : title;
                if (!IsRedactedText(copyTarget))
                    actions.Add(($"📋 {copyTarget}", () => CopyQuickDetailValue(copyTarget)));
                break;

            default: // "activity"
                category = dash["recentActivity"].ToUpper(UiCulture);
                title = dash["recentActivity"];
                fields.Add((dp["summary"], TxtDashboardActivity?.Text ?? "—"));
                break;
        }

        ShowStandaloneDetailOverlay(category, title, fields, actions, covasKind);
        _currentDashboardCardId = cardId;
        if (BtnPrevRowDetail is not null)
        {
            BtnPrevRowDetail.Visibility = Visibility.Visible;
            BtnPrevRowDetail.IsEnabled = idx > 0;
        }
        if (TxtRowDetailCounter is not null)
        {
            TxtRowDetailCounter.Visibility = Visibility.Visible;
            TxtRowDetailCounter.Text = $"{idx + 1} / {visibleIds.Count}";
        }
        if (BtnNextRowDetail is not null)
        {
            BtnNextRowDetail.Visibility = Visibility.Visible;
            BtnNextRowDetail.IsEnabled = idx < visibleIds.Count - 1;
        }
    }

    private void OpenSafeExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return;
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("UI.ExternalUrl", $"Failed to open URL '{uri.AbsoluteUri}': {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal void CloseRowDetailOverlay()
    {
        Interlocked.Increment(ref _rowDetailOverlaySeq);
        _currentRowDetailGrid = null;
        _currentDashboardCardId = null;
        _rowDetailBackdropMouseDown = false;
        _lastRowDetailClosedTick = Environment.TickCount64;
        try { _routeDetailEnrichCts?.Cancel(); } catch { }
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;
        if (RowDetailOverlay is not null)
            RowDetailOverlay.Visibility = Visibility.Collapsed;
    }

    private void CloseRowDetailOverlay_Click(object sender, RoutedEventArgs e) => CloseRowDetailOverlay();

    private void RowDetailOverlayBackdrop_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _rowDetailBackdropMouseDown = ReferenceEquals(e.OriginalSource, RowDetailOverlay);
        e.Handled = true;
    }

    private void RowDetailOverlayBackdrop_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        bool close = _rowDetailBackdropMouseDown;
        _rowDetailBackdropMouseDown = false;
        e.Handled = true;
        if (close)
            CloseRowDetailOverlay();
    }

    private System.Windows.Point? _rowDetailSwipeStart;

    private void TryHandleRowDetailHorizontalSwipe(System.Windows.Point endPoint)
    {
        if (_rowDetailSwipeStart is not System.Windows.Point start || (_currentRowDetailGrid is null && _currentDashboardCardId is null))
        {
            _rowDetailSwipeStart = null;
            return;
        }
        _rowDetailSwipeStart = null;
        double dx = endPoint.X - start.X;
        double dy = endPoint.Y - start.Y;
        if (Math.Abs(dx) >= 55 && Math.Abs(dx) > Math.Abs(dy) * 1.4)
        {
            StepRowDetail(dx < 0 ? 1 : -1);
        }
    }

    private void RowDetailCard_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailCard is not null && (_currentRowDetailGrid is not null || _currentDashboardCardId is not null))
            _rowDetailSwipeStart = e.GetPosition(RowDetailCard);
        e.Handled = true;
    }

    private void RowDetailCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailCard is not null)
            TryHandleRowDetailHorizontalSwipe(e.GetPosition(RowDetailCard));
        e.Handled = true;
    }

    private void RowDetailCard_PreviewTouchDown(object sender, System.Windows.Input.TouchEventArgs e)
    {
        if (RowDetailCard is not null && (_currentRowDetailGrid is not null || _currentDashboardCardId is not null))
            _rowDetailSwipeStart = e.GetTouchPoint(RowDetailCard).Position;
    }

    private void RowDetailCard_PreviewTouchUp(object sender, System.Windows.Input.TouchEventArgs e)
    {
        if (RowDetailCard is not null)
            TryHandleRowDetailHorizontalSwipe(e.GetTouchPoint(RowDetailCard).Position);
    }

    private void StatusBarLeft_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        string msg = TxtStatusBarLeft?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(msg))
            return;
        e.Handled = true;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        ShowStandaloneDetailOverlay(
            dp["statusBar"],
            dp["statusBar"],
            new List<(string Label, string Value)> { (dp["message"], msg) },
            new List<(string Label, Action OnClick)> { ($"📋 {dp["statusBar"]}", () => CopyQuickDetailValue(msg)) });
    }

    private void BtnCopyRowDetail_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentRowDetailClipboardText))
            return;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        if (TrySetClipboardText(_currentRowDetailClipboardText))
            SetStatusBarMessage(dp["detailCopied"]);
        else
            SetStatusBarMessage($"⚠ {dp["detailCopyFailed"]}");
    }

    private void BtnRowDetailArdent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentRowDetailArdentCommodity))
            return;
        string commodity = _currentRowDetailArdentCommodity;
        CloseRowDetailOverlay();
        if (NavInventory is not null)
            NavInventory.IsChecked = true;
        if (SectionNavigationItems?.Children
            .OfType<System.Windows.Controls.Button>()
            .FirstOrDefault(b => ReferenceEquals(b.Tag, ViewInventory.OperationsMarketSection)) is { } marketBtn)
        {
            SectionNavigationButton_Click(marketBtn, new RoutedEventArgs());
        }
        if (ViewInventory.TxtArdentCommodity is not null)
            ViewInventory.TxtArdentCommodity.Text = commodity;
        BtnSearchArdentMarket_Click(sender, e);
    }
}

