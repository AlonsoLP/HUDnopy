// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-core.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Core HUD telemetry state orchestrator dispatching modular Web HUD renderers.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { escapeHtml, formatCount, formatDecimal, formatLocalHm, formatText, isValidCssHexColor, renderTableRows, safeHttpsUrl, syncWebQuickToolsBadge, updateSectionTabs } from './utils.js';
import { renderWebAudioMixer, renderWebCockpitRadio } from './audio-radio.js';
import { refreshWebJournalFiles, renderWebGalpedia, renderWebShipLockerFilter } from './operations.js';
import { renderWebBoxelSurvey } from './ops-exploration.js';
import { clearWebNearbyRareGoodsForPrivacy, refreshWebNearbyRareGoods, renderWebFlightChecklist, renderWebSurvivalAndGcz } from './ops-tactical.js';
import { refreshWebBindsTrainer, renderWebVisionCards } from './ops-immersion.js';
import { renderWebAvionicsVisuals, renderWebExoRadar, renderWebPlanetaryNav, renderWebRouteStarMap, renderWebSurfaceBookmarks, renderWebSystemMap, updateWebSurfaceGuidance } from './avionics-maps.js';
import { applyNavigationMenuPosition, renderAlerts, renderHeaderModules, renderMemoized, renderWebBottomStatusBar } from './render-helpers.js';
import { renderCarrier, renderCarrierTritium, renderCustomDeckTabs, renderMarket, renderMaterials, renderProfile, renderSpansh, renderWebLogbookAndScreenshots, renderWebTimedMacros } from './render-panels.js';
import { renderWebAstrophotography, renderWebBuckyballTimer, renderWebCodexTracker, renderWebJumpSandbox, renderWebLoreRadar, renderWebPadSizeGuard } from './render-exploration.js';
import { renderWebAfkGuardian, renderWebCadetTutor, renderWebCombatPostMortem, renderWebCommsHub, renderWebCqcTracker, renderWebNotorietyAndSlfCrew, renderWebQuickFlip, renderWebStoredModulesRows, renderWebSynthesisAdvisor, renderWebUnlockRoadmap } from './render-operations.js';
import { refreshWebLayoutLocalization } from './layout-editor.js';
import { setSubTabBadge, countTableBodyRows, selectSubTab, getActiveSubTab } from './subtabs.js';

const SAR_OTHER_ITEM_IDS = new Set([
  'wreckagecomponents', 'hostage', 'personaleffects', 'politicalprisoner',
  'encrypteddatastorage', 'technicalblueprints', 'largeexplorationdatacash',
  'smallexplorationdatacash', 'ancientcasket', 'ancientorb', 'ancientrelic',
  'ancienttablet', 'ancienttotem', 'ancienturn', 'prohibitedresearchmaterials',
  'usscargotradeagreement', 'usscargoexperimentalchemicals', 'usscargomilitaryplans',
  'usscargoprototypetech', 'usscargorebeltransmissions', 'usscargotechnicalblueprints',
  'usscargotradedata', 'usscargodiplomaticbag'
]);

const EXPLORATION_EVENT_TYPES = new Set([
  'FSSDiscoveryScan',
  'FSSAllBodiesFound',
  'SAAScanComplete',
  'ScanOrganic',
  'CodexEntry',
  'SellExplorationData',
  'MultiSellExplorationData'
]);

function normalizeCommodityKey(raw) {
  return String(raw || '').trim().replace(/_name;/gi, '').replace(/[$_\s]+/g, '').toLowerCase();
}

function commoditiesMatch(a1, a2, b1, b2 = '') {
  const ka1 = normalizeCommodityKey(a1);
  const ka2 = normalizeCommodityKey(a2);
  const kb1 = normalizeCommodityKey(b1);
  const kb2 = normalizeCommodityKey(b2);
  return (!!ka1 && (ka1 === kb1 || ka1 === kb2)) || (!!ka2 && (ka2 === kb1 || ka2 === kb2));
}

export function renderState(payload) {
  state.lastPayload = payload;
  if (payload.sectionLanguage && payload.sectionLanguage !== state.sectionLanguage) {
    if (!payload.sectionTranslations || typeof payload.sectionTranslations !== 'object' || Array.isArray(payload.sectionTranslations)
      || !payload.navigationTranslations || typeof payload.navigationTranslations !== 'object' || Array.isArray(payload.navigationTranslations)
      || !payload.dashboardTranslations || typeof payload.dashboardTranslations !== 'object' || Array.isArray(payload.dashboardTranslations)
      || !payload.coreAlertTranslations || typeof payload.coreAlertTranslations !== 'object' || Array.isArray(payload.coreAlertTranslations)
      || !payload.tableHeaders || typeof payload.tableHeaders !== 'object' || Array.isArray(payload.tableHeaders)
      || !payload.materialTranslations || typeof payload.materialTranslations !== 'object' || Array.isArray(payload.materialTranslations)
      || !payload.flightTranslations || typeof payload.flightTranslations !== 'object' || Array.isArray(payload.flightTranslations)
      || !payload.operationsTranslations || typeof payload.operationsTranslations !== 'object' || Array.isArray(payload.operationsTranslations)
      || !payload.explorationTranslations || typeof payload.explorationTranslations !== 'object' || Array.isArray(payload.explorationTranslations)
      || !payload.inputTranslations || typeof payload.inputTranslations !== 'object' || Array.isArray(payload.inputTranslations)
      || !payload.deckTranslations || typeof payload.deckTranslations !== 'object' || Array.isArray(payload.deckTranslations)
      || !Array.isArray(payload.deckTabs)
      || !payload.languageSettings || typeof payload.languageSettings.partialWarning !== 'string') {
      console.error('Missing navigation translations received from server.');
      return;
    } else {
      state.sectionLanguage = payload.sectionLanguage;
      document.documentElement.lang = state.sectionLanguage;
      state.sectionTranslations = payload.sectionTranslations;
      state.dashboardTranslations = payload.dashboardTranslations;
      state.coreAlertTranslations = payload.coreAlertTranslations;
      state.materialTranslations = payload.materialTranslations;
      state.flightTranslations = payload.flightTranslations;
      state.operationsTranslations = payload.operationsTranslations;
      state.explorationTranslations = payload.explorationTranslations;
      state.inputTranslations = payload.inputTranslations;
      document.getElementById('connBadge').textContent = state.inputTranslations[state.connectionKey] || document.getElementById('connBadge').textContent;
      document.getElementById('sectionTabs').setAttribute('aria-label', state.inputTranslations.moduleSections);
      state.deckTranslations = payload.deckTranslations;
      const deckSearch = document.getElementById('deckSearch');
      deckSearch.placeholder = state.deckTranslations.search;
      deckSearch.setAttribute('aria-label', state.deckTranslations.search);
      const trainerSearch = document.getElementById('webBindsSearchFilter');
      if (trainerSearch && state.deckTranslations.search) {
        trainerSearch.placeholder = state.deckTranslations.search;
        trainerSearch.setAttribute('aria-label', state.deckTranslations.search);
      }
      document.querySelectorAll('[data-operations-key]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Missing operations translation: ${element.dataset.operationsKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-operations-tooltip-key]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      if (payload.uiTranslations) {
        document.querySelectorAll('[data-ui-key]').forEach(element => {
          const value = payload.uiTranslations[element.dataset.uiKey];
          if (typeof value === 'string' && value) {
            element.textContent = value;
            element.lang = state.sectionLanguage;
          }
        });
      }
      document.querySelectorAll('[data-flight-key]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Missing flight translation: ${element.dataset.flightKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-flight-tooltip-key]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      document.querySelectorAll('[data-flight-placeholder]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.querySelectorAll('[data-operations-placeholder]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.getElementById('materialsTitle').textContent = state.materialTranslations.title;
      for (const [prefix, searchKey] of [['market', 'marketSearch'], ['profile', 'profileSearch']]) {
        const search = document.getElementById(prefix + 'Search');
        search.placeholder = state.operationsTranslations[searchKey];
        search.setAttribute('aria-label', state.operationsTranslations[searchKey]);
        document.getElementById(prefix + 'CategoryFilter').setAttribute('aria-label', state.materialTranslations.categoryFilter);
      }
      const materialSearch = document.getElementById('materialSearch');
      materialSearch.placeholder = state.materialTranslations.searchPlaceholder;
      materialSearch.setAttribute('aria-label', state.materialTranslations.search);
      const categoryFilter = document.getElementById('materialCategoryFilter');
      categoryFilter.setAttribute('aria-label', state.materialTranslations.categoryFilter);
      ['allCategories', 'raw', 'manufactured', 'encoded'].forEach((key, index) => {
        categoryFilter.options[index].textContent = state.materialTranslations[key];
      });
      const cheatsheetCat = document.getElementById('webCheatsheetCategory');
      if (cheatsheetCat) {
        ['allCategories', 'raw', 'encoded', 'manufactured'].forEach((key, index) => {
          if (cheatsheetCat.options[index] && state.materialTranslations[key])
            cheatsheetCat.options[index].textContent = state.materialTranslations[key];
        });
      }
      const svcHealthOverlay = document.getElementById('webServiceHealthOverlay');
      if (svcHealthOverlay && state.flightTranslations?.svcHealthTitle)
        svcHealthOverlay.setAttribute('aria-label', state.flightTranslations.svcHealthTitle);
      const issuesOverlay = document.getElementById('webIssuesOverlay');
      if (issuesOverlay && payload.uiTranslations?.diagIssuesTitle)
        issuesOverlay.setAttribute('aria-label', payload.uiTranslations.diagIssuesTitle);
      const rarityFilter = document.getElementById('materialRarityFilter');
      rarityFilter.setAttribute('aria-label', state.materialTranslations.rarityFilter);
      ['allRarities', 'veryCommon', 'common', 'standard', 'rare', 'veryRare', 'unclassified'].forEach((key, index) => {
        rarityFilter.options[index].textContent = index >= 1 && index <= 5
          ? `${state.materialTranslations[key]} (${index})` : state.materialTranslations[key];
      });
      document.querySelectorAll('th:not([data-spansh-key]):not([data-carrier-key]):not([data-ui-key]):not([data-flight-key])').forEach(header => {
        if (!header.dataset.translationKey) {
          const original = header.textContent.trim();
          if (!original || original === '#' || original === 'ID') return;
          console.error(`Missing table header key: ${original}`);
          return;
        }
        const value = payload.tableHeaders[header.dataset.translationKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Missing header translation: ${header.dataset.translationKey}`);
          return;
        }
        header.textContent = value;
        header.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-deck-key]').forEach(element => {
        const value = state.deckTranslations?.[element.dataset.deckKey];
        if (typeof value !== 'string' || !value) return;
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      if (getActiveSubTab('controls-deck') === 'trainer')
        refreshWebBindsTrainer(0);
      const wishlistTargetEl = document.getElementById('webWishlistTarget');
      if (wishlistTargetEl && state.materialTranslations?.wishlistTargetTip)
        wishlistTargetEl.title = state.materialTranslations.wishlistTargetTip;
      const wishlistBtnEl = document.getElementById('btnWebToggleWishlist');
      if (wishlistBtnEl && state.materialTranslations?.wishlistToggle) {
        wishlistBtnEl.title = state.materialTranslations.wishlistToggle;
        wishlistBtnEl.setAttribute('aria-label', state.materialTranslations.wishlistToggle);
      }
      document.querySelectorAll('[data-dashboard-key]').forEach(element => {
        const value = state.dashboardTranslations[element.dataset.dashboardKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Missing dashboard translation: ${element.dataset.dashboardKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-dashboard-tooltip-key]').forEach(element => {
        const value = state.dashboardTranslations[element.dataset.dashboardTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      const warning = document.getElementById('languageWarning');
      warning.lang = state.sectionLanguage;
      warning.textContent = payload.languageSettings.partialWarning;
      warning.hidden = !payload.languageSettings.partialWarning;
      document.querySelectorAll('nav.tabs button[data-nav-key]').forEach(button => {
        const text = payload.navigationTranslations[button.dataset.navKey];
        if (!text || !text.label || !text.accessibleName || !text.tooltip) {
          console.error(`Missing navigation translation: ${button.dataset.navKey}`);
          return;
        }
        button.querySelector('.nav-label').textContent = text.label;
        button.lang = state.sectionLanguage;
        button.title = text.tooltip;
        button.setAttribute('aria-label', text.accessibleName);
      });
      updateSectionTabs();
      refreshWebLayoutLocalization();
    }
  }
  if (!state.sectionLanguage || !state.dashboardTranslations || !state.operationsTranslations ||
      !state.flightTranslations || !state.coreAlertTranslations || !state.explorationTranslations ||
      !state.materialTranslations || !state.deckTranslations) {
    return;
  }
  applyNavigationMenuPosition(payload.navigationMenuPosition);
  document.body.classList.toggle('hide-nav-labels', payload.hideNavigationMenuText === true);
  renderAlerts(payload);
  const spanshSecEl = document.getElementById('spanshSection');
  if (spanshSecEl) spanshSecEl.hidden = false;
  if (payload.spanshView) renderSpansh(payload.spanshView);
  renderCarrier(payload.carrierView);
  const s = payload.state;
  if (!s) return;
  const langKey = state.sectionLanguage;
  const operations = state.operationsTranslations;
  const view = payload.operationsView;
  if (!view) {
    console.error('Missing operations view payload from server.');
    return;
  }
  const formatOperation = (key, ...args) => formatText(operations[key], ...args);

  const OPTIONAL_THEME_VARS = ['--hud-secondary', '--hud-ok', '--hud-danger', '--hud-bg', '--hud-panel', '--hud-panel-alt', '--hud-text', '--hud-muted'];
  const rootStyle = document.documentElement.style;
  const setOrRemoveThemeVar = (varName, rawHex) => {
    if (isValidCssHexColor(rawHex)) rootStyle.setProperty(varName, rawHex.trim());
    else rootStyle.removeProperty(varName);
  };
  const pal = payload.colorAccessibilityPalette || payload.ColorAccessibilityPalette;
  if (pal) {
    const mode = pal.Mode || pal.mode || 'standard';
    const accent = pal.AccentHex || pal.accentHex;
    const secondary = pal.SecondaryHex || pal.secondaryHex;
    const okHex = pal.OkHex || pal.okHex;
    const dangerHex = pal.DangerHex || pal.dangerHex;
    const bgHex = pal.BgHex || pal.bgHex;
    const panelHex = pal.PanelHex || pal.panelHex;
    const panelAltHex = pal.PanelAltHex || pal.panelAltHex;
    const textHex = pal.TextHex || pal.textHex;
    const mutedHex = pal.MutedHex || pal.mutedHex;
    const palSig = `${mode}|${accent}|${secondary}|${okHex}|${dangerHex}|${bgHex}|${panelHex}|${panelAltHex}|${textHex}|${mutedHex}`;
    if (palSig !== state.lastThemePaletteSig) {
      state.lastThemePaletteSig = palSig;
      document.documentElement.dataset.a11yMode = mode;
      if (isValidCssHexColor(accent)) {
        const clean = accent.trim();
        state.lastThemeAccent = clean;
        rootStyle.setProperty('--hud-accent', clean);
      } else if (isValidCssHexColor(s.ThemeAccentHex)) {
        state.lastThemeAccent = s.ThemeAccentHex.trim();
        rootStyle.setProperty('--hud-accent', state.lastThemeAccent);
      } else {
        rootStyle.removeProperty('--hud-accent');
      }
      setOrRemoveThemeVar('--hud-secondary', secondary);
      setOrRemoveThemeVar('--hud-ok', okHex);
      setOrRemoveThemeVar('--hud-danger', dangerHex);
      setOrRemoveThemeVar('--hud-bg', bgHex);
      setOrRemoveThemeVar('--hud-panel', panelHex);
      setOrRemoveThemeVar('--hud-panel-alt', panelAltHex);
      setOrRemoveThemeVar('--hud-text', textHex);
      setOrRemoveThemeVar('--hud-muted', mutedHex);
    }
  } else {
    const cleanAccent = isValidCssHexColor(s.ThemeAccentHex) ? s.ThemeAccentHex.trim() : '';
    const cleanSecondary = isValidCssHexColor(s.ThemeSecondaryHex) ? s.ThemeSecondaryHex.trim() : '';
    const stdSig = `standard|${cleanAccent}|${cleanSecondary}`;
    if (stdSig !== state.lastThemePaletteSig) {
      state.lastThemePaletteSig = stdSig;
      document.documentElement.dataset.a11yMode = 'standard';
      for (const v of OPTIONAL_THEME_VARS) rootStyle.removeProperty(v);
      if (cleanAccent) {
        state.lastThemeAccent = cleanAccent;
        rootStyle.setProperty('--hud-accent', cleanAccent);
      } else {
        state.lastThemeAccent = '';
        rootStyle.removeProperty('--hud-accent');
      }
      if (cleanSecondary) rootStyle.setProperty('--hud-secondary', cleanSecondary);
    }
  }
  const privacyBtn = document.getElementById('btnWebStreamerPrivacy');
  if (privacyBtn) {
    const sp = payload.streamerPrivacy;
    const isOn = !!(sp && (sp.enabled || sp.Enabled));
    privacyBtn.classList.toggle('privacy-active', isOn);
    privacyBtn.setAttribute('aria-pressed', isOn ? 'true' : 'false');
  }
  const nightBtn = document.getElementById('btnWebNightMode');
  const nm = payload.nightMode;
  const nightOn = !!(nm && (nm.isActiveNow ?? nm.IsActiveNow));
  document.body.classList.toggle('night-red-shift', nightOn);
  const themeMeta = document.getElementById('pwaThemeColor');
  const nextThemeColor = nightOn ? '#D93636' : (state.lastThemeAccent || '#FF7100');
  if (themeMeta && state.lastThemeColorMeta !== nextThemeColor) {
    state.lastThemeColorMeta = nextThemeColor;
    themeMeta.setAttribute('content', nextThemeColor);
  }
  if (nightBtn) {
    nightBtn.classList.toggle('night-active', nightOn);
    nightBtn.setAttribute('aria-pressed', nightOn ? 'true' : 'false');
  }
  syncWebQuickToolsBadge();
  const htBadge = document.getElementById('webHeadTrackingBadge');
  if (htBadge) {
    const ht = payload.headTracking;
    if (ht && (ht.Enabled || ht.enabled || ht.GuiPanelOpen || ht.guiPanelOpen)) {
      const statusTxt = ht.StatusText || ht.statusText || 'HT';
      htBadge.textContent = `👁 ${statusTxt}`;
      htBadge.hidden = false;
    } else {
      htBadge.hidden = true;
    }
  }
  renderWebVisionCards(payload.missionBoardScan || null, payload.pioneerFinds || null);
  renderWebCommsHub(payload.commsHub || null, langKey, operations);
  renderWebSynthesisAdvisor(payload.synthesisAdvisor || null, langKey, operations);
  renderWebNotorietyAndSlfCrew(payload.notorietyTracker || null, payload.slfCrew || null, langKey, operations);
  renderWebCombatPostMortem(payload.combatPostMortem || null, langKey, operations);
  renderWebBuckyballTimer(payload.buckyballTimer || null, langKey, payload.flightTranslations);
  renderWebJumpSandbox(payload.jumpSandbox || null, langKey, payload.flightTranslations);
  renderWebPadSizeGuard(payload.padSizeGuard || null, langKey);
  renderWebQuickFlip(payload.stationQuickFlip || null, langKey, operations);
  renderWebCadetTutor(payload.cadetTutor || null, langKey);
  renderWebCqcTracker(payload.cqcTracker || null, langKey, operations);
  const discOpenBtn = document.getElementById('btnWebOpenDiscoveryCard');
  if (discOpenBtn) discOpenBtn.hidden = !payload.hasLatestDiscoveryCard;
  renderWebUnlockRoadmap(payload.unlockRoadmap || null, langKey, operations);
  renderWebCockpitRadio(payload.radioStatus, payload.radioStations, payload.radioPresets, payload.radioOptions, payload.flightTranslations);
  renderWebAudioMixer(payload.audioMixer, payload.radioStatus, payload.radioStations);

  document.getElementById('onFootStatus').textContent = payload.onFootStatus;
  const telemetry = (value, fractionDigits, multiplier, unit) => value == null
    ? '---' : formatDecimal(value * multiplier, 0, fractionDigits, false) + unit;
  document.getElementById('onFootOxygen').textContent = telemetry(s.Oxygen, 1, 100, '%');
  document.getElementById('onFootHealth').textContent = telemetry(s.Health, 1, 100, '%');
  document.getElementById('onFootTemperature').textContent = telemetry(s.TemperatureKelvin, 2, 1, ' K');
  document.getElementById('onFootGravity').textContent = telemetry(s.Gravity, 2, 1, ' G');
  document.getElementById('onFootWeapon').textContent = s.SelectedWeapon || '---';
  document.getElementById('activeSuit').textContent = s.ActiveSuit || '---';
  document.getElementById('activeSuitLoadout').textContent = s.ActiveSuitLoadout || '---';

  const passengers = s.PassengerManifest || [];
  document.getElementById('passengerStatus').textContent = passengers.length
    ? formatOperation('passengersCount', passengers.length)
    : operations.passengersEmpty;
  const passSig = `${langKey}|${passengers.length}|` + passengers.map((p, i) => `${p.MissionId}:${p.Count}:${view.passengerTypes?.[i]}:${view.passengerExpiries?.[i]}`).join('|');
  renderMemoized('passengerTableBody', passSig, () => {
    renderTableRows('passengerTableBody', passengers, [
      (_, index) => view.passengerTypes[index],
      item => item.Count == null ? '—' : formatCount(item.Count),
      item => item.DestinationSystem,
      item => item.DestinationStation,
      (_, index) => view.passengerExpiries[index],
      item => item.MissionId
    ], operations.passengersEmpty);
  });

  const paxAdvisor = payload.passengerAdvisor;
  const paxCard = document.getElementById('webPassengerAdvisorCard');
  if (paxCard) {
    paxCard.hidden = false;
    if (!paxAdvisor) {
      const sumEl = document.getElementById('webPassengerCabinsSummary');
      if (sumEl) sumEl.textContent = '';
      const riskEl = document.getElementById('webPassengerRiskBanner');
      if (riskEl) { riskEl.hidden = true; riskEl.textContent = ''; }
      renderMemoized('webPassengerStopsBody', `${langKey}|empty`, () => {
        renderTableRows('webPassengerStopsBody', [], [], '—');
      });
    } else {
      const paxCabins = paxAdvisor.CabinCount ?? paxAdvisor.cabinCount ?? 0;
      const paxMissions = paxAdvisor.ActivePassengerMissions ?? paxAdvisor.activePassengerMissions ?? 0;
      if (paxCabins === 0 && paxMissions === 0) {
        const sumEl = document.getElementById('webPassengerCabinsSummary');
        if (sumEl) sumEl.textContent = '';
        const riskEl = document.getElementById('webPassengerRiskBanner');
        if (riskEl) { riskEl.hidden = true; riskEl.textContent = ''; }
        renderMemoized('webPassengerStopsBody', `${langKey}|empty`, () => {
          renderTableRows('webPassengerStopsBody', [], [], '—');
        });
      } else {
        const sumEl = document.getElementById('webPassengerCabinsSummary');
        if (sumEl) sumEl.textContent = paxAdvisor.Summary || paxAdvisor.summary || '';
        const riskEl = document.getElementById('webPassengerRiskBanner');
        const riskText = paxAdvisor.RiskBanner || paxAdvisor.riskBanner || '';
        if (riskEl) {
          riskEl.hidden = !riskText;
          riskEl.textContent = riskText;
        }
        const stops = paxAdvisor.GroupedStops || paxAdvisor.groupedStops || [];
        const stopsSig = `${langKey}|${stops.length}|` + stops.map(x => `${x.DestinationSystem || x.destinationSystem}:${x.DestinationStation || x.destinationStation || ''}:${x.PassengerCount ?? x.passengerCount ?? 0}:${x.MissionCount ?? x.missionCount}:${x.TimeRemainingDisplay || x.timeRemainingDisplay}:${x.RiskSummary || x.riskSummary}`).join('|');
        renderMemoized('webPassengerStopsBody', stopsSig, () => {
          renderTableRows('webPassengerStopsBody', stops, [
            x => x.DestinationSystem || x.destinationSystem || '---',
            x => x.DestinationStation || x.destinationStation || '---',
            x => x.StopsCountDisplay || x.stopsCountDisplay || `${x.MissionCount ?? x.missionCount ?? 0} / ${x.PassengerCount ?? x.passengerCount ?? 0} pax`,
            x => x.TimeRemainingDisplay || x.timeRemainingDisplay || '—',
            x => x.RiskSummary || x.riskSummary || 'Standard'
          ], operations.passengersEmpty);
        });
      }
    }
  }

  const backpack = s.BackpackInventory || [];
  document.getElementById('backpackStatus').textContent = backpack.length
    ? formatOperation('backpackCount', backpack.length)
    : operations.backpackWaiting;
  state.lastUnifiedOnFoot = Array.isArray(payload.unifiedOnFoot) ? payload.unifiedOnFoot : [];

  renderMarket(payload);

  document.getElementById('outfittingStatus').textContent = view.outfittingStatus;
  const outfitItems = s.Outfitting?.Items || [];
  const outfitSig = `${langKey}|${s.Outfitting?.Timestamp || ''}|${s.Outfitting?.StationName || ''}|${outfitItems.length}|${operations.outfittingEmpty}`;
  renderMemoized('outfittingTableBody', outfitSig, () => {
    renderTableRows('outfittingTableBody', outfitItems, [
      item => item.Id,
      item => item.DisplayName,
      item => `${formatCount(item.BuyPrice)} CR`
    ], operations.outfittingEmpty);
  });

  const outComp = payload.outfittingCompare;
  if (outComp) {
    const matches = Array.isArray(outComp.StationMatches) ? outComp.StationMatches : (Array.isArray(outComp.stationMatches) ? outComp.stationMatches : []);
    const targetName = outComp.TargetBuildName || outComp.targetBuildName || '';
    const targetCount = outComp.TargetModuleCount ?? outComp.targetModuleCount ?? 0;
    const missingCount = outComp.MissingTargetCount ?? outComp.missingTargetCount ?? 0;
    const compSummaryEl = document.getElementById('webOutfittingCompareSummary');
    if (compSummaryEl) {
      compSummaryEl.textContent = targetCount === 0 && matches.length === 0
        ? (operations.outfittingCompareEmpty || '')
        : formatText(operations.outfittingCompareSummary, targetName || 'Live', missingCount, matches.length);
    }
    const compWrap = document.getElementById('webOutfittingMatchesTableWrap');
    if (compWrap) compWrap.hidden = matches.length === 0;
    const compSig = `${langKey}|` + matches.map(m => `${m.MatchKind || m.matchKind}:${m.ItemInternal || m.itemInternal}:${m.DisplayName || m.displayName || ''}:${m.InstalledDisplayName || m.installedDisplayName || ''}:${m.BuyPrice ?? m.buyPrice}:${m.Reason || m.reason || ''}`).join('|');
    renderMemoized('webOutfittingMatchesBody', compSig, () => {
      renderTableRows('webOutfittingMatchesBody', matches, [
        m => m.MatchKind || m.matchKind || '—',
        m => m.DisplayName || m.displayName || '—',
        m => m.InstalledDisplayName || m.installedDisplayName || '—',
        m => m.BuyPriceDisplay || m.buyPriceDisplay || `${formatCount(m.BuyPrice ?? m.buyPrice ?? 0)} CR`,
        m => m.Reason || m.reason || '—'
      ], operations.outfittingCompareEmpty || '');
    });
  } else {
    const compSummaryEl = document.getElementById('webOutfittingCompareSummary');
    if (compSummaryEl) compSummaryEl.textContent = operations.outfittingCompareEmpty || '';
    const compWrap = document.getElementById('webOutfittingMatchesTableWrap');
    if (compWrap) compWrap.hidden = true;
    state.renderSigs.delete('webOutfittingMatchesBody');
  }

  document.getElementById('shipyardStatus').textContent = view.shipyardStatus;
  const shipyardItems = s.Shipyard?.Items || [];
  const shipyardSig = `${langKey}|${s.Shipyard?.Timestamp || ''}|${s.Shipyard?.StationName || ''}|${shipyardItems.length}|${operations.shipyardEmpty}`;
  renderMemoized('shipyardTableBody', shipyardSig, () => {
    renderTableRows('shipyardTableBody', shipyardItems, [
      item => item.DisplayName,
      item => `${formatCount(item.ShipPrice)} CR`
    ], operations.shipyardEmpty);
  });

  renderProfile(payload);

  const colonisation = s.Colonisation || {};
  document.getElementById('colonisationStatus').textContent = view.constructionStatus;
  document.getElementById('colonisationProgress').textContent = view.constructionProgress;
  const ravenSt = document.getElementById('webRavenStatus');
  if (ravenSt) {
    const rc = payload.ravenColonial;
    if (rc && rc.enabled && rc.status) {
      ravenSt.textContent = rc.buildId ? `[${rc.buildId}] ${rc.status}` : rc.status;
      ravenSt.hidden = false;
    } else {
      ravenSt.hidden = true;
    }
  }
  const colResList = colonisation.Resources || [];
  const colSig = `${langKey}|${operations.resourcesEmpty}|` + colResList.map(r => `${r.DisplayName}:${r.RequiredAmount}:${r.ProvidedAmount}:${r.ShipCargoAmount || 0}:${r.CarrierCargoAmount || 0}:${r.Payment}`).join('|');
  renderMemoized('colonisationTableBody', colSig, () => {
    renderTableRows('colonisationTableBody', colResList, [
      item => item.DisplayName,
      item => formatCount(item.RequiredAmount),
      item => formatCount(item.ProvidedAmount),
      item => (item.ShipCargoAmount > 0 || item.CarrierCargoAmount > 0)
        ? `${formatCount(item.ShipCargoAmount || 0)} / ${formatCount(item.CarrierCargoAmount || 0)}`
        : '—',
      item => formatCount(Math.max(0, (item.RequiredAmount || 0) - (item.ProvidedAmount || 0) - (item.ShipCargoAmount || 0) - (item.CarrierCargoAmount || 0))),
      item => `${formatCount(item.Payment)} CR`
    ], operations.resourcesEmpty);
  });

  // Full v0.2.0 Desktop <-> Web parity rendering
  if (payload.appVersion) {
    const nextTitle = `HUDnopy v${payload.appVersion} // MFD WEB HUD`;
    if (state.lastDocTitle !== nextTitle) {
      state.lastDocTitle = nextTitle;
      document.title = nextTitle;
    }
  }
  const padBanner = document.getElementById('webLandingPadBanner');
  if (padBanner) {
    if (payload.landingPad) {
      const lp = payload.landingPad;
      const padSig = `${lp.station || ''}|${lp.guidance || ''}|${lp.bayIndicator || ''}`;
      padBanner.hidden = false;
      renderMemoized('webLandingPadBanner', padSig, () => {
        padBanner.replaceChildren();
        const title = document.createElement('div');
        title.textContent = `🛬 ${(lp.station || 'STARPORT').toUpperCase()} — ${lp.guidance}`;
        const bay = document.createElement('div');
        bay.style.cssText = 'font-family:Consolas,monospace;color:var(--hud-secondary);font-size:0.84rem;margin-top:4px;';
        bay.textContent = lp.bayIndicator || '';
        padBanner.appendChild(title);
        padBanner.appendChild(bay);
      });
    } else {
      state.renderSigs.delete('webLandingPadBanner');
      padBanner.hidden = true;
    }
  }

  // Galaxy Server Status + Last BGS Tick
  const gs = payload.galaxyStatus || {};
  const serverMsg = gs.ServerMessage || '---';
  const bgsTickRaw = gs.LastBgsTickUtc || '';
  const bgsMinuteBucket = bgsTickRaw ? Math.floor(Date.now() / 60000) : 0;
  renderMemoized('webGalaxyStatus', `${langKey}|${serverMsg}|${bgsTickRaw}|${bgsMinuteBucket}`, () => {
    const gsLine = document.getElementById('webGalaxyStatusLine');
    const bgsLine = document.getElementById('webBgsTickInfo');
    let tickShort = '---';
    let tickFull = (state.flightTranslations && state.flightTranslations.bgsTickUnavailable) || '---';
    if (bgsTickRaw) {
      const tickDate = new Date(bgsTickRaw);
      if (!isNaN(tickDate.getTime())) {
        const diffMin = Math.max(0, Math.floor((Date.now() - tickDate.getTime()) / 60000));
        const elapsed = diffMin >= 60 ? `${Math.floor(diffMin / 60)}h ${String(diffMin % 60).padStart(2, '0')}m` : `${diffMin}m`;
        const utcStr = tickDate.toISOString().slice(0, 16).replace('T', ' ');
        const localStr = formatLocalHm(tickDate);
        tickShort = `${localStr} (${elapsed})`;
        tickFull = (state.flightTranslations && state.flightTranslations.bgsTickInfo)
          ? formatText(state.flightTranslations.bgsTickInfo, utcStr, localStr, elapsed)
          : `${utcStr} UTC (${localStr} · ${elapsed})`;
      }
    }
    if (gsLine) {
      gsLine.textContent = (state.flightTranslations && state.flightTranslations.galaxyServerStatus)
        ? formatText(state.flightTranslations.galaxyServerStatus, serverMsg, tickShort)
        : `Elite Servers: ${serverMsg} · BGS Tick: ${tickShort}`;
    }
    if (bgsLine) bgsLine.textContent = tickFull;
  });

  // EDSY / Coriolis ship loadout links
  const loadoutRow = document.getElementById('webLoadoutExportRow');
  if (loadoutRow) {
    const links = payload.loadoutLinks;
    if (links && (links.edsyUrl || links.coriolisUrl)) {
      const edsy = document.getElementById('webEdsyLink');
      const cor = document.getElementById('webCoriolisLink');
      const safeEdsy = safeHttpsUrl(links.edsyUrl);
      const safeCor = safeHttpsUrl(links.coriolisUrl);
      if (edsy) { edsy.href = safeEdsy || '#'; edsy.hidden = !safeEdsy; }
      if (cor) { cor.href = safeCor || '#'; cor.hidden = !safeCor; }
      loadoutRow.hidden = !(safeEdsy || safeCor);
    } else {
      loadoutRow.hidden = true;
    }
  }

  // Carrier countdown, financial runway & cAPI cargo
  const fcCountdown = document.getElementById('webCarrierCountdown');
  if (fcCountdown) {
    const depRaw = s.Carrier && s.Carrier.DepartureTime;
    if (depRaw) {
      const remSec = Math.floor((new Date(depRaw).getTime() - Date.now()) / 1000);
      if (remSec > 0) {
        const m = Math.floor(remSec / 60);
        const sec = remSec % 60;
        fcCountdown.textContent = `⏱ T-${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
        fcCountdown.hidden = false;
      } else {
        fcCountdown.hidden = true;
      }
    } else {
      fcCountdown.hidden = true;
    }
  }
  const fcRunway = document.getElementById('webCarrierUpkeepRunway');
  if (fcRunway) {
    const bal = s.Carrier && s.Carrier.Balance;
    if (bal && bal > 0) {
      const wksBase = Math.floor(bal / 5000000);
      const wksTyp = Math.floor(bal / 15000000);
      const mosTyp = (wksTyp / 4.345).toFixed(1);
      fcRunway.textContent = (state.flightTranslations && state.flightTranslations.carrierUpkeepRunway)
        ? formatText(state.flightTranslations.carrierUpkeepRunway, formatCount(wksBase), formatCount(wksTyp), mosTyp)
        : `~${wksBase} wks (5M/wk) · ~${wksTyp} wks / ${mosTyp} mos (15M/wk)`;
    } else {
      fcRunway.textContent = '';
    }
  }
  const fcCargoSec = document.getElementById('webCarrierCargoSection');
  const unifiedCarrier = Array.isArray(payload.unifiedCarrierInventory) ? payload.unifiedCarrierInventory : [];
  if (fcCargoSec) {
    fcCargoSec.hidden = unifiedCarrier.length === 0;
    if (unifiedCarrier.length > 0) {
      const fcCargoSig = `${langKey}|` + unifiedCarrier.map(c => `${c.Commodity}:${c.StockDisplay}:${c.MarketSummary}:${c.OrderQuantityDisplay}`).join('|');
      renderMemoized('webCarrierCargoTableBody', fcCargoSig, () => {
        renderTableRows('webCarrierCargoTableBody', unifiedCarrier, [
          item => item.Commodity,
          item => item.StockDisplay || '—',
          item => item.MarketSummary || '—',
          item => item.OrderType || '—',
          item => item.OrderQuantityDisplay || '—',
          item => item.OriginSystem || '—',
          item => item.DataSource || 'Cargo'
        ], '');
      });
    } else {
      renderMemoized('webCarrierCargoTableBody', `${langKey}|empty`, () => {
        renderTableRows('webCarrierCargoTableBody', [], [], '—');
      });
    }
  }
  const fcServicesSec = document.getElementById('webCarrierServicesSection');
  const fcServicesText = document.getElementById('webCarrierServicesText');
  const fcServices = Array.isArray(s.CarrierServices) ? s.CarrierServices : [];
  if (fcServicesSec && fcServicesText) {
    fcServicesSec.hidden = fcServices.length === 0;
    if (fcServices.length > 0) fcServicesText.textContent = fcServices.join(' · ');
  }
  // EDSM Discovery Badge + Inara Deep Link
  const edsmCard = document.getElementById('webEdsmDiscoveryCard');
  const edsmBadge = document.getElementById('webEdsmDiscoveryBadge');
  const inaraLink = document.getElementById('webInaraSystemLink');
  if (edsmCard && edsmBadge) {
    const disc = s.EdsmDiscoveryIntel;
    const inaraUrl = payload.inaraSystemUrl || '';
    if (disc && disc.SystemName) {
      edsmBadge.textContent = disc.DiscoveryBadge || '';
      edsmBadge.style.color = disc.IsKnownInEdsm ? 'var(--hud-secondary)' : 'var(--hud-ok)';
    } else {
      edsmBadge.textContent = '';
    }
    const safeInara = safeHttpsUrl(inaraUrl);
    if (inaraLink) {
      inaraLink.href = safeInara || '#';
      inaraLink.hidden = !safeInara;
    }
    edsmCard.hidden = !edsmBadge.textContent && !safeInara;
  }
  const galpediaCard = document.getElementById('webGalpediaCard');
  if (galpediaCard) {
    galpediaCard.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.galpedia);
  }
  renderWebGalpedia(payload);
  // Opt-in visibility for Ardent Market & EDAstro DSSA
  const ardentEnabled = !!(payload.enabledIntegrations && payload.enabledIntegrations.ardentMarketApi);
  const ardentSec = document.getElementById('webArdentMarketSection');
  if (ardentSec) {
    ardentSec.hidden = !ardentEnabled;
  }
  const ardentTabBtn = document.getElementById('tabBtnInvMarketArdent');
  if (ardentTabBtn) {
    ardentTabBtn.hidden = !ardentEnabled;
    if (!ardentEnabled && ardentTabBtn.classList.contains('active')) {
      selectSubTab('inv-market', 'station');
    }
  }
  const dssaBtn = document.getElementById('btnWebNearestDssa');
  if (dssaBtn) {
    dssaBtn.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.edastroDssa);
  }
  // EliteBGS refresh button visibility (merged into unified #webBgsCard)
  const bgsRefreshBtn = document.getElementById('btnWebRefreshEliteBgs');
  const bgsWatchItems = Array.isArray(s.WatchedBgsFactions) ? s.WatchedBgsFactions : [];
  const bgsEnabled = !!(payload.enabledIntegrations && payload.enabledIntegrations.eliteBgsWatchlist);
  if (bgsRefreshBtn) {
    bgsRefreshBtn.hidden = !bgsEnabled && bgsWatchItems.length === 0;
  }
  const factionSearchBox = document.getElementById('webFactionSearchBox');
  if (factionSearchBox) {
    factionSearchBox.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.spanshFactionsDump);
  }
  const savingsBadge = document.getElementById('webAiSavingsBadge');
  if (savingsBadge && payload.aiMetrics) {
    savingsBadge.textContent = formatText(
      state.operationsTranslations?.covasSavingsBadge || '⚡ 0-token: {0} · LLM: {1}',
      payload.aiMetrics.zeroTokenResponses || 0,
      payload.aiMetrics.llmTurns || 0
    );
  }
  const profileBadge = document.getElementById('webAiProfileBadge');
  if (profileBadge) {
    const prof = payload.activeCovasProfile;
    const profEnabled = !!(prof && (prof.enabled ?? prof.Enabled));
    profileBadge.textContent = profEnabled
      ? `🧭 ${String(prof.roleKey ?? prof.RoleKey ?? '').toUpperCase()} (${prof.personality ?? prof.Personality ?? ''}/${prof.voiceDspMode ?? prof.VoiceDspMode ?? ''})`
      : '';
  }
  // Editable system note & surface bookmarks sync
  const noteInput = document.getElementById('webSystemNoteInput');
  if (noteInput && document.activeElement !== noteInput) {
    noteInput.value = s.CurrentSystemNote || '';
  }
  if (Array.isArray(payload.surfaceBookmarks)) {
    renderWebSurfaceBookmarks(payload.surfaceBookmarks);
  }

  // Cargo instant sell value + colonisation cross-reference
  const cargoProfitEl = document.getElementById('webCargoTradeProfit');
  const cargoList = Array.isArray(s.CargoInventory) ? s.CargoInventory : [];
  if (cargoProfitEl) {
    const marketItems = (s.Market && Array.isArray(s.Market.Items)) ? s.Market.Items : [];
    const colRes = (s.Colonisation && Array.isArray(s.Colonisation.Resources)) ? s.Colonisation.Resources : [];
    const hideCredits = !!(payload.streamerPrivacy?.activeForWeb && payload.streamerPrivacy?.hideCredits);
    let cargoProfitSig = `${langKey}|${hideCredits ? 1 : 0}|${s.Market?.Timestamp || ''}|${s.Market?.StationName || ''}|${marketItems.length}|`;
    for (let i = 0; i < cargoList.length; i++) {
      const c = cargoList[i];
      cargoProfitSig += `${c.Name || ''}:${c.DisplayName || ''}:${c.Count || 0};`;
    }
    cargoProfitSig += '|';
    for (let i = 0; i < colRes.length; i++) {
      const r = colRes[i];
      cargoProfitSig += `${r.Name || ''}:${r.DisplayName || ''}:${r.RequiredAmount || 0}:${r.ProvidedAmount || 0};`;
    }
    renderMemoized('webCargoTradeProfit', cargoProfitSig, () => {
      const notes = [];
      if (!hideCredits && cargoList.length > 0 && marketItems.length > 0) {
        const marketByKey = new Map();
        for (let i = 0; i < marketItems.length; i++) {
          const x = marketItems[i];
          const k1 = normalizeCommodityKey(x.Name);
          if (k1 && !marketByKey.has(k1)) marketByKey.set(k1, x);
          const k2 = normalizeCommodityKey(x.DisplayName);
          if (k2 && !marketByKey.has(k2)) marketByKey.set(k2, x);
        }
        let totalSell = 0, totalProfit = 0;
        for (const c of cargoList) {
          const m = marketByKey.get(normalizeCommodityKey(c.Name)) || marketByKey.get(normalizeCommodityKey(c.DisplayName));
          if (m && m.SellPrice > 0) {
            totalSell += m.SellPrice * c.Count;
            if (m.MeanPrice > 0 && m.SellPrice > m.MeanPrice) totalProfit += (m.SellPrice - m.MeanPrice) * c.Count;
          }
        }
        if (totalSell > 0) {
          notes.push((operations && operations.cargoMarketSummary)
            ? formatText(operations.cargoMarketSummary, formatCount(totalSell), formatCount(totalProfit), '')
            : `${formatCount(totalSell)} CR (+${formatCount(totalProfit)} CR)`);
        }
      }
      if (cargoList.length > 0 && colRes.length > 0) {
        const neededColKeys = new Set();
        for (let i = 0; i < colRes.length; i++) {
          const r = colRes[i];
          if (r.RequiredAmount > r.ProvidedAmount) {
            const k1 = normalizeCommodityKey(r.Name);
            if (k1) neededColKeys.add(k1);
            const k2 = normalizeCommodityKey(r.DisplayName);
            if (k2) neededColKeys.add(k2);
          }
        }
        if (neededColKeys.size > 0) {
          const matches = [];
          for (const c of cargoList) {
            if (neededColKeys.has(normalizeCommodityKey(c.Name)) || neededColKeys.has(normalizeCommodityKey(c.DisplayName))) {
              matches.push(`${c.DisplayName || c.Name} (${c.Count} t)`);
            }
          }
          if (matches.length > 0) {
            notes.push((operations && operations.cargoColonisationMatches)
              ? formatText(operations.cargoColonisationMatches, matches.join(', '))
              : `★ ${matches.join(', ')}`);
          }
        }
      }
      cargoProfitEl.textContent = notes.join('  |  ');
      cargoProfitEl.hidden = notes.length === 0;
    });
  }

  // Missions grouped by system + missing cargo warning
  const mGroupEl = document.getElementById('webMissionsGrouped');
  const mWarnEl = document.getElementById('webMissionsCargoWarning');
  if (mGroupEl && mWarnEl) {
    const missions = Array.isArray(s.ActiveMissions) ? s.ActiveMissions : [];
    const hideCredits = !!(payload.streamerPrivacy?.activeForWeb && payload.streamerPrivacy?.hideCredits);
    let missionsSumSig = `${langKey}|${hideCredits ? 1 : 0}|`;
    for (let i = 0; i < missions.length; i++) {
      const m = missions[i];
      missionsSumSig += `${m.DestinationSystem || ''}:${m.Reward || 0}:${m.Commodity || ''}:${m.Count || 0}:${m.PassengerMission === true ? 1 : 0};`;
    }
    missionsSumSig += '|';
    for (let i = 0; i < cargoList.length; i++) {
      const c = cargoList[i];
      missionsSumSig += `${c.Name || ''}:${c.DisplayName || ''}:${c.Count || 0};`;
    }
    renderMemoized('webMissionsSummary', missionsSumSig, () => {
      const bySys = new Map();
      const reqByComm = new Map();
      for (const m of missions) {
        const sysName = typeof m.DestinationSystem === 'string' ? m.DestinationSystem.trim() : '';
        if (sysName) {
          const k = sysName.toLowerCase();
          const prev = bySys.get(k) || { label: sysName, count: 0, cr: 0, tons: 0 };
          prev.count++;
          prev.cr += m.Reward || 0;
          if (m.Commodity && m.Count) prev.tons += m.Count;
          bySys.set(k, prev);
        }
        if (m.Commodity && m.Count > 0 && m.PassengerMission !== true) {
          const ck = m.Commodity.trim().toLowerCase();
          const prev = reqByComm.get(ck) || { name: m.Commodity.trim(), req: 0 };
          prev.req += m.Count;
          reqByComm.set(ck, prev);
        }
      }
      if (bySys.size > 0) {
        const parts = [...bySys.values()].sort((a, b) => b.count - a.count || b.cr - a.cr).slice(0, 5)
          .map(v => {
            const crText = hideCredits
              ? '[HIDDEN]'
              : (v.cr >= 1e6 ? (v.cr / 1e6).toFixed(1) + 'M CR' : formatCount(v.cr) + ' CR');
            return `${v.label} (${v.count} · ${crText}${v.tons > 0 ? ' · ' + v.tons + ' t' : ''})`;
          });
        mGroupEl.textContent = (operations && operations.missionsBySystem)
          ? formatText(operations.missionsBySystem, parts.join('  |  '))
          : parts.join('  |  ');
        mGroupEl.hidden = false;
      } else {
        mGroupEl.hidden = true;
      }
      const missing = [];
      if (reqByComm.size > 0) {
        const cargoCountByKey = new Map();
        for (const c of cargoList) {
          const cnt = c.Count || 0;
          if (!cnt) continue;
          const k1 = normalizeCommodityKey(c.Name);
          if (k1) cargoCountByKey.set(k1, (cargoCountByKey.get(k1) || 0) + cnt);
          const k2 = normalizeCommodityKey(c.DisplayName);
          if (k2 && k2 !== k1) cargoCountByKey.set(k2, (cargoCountByKey.get(k2) || 0) + cnt);
        }
        for (const [, info] of reqByComm) {
          const carried = cargoCountByKey.get(normalizeCommodityKey(info.name)) || 0;
          if (carried < info.req) missing.push(`${info.name} (${carried}/${info.req} t)`);
        }
      }
      if (missing.length > 0) {
        mWarnEl.textContent = (operations && operations.missionsMissingCargo)
          ? formatText(operations.missionsMissingCargo, missing.slice(0, 4).join(', '))
          : `⚠ ${missing.slice(0, 4).join(', ')}`;
        mWarnEl.hidden = false;
      } else {
        mWarnEl.hidden = true;
      }
    });
  }

  // Engineering Wishlist (live + interactive blueprint planner)
  const wishRows = Array.isArray(payload.engineeringWishlist) ? payload.engineeringWishlist : [];
  const bpSel = document.getElementById('webEngineeringBlueprint');
  if (bpSel && Array.isArray(payload.engineeringCatalog)) {
    const bpSig = `${langKey}|` + payload.engineeringCatalog.map(b => `${b.Id || b.id || ''}:${b.DisplayName || b.displayName || ''}`).join('|');
    if (bpSig !== state.renderSigs.get('webEngineeringBlueprint')) {
      state.renderSigs.set('webEngineeringBlueprint', bpSig);
      const prevVal = bpSel.value;
      bpSel.innerHTML = payload.engineeringCatalog.map(b => `<option value="${escapeHtml(b.Id || b.id || '')}">${escapeHtml(b.DisplayName || b.displayName || '')}</option>`).join('');
      if (prevVal && [...bpSel.options].some(o => o.value === prevVal)) bpSel.value = prevVal;
    }
  }
  const wishSig = `${langKey}|` + wishRows.map(r => `${r.MaterialName}:${r.Required}:${r.Owned}:${r.StatusDisplay}`).join('|');
  renderMemoized('webWishlistTableBody', wishSig, () => {
    renderTableRows('webWishlistTableBody', wishRows, [
      r => r.MaterialName,
      r => r.TraderCategory || r.Category,
      r => formatCount(r.Required),
      r => formatCount(r.Owned),
      r => r.StatusDisplay
    ], '');
  });

  // Mining filter sync
  const mTargetsEl = document.getElementById('webMiningTargets');
  if (mTargetsEl && document.activeElement !== mTargetsEl && typeof payload.miningTargets === 'string') {
    mTargetsEl.value = payload.miningTargets;
  }
  const mPctEl = document.getElementById('webMiningMinPercent');
  if (mPctEl && document.activeElement !== mPctEl && typeof payload.miningMinPercent === 'number') {
    mPctEl.value = String(payload.miningMinPercent);
  }
  const mCoresEl = document.getElementById('webMiningTargetCores');
  if (mCoresEl && document.activeElement !== mCoresEl && typeof payload.miningTargetCores === 'string') {
    mCoresEl.value = payload.miningTargetCores;
  }

  // Market colonisation summary
  const mktColEl = document.getElementById('webMarketColonisationSummary');
  if (mktColEl) {
    const mktItems = (s.Market && Array.isArray(s.Market.Items)) ? s.Market.Items : [];
    let colMatches = null;
    let mktColSig = `${langKey}|`;
    for (let i = 0; i < mktItems.length; i++) {
      const m = mktItems[i];
      if ((m.ColonisationNeeded || 0) > 0 && m.Stock > 0) {
        if (!colMatches) colMatches = [];
        colMatches.push(m);
        mktColSig += `${m.DisplayName || ''}:${m.ColonisationNeeded || 0}:${m.Stock || 0};`;
      }
    }
    renderMemoized('webMarketColonisationSummary', mktColSig, () => {
      if (colMatches && colMatches.length > 0) {
        colMatches.sort((a, b) => (b.ColonisationNeeded || 0) - (a.ColonisationNeeded || 0));
        const top = colMatches.slice(0, 6);
        mktColEl.textContent = formatText(state.operationsTranslations.marketColonisationMatch || '★ Colonisation supplies in stock ({0}): {1}', top.length, top.map(m => `${m.DisplayName}: ${formatCount(m.ColonisationNeeded || m.Stock)} t`).join(' · '));
        mktColEl.hidden = false;
      } else {
        mktColEl.hidden = true;
      }
    });
  }

  // Frontier cAPI Stored Ships, Community Goals & Dashboard summary
  const ships = Array.isArray(s.StoredShips) ? s.StoredShips : [];
  const cgs = Array.isArray(s.CommunityGoals) ? s.CommunityGoals : [];
  const storedSec = document.getElementById('webStoredShipsSection');
  if (storedSec) {
    storedSec.hidden = false;
    if (ships.length > 0) {
      const shipsSig = `${langKey}|` + ships.map(x => `${x.ShipType}:${x.ShipName || ''}:${x.StarSystem || ''}:${x.StationName || ''}:${x.ValueDisplay || x.Value}`).join('|');
      renderMemoized('webStoredShipsTableBody', shipsSig, () => {
        renderTableRows('webStoredShipsTableBody', ships, [
          x => x.ShipType,
          x => x.ShipName || '---',
          x => x.StarSystem || '---',
          x => x.StationName || '---',
          x => x.ValueDisplay || `${formatCount(x.Value)} CR`
        ], '');
      });
    } else {
      renderMemoized('webStoredShipsTableBody', `${langKey}|empty`, () => {
        renderTableRows('webStoredShipsTableBody', [], [], '—');
      });
    }
  }
  const storedModsSec = document.getElementById('webStoredModulesSection');
  const storedAnalysis = payload.storedModulesAnalysis;
  const rawStoredMods = Array.isArray(s.StoredModules) ? s.StoredModules : [];
  if (storedModsSec) {
    storedModsSec.hidden = false;
    const totalCount = storedAnalysis ? (storedAnalysis.TotalCount ?? storedAnalysis.totalCount ?? rawStoredMods.length) : rawStoredMods.length;
    if (totalCount > 0 || rawStoredMods.length > 0) {
      renderWebStoredModulesRows(payload);
    } else {
      const modsSum = document.getElementById('webStoredModulesSummary');
      if (modsSum) modsSum.textContent = '';
      renderMemoized('webStoredModulesTableBody', `${langKey}|empty`, () => {
        renderTableRows('webStoredModulesTableBody', [], [], '—');
      });
    }
  }
  const cgSec = document.getElementById('webCommunityGoalsSection');
  if (cgSec) {
    cgSec.hidden = false;
    if (cgs.length > 0) {
      const cap = Number(s.CargoCapacity || 0);
      const cgsSig = `${langKey}|${cap}|` + cgs.map(g => `${g.Title}:${g.StarSystem || ''}:${g.BandAndTierDisplay || ''}:${g.ProgressDisplay || g.CurrentTotal}:${g.RemainingDisplay || ''}:${g.HaulEstimateDisplay || ''}`).join('|');
      renderMemoized('webCommunityGoalsTableBody', cgsSig, () => {
        renderTableRows('webCommunityGoalsTableBody', cgs, [
          g => g.Title,
          g => g.StarSystem || '---',
          g => g.BandAndTierDisplay || '—',
          g => g.ProgressDisplay || formatCount(g.CurrentTotal),
          g => g.RemainingDisplay || g.ExpiryDisplay || '---',
          g => g.HaulEstimateDisplay || (cap > 0 ? `1,000t = ${Math.max(1, Math.ceil(1000 / cap))} trip(s)` : '—')
        ], '');
      });
    } else {
      renderMemoized('webCommunityGoalsTableBody', `${langKey}|empty`, () => {
        renderTableRows('webCommunityGoalsTableBody', [], [], '—');
      });
    }
  }
  const capiCard = document.getElementById('webCapiSummaryCard');
  const capiBody = document.getElementById('webCapiSummary');
  if (capiCard && capiBody) {
    if (ships.length > 0 || cgs.length > 0) {
      const parts = [];
      if (ships.length > 0) parts.push(`Stored Ships: ${ships.length} (${ships.slice(0, 4).map(x => x.ShipType + (x.StarSystem ? ' @ ' + x.StarSystem : '')).join(', ')})`);
      if (cgs.length > 0) parts.push(`Community Goals: ${cgs.map(g => `${g.Title} [${g.StarSystem}]`).join(' · ')}`);
      capiBody.textContent = parts.join('  |  ');
      capiCard.hidden = false;
    } else {
      capiCard.hidden = true;
    }
  }

  renderWebBottomStatusBar(payload);
  renderWebAvionicsVisuals(payload);

  // GalNet News (tab-activity -> galnet)
  const galnetTbody = document.getElementById('webGalnetTableBody');
  const galnetBodyEl = document.getElementById('webGalnetBody');
  const articles = Array.isArray(payload.galnetArticles) ? payload.galnetArticles : [];
  if (articles.length === 0 || state.selectedGalnetIndex >= articles.length) {
    state.selectedGalnetIndex = 0;
  }
  if (galnetTbody) {
    const galnetArticlesSig = `${langKey}|` + articles.map(a => `${a.Date || ''}:${a.Title || ''}:${(a.Body || '').length}`).join('|');
    const fullGalnetSig = `${galnetArticlesSig}|${state.selectedGalnetIndex}`;
    renderMemoized('webGalnetTableBody', fullGalnetSig, () => {
      galnetTbody.replaceChildren();
      if (articles.length === 0) {
        const tr = document.createElement('tr');
        const td = document.createElement('td');
        td.colSpan = 2;
        td.style.color = 'var(--hud-muted)';
        td.textContent = '---';
        tr.appendChild(td);
        galnetTbody.appendChild(tr);
        if (galnetBodyEl) galnetBodyEl.textContent = '';
      } else {
        articles.forEach((art, idx) => {
          const tr = document.createElement('tr');
          tr.style.cursor = 'pointer';
          tr.dataset.body = art.Body || '';
          tr.dataset.title = art.Title || '';
          tr.classList.toggle('current-system', idx === state.selectedGalnetIndex);
          tr.onclick = () => {
            state.selectedGalnetIndex = idx;
            state.renderSigs.set('webGalnetTableBody', `${galnetArticlesSig}|${idx}`);
            galnetTbody.querySelectorAll('tr').forEach((row, rowIdx) => row.classList.toggle('current-system', rowIdx === idx));
            if (galnetBodyEl) galnetBodyEl.textContent = `${art.Title}\n(${art.Date})\n\n${art.Body || ''}`;
          };
          const tdDate = document.createElement('td');
          tdDate.textContent = art.Date || '';
          const tdTitle = document.createElement('td');
          tdTitle.textContent = art.Title || '';
          tr.appendChild(tdDate);
          tr.appendChild(tdTitle);
          galnetTbody.appendChild(tr);
          if (idx === state.selectedGalnetIndex && galnetBodyEl) {
            galnetBodyEl.textContent = `${art.Title}\n(${art.Date})\n\n${art.Body || ''}`;
          }
        });
      }
    });
  }

  const gp = payload.galnetPlayer;
  const gpEl = document.getElementById('webGalnetNowPlaying');
  if (gp && gpEl) gpEl.textContent = gp.SummaryText ?? gp.summaryText ?? 'GalNet voice reader idle.';

  const sb = payload.cockpitSoundboard;
  const sbChk = document.getElementById('webSoundboardToggle');
  if (sb && sbChk) sbChk.checked = !!(sb.Enabled ?? sb.enabled);

  const hasSessionData = s.CommanderName && s.CommanderName !== 'CMDR DESCONOCIDO';
  const text = state.dashboardTranslations;
  const shipName = !hasSessionData && s.ShipName === 'SIN SEÑAL' ? text.noSignal : (s.ShipName || '---');
  const oneDecimal = value => formatDecimal(value, 1, 1, true);
  renderHeaderModules(payload.headerModules);
  document.getElementById('shipTitle').textContent = `${shipName} [${s.ShipIdent || '---'}]`;
  document.getElementById('shipSubHeader').textContent = `${s.ShipType || '---'} // ${text.profile}: ${payload.presetName || 'ED'}`;
  const modeLabel = s.IsGameDetected ? text.online : text.inactive;
  document.getElementById('modeBadge').textContent = modeLabel;
  document.getElementById('simBadge').textContent = modeLabel;
  document.getElementById('dashCommander').textContent = hasSessionData ? s.CommanderName : text.unknownCommander;
  document.getElementById('dashShip').textContent = `${shipName} [${s.ShipIdent || '---'}] · ${s.ShipType || '---'}`;
  document.getElementById('dashSystem').textContent = s.CurrentSystem || '---';
  document.getElementById('dashLocation').textContent = s.DestinationName
    ? `${text.destination}: ${s.DestinationName}`
    : s.StationName
      ? `${text.station}: ${s.StationName}`
      : s.BodyName
        ? `${text.body}: ${s.BodyName}`
        : hasSessionData ? text.deepSpace : '---';
  const waypoints = s.NavRoute || [];
  const currentWaypointIndex = waypoints.findIndex(waypoint => waypoint.IsCurrentSystem);
  const nextWaypoint = currentWaypointIndex >= 0
    ? waypoints[currentWaypointIndex + 1]
    : waypoints.find(waypoint => !waypoint.IsCurrentSystem);
  const remainingJumps = Math.max(0, waypoints.length - 1 - Math.max(0, currentWaypointIndex));
  document.getElementById('dashRoute').textContent = nextWaypoint
    ? `${nextWaypoint.StarSystem} · ${oneDecimal(nextWaypoint.StepDistanceLy)} ${text.lightYears} · ${text.remainingJumps}: ${remainingJumps}`
    : text.noNextJump;
  const recentEvents = view.journalEvents;
  document.getElementById('dashActivity').textContent = recentEvents.length > 0
    ? `${recentEvents[0].Timestamp} · ${recentEvents[0].EventType}: ${recentEvents[0].Summary}`
    : text.waitingEvents;

  document.getElementById('pipSys').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsSys) : '---';
  document.getElementById('pipEng').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsEng) : '---';
  document.getElementById('pipWep').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsWep) : '---';

  const copilotItems = [];
  if (s.JumpTargetSystem) {
    const starNote = s.JumpTargetIsHazardous
      ? state.flightTranslations.copilotJumpHazard
      : s.JumpTargetIsScoopable
        ? state.flightTranslations.copilotJumpScoopable
        : state.flightTranslations.copilotJumpNonScoopable;
    copilotItems.push(formatText(state.flightTranslations.copilotJumpTarget, s.JumpTargetSystem, s.JumpTargetStarClass || '', starNote));
  }
  if (typeof s.ApproachBodyGravityG === 'number' && s.ApproachBodyGravityG >= 1.5) {
    copilotItems.push(formatText(state.flightTranslations.copilotHighGravity, oneDecimal(s.ApproachBodyGravityG)));
  }
  if (s.HasLimpetController) {
    copilotItems.push(s.LimpetCount === 0
      ? state.flightTranslations.copilotNoLimpets
      : formatText(state.flightTranslations.copilotLimpets, s.LimpetCount));
  }
  if (typeof s.FsdHealthPercent === 'number') {
    if (s.FsdHealthPercent < 80)
      copilotItems.push(formatText(state.flightTranslations.copilotFsdWear, Math.round(s.FsdHealthPercent)));
    else if (s.IsFsdSupercharged)
      copilotItems.push(formatText(state.flightTranslations.copilotFsdSupercharged, Math.round(s.FsdHealthPercent)));
  }
  if (s.SupercruiseOverdriveActive) copilotItems.push(state.flightTranslations.copilotScoActive);
  if (!s.Docked && !s.Landed && !s.Supercruise && s.HasStatusTelemetry) {
    const blockers = [];
    if (s.LandingGearDown) blockers.push(state.flightTranslations.gear);
    if (s.CargoScoopDeployed) blockers.push(state.flightTranslations.scoop);
    if (s.HardpointsDeployed) blockers.push(state.flightTranslations.hardpoints);
    if (blockers.length > 0) copilotItems.push(formatText(state.flightTranslations.copilotBlockers, blockers.join(', ')));
  }
  document.getElementById('copilotTacticalStatus').textContent = copilotItems.length > 0
    ? copilotItems.join('  ·  ')
    : state.flightTranslations.copilotNominal;

  const autonomy = payload.shipAutonomy;
  const autonomyEl = document.getElementById('webAutonomySummary');
  if (autonomy && autonomyEl) {
    const autoDisp = autonomy.AutonomyDisplay || autonomy.autonomyDisplay || '---';
    const burnRate = Number(autonomy.BurnRateTonsPerHour ?? autonomy.burnRateTonsPerHour ?? 0).toFixed(2);
    const jumpRange = Number(autonomy.CurrentJumpRangeLy ?? autonomy.currentJumpRangeLy ?? 0).toFixed(1);
    const jumpsLeft = autonomy.MaxJumpsRemaining ?? autonomy.maxJumpsRemaining ?? 0;
    const totalLy = Math.round(Number(autonomy.TotalRangeRemainingLy ?? autonomy.totalRangeRemainingLy ?? 0));
    const activeMw = Number(autonomy.ActivePowerMw ?? autonomy.activePowerMw ?? 0).toFixed(1);
    const thermal = autonomy.ThermalState || autonomy.thermalState || 'Nominal';
    autonomyEl.textContent = formatText(state.flightTranslations.autonomySummaryLine, autoDisp, burnRate, jumpRange, jumpsLeft, totalLy, activeMw, thermal);
  }

  const rebuy = payload.rebuyAudit;
  const rebuyEl = document.getElementById('webRebuyAuditBadge');
  if (rebuy && rebuyEl) {
    const cost = Number(rebuy.RebuyCost ?? rebuy.rebuyCost ?? 0);
    if (cost <= 0) {
      rebuyEl.textContent = state.flightTranslations.rebuyUnknownLine || '';
      rebuyEl.style.color = 'var(--hud-muted)';
    } else {
      const ratio = Number(rebuy.CoverageRatio ?? rebuy.coverageRatio ?? 0).toFixed(1);
      const minMult = rebuy.MinimumSafeMultiplier ?? rebuy.minimumSafeMultiplier ?? 2;
      const riskCredits = Number(rebuy.CargoValueAtRisk ?? rebuy.cargoValueAtRisk ?? 0);
      const riskLevel = rebuy.RiskLevel || rebuy.riskLevel || 'safe';
      rebuyEl.textContent = formatText(state.flightTranslations.rebuyAuditLine, formatCount(cost), ratio, minMult, formatCount(riskCredits));
      rebuyEl.style.color = riskLevel === 'critical' ? 'var(--hud-danger)' : (riskLevel === 'warning' ? 'var(--hud-secondary)' : 'var(--hud-accent)');
    }
  }
  const atRiskEl = document.getElementById('webAtRiskCapitalBanner');
  if (atRiskEl && rebuy) {
    const totalRisk = Number(rebuy.TotalAtRiskCredits ?? rebuy.totalAtRiskCredits ?? 0);
    const highGrav = !!(rebuy.HighGravityRiskWarning ?? rebuy.highGravityRiskWarning);
    if (totalRisk > 0) {
      atRiskEl.textContent = rebuy.AtRiskSummary || rebuy.atRiskSummary || '';
      atRiskEl.hidden = false;
      atRiskEl.style.color = (highGrav || totalRisk >= 50000000) ? 'var(--hud-danger)' : 'var(--hud-secondary)';
    } else {
      atRiskEl.textContent = '';
      atRiskEl.hidden = true;
    }
  }
  renderWebSurvivalAndGcz(payload);
  const shipIntegrity = payload.shipIntegrity;
  const siSummaryEl = document.getElementById('webShipIntegritySummary');
  const siBadgeEl = document.getElementById('webShipIntegrityBadge');
  if (shipIntegrity && siSummaryEl && siBadgeEl) {
    const pct = Number(shipIntegrity.EstimatedIntegrityPercent ?? shipIntegrity.estimatedIntegrityPercent ?? 100);
    const hullRes = Number(shipIntegrity.EffectiveHullResistancePercent ?? shipIntegrity.effectiveHullResistancePercent ?? 100);
    const dockedWarn = !!(shipIntegrity.DockedReminderActive ?? shipIntegrity.dockedReminderActive);
    const needsMaint = !!(shipIntegrity.NeedsAdvancedMaintenance ?? shipIntegrity.needsAdvancedMaintenance);
    const repairedAt = shipIntegrity.LastRepairedDisplay || shipIntegrity.lastRepairedDisplay || '—';
    siSummaryEl.textContent = formatText(
      state.flightTranslations?.shipIntegrityLastRepairFmt || '{0} (Last repair: {1})',
      shipIntegrity.StatusSummary || shipIntegrity.statusSummary || `${pct.toFixed(0)}%`,
      repairedAt
    );
    siBadgeEl.textContent = dockedWarn
      ? (state.flightTranslations.shipIntegrityDockedBadge || '⚠ Repair Ship Integrity in Advanced Maintenance')
      : needsMaint
        ? formatText(state.flightTranslations.shipIntegrityWearBadge || '⚠ Wear {0}% -> Hull {1}%', pct.toFixed(0), hullRes.toFixed(0))
        : formatText(state.flightTranslations.shipIntegrityOkBadge || '✓ {0}% · Hull {1}%', pct.toFixed(0), hullRes.toFixed(0));
    siBadgeEl.style.color = dockedWarn ? 'var(--hud-danger)' : (needsMaint ? 'var(--hud-secondary)' : 'var(--hud-accent)');
    const paintBtn = document.getElementById('btnWebPaintGuard');
    const paintWarn = document.getElementById('webPaintGuardWarning');
    const paintOn = !!(shipIntegrity.ProtectZeroPaintjob ?? shipIntegrity.protectZeroPaintjob);
    const paintDocked = !!(shipIntegrity.PaintGuardDockedWarningActive ?? shipIntegrity.paintGuardDockedWarningActive);
    const paintMsg = shipIntegrity.PaintGuardMessage || shipIntegrity.paintGuardMessage || '';
    if (paintBtn) paintBtn.style.opacity = paintOn ? '1' : '0.72';
    if (paintWarn) {
      paintWarn.textContent = paintMsg;
      paintWarn.hidden = !paintMsg;
      paintWarn.style.color = paintDocked ? 'var(--hud-danger)' : 'var(--hud-ok)';
    }
  }
  renderWebAfkGuardian(payload.afkGuardian || null);
  renderWebFlightChecklist(payload.flightChecklist);

  const targetBox = document.getElementById('webTargetCard');
  const target = s.CurrentTarget;
  if (target && target.Ship) {
    const rankPart = target.PilotRank ? ` [${target.PilotRank}]` : '';
    const pilotPart = target.PilotName ? ` · ${target.PilotName}${rankPart}` : '';
    document.getElementById('webTargetHeader').textContent = `${target.Ship}${pilotPart}`;
    const legal = target.IsWanted ? state.flightTranslations.targetWanted : (target.LegalStatus || state.flightTranslations.targetClean);
    const bountyPart = target.Bounty > 0 ? ` · ${formatText(state.flightTranslations.targetBounty, formatCount(target.Bounty))}` : '';
    const factionPart = target.Faction ? ` · ${target.Faction}` : '';
    const stEl = document.getElementById('webTargetStatus');
    stEl.textContent = `${legal}${bountyPart}${factionPart}`;
    stEl.style.color = target.IsWanted ? 'var(--hud-danger)' : 'var(--hud-text)';
    const shTxt = target.ShieldHealth != null ? `${oneDecimal(target.ShieldHealth)}%` : '—';
    const huTxt = target.HullHealth != null ? `${oneDecimal(target.HullHealth)}%` : '—';
    let vitals = formatText(state.flightTranslations.targetShieldHull, shTxt, huTxt);
    if (target.Subsystem) {
      const subH = target.SubsystemHealth != null ? `${oneDecimal(target.SubsystemHealth)}%` : '—';
      vitals += ` · ${formatText(state.flightTranslations.targetSubsystem, target.Subsystem, subH)}`;
    }
    document.getElementById('webTargetVitals').textContent = vitals;
    const badgeEl = document.getElementById('webTargetTacticalBadge');
    if (badgeEl) {
      const badges = [];
      if (target.IsMassacreTarget) badges.push('🎯 MASSACRE');
      const lk = payload.tacticalEncounters?.activeLookup;
      if (lk) {
        if (lk.WatchlistTag || lk.watchlistTag) badges.push(`🏷 ${String(lk.WatchlistTag || lk.watchlistTag).toUpperCase()}`);
        const inter = lk.InterdictionsByPilot ?? lk.interdictionsByPilot ?? 0;
        if (inter > 0) badges.push(`⚠ INTERDICTOR ×${inter}`);
        const seen = lk.TimesSeen ?? lk.timesSeen ?? 0;
        if (seen > 1) badges.push(`👁 ×${seen}`);
      }
      badgeEl.textContent = badges.join('  ·  ');
      badgeEl.hidden = badges.length === 0;
    }
    targetBox.hidden = false;
    setSubTabBadge('flight-resources', 'tactical', 1, { isAlert: !!target.IsWanted });
  } else {
    targetBox.hidden = true;
    setSubTabBadge('flight-resources', 'tactical', 0);
  }

  const vehicleBox = document.getElementById('vehicleTelemetryBox');
  if (s.InSRV || s.InFighter) {
    const vParts = [];
    if (s.InSRV) {
      vParts.push(state.flightTranslations.vehicleSrv);
      vParts.push(`${state.flightTranslations.srvHandbrake}: ${s.SrvHandbrake ? state.flightTranslations.active : state.flightTranslations.inactive}`);
      vParts.push(`${state.flightTranslations.srvDriveAssist}: ${s.SrvDriveAssist ? state.flightTranslations.active : state.flightTranslations.inactive}`);
      vParts.push(`${state.flightTranslations.srvTurret}: ${s.SrvUsingTurretView ? state.flightTranslations.active : (s.SrvTurretRetracted ? state.flightTranslations.srvRetracted : state.flightTranslations.inactive)}`);
      if (s.SrvHighBeam) vParts.push(state.flightTranslations.srvHighBeam);
    }
    if (s.InFighter) vParts.push(state.flightTranslations.vehicleFighter);
    document.getElementById('vehicleStatusText').textContent = vParts.join('  ·  ');
    vehicleBox.hidden = false;
  } else {
    vehicleBox.hidden = true;
  }

  const shipModules = s.ShipModules || [];
  const modsSig = `${langKey}|${state.flightTranslations.modulesWaiting}|` + shipModules.map(m => `${m.Slot}:${m.DisplayName}:${m.On ? 1 : 0}:${m.Priority || 0}:${m.PowerDrawMw || 0}:${m.HealthDisplay}:${m.PriorityDisplay}:${m.PowerDisplay}:${m.AmmoDisplay}:${m.Engineering || ''}`).join('|');
  renderMemoized('shipModulesTableBody', modsSig, () => {
    let totalPower = 0;
    const prioPower = [0, 0, 0, 0, 0, 0];
    const ammoList = [];
    for (const m of shipModules) {
      if (m.On && m.PowerDrawMw > 0) {
        totalPower += m.PowerDrawMw;
        if (m.Priority >= 1 && m.Priority <= 5) prioPower[m.Priority] += m.PowerDrawMw;
      }
      if (ammoList.length < 8 && (m.AmmoInClip != null || m.AmmoInHopper != null)) {
        ammoList.push(`${m.DisplayName}: ${m.AmmoDisplay}`);
      }
    }
    const byPrio = [];
    for (let p = 1; p <= 5; p++) {
      if (prioPower[p] > 0) {
        byPrio.push(`P${p}: ${prioPower[p].toFixed(2)} MW (${totalPower > 0 ? Math.round(prioPower[p] / totalPower * 100) : 0}%)`);
      }
    }
    document.getElementById('modulesPowerSummary').textContent = shipModules.length === 0
      ? state.flightTranslations.modulesWaiting
      : (byPrio.length > 0
        ? formatText(state.flightTranslations.modulesPowerSummary, totalPower.toFixed(2), byPrio.join(' · '))
        : formatText(state.flightTranslations.modulesCount, shipModules.length));
    document.getElementById('modulesAmmoSummary').textContent = ammoList.length > 0
      ? formatText(state.flightTranslations.modulesAmmoSummary, ammoList.join(' · '))
      : '';
    renderTableRows('shipModulesTableBody', shipModules, [
      m => m.Slot, m => m.DisplayName, m => m.HealthDisplay, m => m.PriorityDisplay, m => m.PowerDisplay, m => m.AmmoDisplay, m => m.Engineering || '—'
    ], state.flightTranslations.modulesWaiting);
  });

  const shipLocker = s.ShipLockerInventory || [];
  document.getElementById('shipLockerStatus').textContent = shipLocker.length === 0
    ? operations.shipLockerWaiting
    : formatOperation('shipLockerCount', shipLocker.length);
  renderWebShipLockerFilter();

  const engineers = s.Engineers || [];
  document.getElementById('engineersStatus').textContent = engineers.length === 0
    ? operations.engineersWaiting
    : formatOperation('engineersCount', engineers.length);
  const engSig = `${langKey}|${operations.engineersWaiting}|` + engineers.map(e => `${e.Name}:${e.Progress || ''}:${e.RankDisplay || ''}`).join('|');
  renderMemoized('engineersTableBody', engSig, () => {
    renderTableRows('engineersTableBody', engineers, [
      e => e.Name, e => e.Progress || '—', e => e.RankDisplay || '—'
    ], operations.engineersWaiting);
  });

  const asteroid = s.LastProspectedAsteroid;
  document.getElementById('webProspectorSummary').textContent = asteroid
    ? `${asteroid.Timestamp} · ${asteroid.SummaryDisplay} (${oneDecimal(asteroid.Remaining)}%)`
    : operations.prospectorWaiting;
  const verdEl = document.getElementById('webProspectorVerdict');
  if (verdEl) {
    const ev = payload.prospectorEval;
    if (s.LastProspectedAsteroid && ev) {
      const code = ev.VerdictCode || ev.verdictCode || 'SKIP';
      const core = ev.MatchedCore || ev.matchedCore;
      const mats = ev.MaterialMatches || ev.materialMatches || [];
      verdEl.textContent = code === 'CORE'
        ? `★ CORE: ${core}`
        : code === 'JACKPOT'
          ? `★ ${mats.map(m => `${m.DisplayName || m.displayName} ${Number(m.Proportion ?? m.proportion ?? 0).toFixed(1)}% >= ${m.Threshold ?? m.threshold}%`).join(' · ')}`
          : code;
      verdEl.style.color = (ev.IsJackpot || ev.isJackpot) ? 'var(--hud-accent)' : ((ev.IsDepleted || ev.isDepleted) ? 'var(--hud-danger)' : 'var(--hud-muted)');
      verdEl.hidden = false;
    } else {
      verdEl.hidden = true;
    }
  }
  const mining = s.MiningSession || {};
  const nonLimpet = Math.max(0, (s.CargoUsed || 0) - (s.LimpetCount || 0));
  const fillPct = s.CargoCapacity > 0 ? Math.min(100, Math.round(nonLimpet * 100 / s.CargoCapacity)) : 0;
  document.getElementById('webMiningSessionStats').textContent = formatText(
    operations.miningSessionSummary,
    mining.TotalRefinedTons || 0, oneDecimal(mining.TonsPerHour || 0), mining.AsteroidsProspected || 0, fillPct
  );
  const refinedRows = mining.RefinedByMineral || [];
  const miningSig = `${langKey}|${operations.prospectorWaiting}|` + refinedRows.map(m => `${m.Mineral}:${m.Tons}`).join('|');
  renderMemoized('miningRefinedTableBody', miningSig, () => {
    renderTableRows('miningRefinedTableBody', refinedRows, [
      m => m.Mineral, m => formatCount(m.Tons)
    ], operations.prospectorWaiting);
  });

  const respawnSnap = payload.asteroidRespawns;
  const respawnSummaryEl = document.getElementById('webAsteroidRespawnSummary');
  const respawnBodyEl = document.getElementById('webAsteroidRespawnsTableBody');
  if (respawnSummaryEl && respawnBodyEl && respawnSnap) {
    const respEntries = respawnSnap.Entries || respawnSnap.entries || [];
    const respSum = respawnSnap.Summary || respawnSnap.summary || '';
    respawnSummaryEl.textContent = respSum;
    const respSig = `${langKey}|${respSum}|` + respEntries.map(e => `${e.Id || e.id}:${e.StatusBadge || e.statusBadge}:${e.RingOrBodyName || e.ringOrBodyName}:${e.HotspotMineral || e.hotspotMineral}`).join('|');
    renderMemoized('webAsteroidRespawnsTableBody', respSig, () => {
      respawnBodyEl.replaceChildren();
      if (respEntries.length === 0) {
        const row = document.createElement('tr');
        const cell = document.createElement('td');
        cell.colSpan = 6;
        cell.textContent = respSum || operations.asteroidRespawnEmpty || 'No asteroid respawn timers tracked.';
        row.append(cell);
        respawnBodyEl.append(row);
        return;
      }
      respEntries.forEach(entry => {
        const row = document.createElement('tr');
        const id = entry.Id || entry.id || '';
        const isReady = !!(entry.IsReady ?? entry.isReady);
        [
          entry.ModeBadge || entry.modeBadge || '',
          entry.RingOrBodyName || entry.ringOrBodyName || '',
          entry.HotspotMineral || entry.hotspotMineral || '',
          entry.StatusBadge || entry.statusBadge || '',
          entry.ReadyUtcDisplay || entry.readyUtcDisplay || ''
        ].forEach((val, idx) => {
          const td = document.createElement('td');
          td.textContent = val;
          if (idx === 3) {
            td.style.fontWeight = '700';
            td.style.color = isReady ? 'var(--hud-ok)' : 'var(--hud-secondary)';
          }
          row.append(td);
        });
        const actTd = document.createElement('td');
        const delBtn = document.createElement('button');
        delBtn.type = 'button';
        delBtn.className = 'deck-button';
        delBtn.style.minHeight = '38px';
        delBtn.style.padding = '0 10px';
        delBtn.dataset.action = 'delete-asteroid-respawn';
        delBtn.dataset.respawnId = id;
        delBtn.textContent = operations.asteroidRespawnDeleteBtn || '🗑';
        actTd.append(delBtn);
        row.append(actTd);
        respawnBodyEl.append(row);
      });
    });
  }

  const combat = s.CombatSession || {};
  document.getElementById('webCombatSessionStats').textContent = formatText(
    operations.combatSessionSummary,
    formatCount(combat.TotalKills || 0), formatCount(combat.PendingCredits || 0), formatCount(combat.CreditsPerHour || 0)
  );
  const combatFactions = combat.ByFaction || [];
  const combatFacSig = `${langKey}|${operations.massacreEmpty}|` + combatFactions.map(f => `${f.Faction}:${f.Kills}:${f.PendingCredits}`).join('|');
  renderMemoized('combatFactionsTableBody', combatFacSig, () => {
    renderTableRows('combatFactionsTableBody', combatFactions, [
      f => f.Faction, f => formatCount(f.Kills), f => `${formatCount(f.PendingCredits)} CR`
    ], operations.massacreEmpty);
  });
  const stacks = s.MassacreStacks || [];
  if (stacks.length === 0) {
    document.getElementById('webMassacreSummary').textContent = operations.massacreEmpty;
  } else {
    const totalM = stacks.reduce((a, m) => a + (m.MissionCount || 0), 0);
    const byTarget = {};
    stacks.forEach(m => {
      const k = (m.TargetFaction || '').toLowerCase();
      byTarget[k] = Math.max(byTarget[k] || 0, m.RequiredKills || 0);
    });
    const effKills = Object.values(byTarget).reduce((a, b) => a + b, 0);
    const totalR = stacks.reduce((a, m) => a + (m.TotalReward || 0), 0);
    document.getElementById('webMassacreSummary').textContent = formatText(
      operations.massacreSummary,
      formatCount(totalM), formatCount(effKills), formatCount(totalR)
    );
  }
  const stacksSig = `${langKey}|${operations.massacreEmpty}|` + stacks.map(m => `${m.IssuingFaction}:${m.TargetFaction}:${m.MissionCount}:${m.RequiredKills}:${m.TotalReward}`).join('|');
  renderMemoized('massacreStacksTableBody', stacksSig, () => {
    renderTableRows('massacreStacksTableBody', stacks, [
      m => m.IssuingFaction, m => m.TargetFaction, m => formatCount(m.MissionCount), m => formatCount(m.RequiredKills), m => `${formatCount(m.TotalReward)} CR`
    ], operations.massacreEmpty);
  });

  const encRecent = payload.tacticalEncounters?.recent || [];
  const encSig = `${langKey}|` + encRecent.map(e => `${e.PilotName}:${e.LastShip}:${e.TimesSeen}:${e.WatchlistTag}:${e.WatchlistNotes}`).join('|');
  renderMemoized('webTacticalEncountersBody', encSig, () => {
    renderTableRows('webTacticalEncountersBody', encRecent, [
      e => e.PilotName || '',
      e => e.LastShip || '—',
      e => formatCount(e.TimesSeen || 0),
      e => e.WatchlistTag || '—',
      e => e.WatchlistNotes || '—'
    ], '');
  });

  const ax = payload.antiXeno;
  if (ax) {
    const axCue = ax.ActiveAlertCue ?? ax.activeAlertCue ?? '';
    const axBanner = document.getElementById('webAxAlertBanner');
    if (axBanner) {
      axBanner.textContent = axCue;
      axBanner.hidden = !axCue;
    }
    const axSum = document.getElementById('webAxSummary');
    if (axSum) {
      axSum.textContent = ax.SummaryText ?? ax.summaryText ?? 'AX Standing By · 0 kills · 0 Cr';
      axSum.style.color = (ax.CausticActive || ax.causticActive || ax.ShutdownFieldWarning || ax.shutdownFieldWarning)
        ? 'var(--hud-danger)'
        : 'var(--hud-secondary)';
    }
    const axRows = Array.isArray(ax.Breakdown ?? ax.breakdown) ? (ax.Breakdown ?? ax.breakdown) : [];
    const axBody = document.getElementById('webAxKillsBody');
    const axScroll = axBody?.closest('.table-scroll');
    if (axScroll) axScroll.hidden = axRows.length === 0;
    const axSig = `${langKey}|` + axRows.map(r => `${r.Variant || r.variant}:${r.Kills ?? r.kills}:${r.Credits ?? r.credits}`).join('|');
    renderMemoized('webAxKillsBody', axSig, () => {
      renderTableRows('webAxKillsBody', axRows, [
        r => r.Variant ?? r.variant ?? '—',
        r => formatCount(r.Kills ?? r.kills ?? 0),
        r => r.CreditsDisplay ?? r.creditsDisplay ?? '0 Cr'
      ], '');
    });
  }

  // Update live combat sub-tab badges
  setSubTabBadge('combat', 'factions', combatFactions.length + stacks.length);
  const hasHostileWatch = encRecent.some(e => {
    const t = String(e.WatchlistTag || e.watchlistTag || '').toLowerCase();
    return t === 'hostile' || t === 'ganker';
  });
  setSubTabBadge('combat', 'watchlist', encRecent.length, { isAlert: hasHostileWatch });
  const axAlert = !!(ax && (ax.CausticActive || ax.causticActive || ax.ShutdownFieldWarning || ax.shutdownFieldWarning || ax.ActiveAlertCue || ax.activeAlertCue));
  const axCount = ax && Array.isArray(ax.Breakdown ?? ax.breakdown) ? (ax.Breakdown ?? ax.breakdown).length : 0;
  const gczActive = !!(payload.groundCz && (payload.groundCz.Active ?? payload.groundCz.active));
  setSubTabBadge('combat', 'ax-gcz', axCount + (gczActive ? 1 : 0), { isAlert: axAlert, customText: axAlert ? '!' : '' });
  const crewRows = payload.slfCrew ? (payload.slfCrew.CrewMembers || payload.slfCrew.crewMembers || []) : [];
  const crewWarn = !!(payload.slfCrew && (payload.slfCrew.WarningBanner || payload.slfCrew.warningBanner));
  const notorietyLevel = Number(payload.notoriety?.NotorietyLevel ?? payload.notoriety?.notorietyLevel ?? 0) || 0;
  const afkEnabled = !!(payload.afkGuardian && (payload.afkGuardian.Enabled ?? payload.afkGuardian.enabled));
  const afkAlarm = !!(payload.afkGuardian && (payload.afkGuardian.AlarmActive ?? payload.afkGuardian.alarmActive));
  const slfSecAlert = crewWarn || afkAlarm || notorietyLevel > 0;
  setSubTabBadge('combat', 'slf-security', crewRows.length + notorietyLevel + (afkEnabled ? 1 : 0), { isAlert: slfSecAlert, customText: afkAlarm ? '!' : '' });
  const pmLatest = payload.combatPostMortem ? (payload.combatPostMortem.LatestReport || payload.combatPostMortem.latestReport || null) : null;
  const pmCount = pmLatest && Array.isArray(pmLatest.Timeline || pmLatest.timeline) ? (pmLatest.Timeline || pmLatest.timeline).length : 0;
  const cqcRows = payload.cqcTracker ? (payload.cqcTracker.RecentMatches || payload.cqcTracker.recentMatches || []) : [];
  setSubTabBadge('combat', 'postmortem-cqc', pmCount + cqcRows.length, { isAlert: !!pmLatest });

  const sess = s.SessionStats || {};
  const netSign = (sess.NetCredits || 0) >= 0 ? '+' : '';
  const dashT = payload.dashboardTranslations || {};
  if (dashT.sessionStatsSummary) {
    document.getElementById('webSessionStatsSummary').textContent = formatText(
      dashT.sessionStatsSummary,
      `${netSign}${formatCount(sess.NetCredits || 0)}`,
      formatCount(sess.CreditsPerHour || 0),
      formatCount(sess.SystemsVisited || 0),
      oneDecimal(sess.TotalDistanceLy || 0),
      formatCount(sess.BodiesScanned || 0),
      formatCount(sess.OrganicsAnalysed || 0),
      formatCount(sess.MissionsCompleted || 0)
    );
  }

  const ledger = payload.sessionLedger;
  if (ledger) {
    const compEl = document.getElementById('webSessionLedgerComparison');
    if (compEl) {
      const avg = ledger.HistoricalAvgCreditsPerHour ?? ledger.historicalAvgCreditsPerHour ?? 0;
      const delta = ledger.DeltaVsAveragePercent ?? ledger.deltaVsAveragePercent;
      const histCount = (ledger.RecentSessions || ledger.recentSessions || []).length;
      const opsT = state.operationsTranslations || {};
      const deltaStr = typeof delta === 'number'
        ? formatText(opsT.sessionLedgerAvgDeltaFmt || ' ({0}% vs avg {1} CR/h)', `${delta >= 0 ? '+' : ''}${delta.toFixed(1)}`, formatCount(avg))
        : '';
      const archStr = formatText(opsT.sessionLedgerArchivedFmt || '{0} archived', histCount);
      compEl.textContent = `${formatCount(ledger.TotalNetCredits ?? ledger.totalNetCredits ?? 0)} CR · ${formatCount(ledger.TotalCreditsPerHour ?? ledger.totalCreditsPerHour ?? 0)} CR/h${deltaStr} · ${archStr}`;
    }
    const rareEl = document.getElementById('webSessionLedgerRareMats');
    if (rareEl) {
      const opsT = state.operationsTranslations || {};
      const rareCount = ledger.RareMaterialsCollected ?? ledger.rareMaterialsCollected ?? 0;
      const rareTop = ledger.TopRareMaterials || ledger.topRareMaterials || [];
      rareEl.textContent = formatText(opsT.sessionLedgerRareMatsFmt || '★ G4/G5 Rare: {0} ({1})', rareCount, rareTop.join(', '));
      rareEl.hidden = rareCount <= 0 && rareTop.length === 0;
    }
    const acts = ledger.Activities || ledger.activities || [];
    const ledgerSig = `${langKey}|` + acts.map(a => `${a.ActivityKey}:${a.NetCredits}:${a.CreditsPerHour}:${a.EventCount}`).join('|');
    renderMemoized('webSessionLedgerTableBody', ledgerSig, () => {
      renderTableRows('webSessionLedgerTableBody', acts, [
        a => a.ActivityLabel || a.activityLabel || '',
        a => a.NetCreditsDisplay || a.netCreditsDisplay || '0 CR',
        a => a.CreditsPerHourDisplay || a.creditsPerHourDisplay || '0 CR/h',
        a => formatCount(a.EventCount ?? a.eventCount ?? 0)
      ], '');
    });
  }

  const pwCard = document.getElementById('webPluginWidgetsCard');
  const pwHost = document.getElementById('webPluginWidgetsHost');
  if (pwCard && pwHost) {
    const pWidgets = payload.pluginWidgets || [];
    const pwSig = `${langKey}|` + pWidgets.map(w => `${w.PluginId || w.pluginId}:${w.Title || w.title}:${w.Body || w.body}`).join('|');
    if (pWidgets.length === 0) {
      state.renderSigs.delete('webPluginWidgetsHost');
      pwCard.hidden = true;
      pwHost.replaceChildren();
    } else {
      pwCard.hidden = false;
      renderMemoized('webPluginWidgetsHost', pwSig, () => {
        const nodes = pWidgets.map(w => {
          const box = document.createElement('div');
          box.style.cssText = 'padding:6px 10px;border:1px solid var(--hud-border);background:var(--hud-panel-alt);';
          const ttl = document.createElement('div');
          ttl.style.cssText = 'color:var(--hud-secondary);font-weight:700;font-size:0.8rem;';
          ttl.textContent = w.Title || w.title || '';
          const bdy = document.createElement('div');
          bdy.style.cssText = 'color:var(--hud-text);font-size:0.84rem;';
          bdy.textContent = w.Body || w.body || '';
          box.append(ttl, bdy);
          return box;
        });
        pwHost.replaceChildren(...nodes);
      });
    }
  }

  const rec = payload.flightRecorder;
  if (rec) {
    const recBtn = document.getElementById('btnWebRecorderToggle');
    if (recBtn) recBtn.textContent = (rec.IsRecording || rec.isRecording) ? '⏹ Stop Rec' : '⏺ Rec';
    const recTxt = document.getElementById('webRecorderStatusText');
    if (recTxt) recTxt.textContent = rec.StatusText || rec.statusText || 'Idle';
    const spdEl = document.getElementById('webReplaySpeedSelect');
    const spdVal = String(Math.round(rec.SpeedMultiplier ?? rec.speedMultiplier ?? 1));
    if (spdEl && document.activeElement !== spdEl && ['1', '2', '5'].includes(spdVal)) {
      spdEl.value = spdVal;
    }
  }

  document.getElementById('webPowerplaySummary').textContent = s.PowerplaySummary
    ? formatText(state.flightTranslations.bgsPowerplay, s.PowerplaySummary)
    : state.flightTranslations.bgsNoPowerplay;
  const unifiedFactions = Array.isArray(payload.unifiedFactions) ? payload.unifiedFactions : (s.SystemFactions || []);
  const bgsSig = `${langKey}|${s.CurrentSystem || ''}|${state.flightTranslations.bgsNoPowerplay}|` + unifiedFactions.map(f => `${f.DisplayName || f.Name}:${f.InfluenceDisplay}:${f.FactionState}:${f.ReputationDisplay}:${f.DataSource}`).join('|');
  renderMemoized('webSystemFactionsTableBody', bgsSig, () => {
    renderTableRows('webSystemFactionsTableBody', unifiedFactions, [
      f => f.DisplayName || f.Name,
      f => f.InfluenceDisplay,
      f => f.FactionState || '—',
      f => f.SystemName || s.CurrentSystem || '—',
      f => f.Government || '—',
      f => f.ReputationDisplay || '—',
      f => f.ActiveStates || '—',
      f => f.PendingStates || '—',
      f => f.DataSource || 'Journal'
    ], state.flightTranslations.bgsNoPowerplay);
  });

  // BGS Watchlist & Post-Tick Deltas
  const bgsDeltaBox = document.getElementById('webBgsDeltasBox');
  const bgsDeltaPayload = payload.bgsWatchlistDeltas || {};
  const bgsDeltaItems = Array.isArray(bgsDeltaPayload.items) ? bgsDeltaPayload.items : [];
  const bgsDeltaChanges = Array.isArray(bgsDeltaPayload.recentChanges) ? bgsDeltaPayload.recentChanges : [];
  const showBgsDeltas = bgsEnabled || bgsDeltaItems.length > 0 || bgsDeltaChanges.length > 0;
  if (bgsDeltaBox) bgsDeltaBox.hidden = !showBgsDeltas;
  if (!showBgsDeltas) {
    renderMemoized('webBgsDeltasTableBody', `${langKey}|empty`, () => {
      renderTableRows('webBgsDeltasTableBody', [], [], '—');
    });
  }
  if (showBgsDeltas) {
    const changesEl = document.getElementById('webBgsRecentChanges');
    if (changesEl) {
      if (bgsDeltaChanges.length === 0) {
        changesEl.textContent = state.flightTranslations.bgsWatchNoChanges || '';
      } else {
        const latest = bgsDeltaChanges[0];
        const deltaStr = Number(latest.DeltaPercent || 0) > 0 ? `+${Number(latest.DeltaPercent).toFixed(1)}%` : `${Number(latest.DeltaPercent || 0).toFixed(1)}%`;
        changesEl.textContent = formatText(state.flightTranslations.bgsWatchLatestChange, latest.FactionName || '', latest.SystemName || '', deltaStr, latest.CurrentState || 'None');
      }
    }
    const deltaSig = `${langKey}|` + bgsDeltaItems.map(i => `${i.FactionName}:${i.SystemName}:${i.InfluenceDisplay}:${i.InfluenceDeltaDisplay}:${i.StateTransitionDisplay}`).join('|');
    renderMemoized('webBgsDeltasTableBody', deltaSig, () => {
      renderTableRows('webBgsDeltasTableBody', bgsDeltaItems, [
        i => i.FactionName || '—',
        i => i.SystemName || '—',
        i => i.InfluenceDisplay || '—',
        i => i.InfluenceDeltaDisplay || '—',
        i => i.StateTransitionDisplay || i.State || '—'
      ], state.flightTranslations.bgsWatchNoChanges);
    });
  }

  // Powerplay 2.0 Tactical
  const pp = payload.powerplayTactical;
  if (pp) {
    const ppPower = pp.PledgedPower || pp.pledgedPower || '';
    const ppRank = pp.Rank ?? pp.rank ?? 0;
    const ppTotal = pp.TotalMerits ?? pp.totalMerits ?? 0;
    const ppNext = pp.NextRankMerits ?? pp.nextRankMerits ?? 2000;
    const ppPct = pp.RankProgressPercent ?? pp.rankProgressPercent ?? 0;
    const ppSession = pp.SessionMerits ?? pp.sessionMerits ?? 0;
    const ppPerHr = pp.MeritsPerHour ?? pp.meritsPerHour ?? 0;
    const ppWeekly = pp.WeeklyCycleMerits ?? pp.weeklyCycleMerits ?? 0;
    const ppToNext = pp.MeritsToNextRank ?? pp.meritsToNextRank ?? 0;

    const rankEl = document.getElementById('webPowerplayRankSummary');
    if (rankEl) {
      rankEl.textContent = ppPower
        ? formatText(state.flightTranslations.ppRankSummary, ppPower, ppRank, ppTotal, ppNext, ppPct)
        : (state.flightTranslations.ppUnpledged || '');
    }
    const barEl = document.getElementById('webPowerplayRankBar');
    if (barEl) {
      const pct = Math.max(0, Math.min(100, Number(ppPct || 0)));
      barEl.style.width = `${pct}%`;
    }
    const rateEl = document.getElementById('webPowerplayMeritsRate');
    if (rateEl) {
      rateEl.textContent = formatText(state.flightTranslations.ppMeritsRate, ppSession, ppPerHr, ppWeekly, ppToNext);
    }
    const sysEl = document.getElementById('webPowerplaySystemRole');
    if (sysEl) {
      const sys = pp.CurrentSystem || pp.currentSystem || {};
      const ctrlPower = sys.ControllingPower || sys.controllingPower || '';
      const ppState = sys.PowerplayState || sys.powerplayState || '';
      const sysName = sys.SystemName || sys.systemName || '—';
      const role = sys.TacticalRole || sys.tacticalRole || 'neutral';
      const rawCtrlPct = sys.ControlProgressPercent ?? sys.controlProgressPercent;
      const hasPp = Boolean(ctrlPower || ppState);
      const ctrlPct = rawCtrlPct !== null && rawCtrlPct !== undefined ? `${Number(rawCtrlPct).toFixed(1)}%` : '—';
      sysEl.textContent = hasPp
        ? formatText(state.flightTranslations.ppSystemStatusLine, sysName, String(role).toUpperCase(), ctrlPower || '—', ppState || '—', ctrlPct)
        : (state.flightTranslations.ppSystemNeutral || '');
    }
    const suggestions = Array.isArray(pp.SuggestedActivities) ? pp.SuggestedActivities : (Array.isArray(pp.suggestedActivities) ? pp.suggestedActivities : []);
    const ppSig = `${langKey}|` + suggestions.map(a => `${a.Priority || a.priority}:${a.Activity || a.activity}:${a.Reason || a.reason}`).join('|');
    renderMemoized('webPowerplaySuggestionsBody', ppSig, () => {
      renderTableRows('webPowerplaySuggestionsBody', suggestions, [
        a => a.Priority || a.priority || '—',
        a => a.Activity || a.activity || '—',
        a => a.Reason || a.reason || '—'
      ], state.flightTranslations.ppSystemNeutral);
    });
  }

  // Encrypted Wingman Sync
  const wing = payload.wingSync;
  const wingCard = document.getElementById('webWingSyncCard');
  const wingMembers = wing ? (Array.isArray(wing.Members) ? wing.Members : (Array.isArray(wing.members) ? wing.members : [])) : [];
  const wingEnabled = Boolean(wing && (wing.Enabled || wing.enabled));
  const showWing = Boolean(wing && (wingEnabled || wingMembers.length > 0));
  if (wingCard) wingCard.hidden = false;
  if (!showWing) {
    const wingStatusEl = document.getElementById('webWingCardStatus');
    if (wingStatusEl) wingStatusEl.textContent = '';
    renderMemoized('webWingMembersBody', `${langKey}|empty`, () => {
      renderTableRows('webWingMembersBody', [], [], '—');
    });
  } else if (wing) {
    const wingStatusEl = document.getElementById('webWingCardStatus');
    if (wingStatusEl) {
      const wMode = String(wing.Mode || wing.mode || 'client').toUpperCase();
      const wRoom = wing.RoomId || wing.roomId || '—';
      const wText = wing.StatusText || wing.statusText || '';
      const wPeers = wing.PeerCount ?? wing.peerCount ?? 0;
      wingStatusEl.textContent = formatText(state.flightTranslations.wingCardStatusLine, wMode, wRoom, wText, wPeers);
    }
    const wingSig = `${langKey}|` + wingMembers.map(m => `${m.Commander || m.commander}:${m.DisplayLocation || m.displayLocation}:${m.VitalsDisplay || m.vitalsDisplay}:${m.TargetOrAlertDisplay || m.targetOrAlertDisplay}:${m.ExobioDisplay || m.exobioDisplay}`).join('|');
    renderMemoized('webWingMembersBody', wingSig, () => {
      renderTableRows('webWingMembersBody', wingMembers, [
        m => m.Commander || m.commander || '—',
        m => m.DisplayLocation || m.displayLocation || m.StarSystem || m.starSystem || '—',
        m => m.VitalsDisplay || m.vitalsDisplay || '—',
        m => m.TargetOrAlertDisplay || m.targetOrAlertDisplay || '—',
        m => m.ExobioDisplay || m.exobioDisplay || '—'
      ], '—');
    });
  }

  const routeLyEl = document.getElementById('webCarrierRouteLy');
  if (routeLyEl && !routeLyEl.dataset.tritiumBound) {
    routeLyEl.dataset.tritiumBound = '1';
    routeLyEl.addEventListener('input', () => {
      if (state.lastPayload?.state) renderCarrierTritium(state.lastPayload.state);
    });
  }
  renderCarrierTritium(s);

  const fcUp = payload.carrierUpkeep;
  if (fcUp) {
    const fcSumEl = document.getElementById('webCarrierForecastSummary');
    if (fcSumEl) {
      fcSumEl.textContent = fcUp.SummaryText || fcUp.summaryText || '---';
      fcSumEl.style.color = (fcUp.IsLowRunwayWarning ?? fcUp.isLowRunwayWarning) ? 'var(--hud-danger)' : 'var(--hud-secondary)';
    }
    const fcEcoEl = document.getElementById('webCarrierJumpFuelEconomics');
    if (fcEcoEl) {
      const hasFc = Boolean(fcUp.HasCarrier ?? fcUp.hasCarrier);
      const tJump = Number(fcUp.TritiumPerMaxJumpTons ?? fcUp.tritiumPerMaxJumpTons ?? 0);
      const tCost = Number(fcUp.TritiumCostPerMaxJumpCredits ?? fcUp.tritiumCostPerMaxJumpCredits ?? 0);
      const dJumps = Number(fcUp.MaxJumpsWithDepotFuel ?? fcUp.maxJumpsWithDepotFuel ?? 0);
      fcEcoEl.textContent = hasFc
        ? `500 Ly Jump: ${formatCount(tJump)} t Tritium (~${formatCount(tCost)} CR) · Depot jumps: ${dJumps}`
        : '---';
    }
    const upSvcs = Array.isArray(fcUp.Services ?? fcUp.services) ? (fcUp.Services ?? fcUp.services) : [];
    const upSig = `${langKey}|` + upSvcs.map(x => `${x.Role}:${x.Active}:${x.CurrentWeeklyCost}`).join('|');
    renderMemoized('webCarrierUpkeepServicesBody', upSig, () => {
      renderTableRows('webCarrierUpkeepServicesBody', upSvcs, [
        x => x.DisplayName || x.displayName || x.Role || '—',
        x => x.StatusDisplay || x.statusDisplay || '—',
        x => x.WeeklyCostDisplay || x.weeklyCostDisplay || '—',
        x => x.SavingsDisplay || x.savingsDisplay || '—'
      ], '—');
    });
  }

  const fcMkt = payload.carrierMarketMonitor;
  if (fcMkt) {
    const ordSum = document.getElementById('webCarrierOrdersSummary');
    if (ordSum) ordSum.textContent = fcMkt.SummaryText || fcMkt.summaryText || '---';
    const ordList = Array.isArray(fcMkt.Orders ?? fcMkt.orders) ? (fcMkt.Orders ?? fcMkt.orders) : [];
    const ordSig = `${langKey}|` + ordList.map(o => `${o.Commodity}:${o.OrderType}:${o.RemainingQuantity}:${o.CarrierPrice}:${o.AlertState}:${o.UnitSpreadCredits}`).join('|');
    renderMemoized('webCarrierOrdersTableBody', ordSig, () => {
      renderTableRows('webCarrierOrdersTableBody', ordList, [
        o => o.Commodity || o.commodity || '—',
        o => o.OrderType || o.orderType || '—',
        o => o.FillDisplay || o.fillDisplay || '—',
        o => o.PriceDisplay || o.priceDisplay || '—',
        o => o.SpreadDisplay || o.spreadDisplay || '—',
        o => o.StatusBadge || o.statusBadge || '—'
      ], '—');
    });
  }

  const fcMats = s.CarrierMaterials || [];
  document.getElementById('webCarrierMaterialsStatus').textContent = fcMats.length === 0
    ? state.flightTranslations.fcMaterialsWaiting
    : formatText(state.flightTranslations.fcMaterialsCount, s.CarrierMaterialsStation || 'Carrier', fcMats.length);
  const fcMatsSig = `${langKey}|${state.flightTranslations.fcMaterialsWaiting}|` + fcMats.map(m => `${m.DisplayName}:${m.Price}:${m.Stock}:${m.Demand}`).join('|');
  renderMemoized('webCarrierMaterialsTableBody', fcMatsSig, () => {
    renderTableRows('webCarrierMaterialsTableBody', fcMats, [
      m => m.DisplayName, m => `${formatCount(m.Price)} CR`, m => formatCount(m.Stock), m => formatCount(m.Demand)
    ], state.flightTranslations.fcMaterialsWaiting);
  });

  document.getElementById('surfaceLiveCoords').textContent = s.HasLatLong
    ? `${s.BodyName || s.CurrentSystem || '---'} · LAT: ${Number(s.Latitude).toFixed(4)}° · LON: ${Number(s.Longitude).toFixed(4)}° · ALT: ${oneDecimal(s.Altitude)} m · ${state.flightTranslations.heading}: ${Math.round(s.Heading)}°`
    : state.flightTranslations.noSurface;
  renderWebPlanetaryNav(payload);
  updateWebSurfaceGuidance(s);

  const rf = payload.routeFeeder;
  if (rf) {
    const rfAuto = document.getElementById('webSpanshAutoCopy');
    if (rfAuto) rfAuto.checked = Boolean(rf.AutoCopyEnabled ?? rf.autoCopyEnabled);
    const rfVoice = document.getElementById('webRouteFeederVoice');
    if (rfVoice) rfVoice.checked = Boolean(rf.VoiceAnnounceEnabled ?? rf.voiceAnnounceEnabled);

    const rfItems = Array.isArray(rf.Items ?? rf.items) ? (rf.Items ?? rf.items) : [];
    const rfTotal = Number(rf.TotalCount ?? rf.totalCount ?? rfItems.length);
    const rfComp = Number(rf.CompletedCount ?? rf.completedCount ?? 0);
    const rfSig = `${langKey}|${rfTotal}|${rfComp}|` + rfItems.map(x => `${x.Index ?? x.index}:${x.SystemName ?? x.systemName}:${x.Completed ?? x.completed}:${x.Details ?? x.details}`).join('|');
    const statusEl = document.getElementById('webSpanshRouteStatus');
    const tbody = document.getElementById('webSpanshRouteTableBody');
    if (rfTotal > 0 && statusEl && tbody) {
      const nextDet = rf.NextDetails ?? rf.nextDetails ?? '';
      statusEl.textContent = `[${rfComp}/${rfTotal}] ${rf.StatusMessage ?? rf.statusMessage ?? ''}` + (nextDet ? ` · ${nextDet}` : '');
      renderMemoized('webSpanshRouteTableBody', rfSig, () => {
        renderTableRows('webSpanshRouteTableBody', rfItems, [
          w => String(w.Index ?? w.index ?? ''),
          w => `${(w.Completed ?? w.completed) ? '✓ ' : ''}${w.SystemName ?? w.systemName ?? ''}`,
          w => w.DistanceDisplay ?? w.distanceDisplay ?? '—',
          w => w.Details ?? w.details ?? ''
        ], '');
      });
      const wrap = tbody.closest('.table-scroll');
      if (wrap) wrap.hidden = false;
    } else if (statusEl && state.renderSigs.get('webSpanshRouteTableBody') && rfTotal === 0) {
      state.renderSigs.delete('webSpanshRouteTableBody');
      tbody?.replaceChildren();
      const wrap = tbody?.closest('.table-scroll');
      if (wrap) wrap.hidden = true;
      statusEl.textContent = rf.StatusMessage ?? rf.statusMessage ?? '';
    }
  }
  const surfEvents = s.RecentSurfaceEvents || [];
  const surfSig = `${langKey}|${state.flightTranslations.noSurface}|` + surfEvents.map(e => `${e.Timestamp}:${e.EventType}:${e.BodyName || ''}:${e.CoordinatesDisplay || ''}`).join('|');
  renderMemoized('surfaceEventsTableBody', surfSig, () => {
    renderTableRows('surfaceEventsTableBody', surfEvents, [
      e => e.Timestamp, e => e.EventType, e => e.BodyName || '—', e => e.Details || '—', e => e.CoordinatesDisplay || '—'
    ], state.flightTranslations.noSurface);
  });

  const matrixKey = `${state.sectionLanguage}:${s.RawFlags}`;
  if (matrixKey !== state.lastStatusMatrixKey) {
    state.lastStatusMatrixKey = matrixKey;
    const flags = [
      { name: state.flightTranslations.gear, on: s.LandingGearDown },
      { name: state.flightTranslations.lights, on: s.LightsOn },
      { name: state.flightTranslations.nightVision, on: s.NightVision },
      { name: state.flightTranslations.scoop, on: s.CargoScoopDeployed },
      { name: state.flightTranslations.hardpoints, on: s.HardpointsDeployed },
      { name: state.flightTranslations.supercruiseStatus, on: s.Supercruise },
      { name: state.flightTranslations.flightAssist, on: s.FlightAssistOff, danger: true },
      { name: state.flightTranslations.analysisMode, on: s.AnalysisMode },
      { name: state.flightTranslations.silentRunning, on: s.SilentRunning, danger: true },
      { name: state.flightTranslations.shieldsOnline, on: s.ShieldsUp },
      { name: state.flightTranslations.massLock, on: s.FsdMassLocked, danger: true },
      { name: state.flightTranslations.docked, on: s.Docked }
    ];

    const matrixEl = document.getElementById('statusMatrix');
    matrixEl.innerHTML = flags.map(f => `
        <div class="flag-btn ${f.on ? 'on' : ''} ${f.danger ? 'danger' : ''}">
          <div style="font-weight:700;font-size:0.84rem;">${escapeHtml(f.name)}</div>
          <div class="state-dot">${escapeHtml(f.on ? '● ' + state.flightTranslations.active : '○ ' + state.flightTranslations.inactive)}</div>
        </div>
      `).join('');
  }

  // Navigation
  document.getElementById('navSys').textContent = s.CurrentSystem || '---';
  document.getElementById('navSec').textContent = s.SecurityLevel || '---';
  document.getElementById('navEco').textContent = s.Economy || '---';
  document.getElementById('navAll').textContent = s.AllegianceIsFallback ? state.flightTranslations.independent : (s.Allegiance || '---');
  document.getElementById('navBody').textContent = s.StationName || s.BodyName || '---';
  const surfaceNumber = (value, digits) => formatDecimal(value || 0, digits, digits, false);
  document.getElementById('navCoords').textContent = s.HasLatLong
    ? `LAT: ${surfaceNumber(s.Latitude, 4)}° | LON: ${surfaceNumber(s.Longitude, 4)}° | ALT: ${surfaceNumber(s.Altitude, 1)} m | ${state.flightTranslations.heading}: ${surfaceNumber(s.Heading, 0)}°`
    : state.flightTranslations.noSurface;

  const route = s.NavRoute || [];
  let routeLabel = route.length > 0 ? formatText(state.flightTranslations.remaining, Math.max(0, route.length - 1)) : state.flightTranslations.noRoute;
  if (route.length > 1) {
    if (s.RouteHasNoFuelStar)
      routeLabel += '  ·  ⚠ ' + state.flightTranslations.routeNoFuelStar;
    else if (typeof s.JumpsToNextFuelStar === 'number' && s.JumpsToNextFuelStar > 1)
      routeLabel += '  ·  ' + formatText(state.flightTranslations.routeNextFuelStar, s.JumpsToNextFuelStar);
  }
  document.getElementById('routeCount').textContent = routeLabel;
  const routeSig = `${langKey}|${state.flightTranslations.noRouteFile}|` + route.map(r => `${r.Index}:${r.StarSystem}:${r.StarClass}:${r.IsFuelStar}:${r.StepDistanceLy}:${r.IsCurrentSystem}`).join('|');
  renderMemoized('routeTableBody', routeSig, () => {
    renderTableRows('routeTableBody', route, [
      r => r.Index, r => r.StarSystem, r => r.StarClass, r => r.IsFuelStar ? '✓' : '✕',
      r => `${oneDecimal(r.StepDistanceLy)} ${text.lightYears}`,
      r => `${oneDecimal(r.DistanceFromStartLy)} ${text.lightYears}`
    ], state.flightTranslations.noRouteFile);
    route.forEach((r, index) => {
      const row = document.getElementById('routeTableBody').rows[index];
      row.classList.toggle('current-system', !!r.IsCurrentSystem);
      [0, 2, 3].forEach(column => row.cells[column].classList.add('route-centered'));
      const indicator = document.createElement('span');
      indicator.className = `route-fuel-indicator ${r.IsFuelStar ? 'route-fuel-yes' : 'route-fuel-no'}`;
      indicator.textContent = r.IsFuelStar ? '✓' : '✕';
      row.cells[3].replaceChildren(indicator);
    });
    if (route.length === 0) {
      const emptyCell = document.querySelector('#routeTableBody td');
      if (emptyCell) emptyCell.style.color = 'var(--hud-muted)';
    }
  });
  renderWebRouteStarMap(payload);

  // Cargo hold
  const cargo = s.CargoInventory || [];
  const cargoSig = `${langKey}|${operations.cargoEmpty}|` + cargo.map((c, idx) => `${c.DisplayName}:${c.Count}:${c.Stolen}:${view.cargoStates?.[idx] || ''}`).join('|');
  renderMemoized('cargoTableBody', cargoSig, () => {
    renderTableRows('cargoTableBody', cargo, [
      item => item.DisplayName,
      item => `${formatCount(item.Count)} T`,
      (_, index) => view.cargoStates[index]
    ], operations.cargoEmpty);
    cargo.forEach((item, index) => {
      const row = document.getElementById('cargoTableBody').rows[index];
      if (!row) return;
      row.cells[1].style.fontWeight = '700';
      row.cells[1].style.color = 'var(--hud-accent)';
      if (item.Stolen > 0) row.cells[2].style.color = 'var(--hud-danger)';
    });
  });

  const sarEl = document.getElementById('webSarCargoSummary');
  if (sarEl) {
    let occ = 0, dmg = 0, bb = 0, oth = 0;
    for (const item of cargo) {
      const cnt = Number(item?.Count) || 0;
      if (cnt <= 0) continue;
      const k = String(item?.Name || '').trim().toLowerCase();
      if (k === 'occupiedcryopod') occ += cnt;
      else if (k === 'damagedescapepod') dmg += cnt;
      else if (k === 'usscargoblackbox') bb += cnt;
      else if (SAR_OTHER_ITEM_IDS.has(k) || (k.startsWith('thargoid') && k.includes('tissuesample')) || k === 'thargoidpod' || k === 'thargoidbiostoragecapsule') oth += cnt;
    }
    const tot = occ + dmg + bb + oth;
    if (tot > 0) {
      const tmpl = (operations && operations.sarCargoSummary) || '🚑 SAR cargo aboard: {0} T (Occupied {1} · Damaged {2} · Black boxes {3} · Other {4})';
      sarEl.textContent = tmpl
        .replace('{0}', String(tot))
        .replace('{1}', String(occ))
        .replace('{2}', String(dmg))
        .replace('{3}', String(bb))
        .replace('{4}', String(oth));
      sarEl.hidden = false;
    } else {
      sarEl.hidden = true;
    }
  }

  const bulkTax = payload.bulkSalesTax;
  const bulkTaxCard = document.getElementById('webBulkSalesTaxCard');
  const bulkTaxMarketBanner = document.getElementById('webMarketBulkTaxBanner');
  if (bulkTaxCard) {
    const hasWarn = !!(bulkTax && (bulkTax.HasWarnings || bulkTax.hasWarnings));
    bulkTaxCard.hidden = !hasWarn;
    if (bulkTaxMarketBanner) {
      bulkTaxMarketBanner.hidden = !hasWarn;
      bulkTaxMarketBanner.textContent = hasWarn ? (bulkTax.Summary || bulkTax.summary || '') : '';
    }
    if (hasWarn) {
      const sumEl = document.getElementById('webBulkSalesTaxSummary');
      if (sumEl) sumEl.textContent = bulkTax.Summary || bulkTax.summary || '';
      const taxItems = Array.isArray(bulkTax.Items || bulkTax.items) ? (bulkTax.Items || bulkTax.items) : [];
      const topItem = taxItems[0] || null;
      const findBtn = document.getElementById('webBulkTaxFindArdentBtn');
      if (findBtn) {
        const ardentOn = !!(payload.enabledIntegrations && payload.enabledIntegrations.ardentMarketApi);
        findBtn.hidden = !ardentOn || !topItem;
        if (topItem) {
          findBtn.dataset.commodity = topItem.DisplayName || topItem.displayName || topItem.CommodityKey || topItem.commodityKey || '';
          findBtn.dataset.minDemand = String(topItem.RecommendedMinDemand ?? topItem.recommendedMinDemand ?? 0);
        }
      }
      const taxSig = `${langKey}|` + taxItems.map(i => `${i.CommodityKey || i.commodityKey}:${i.CargoCount ?? i.cargoCount}:${i.StationDemand ?? i.stationDemand}`).join('|');
      renderMemoized('webBulkSalesTaxBody', taxSig, () => {
        renderTableRows('webBulkSalesTaxBody', taxItems, [
          i => i.DisplayName || i.displayName || '',
          i => `${formatCount(i.CargoCount ?? i.cargoCount ?? 0)} t`,
          i => i.DemandDisplay || i.demandDisplay || formatCount(i.StationDemand ?? i.stationDemand ?? 0),
          i => i.DemandPercentDisplay || i.demandPercentDisplay || '',
          i => i.RecommendedMinDemandDisplay || i.recommendedMinDemandDisplay || ''
        ], '');
      });
    }
  }

  const sm = payload.smugglingProtocol;
  if (sm) {
    const risk = sm.RiskLevel ?? sm.riskLevel ?? 'CLEAR';
    const badgeEl = document.getElementById('webSmugglingRiskBadge');
    if (badgeEl) {
      badgeEl.textContent = risk;
      badgeEl.style.color = risk === 'HIGH' ? 'var(--hud-danger)' : (risk === 'CAUTION' ? 'var(--hud-secondary)' : 'var(--hud-accent)');
    }
    const smSumEl = document.getElementById('webSmugglingSummary');
    if (smSumEl) smSumEl.textContent = sm.SummaryText ?? sm.summaryText ?? '';
    const smAdvEl = document.getElementById('webSmugglingAdvice');
    if (smAdvEl) smAdvEl.textContent = sm.ProtocolAdvice ?? sm.protocolAdvice ?? '';
  }

  const rg = payload.rareGoods;
  if (rg) {
    const rgSumEl = document.getElementById('webRareGoodsSummary');
    if (rgSumEl) rgSumEl.textContent = rg.SummaryText ?? rg.summaryText ?? '';
    const lots = Array.isArray(rg.Lots ?? rg.lots) ? (rg.Lots ?? rg.lots) : [];
    const rgBody = document.getElementById('webRareGoodsBody');
    const rgScroll = rgBody?.closest('.table-scroll');
    if (rgScroll) rgScroll.hidden = lots.length === 0;
    const rgSig = `${langKey}|` + lots.map(l => `${l.CommodityKey || l.commodityKey}:${l.Quantity ?? l.quantity}:${l.OriginSystem || l.originSystem}:${l.CurrentDistanceLy ?? l.currentDistanceLy}`).join('|');
    renderMemoized('webRareGoodsBody', rgSig, () => {
      renderTableRows('webRareGoodsBody', lots, [
        l => l.CommodityName ?? l.commodityName ?? '',
        l => formatCount(l.Quantity ?? l.quantity ?? 0),
        l => l.OriginSystem ?? l.originSystem ?? '',
        l => l.DistanceDisplay ?? l.distanceDisplay ?? '',
        l => l.StatusBadge ?? l.statusBadge ?? ''
      ], '');
    });
  }

  const nrSearchEl = document.getElementById('webNearbyRareSearch');
  if (nrSearchEl && operations.rareFinderSearchPlaceholder) {
    nrSearchEl.placeholder = operations.rareFinderSearchPlaceholder;
    nrSearchEl.setAttribute('aria-label', operations.rareFinderSearchPlaceholder);
  }
  const nrMaxLyEl = document.getElementById('webNearbyRareMaxLy');
  if (nrMaxLyEl && payload.tableHeaders?.rareDistance) nrMaxLyEl.setAttribute('aria-label', payload.tableHeaders.rareDistance);
  const nrMaxLsEl = document.getElementById('webNearbyRareMaxLs');
  if (nrMaxLsEl && payload.tableHeaders?.rareArrivalLs) nrMaxLsEl.setAttribute('aria-label', payload.tableHeaders.rareArrivalLs);
  const nrHideLoc = !!(payload.streamerPrivacy?.activeForWeb && payload.streamerPrivacy?.hideLocation);
  if (nrHideLoc) {
    const privSig = `${langKey}|PRIV`;
    if (state.lastNearbyRareTriggerSig !== privSig) {
      state.lastNearbyRareTriggerSig = privSig;
      state.nearbyRareRetryAfterMs = 0;
      clearWebNearbyRareGoodsForPrivacy(operations.rareFinderPrivacyHidden);
    }
  } else {
    const hasFinitePos = Array.isArray(s.StarPos) && s.StarPos.length >= 3 &&
      Number.isFinite(Number(s.StarPos[0])) &&
      Number.isFinite(Number(s.StarPos[1])) &&
      Number.isFinite(Number(s.StarPos[2]));
    const nrPosKey = hasFinitePos
      ? `${Number(s.StarPos[0]).toFixed(1)},${Number(s.StarPos[1]).toFixed(1)},${Number(s.StarPos[2]).toFixed(1)}`
      : 'SOL';
    const nrSig = `${langKey}|OK|${nrPosKey}|${s.CurrentSystem || ''}`;
    if (state.lastNearbyRareTriggerSig !== nrSig && Date.now() >= (state.nearbyRareRetryAfterMs || 0)) {
      state.lastNearbyRareTriggerSig = nrSig;
      refreshWebNearbyRareGoods();
    }
  }

  renderMaterials(s);

  const missions = s.ActiveMissions || [];
  document.getElementById('missionsStatus').textContent = missions.length === 0
    ? operations.missionsEmpty
    : formatOperation('missionsWeb', missions.length, payload.missionExpiryWarningHours ?? 24, payload.missionExpiryCriticalHours ?? 1);
  const missionsSig = `${langKey}|${payload.missionExpiryWarningHours ?? 24}|${payload.missionExpiryCriticalHours ?? 1}|${operations.missionsNone}|` +
    missions.map((m, idx) => `${m.Id || m.Name}:${view.missions?.[idx]?.name || ''}:${m.DestinationSystem || ''}:${m.DestinationStation || ''}:${view.missions?.[idx]?.expiry || ''}:${view.missions?.[idx]?.remaining || ''}:${m.ObjectiveDisplay || ''}`).join('|');
  renderMemoized('missionsTableBody', missionsSig, () => {
    const missionsBody = document.getElementById('missionsTableBody');
    missionsBody.replaceChildren();
    if (missions.length === 0) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = 6;
      cell.textContent = operations.missionsNone;
      row.append(cell);
      missionsBody.append(row);
    } else {
      missions.forEach((mission, index) => {
        const row = document.createElement('tr');
        const mv = (view.missions && view.missions[index]) || {};
        const expiry = mission.Expiry ? new Date(mission.Expiry) : null;
        const remainingMs = expiry ? expiry.getTime() - Date.now() : null;
        const values = [
          mv.name || mission.Name || '',
          mission.DestinationSystem,
          mission.DestinationStation,
          mission.ObjectiveDisplay,
          mv.expiry || '',
          mv.remaining || ''
        ];
        values.forEach(value => {
          const cell = document.createElement('td');
          cell.textContent = value ?? '';
          row.append(cell);
        });
        if (remainingMs !== null && remainingMs <= (payload.missionExpiryCriticalHours ?? 1) * 3600000)
          row.style.color = 'var(--hud-danger)';
        else if (remainingMs !== null && remainingMs <= (payload.missionExpiryWarningHours ?? 24) * 3600000)
          row.style.color = 'var(--hud-secondary)';
        missionsBody.append(row);
      });
    }
  });

  // Journal log
  const events = view.journalEvents;
  const explorationBodies = s.ExplorationBodies || [];
  const exploration = state.explorationTranslations;
  document.getElementById('explorationBodiesStatus').textContent = explorationBodies.length === 0
    ? exploration.empty
    : formatText(exploration.bodyCount, explorationBodies.length, explorationBodies[0].SystemName);
  const portfolioEl = document.getElementById('explorationPortfolio');
  const summaryParts = [];
  if (typeof s.SystemTotalBodies === 'number' && s.SystemTotalBodies > 0) {
    summaryParts.push(s.SystemAllBodiesFound
      ? formatText(exploration.fssProgressComplete, s.SystemTotalBodies)
      : formatText(exploration.fssProgress, s.SystemScannedBodies || 0, s.SystemTotalBodies));
  }
  if ((s.UnsoldCartographyCredits || 0) > 0 || (s.UnsoldExobiologyCredits || 0) > 0) {
    summaryParts.push(exploration.unsoldPortfolio
      .replace('{0:N0}', () => Number(s.UnsoldCartographyCredits || 0).toLocaleString(state.sectionLanguage))
      .replace('{1:N0}', () => Number(s.UnsoldExobiologyCredits || 0).toLocaleString(state.sectionLanguage)));
  }
  portfolioEl.textContent = summaryParts.join('  ·  ');
  portfolioEl.hidden = summaryParts.length === 0;

  const exoCard = document.getElementById('exobiologyTracker');
  const exo = s.ExobiologyTracker;
  if (exo && exo.SamplesCollected > 0 && exo.SamplesCollected < 3) {
    const pct = exo.RequiredDistanceMeters > 0
      ? Math.max(0, Math.min(100, (exo.CurrentDistanceMeters / exo.RequiredDistanceMeters) * 100))
      : 0;
    document.getElementById('exoTrackerTitle').textContent = formatText(
      exploration.exoTrackerTitle, exo.Species || exploration.organicSpeciesFallback, exo.SamplesCollected
    );
    document.getElementById('exoTrackerDist').textContent = (exo.CanSampleNext ? exploration.exoTrackerReady : exploration.exoTrackerDistance)
      .replace('{0:N0}', () => Math.round(exo.CurrentDistanceMeters || 0).toLocaleString(state.sectionLanguage))
      .replace('{1:N0}', () => Number(exo.RequiredDistanceMeters || 500).toLocaleString(state.sectionLanguage));
    document.getElementById('exoTrackerBar').style.width = pct + '%';
    exoCard.hidden = false;
    renderWebExoRadar(exo);
    const guidePanel = document.getElementById('webExoGuidePanel');
    const guideSvg = document.getElementById('webExoGuideSvg');
    const gInfo = payload.exobiologyGuide;
    if (guidePanel && guideSvg && gInfo && gInfo.svgPath) {
      const flT = state.flightTranslations || {};
      const exoGuideSig = `${langKey}|${gInfo.genus}|${gInfo.terrainKey}|${gInfo.tipKey}|${gInfo.svgPath}`;
      guidePanel.hidden = false;
      renderMemoized('webExoGuidePanel', exoGuideSig, () => {
        guideSvg.replaceChildren();
        const pathEl = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        pathEl.setAttribute('d', gInfo.svgPath);
        pathEl.setAttribute('fill', 'none');
        pathEl.setAttribute('stroke', 'var(--hud-accent)');
        pathEl.setAttribute('stroke-width', '2.4');
        pathEl.setAttribute('stroke-linecap', 'round');
        pathEl.setAttribute('stroke-linejoin', 'round');
        guideSvg.appendChild(pathEl);
        document.getElementById('webExoGuideTerrain').textContent = `${gInfo.genus} · ${flT[gInfo.terrainKey] || gInfo.terrainKey}`;
        document.getElementById('webExoGuideTip').textContent = flT[gInfo.tipKey] || '';
      });
    } else if (guidePanel) {
      state.renderSigs.delete('webExoGuidePanel');
      guidePanel.hidden = true;
    }
  } else {
    exoCard.hidden = true;
  }
  renderWebSystemMap(payload.systemMap);
  renderWebBoxelSurvey(payload.boxelInfo);
  renderWebAstrophotography(payload.astrophotography, langKey);
  renderWebCodexTracker(payload.codexTracker, langKey);
  renderWebLoreRadar(payload.loreRadar, langKey);
  const bodiesSig = `${langKey}|${exploration.emptyTable}|` + explorationBodies.map((b, i) => {
    const pres = view.explorationBodies?.[i];
    return `${b.BodyName}:${b.HierarchyName || ''}:${b.WasDiscovered}:${b.WasMapped}:${b.GenusesDisplay || ''}:${b.AnalysedSpeciesDisplay || ''}:${b.RingsDisplay || ''}:${pres?.Interest || ''}:${pres?.Materials || ''}:${pres?.Orbital || ''}:${b.DataSource || ''}:${pres?.Estimate || ''}:${b.BiologicalSignalCount || 0}`;
  }).join('|');
  renderMemoized('explorationBodiesTableBody', bodiesSig, () => {
    const explorationBodiesBody = document.getElementById('explorationBodiesTableBody');
    explorationBodiesBody.replaceChildren();
    if (explorationBodies.length === 0) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = 18;
      cell.textContent = exploration.emptyTable;
      row.append(cell);
      explorationBodiesBody.append(row);
    } else {
      explorationBodies.forEach((body, index) => {
        const row = document.createElement('tr');
        const presentation = (view.explorationBodies && view.explorationBodies[index]) || {};
        [
          body.HierarchyName || body.BodyName,
          body.BodyType,
          presentation.Radius,
          presentation.Gravity,
          presentation.Temperature,
          body.AtmosphereDisplay,
          presentation.Materials,
          presentation.Composition,
          presentation.AtmosphereComposition,
          presentation.Orbital,
          body.RingsDisplay,
          presentation.Interest,
          body.GenusesDisplay,
          body.AnalysedSpeciesDisplay
        ].forEach(value => {
          const cell = document.createElement('td');
          cell.textContent = value || '—';
          row.append(cell);
        });
        [
          body.WasDiscovered,
          body.WasMapped
        ].forEach((value, idx) => {
          const cell = document.createElement('td');
          const indicator = document.createElement('span');
          indicator.className = 'exploration-status';
          indicator.textContent = value === true ? '✓' : value === false ? '✗' : '—';
          indicator.style.color = value === true
            ? 'var(--hud-ok)'
            : value === false
              ? 'var(--hud-danger)'
              : 'var(--hud-muted)';
          indicator.title = idx === 0 ? presentation.Discovery : presentation.Mapping;
          cell.append(indicator);
          row.append(cell);
        });
        const estimateCell = document.createElement('td');
        estimateCell.textContent = presentation.Estimate;
        row.append(estimateCell);
        const sourceCell = document.createElement('td');
        sourceCell.textContent = body.DataSource || 'Local';
        if (body.DataSource === 'Spansh') sourceCell.style.color = 'var(--hud-muted)';
        else if (body.DataSource === 'Local+Spansh') sourceCell.style.color = 'var(--hud-ok)';
        row.append(sourceCell);
        explorationBodiesBody.append(row);
      });
    }
  });

  const milestones = events.filter(ev => EXPLORATION_EVENT_TYPES.has(ev.EventType));
  const eventColumns = [ev => ev.Timestamp, ev => ev.EventType, ev => ev.Summary];
  const milestonesSig = `${langKey}|${exploration.milestonesEmpty}|` + milestones.map(e => `${e.Timestamp}:${e.EventType}:${e.Summary}`).join('|');
  renderMemoized('explorationTableBody', milestonesSig, () => {
    renderTableRows('explorationTableBody', milestones, eventColumns, exploration.milestonesEmpty);
    for (const row of document.getElementById('explorationTableBody').rows) {
      if (row.cells.length !== 3) continue;
      row.cells[0].style.fontFamily = 'Consolas,monospace';
      row.cells[0].style.color = 'var(--hud-muted)';
      row.cells[1].style.color = 'var(--hud-accent)';
      row.cells[1].style.fontWeight = '700';
    }
  });
  if (!state.webViewingHistoricalJournal) {
    state.webCurrentJournalEvents = events;
    const journalSig = `${langKey}|${exploration.journalEmpty}|` + events.map(e => `${e.Timestamp}:${e.EventType}:${e.Summary}`).join('|');
    renderMemoized('journalTableBody', journalSig, () => {
      renderTableRows('journalTableBody', events, eventColumns, exploration.journalEmpty);
      for (const row of document.getElementById('journalTableBody').rows) {
        if (row.cells.length !== 3) continue;
        row.cells[0].style.fontFamily = 'Consolas,monospace';
        row.cells[0].style.color = 'var(--hud-muted)';
        row.cells[1].style.color = 'var(--hud-accent)';
        row.cells[1].style.fontWeight = '700';
      }
    });
  }
  if (!state.webJournalFilesLoaded) {
    state.webJournalFilesLoaded = true;
    refreshWebJournalFiles();
  }

  const autoCtxEl = document.getElementById('webAutoContextDeck');
  if (autoCtxEl && typeof payload.autoContextDeck === 'boolean')
    autoCtxEl.checked = payload.autoContextDeck;

  if (payload.autoContextDeck && payload.autoContextDeckTabId) {
    if (payload.autoContextDeckTabId !== state.lastWebAutoContextTabId) {
      state.lastWebAutoContextTabId = payload.autoContextDeckTabId;
      state.activeSectionByTab.set('tab-deck', payload.autoContextDeckTabId);
      state.lastDeckRenderKey = '';
    }
  } else {
    state.lastWebAutoContextTabId = '';
  }

  // Control deck
  if (Array.isArray(payload.deckTabs)) {
    renderCustomDeckTabs(payload.deckTabs);
    const rev = payload.deckConfigRevision;
    if (rev !== undefined && rev !== state.lastDeckTrainerRev) {
      state.lastDeckTrainerRev = rev;
      if (getActiveSubTab('controls-deck') === 'trainer')
        refreshWebBindsTrainer(0);
    }
  }
  renderWebTimedMacros(payload);
  renderWebLogbookAndScreenshots(payload);
  refreshWebNavSubTabBadges(payload);
  refreshWebInventorySubTabBadges(payload);
  refreshWebOpsAndActivitySubTabBadges();
  document.body.classList.add('localized');
}

function refreshWebNavSubTabBadges(payload) {
  const bgsCount = countTableBodyRows('webSystemFactionsTableBody')
    + countTableBodyRows('webBgsDeltasTableBody')
    + countTableBodyRows('webFactionSearchTableBody');
  setSubTabBadge('nav-system', 'bgs', bgsCount);
  setSubTabBadge('nav-system', 'powerplay', countTableBodyRows('webPowerplaySuggestionsBody'));
  setSubTabBadge('nav-system', 'stations-wing',
    countTableBodyRows('spanshStationsTableBody') + countTableBodyRows('webWingMembersBody'));

  setSubTabBadge('nav-route', 'active-route', countTableBodyRows('routeTableBody'));
  setSubTabBadge('nav-route', 'spansh-route', countTableBodyRows('webSpanshRouteTableBody'));
  setSubTabBadge('nav-route', 'buckyball',
    countTableBodyRows('webBuckyballSplitsBody') + countTableBodyRows('webBuckyballPbsBody'));
  const padConflicts = countTableBodyRows('webPadConflictsBody');
  setSubTabBadge('nav-route', 'sandbox-pads', padConflicts, { isAlert: padConflicts > 0 });

  setSubTabBadge('nav-exploration', 'bodies-map', countTableBodyRows('explorationBodiesTableBody'));
  setSubTabBadge('nav-exploration', 'boxel-astro',
    countTableBodyRows('webBoxelCandidatesBody') + countTableBodyRows('webAstrophotographyTableBody'));
  setSubTabBadge('nav-exploration', 'codex', countTableBodyRows('webCodexRegionsTableBody'));
  const loreBanner = document.getElementById('webLoreAlertBanner');
  const loreAlert = !!(loreBanner && !loreBanner.hidden && loreBanner.textContent.trim().length > 0);
  setSubTabBadge('nav-exploration', 'lore', countTableBodyRows('webLoreRadarTableBody'), { isAlert: loreAlert, customText: loreAlert ? '!' : '' });

  setSubTabBadge('nav-surface', 'bookmarks', countTableBodyRows('webSurfaceBookmarksTableBody'));
  setSubTabBadge('nav-surface', 'surface-events', countTableBodyRows('surfaceEventsTableBody'));

  setSubTabBadge('nav-carrier', 'upkeep', countTableBodyRows('webCarrierUpkeepServicesBody'));
  setSubTabBadge('nav-carrier', 'market',
    countTableBodyRows('webCarrierOrdersTableBody') + countTableBodyRows('webCarrierCargoTableBody'));
  setSubTabBadge('nav-carrier', 'bartender', countTableBodyRows('webCarrierMaterialsTableBody'));

  setSubTabBadge('nav-spansh', 'services', countTableBodyRows('webSpanshServiceTableBody'));
  setSubTabBadge('nav-spansh', 'deep', countTableBodyRows('webDeepSearchTableBody'));
}

function refreshWebInventorySubTabBadges() {
  const bulkTaxCard = document.getElementById('webBulkSalesTaxCard');
  const smuggleBadgeText = (document.getElementById('webSmugglingRiskBadge')?.textContent || '').toUpperCase();
  const cargoAlert = !!(bulkTaxCard && !bulkTaxCard.hidden)
    || smuggleBadgeText.includes('HIGH')
    || smuggleBadgeText.includes('CRITICAL');
  setSubTabBadge('inv-cargo', 'hold', countTableBodyRows('cargoTableBody'), { isAlert: cargoAlert });
  setSubTabBadge('inv-cargo', 'rares-active', countTableBodyRows('webRareGoodsBody'));
  setSubTabBadge('inv-cargo', 'rares-finder', countTableBodyRows('webNearbyRareBody'));

  setSubTabBadge('inv-materials', 'inventory', countTableBodyRows('materialsTableBody'));
  setSubTabBadge('inv-materials', 'farming', countTableBodyRows('webCheatsheetBody'));
  const synthWarn = document.getElementById('webSynthesisEdgeWarning');
  const synthAlert = !!(synthWarn && !synthWarn.hidden && synthWarn.textContent.trim().length > 0);
  setSubTabBadge('inv-materials', 'synthesis', countTableBodyRows('webSynthesisAdvisorTableBody'), { isAlert: synthAlert });

  setSubTabBadge('inv-engineers', 'progress', countTableBodyRows('engineersTableBody'));
  setSubTabBadge('inv-engineers', 'wishlist',
    countTableBodyRows('webWishlistTableBody') + countTableBodyRows('webShoppingTripBody'));
  setSubTabBadge('inv-engineers', 'roadmap', countTableBodyRows('webUnlockRoadmapTableBody'));

  setSubTabBadge('inv-market', 'station', countTableBodyRows('marketTableBody'));
  setSubTabBadge('inv-market', 'quick-flip', countTableBodyRows('webQuickFlipTableBody'));
  setSubTabBadge('inv-market', 'spansh-trade', countTableBodyRows('webSpanshTradeTableBody'));
  setSubTabBadge('inv-market', 'ardent', countTableBodyRows('webArdentTableBody'));

  setSubTabBadge('inv-outfitting', 'station', countTableBodyRows('outfittingTableBody'));
  setSubTabBadge('inv-outfitting', 'comparator', countTableBodyRows('webOutfittingMatchesBody'));
  setSubTabBadge('inv-outfitting', 'stored', countTableBodyRows('webStoredModulesTableBody'));

  setSubTabBadge('inv-shipyard', 'station', countTableBodyRows('shipyardTableBody'));
  setSubTabBadge('inv-shipyard', 'stored', countTableBodyRows('webStoredShipsTableBody'));
}

function refreshWebOpsAndActivitySubTabBadges() {
  setSubTabBadge('ops-missions', 'active', countTableBodyRows('missionsTableBody'));
  setSubTabBadge('ops-missions', 'cg', countTableBodyRows('webCommunityGoalsTableBody'));
  setSubTabBadge('ops-passengers', 'missions', countTableBodyRows('passengerTableBody'));
  const paxRisk = document.getElementById('webPassengerRiskBanner');
  const paxAlert = !!(paxRisk && !paxRisk.hidden && paxRisk.textContent.trim().length > 0);
  setSubTabBadge('ops-passengers', 'advisor', countTableBodyRows('webPassengerStopsBody'), { isAlert: paxAlert });
  setSubTabBadge('ops-mining', 'session', countTableBodyRows('miningRefinedTableBody'));
  setSubTabBadge('ops-mining', 'rings', countTableBodyRows('webSpanshMiningTableBody'));
  setSubTabBadge('ops-mining', 'respawns', countTableBodyRows('webAsteroidRespawnsTableBody'));
  setSubTabBadge('ops-colonisation', 'resources', countTableBodyRows('colonisationTableBody'));
  setSubTabBadge('ops-colonisation', 'suppliers', countTableBodyRows('webColonisationSupplierTableBody'));

  setSubTabBadge('act-ai', 'vision',
    countTableBodyRows('webMissionBoardBody') + countTableBodyRows('webPioneerFindsBody'));
  setSubTabBadge('act-ai', 'comms', countTableBodyRows('webCommsFeedTableBody'));
  setSubTabBadge('act-ai', 'cadet', countTableBodyRows('webCadetTipsTableBody'));
  setSubTabBadge('act-logbook', 'screenshots', countTableBodyRows('webScreenshotsTableBody'));
  setSubTabBadge('act-journal', 'events', countTableBodyRows('journalTableBody'));
  setSubTabBadge('act-journal', 'trophies', countTableBodyRows('webCareerTrophiesBody'));
  setSubTabBadge('act-profile', 'stats', countTableBodyRows('commanderProfileTableBody'));
  setSubTabBadge('act-profile', 'notes', countTableBodyRows('webFieldNotesBody'));

  setSubTabBadge('controls-deck', 'trainer', countTableBodyRows('webBindsTrainerBody'));
}
