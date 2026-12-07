// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/app.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: ES module entry point and delegated DOM event dispatcher for the
//              HUDnopy Web HUD.
// -----------------------------------------------------------------------------

import { state, hooks } from './js/state.js';
import {
  initGlobalErrorHandlers,
  initWebInputConstraints,
  openWebInaraCurrentSystem,
  switchTab,
  updateSectionTabs
} from './js/utils.js';
import {
  changeWebRadioStation,
  initWebPwaTools,
  playWebRadioPreset,
  previewWebRadioVolume,
  setWebRadioDsp,
  setWebRadioSleep,
  setWebRadioVolume,
  stepWebRadioStation,
  stepWebSlider,
  toggleWebAudioMute,
  toggleWebFullscreen,
  toggleWebHaptics,
  toggleWebLocalRadioMirror,
  toggleWebLocalSfx,
  toggleWebRadio,
  toggleWebRadioFavorite,
  toggleWebWakeLock,
  updateWebRadioOptions
} from './js/audio-radio.js';
import {
  connectWs,
  fetchInitialState,
  initWsConnectivityListeners,
  sendCmd,
  unregisterLegacyServiceWorkers
} from './js/ws.js';
import {
  applyAllWebCovasProposals,
  applyWebCovasProposalPopup,
  checkWebMicrophoneAvailability,
  copyWebAiChat,
  dismissWebCovasProposalPopup,
  exportWebAiChat,
  initMicrophoneDeviceListener,
  refreshWebGalnet,
  runWebAiQuick,
  sendWebAiPrompt,
  sendWebAiVision,
  speakWebGalnet,
  toggleWebAiHandsFree,
  toggleWebAiVoice
} from './js/covas.js';
import {
  analyzeWebExpedition,
  checkWebBoxelSpansh,
  closeWebIssuesOverlay,
  closeWebServiceHealthOverlay,
  copyNextWebBoxel,
  exportWebExpeditionMarkdown,
  exportWebJournal,
  fetchWebEdsmIntel,
  fetchWebNearestDssa,
  findWebWishlistTrader,
  importWebPastedRoute,
  importWebSpanshCsv,
  initOperationsListeners,
  loadWebShoppingTripRoute,
  lookupWebGalpedia,
  onWebJournalHistoryChange,
  onWebServiceHealthStripKeydown,
  planWebShoppingTrip,
  plotWebSpanshRoute,
  plotWebSpanshTrade,
  refreshWebEliteBgs,
  refreshWebGalaxyStatus,
  refreshWebJournalFiles,
  refreshWebServicesHealth,
  renderWebShipLockerFilter,
  resetWebSessionStats,
  routeFeederWebAction,
  saveWebSystemNote,
  searchWebArdentMarket,
  searchWebColonisationSupplier,
  searchWebSpanshBodies,
  searchWebSpanshCarriers,
  searchWebSpanshFactions,
  searchWebSpanshItem,
  searchWebSpanshMining,
  searchWebSpanshService,
  speakWebGalpedia,
  syncWebRavenColonial,
  toggleSelectedWebMaterialWishlist,
  toggleWebAutoContextDeck,
  toggleWebIssuesOverlay,
  toggleWebRoutePastePanel,
  toggleWebServiceHealthOverlay,
  updateWebWishlist
} from './js/operations.js';
import {
  applyWebPipPreset,
  archiveWebSessionLedger,
  axWebAction,
  checklistWebAction,
  clearWebRareGoods,
  clearWebTargetBuild,
  controlWebFlightReplay,
  copyWebRepairSystem,
  copyWebRescueReport,
  exportWebEncountersCsv,
  exportWebSessionLedgerCsv,
  findWebRepairStation,
  importWebTargetBuild,
  refreshWebCarrierArbitrage,
  resetWebCombatSession,
  resetWebMiningSession,
  saveWebMiningFilter,
  saveWebWatchlistTag,
  sendWebGczOutcome,
  toggleWebFlightRecording
} from './js/ops-tactical.js';
import {
  addWebFieldNote,
  addWebMacroSelectedAction,
  addWebMacroSelectedDelay,
  analyzeWebTrophies,
  cancelWebTimedMacro,
  clearWebPioneerFinds,
  controlWebGalnetPlayer,
  copyWebCheatsheetSystem,
  copyWebLogbookFormat,
  copyWebPioneerFind,
  deleteWebFieldNote,
  deleteWebLogbookEntry,
  deleteWebTimedMacro,
  downloadWebLogbookMarkdown,
  generateWebLogbook,
  loadWebMacroPreset,
  onWebLogbookEntrySelected,
  previewWebSoundboardCue,
  refreshWebMaterialCheatsheet,
  resetWebTimedMacros,
  runWebTimedMacroSteps,
  saveWebTimedMacro,
  scanWebCommanders,
  scanWebMissionBoard,
  scanWebPioneerShop,
  shareWebPioneerDiscord,
  switchWebCommander,
  toggleWebSoundboard
} from './js/ops-immersion.js';
import {
  closeWebRowDetail,
  copyWebRowDetail,
  initDetailPopupListeners,
  onWebRowDetailBackdropClick,
  openWebRowDetailInCovas,
  refreshWebRowDetailCovasButtonState,
  searchArdentFromRowDetail,
  stepWebRowDetail
} from './js/detail-popup.js';
import {
  deleteWebSurfaceBookmark,
  initAvionicsListeners,
  navigateWebBookmark,
  renderWebRouteStarMap,
  saveWebSurfaceBookmark,
  targetWebLastExoSample,
  toggleWebSystemMap,
  toggleWebSystemMapMode,
  setWebSystemMapFilter,
  controlWebRouteStarMap,
  selectWebSurfaceSite,
  resetWebSurfaceSiteChecklist,
  clearWebSurfaceTarget,
  updateWebSurfaceOptions
} from './js/avionics-maps.js';
import {
  dismissActiveAlertBanner,
  showWebProcessHealthDetail
} from './js/render-helpers.js';
import {
  renderCustomDeckTabs,
  renderMarket,
  renderMaterials,
  renderProfile
} from './js/render-panels.js';
import { renderState } from './js/render-core.js';

hooks.onWsState = renderState;
hooks.onCovasBusyChange = refreshWebRowDetailCovasButtonState;

const CLICK_ACTIONS = {
  'toggle-wake-lock': () => toggleWebWakeLock(),
  'toggle-fullscreen': () => toggleWebFullscreen(),
  'dismiss-alert-banner': () => dismissActiveAlertBanner(),
  'switch-tab': el => {
    const tab = el.dataset.arg || 'dashboard';
    switchTab(tab, el);
    if (tab === 'nav' && state.lastPayload) {
      requestAnimationFrame(() => renderWebRouteStarMap(state.lastPayload));
    }
  },
  'reset-session-stats': () => resetWebSessionStats(),
  'refresh-galaxy-status': () => refreshWebGalaxyStatus(),
  'send-cmd': el => { if (el.dataset.arg) sendCmd(el.dataset.arg); },
  'reset-combat-session': () => resetWebCombatSession(),
  'open-inara-system': () => openWebInaraCurrentSystem(),
  'fetch-edsm-intel': () => fetchWebEdsmIntel(),
  'save-system-note': () => saveWebSystemNote(),
  'speak-galpedia': el => speakWebGalpedia(el.dataset.arg === 'true'),
  'lookup-galpedia': () => lookupWebGalpedia(),
  'refresh-elite-bgs': () => refreshWebEliteBgs(),
  'search-spansh-factions': () => searchWebSpanshFactions(),
  'plot-spansh-route': () => plotWebSpanshRoute(),
  'trigger-click': el => {
    const targetId = el.dataset.targetId;
    if (targetId) document.getElementById(targetId)?.click();
  },
  'toggle-system-map': () => toggleWebSystemMap(),
  'toggle-system-map-mode': () => toggleWebSystemMapMode(),
  'filter-system-map': el => setWebSystemMapFilter(el.dataset.arg || 'all'),
  'route-map-mode': () => controlWebRouteStarMap('route-map-mode'),
  'route-map-zoom-in': () => controlWebRouteStarMap('route-map-zoom-in'),
  'route-map-zoom-out': () => controlWebRouteStarMap('route-map-zoom-out'),
  'route-map-reset': () => controlWebRouteStarMap('route-map-reset'),
  'copy-next-boxel': () => copyNextWebBoxel(),
  'check-boxel-spansh': () => checkWebBoxelSpansh(),
  'sync-raven-colonial': () => syncWebRavenColonial(),
  'reset-surface-site-checklist': () => resetWebSurfaceSiteChecklist(),
  'target-last-exo': () => targetWebLastExoSample(),
  'save-surface-bookmark': () => saveWebSurfaceBookmark(),
  'nav-bookmark': el => {
    const lat = Number(el.dataset.lat);
    const lon = Number(el.dataset.lon);
    if (Number.isFinite(lat) && Number.isFinite(lon)) navigateWebBookmark(lat, lon);
  },
  'del-bookmark': el => deleteWebSurfaceBookmark(el.dataset.label || ''),
  'spansh-service': el => { if (el.dataset.arg) searchWebSpanshService(el.dataset.arg); },
  'search-spansh-item': () => searchWebSpanshItem(),
  'search-spansh-bodies': () => searchWebSpanshBodies(),
  'search-spansh-carriers': el => searchWebSpanshCarriers(el.dataset.arg || undefined),
  'fetch-nearest-dssa': () => fetchWebNearestDssa(),
  'save-mining-filter': () => saveWebMiningFilter(),
  'reset-mining-session': () => resetWebMiningSession(),
  'search-spansh-mining': () => searchWebSpanshMining(),
  'search-colonisation-supplier': () => searchWebColonisationSupplier(),
  'toggle-material-wishlist': () => toggleSelectedWebMaterialWishlist(),
  'update-wishlist': el => { if (el.dataset.arg) updateWebWishlist(el.dataset.arg); },
  'find-wishlist-trader': () => findWebWishlistTrader(),
  'plan-shopping-trip': () => planWebShoppingTrip(false),
  'load-shopping-trip-route': () => loadWebShoppingTripRoute(),
  'plot-spansh-trade': () => plotWebSpanshTrade(),
  'search-ardent-market': () => searchWebArdentMarket(),
  'speak-galnet': el => speakWebGalnet(el.dataset.arg === 'true'),
  'copy-ai-chat': () => copyWebAiChat(),
  'export-ai-chat': () => exportWebAiChat(),
  'ai-quick': el => { if (el.dataset.arg) runWebAiQuick(el.dataset.arg); },
  'send-ai-vision': () => sendWebAiVision(),
  'toggle-ai-handsfree': () => toggleWebAiHandsFree(),
  'toggle-ai-voice': () => toggleWebAiVoice(),
  'send-ai-prompt': () => sendWebAiPrompt(),
  'refresh-galnet': () => refreshWebGalnet(),
  'radio-step': el => { if (el.dataset.arg) stepWebRadioStation(el.dataset.arg); },
  'toggle-radio': () => toggleWebRadio(),
  'toggle-radio-favorite': () => toggleWebRadioFavorite(),
  'toggle-audio-mute': el => { if (el.dataset.arg) toggleWebAudioMute(el.dataset.arg); },
  'radio-vol-step': el => stepWebSlider('webRadioVolume', Number(el.dataset.delta || 0), setWebRadioVolume),
  'radio-preset': el => playWebRadioPreset(el.dataset.stationId || ''),
  'refresh-journal-files': () => refreshWebJournalFiles(),
  'export-journal': el => { if (el.dataset.arg) exportWebJournal(el.dataset.arg); },
  'analyze-expedition': () => analyzeWebExpedition(),
  'export-expedition-md': () => exportWebExpeditionMarkdown(),
  'toggle-service-health': () => toggleWebServiceHealthOverlay(),
  'toggle-issues-overlay': () => toggleWebIssuesOverlay(),
  'refresh-services-health': () => refreshWebServicesHealth(),
  'close-service-health': () => closeWebServiceHealthOverlay(),
  'close-issues-overlay': () => closeWebIssuesOverlay(),
  'apply-all-covas-proposals': () => applyAllWebCovasProposals(),
  'apply-covas-proposal': () => applyWebCovasProposalPopup(),
  'dismiss-covas-proposal': () => dismissWebCovasProposalPopup(),
  'row-detail-backdrop': (_, e) => onWebRowDetailBackdropClick(e),
  'step-row-detail': el => stepWebRowDetail(Number(el.dataset.delta || 0)),
  'search-ardent-row-detail': () => searchArdentFromRowDetail(),
  'copy-row-detail': () => copyWebRowDetail(),
  'close-row-detail': () => closeWebRowDetail(),
  'open-row-detail-covas': () => openWebRowDetailInCovas(),
  'generate-logbook': el => generateWebLogbook(el.dataset.arg === 'true'),
  'copy-logbook-md': () => copyWebLogbookFormat('md'),
  'copy-logbook-inara': () => copyWebLogbookFormat('inara'),
  'download-logbook-md': () => downloadWebLogbookMarkdown(),
  'delete-logbook-entry': () => deleteWebLogbookEntry(),
  'run-timed-macro': el => runWebTimedMacroSteps(el.dataset.steps || ''),
  'cancel-timed-macro': () => cancelWebTimedMacro(),
  'web-macro-add-action': () => addWebMacroSelectedAction(),
  'web-macro-add-delay': () => addWebMacroSelectedDelay(),
  'web-macro-load-preset': () => loadWebMacroPreset(),
  'web-macro-save': () => saveWebTimedMacro(),
  'delete-timed-macro': el => deleteWebTimedMacro(el.dataset.index ?? -1),
  'web-macro-reset': () => resetWebTimedMacros(),
  'pip-preset': el => applyWebPipPreset(el.dataset.preset || ''),
  'save-watchlist-tag': () => saveWebWatchlistTag(),
  'export-encounters-csv': () => exportWebEncountersCsv(),
  'archive-session-ledger': () => archiveWebSessionLedger(),
  'export-session-ledger-csv': () => exportWebSessionLedgerCsv(),
  'recorder-toggle': () => toggleWebFlightRecording(),
  'replay-pause-toggle': () => controlWebFlightReplay((state.lastPayload?.flightRecorder?.IsPaused ?? state.lastPayload?.flightRecorder?.isPaused) ? 'resume' : 'pause'),
  'replay-stop': () => controlWebFlightReplay('stop'),
  'import-target-build': () => importWebTargetBuild(),
  'clear-target-build': () => clearWebTargetBuild(),
  'scan-mission-board': () => scanWebMissionBoard(),
  'scan-pioneer-shop': () => scanWebPioneerShop(),
  'copy-pioneer-find': el => copyWebPioneerFind(el),
  'share-pioneer-discord': el => shareWebPioneerDiscord(el),
  'clear-pioneer-finds': () => clearWebPioneerFinds(),
  'copy-fuel-rats': () => copyWebRescueReport('fuel'),
  'copy-hull-seals': () => copyWebRescueReport('hull'),
  'find-repair-station': () => findWebRepairStation(),
  'copy-repair-station': () => copyWebRepairSystem(),
  'gcz-outcome': el => { if (el.dataset.arg) sendWebGczOutcome(el.dataset.arg); },
  'checklist-next': () => checklistWebAction('next'),
  'checklist-reset': () => checklistWebAction('reset'),
  'checklist-add': () => {
    const inp = document.getElementById('webChecklistCustomInput');
    const label = (inp?.value || '').trim();
    if (!label) return;
    if (inp) inp.value = '';
    checklistWebAction('add', { label });
  },
  'checklist-toggle': el => { if (el.dataset.itemId) checklistWebAction('toggle', { itemId: el.dataset.itemId }); },
  'analyze-trophies': () => analyzeWebTrophies(),
  'show-process-health-detail': () => showWebProcessHealthDetail(),
  'toggle-route-paste': () => toggleWebRoutePastePanel(),
  'import-pasted-route': () => importWebPastedRoute(),
  'route-feeder-action': el => { if (el.dataset.arg) routeFeederWebAction(el.dataset.arg); },
  'clear-surface-target': () => clearWebSurfaceTarget(),
  'refresh-carrier-arbitrage': () => refreshWebCarrierArbitrage(),
  'ax-action': el => { if (el.dataset.arg) axWebAction(el.dataset.arg); },
  'rares-clear': () => clearWebRareGoods(),
  'scan-commanders': () => scanWebCommanders(),
  'add-field-note': () => addWebFieldNote(),
  'delete-field-note': el => { if (el.dataset.arg) deleteWebFieldNote(el.dataset.arg); },
  'galnet-player': el => { if (el.dataset.arg) controlWebGalnetPlayer(el.dataset.arg); },
  'soundboard-preview': el => { if (el.dataset.arg) previewWebSoundboardCue(el.dataset.arg); },
  'copy-cheatsheet-system': el => { if (el.dataset.arg) copyWebCheatsheetSystem(el.dataset.arg); }
};

const CHANGE_ACTIONS = {
  'toggle-auto-context-deck': el => toggleWebAutoContextDeck(!!el.checked),
  'toggle-local-sfx': el => toggleWebLocalSfx(!!el.checked),
  'toggle-haptics': el => toggleWebHaptics(!!el.checked),
  'import-spansh-csv': el => importWebSpanshCsv(el),
  'ship-locker-filter': () => renderWebShipLockerFilter(),
  'change-radio-station': () => changeWebRadioStation(),
  'set-radio-volume': el => setWebRadioVolume(el.value),
  'set-radio-dsp': el => setWebRadioDsp(el.value),
  'set-radio-sleep': el => setWebRadioSleep(el.value),
  'update-radio-options': () => updateWebRadioOptions(),
  'toggle-local-radio-mirror': el => toggleWebLocalRadioMirror(!!el.checked),
  'journal-history-change': () => onWebJournalHistoryChange(),
  'select-logbook-entry': () => onWebLogbookEntrySelected(),
  'surface-site-change': el => selectWebSurfaceSite(el.value),
  'replay-speed-change': el => controlWebFlightReplay('speed', el.value),
  'market-filter': () => { if (state.lastPayload) renderMarket(state.lastPayload); },
  'checklist-profile': el => checklistWebAction('select', { profileId: el.value }),
  'route-feeder-auto-copy': el => routeFeederWebAction('toggle-auto-copy', { enabled: !!el.checked }),
  'route-feeder-voice': el => routeFeederWebAction('toggle-voice', { enabled: !!el.checked }),
  'surface-nav-options': () => updateWebSurfaceOptions(),
  'switch-commander': el => switchWebCommander(el.value),
  'soundboard-toggle': el => toggleWebSoundboard(!!el.checked),
  'cheatsheet-filter': () => refreshWebMaterialCheatsheet()
};

const INPUT_ACTIONS = {
  'ship-locker-filter': () => renderWebShipLockerFilter(),
  'preview-radio-volume': el => previewWebRadioVolume(el.value),
  'cheatsheet-filter': () => refreshWebMaterialCheatsheet(150)
};

const ENTER_ACTIONS = {
  'lookup-galpedia': () => lookupWebGalpedia(),
  'send-ai-prompt': () => sendWebAiPrompt(),
  'search-spansh-factions': () => searchWebSpanshFactions(),
  'checklist-add': () => {
    const inp = document.getElementById('webChecklistCustomInput');
    const label = (inp?.value || '').trim();
    if (!label) return;
    if (inp) inp.value = '';
    checklistWebAction('add', { label });
  }
};

const KEYDOWN_ACTIONS = {
  'service-health-strip-keydown': (_, e) => onWebServiceHealthStripKeydown(e)
};

function bindDelegatedEvents() {
  document.addEventListener('click', e => {
    const el = e.target instanceof Element ? e.target.closest('[data-action]') : null;
    if (!el) return;
    if (el.dataset.stopPropagation === 'true') e.stopPropagation();
    const handler = CLICK_ACTIONS[el.dataset.action];
    if (handler) handler(el, e);
  });

  document.addEventListener('change', e => {
    const el = e.target instanceof Element ? e.target.closest('[data-change-action]') : null;
    if (!el) return;
    const handler = CHANGE_ACTIONS[el.dataset.changeAction];
    if (handler) handler(el, e);
  });

  document.addEventListener('input', e => {
    const el = e.target instanceof Element ? e.target.closest('[data-input-action]') : null;
    if (!el) return;
    const handler = INPUT_ACTIONS[el.dataset.inputAction];
    if (handler) handler(el, e);
  });

  document.addEventListener('keydown', e => {
    if (!(e.target instanceof Element)) return;
    const keyTarget = e.target.closest('[data-keydown-action]');
    if (keyTarget) {
      const handler = KEYDOWN_ACTIONS[keyTarget.dataset.keydownAction];
      if (handler) handler(keyTarget, e);
    }
    if (e.key === 'Enter') {
      const enterTarget = e.target.closest('[data-enter-action]');
      if (enterTarget) {
        const handler = ENTER_ACTIONS[enterTarget.dataset.enterAction];
        if (handler) handler(enterTarget, e);
      }
    }
  });
}

function bindFilterListeners() {
  ['materialSearch', 'materialCategoryFilter', 'materialRarityFilter'].forEach(id => {
    document.getElementById(id)?.addEventListener(id === 'materialSearch' ? 'input' : 'change', () => {
      if (state.lastPayload && state.lastPayload.state)
        renderMaterials(state.lastPayload.state);
    });
  });

  for (const [prefix, render] of [['market', renderMarket], ['profile', renderProfile]]) {
    for (const [suffix, event] of [['Search', 'input'], ['CategoryFilter', 'change']]) {
      document.getElementById(prefix + suffix)?.addEventListener(event, () => {
        if (state.lastPayload?.state && state.lastPayload.operationsView) render(state.lastPayload);
      });
    }
  }

  document.getElementById('deckSearch')?.addEventListener('input', () => {
    if (state.lastPayload && Array.isArray(state.lastPayload.deckTabs))
      renderCustomDeckTabs(state.lastPayload.deckTabs);
  });
  document.getElementById('sectionTabs')?.addEventListener('click', () => {
    if (document.getElementById('tab-nav')?.classList.contains('active') && state.lastPayload) {
      requestAnimationFrame(() => renderWebRouteStarMap(state.lastPayload));
    }
  });
}

function bootstrap() {
  initGlobalErrorHandlers();
  unregisterLegacyServiceWorkers();
  initWebPwaTools();
  initWebInputConstraints();
  initAvionicsListeners();
  initDetailPopupListeners();
  initOperationsListeners();
  refreshWebMaterialCheatsheet();
  initMicrophoneDeviceListener();
  bindDelegatedEvents();
  bindFilterListeners();
  updateSectionTabs();
  checkWebMicrophoneAvailability();
  initWsConnectivityListeners();
  fetchInitialState();
  connectWs();
  setTimeout(() => { document.body.classList.add('localized'); }, 4000);
}

bootstrap();
