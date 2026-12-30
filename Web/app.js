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
  closeWebQuickToolsMenu,
  initGlobalErrorHandlers,
  initWebInputConstraints,
  openWebInaraCurrentSystem,
  reportWebClientError,
  showToast,
  switchTab,
  syncWebQuickToolsBadge,
  updateSectionTabs
} from './js/utils.js';
import {
  changeWebRadioStation,
  initWebPwaTools,
  playWebRadioPreset,
  previewWebRadioVolume,
  promptWebPwaInstall,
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
  toggleWebLocalTtsMirror,
  toggleWebRadio,
  toggleWebRadioFavorite,
  toggleWebWakeLock,
  updateWebRadioOptions
} from './js/audio-radio.js';
import {
  connectWs,
  fetchInitialState,
  initWsConnectivityListeners,
  registerPwaServiceWorker,
  sendCmd
} from './js/ws.js';
import {
  applyWebLayoutPreset,
  copyDesktopLayoutToWeb,
  initWebLayoutEditor,
  moveWebLayoutCard,
  resetWebLayout,
  setWebLayoutCardVisibility,
  toggleWebLayoutCardSize,
  toggleWebLayoutEditor
} from './js/layout-editor.js';
import { initSubTabs, selectSubTab } from './js/subtabs.js';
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
  closeWebIssuesOverlay,
  closeWebServiceHealthOverlay,
  exportWebExpeditionMarkdown,
  exportWebJournal,
  fetchWebEdsmIntel,
  findWebWishlistTrader,
  importWebPastedRoute,
  importWebSpanshCsv,
  clearReadyWebAsteroidRespawns,
  deleteWebAsteroidRespawn,
  findWebInterstellarFactors,
  findWebQuickFlipBuyer,
  initOperationsListeners,
  loadWebShoppingTripRoute,
  lookupWebGalpedia,
  markWebAsteroidRespawn,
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
  resetWebShipIntegrity,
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
  searchArdentNoBulkTax,
  speakWebGalpedia,
  syncWebRavenColonial,
  toggleSelectedWebMaterialWishlist,
  toggleWebAutoContextDeck,
  toggleWebIssuesOverlay,
  toggleWebNightMode,
  toggleWebPaintGuard,
  toggleWebRoutePastePanel,
  toggleWebServiceHealthOverlay,
  updateWebWishlist
} from './js/operations.js';
import {
  applyWebJumpSandboxPreset,
  checkWebBoxelSpansh,
  controlWebBuckyball,
  copyNextWebBoxel,
  exportWebBuckyballCsv,
  fetchWebNearestDssa,
  scanWebCodexHistory,
  toggleWebLoreVisited
} from './js/ops-exploration.js';
import {
  applyWebPipPreset,
  archiveWebSessionLedger,
  axWebAction,
  checklistWebAction,
  clearWebRareGoods,
  clearWebTargetBuild,
  controlWebFlightReplay,
  copyWebNearbyRareSystem,
  copyWebRepairSystem,
  copyWebRescueReport,
  exportWebEncountersCsv,
  exportWebSessionLedgerCsv,
  findWebRepairStation,
  importWebTargetBuild,
  refreshWebCarrierArbitrage,
  refreshWebNearbyRareGoods,
  resetWebCombatSession,
  resetWebMiningSession,
  saveWebMiningFilter,
  saveWebWatchlistTag,
  sendWebGczOutcome,
  toggleWebFlightRecording,
  adjustWebNotoriety,
  auditWebCqcHistory,
  auditWebSlfCrew,
  clearWebCombatPostMortem,
  controlWebAfkGuardian,
  logWebCqcMatch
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
  exportWebUniversalCsv,
  refreshWebBindsTrainer,
  toggleWebBindsTrainer,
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
  toggleWebSoundboard,
  toggleWebStreamerPrivacy,
  sendWebCommsPreset,
  sendWebCommsCustom,
  saveWebCommsPreset,
  updateWebCommsSettings,
  generateWebDiscoveryCard,
  openWebDiscoveryCard,
  controlWebCadetTutor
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
  redrawWebGalaxyHeatmap,
  renderWebExoRadar,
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
import { recalculateWebJumpSandbox } from './js/render-exploration.js';
import { renderWebStoredModulesRows } from './js/render-operations.js';

hooks.onWsState = renderState;
hooks.onCovasBusyChange = refreshWebRowDetailCovasButtonState;

const CLICK_ACTIONS = {
  'select-subtab': (el) => {
    const group = el.dataset.subtabGroup;
    const tab = el.dataset.subtab;
    selectSubTab(group, tab);
    if (group === 'nav-route' && tab === 'active-route' && state.lastPayload) {
      requestAnimationFrame(() => renderWebRouteStarMap(state.lastPayload));
    } else if (group === 'act-journal' && tab === 'trophies') {
      requestAnimationFrame(() => redrawWebGalaxyHeatmap());
    } else if (group === 'controls-deck' && tab === 'trainer') {
      void refreshWebBindsTrainer(0);
    }
  },
  'toggle-quick-tools': () => {
    const menu = document.getElementById('webQuickToolsMenu');
    const trigger = document.getElementById('btnWebQuickTools');
    if (!menu) return;
    const nextOpen = menu.hidden;
    menu.hidden = !nextOpen;
    if (trigger) trigger.setAttribute('aria-expanded', nextOpen ? 'true' : 'false');
    if (nextOpen) syncWebQuickToolsBadge();
  },
  'toggle-streamer-privacy': () => toggleWebStreamerPrivacy(),
  'install-pwa': () => { closeWebQuickToolsMenu(); promptWebPwaInstall(); },
  'toggle-night-mode': () => toggleWebNightMode(),
  'toggle-layout-editor': () => { closeWebQuickToolsMenu(); toggleWebLayoutEditor(); },
  'layout-preset': el => { if (el.dataset.arg) applyWebLayoutPreset(el.dataset.arg); },
  'layout-copy-pc': () => copyDesktopLayoutToWeb(),
  'layout-reset': () => resetWebLayout(),
  'layout-move-card': el => { if (el.dataset.cardId) moveWebLayoutCard(el.dataset.cardId, Number(el.dataset.dir || 1)); },
  'layout-resize-card': el => { if (el.dataset.cardId) toggleWebLayoutCardSize(el.dataset.cardId); },
  'layout-hide-card': el => { if (el.dataset.cardId) setWebLayoutCardVisibility(el.dataset.cardId, false); },
  'layout-show-card': el => { if (el.dataset.cardId) setWebLayoutCardVisibility(el.dataset.cardId, true); },
  'ship-integrity-reset': () => resetWebShipIntegrity(),
  'ardent-no-bulk-tax': el => searchArdentNoBulkTax(el),
  'toggle-wake-lock': () => toggleWebWakeLock(),
  'toggle-fullscreen': () => { closeWebQuickToolsMenu(); toggleWebFullscreen(); },
  'dismiss-alert-banner': () => dismissActiveAlertBanner(),
  'switch-tab': el => {
    const tab = el.dataset.arg || 'dashboard';
    switchTab(tab, el);
    if (tab === 'nav' && state.lastPayload) {
      requestAnimationFrame(() => {
        if (document.querySelector('#tab-nav .module-section[data-section-key="route"].active'))
          renderWebRouteStarMap(state.lastPayload);
        if (document.querySelector('#tab-nav .module-section[data-section-key="exploration"].active'))
          renderWebExoRadar(state.lastPayload.state?.ExobiologyTracker);
      });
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
  'mark-laser-respawn': async () => { if (await markWebAsteroidRespawn('laser') && state.lastPayload) renderState(state.lastPayload); },
  'mark-core-respawn': async () => { if (await markWebAsteroidRespawn('core') && state.lastPayload) renderState(state.lastPayload); },
  'delete-asteroid-respawn': async el => { if (await deleteWebAsteroidRespawn(el) && state.lastPayload) renderState(state.lastPayload); },
  'clear-ready-respawns': async () => { if (await clearReadyWebAsteroidRespawns() && state.lastPayload) renderState(state.lastPayload); },
  'search-spansh-mining': () => searchWebSpanshMining(),
  'search-colonisation-supplier': () => searchWebColonisationSupplier(),
  'send-comms-preset': el => sendWebCommsPreset(el),
  'send-comms-custom': async () => { await sendWebCommsCustom(); if (state.lastPayload) renderState(state.lastPayload); },
  'save-comms-preset': async () => { if (await saveWebCommsPreset() && state.lastPayload) renderState(state.lastPayload); },
  'clear-comms-feed': async () => { if (await updateWebCommsSettings({ clearMessages: true }) && state.lastPayload) renderState(state.lastPayload); },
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
  'export-universal-csv': () => exportWebUniversalCsv(),
  'toggle-binds-trainer': () => toggleWebBindsTrainer(),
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
  'notoriety-adjust': async el => { if (el.dataset.arg && await adjustWebNotoriety(el.dataset.arg) && state.lastPayload) renderState(state.lastPayload); },
  'find-interstellar-factors': () => findWebInterstellarFactors(),
  'audit-slf-crew': async () => { if (await auditWebSlfCrew() && state.lastPayload) renderState(state.lastPayload); },
  'clear-post-mortem': async () => { if (await clearWebCombatPostMortem() && state.lastPayload) renderState(state.lastPayload); },
  'buckyball-control': async el => { if (el.dataset.arg && await controlWebBuckyball(el.dataset.arg) && state.lastPayload) renderState(state.lastPayload); },
  'buckyball-export-csv': () => exportWebBuckyballCsv(),
  'toggle-paint-guard': async () => { if (await toggleWebPaintGuard() && state.lastPayload) renderState(state.lastPayload); },
  'afk-guardian-control': async el => { if (el.dataset.arg && await controlWebAfkGuardian(el.dataset.arg) && state.lastPayload) renderState(state.lastPayload); },
  'jump-sandbox-preset': el => { if (el.dataset.arg) { applyWebJumpSandboxPreset(el.dataset.arg); recalculateWebJumpSandbox(); } },
  'quick-flip-find-ardent': () => findWebQuickFlipBuyer(),
  'generate-discovery-card': () => generateWebDiscoveryCard(),
  'open-discovery-card': () => openWebDiscoveryCard(),
  'reset-cadet-milestones': async () => { if (await controlWebCadetTutor({ reset: true }) && state.lastPayload) renderState(state.lastPayload); },
  'audit-cqc': async () => { if (await auditWebCqcHistory() && state.lastPayload) renderState(state.lastPayload); },
  'log-cqc-match': async () => { if (await logWebCqcMatch() && state.lastPayload) renderState(state.lastPayload); },
  'scan-codex-history': async () => { if (await scanWebCodexHistory() && state.lastPayload) renderState(state.lastPayload); },
  'toggle-lore-visited': async el => {
    const id = el.dataset.arg || '';
    const cur = el.dataset.visited === 'true';
    if (await toggleWebLoreVisited(id, cur) && state.lastPayload) renderState(state.lastPayload);
  },
  'rares-clear': () => clearWebRareGoods(),
  'copy-nearby-rare-system': el => { if (el.dataset.arg) copyWebNearbyRareSystem(el.dataset.arg); },
  'scan-commanders': () => scanWebCommanders(),
  'add-field-note': () => addWebFieldNote(),
  'delete-field-note': el => { if (el.dataset.arg) deleteWebFieldNote(el.dataset.arg); },
  'galnet-player': el => { if (el.dataset.arg) controlWebGalnetPlayer(el.dataset.arg); },
  'soundboard-preview': el => { if (el.dataset.arg) previewWebSoundboardCue(el.dataset.arg); },
  'copy-cheatsheet-system': el => { if (el.dataset.arg) copyWebCheatsheetSystem(el.dataset.arg); }
};

const CHANGE_ACTIONS = {
  'toggle-auto-context-deck': el => toggleWebAutoContextDeck(!!el.checked),
  'toggle-comms-translator': async el => { if (await updateWebCommsSettings({ translatorEnabled: !!el.checked }) && state.lastPayload) renderState(state.lastPayload); },
  'toggle-comms-tts': async el => { if (await updateWebCommsSettings({ speakTranslations: !!el.checked }) && state.lastPayload) renderState(state.lastPayload); },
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
  'toggle-local-tts-mirror': el => toggleWebLocalTtsMirror(!!el.checked),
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
  'cheatsheet-filter': () => refreshWebMaterialCheatsheet(),
  'nearby-rare-filter': () => refreshWebNearbyRareGoods(),
  'stored-modules-filter': () => renderWebStoredModulesRows(),
  'jump-sandbox-input': () => recalculateWebJumpSandbox(),
  'toggle-cadet-tutor': async el => { if (await controlWebCadetTutor({ enabled: !!el.checked }) && state.lastPayload) renderState(state.lastPayload); },
  'toggle-cadet-tts': async el => { if (await controlWebCadetTutor({ speakTts: !!el.checked }) && state.lastPayload) renderState(state.lastPayload); },
  'binds-trainer-filter-change': () => refreshWebBindsTrainer(0)
};

const INPUT_ACTIONS = {
  'ship-locker-filter': () => renderWebShipLockerFilter(),
  'preview-radio-volume': el => previewWebRadioVolume(el.value),
  'cheatsheet-filter': () => refreshWebMaterialCheatsheet(150),
  'nearby-rare-filter': () => refreshWebNearbyRareGoods(150),
  'stored-modules-filter': () => renderWebStoredModulesRows(),
  'jump-sandbox-input': () => recalculateWebJumpSandbox(),
  'binds-trainer-search-input': () => refreshWebBindsTrainer(150)
};

const ENTER_ACTIONS = {
  'lookup-galpedia': () => lookupWebGalpedia(),
  'send-ai-prompt': () => sendWebAiPrompt(),
  'send-comms-custom': async () => { await sendWebCommsCustom(); if (state.lastPayload) renderState(state.lastPayload); },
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

function invokeDelegatedAction(actionName, handler, el, e) {
  try {
    const result = handler(el, e);
    if (result && typeof result.then === 'function') {
      result.catch(err => {
        const msg = err?.message || String(err || 'Action failed');
        reportWebClientError(msg, `delegated:${actionName}`, err?.stack || '');
        showToast(`⚠ ${msg}`);
      });
    }
  } catch (err) {
    const msg = err?.message || String(err || 'Action failed');
    reportWebClientError(msg, `delegated:${actionName}`, err?.stack || '');
    showToast(`⚠ ${msg}`);
  }
}

function bindDelegatedEvents() {
  document.addEventListener('click', e => {
    const qtContainer = document.getElementById('webQuickToolsContainer');
    const qtMenu = document.getElementById('webQuickToolsMenu');
    if (qtMenu && !qtMenu.hidden && qtContainer && e.target instanceof Node && !qtContainer.contains(e.target)) {
      closeWebQuickToolsMenu();
    }
    const el = e.target instanceof Element ? e.target.closest('[data-action]') : null;
    if (!el) return;
    if (el.dataset.stopPropagation === 'true') e.stopPropagation();
    const actionName = el.dataset.action;
    const handler = CLICK_ACTIONS[actionName];
    if (handler) invokeDelegatedAction(actionName, handler, el, e);
  });

  document.addEventListener('change', e => {
    const el = e.target instanceof Element ? e.target.closest('[data-change-action]') : null;
    if (!el) return;
    const actionName = el.dataset.changeAction;
    const handler = CHANGE_ACTIONS[actionName];
    if (handler) invokeDelegatedAction(actionName, handler, el, e);
  });

  document.addEventListener('input', e => {
    const el = e.target instanceof Element ? e.target.closest('[data-input-action]') : null;
    if (!el) return;
    const actionName = el.dataset.inputAction;
    const handler = INPUT_ACTIONS[actionName];
    if (handler) invokeDelegatedAction(actionName, handler, el, e);
  });

  document.addEventListener('keydown', e => {
    if (e.key === 'Escape') {
      const qtMenu = document.getElementById('webQuickToolsMenu');
      if (qtMenu && !qtMenu.hidden) {
        closeWebQuickToolsMenu();
        document.getElementById('btnWebQuickTools')?.focus();
        return;
      }
    }
    if (!(e.target instanceof Element)) return;
    const keyTarget = e.target.closest('[data-keydown-action]');
    if (keyTarget) {
      const actionName = keyTarget.dataset.keydownAction;
      const handler = KEYDOWN_ACTIONS[actionName];
      if (handler) invokeDelegatedAction(actionName, handler, keyTarget, e);
    }
    if (e.key === 'Enter' && !e.isComposing) {
      const enterTarget = e.target.closest('[data-enter-action]');
      if (enterTarget) {
        const actionName = enterTarget.dataset.enterAction;
        const handler = ENTER_ACTIONS[actionName];
        if (handler) invokeDelegatedAction(actionName, handler, enterTarget, e);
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
      requestAnimationFrame(() => {
        if (document.querySelector('#tab-nav .module-section[data-section-key="route"].active'))
          renderWebRouteStarMap(state.lastPayload);
        if (document.querySelector('#tab-nav .module-section[data-section-key="exploration"].active'))
          renderWebExoRadar(state.lastPayload.state?.ExobiologyTracker);
      });
    }
  });
}

function bootstrap() {
  initGlobalErrorHandlers();
  registerPwaServiceWorker();
  initWebPwaTools();
  initWebLayoutEditor();
  initSubTabs();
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
