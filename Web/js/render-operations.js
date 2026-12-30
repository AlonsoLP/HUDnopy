// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-operations.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Web HUD operations, trade, synthesis, engineering, tactical telemetry, cadet, and CQC renderers.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { formatCount, formatText, renderTableRows } from './utils.js';
import { playWebAfkSirenBeep, triggerWebHaptic } from './audio-radio.js';
import { renderMemoized } from './render-helpers.js';
import { countTableBodyRows, setSubTabBadge } from './subtabs.js';

function formatUtcDateTime(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  const pad2 = n => String(n).padStart(2, '0');
  return `${d.getUTCFullYear()}-${pad2(d.getUTCMonth() + 1)}-${pad2(d.getUTCDate())} ${pad2(d.getUTCHours())}:${pad2(d.getUTCMinutes())}:${pad2(d.getUTCSeconds())}`;
}

function formatUtcTimeHms(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  const pad2 = n => String(n).padStart(2, '0');
  return `${pad2(d.getUTCHours())}:${pad2(d.getUTCMinutes())}:${pad2(d.getUTCSeconds())}`;
}

function formatLocalTimeHms(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  const pad2 = n => String(n).padStart(2, '0');
  return `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
}

function formatLocalDateTime(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  const pad2 = n => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

export function renderWebCommsHub(comms, langKey, operations) {
  const trEl = document.getElementById('chkWebCommsTranslator');
  const ttsEl = document.getElementById('chkWebCommsSpeakTts');
  const btnWrap = document.getElementById('webCommsQuickReplyButtons');
  const tbody = document.getElementById('webCommsFeedTableBody');
  if (!btnWrap || !tbody || !comms) return;

  if (trEl) trEl.checked = !!(comms.TranslatorEnabled ?? comms.translatorEnabled);
  if (ttsEl) ttsEl.checked = !!(comms.SpeakTranslations ?? comms.speakTranslations);

  const presets = comms.QuickReplies || comms.quickReplies || [];
  const presetSig = `${langKey}|` + presets.map(p => `${p.Id || p.id}:${p.Channel || p.channel}:${p.Label || p.label}:${p.Message || p.message || ''}`).join('|');
  renderMemoized('webCommsQuickReplyButtons', presetSig, () => {
    btnWrap.replaceChildren();
    presets.forEach(p => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'deck-button';
      btn.style.minHeight = '38px';
      btn.style.padding = '0 10px';
      btn.dataset.action = 'send-comms-preset';
      btn.dataset.presetId = p.Id || p.id || '';
      btn.title = p.Message || p.message || '';
      btn.textContent = `${p.Channel || p.channel || '/l'} ${p.Label || p.label || ''}`;
      btnWrap.append(btn);
    });
  });

  const msgs = comms.Messages || comms.messages || [];
  const msgSig = `${langKey}|` + msgs.map(m => `${m.Id || m.id}:${m.WasTranslated || m.wasTranslated}:${m.TranslatedText || m.translatedText || ''}`).join('|');
  renderMemoized('webCommsFeedTableBody', msgSig, () => {
    renderTableRows('webCommsFeedTableBody', msgs, [
      m => m.TimestampDisplay || m.timestampDisplay || '',
      m => m.Channel || m.channel || '',
      m => m.Sender || m.sender || '',
      m => m.OriginalText || m.originalText || '',
      m => (m.TranslatedText || m.translatedText || '') || '—'
    ], operations?.commsFeedEmpty || 'No incoming player chat messages yet.');
  });
}

export function renderWebSynthesisAdvisor(syn, langKey, operations) {
  const sumEl = document.getElementById('webSynthesisSummary');
  const warnEl = document.getElementById('webSynthesisEdgeWarning');
  const tbody = document.getElementById('webSynthesisAdvisorTableBody');
  if (!sumEl || !tbody || !syn) return;
  const summary = syn.Summary || syn.summary || '';
  const warn = syn.EdgeWarningBanner || syn.edgeWarningBanner || '';
  sumEl.textContent = summary;
  if (warnEl) {
    warnEl.textContent = warn;
    warnEl.hidden = !warn;
  }
  const rows = syn.Recipes || syn.recipes || [];
  const sig = `${langKey}|${summary}|` + rows.map(r => `${r.Id || r.id}:${r.CraftableCharges ?? r.craftableCharges}:${r.LimitingAvailable ?? r.limitingAvailable}`).join('|');
  renderMemoized('webSynthesisAdvisorTableBody', sig, () => {
    renderTableRows('webSynthesisAdvisorTableBody', rows, [
      r => r.Name || r.name || '',
      r => r.Tier || r.tier || '',
      r => r.ChargesDisplay || r.chargesDisplay || '×0',
      r => r.LimitingMaterial || r.limitingMaterial || '',
      r => r.IngredientsDisplay || r.ingredientsDisplay || ''
    ], operations?.synthesisEmpty || 'Materials inventory not loaded yet.');
  });
}

export function renderWebNotorietyAndSlfCrew(notoriety, slfCrew, langKey, operations) {
  const notSum = document.getElementById('webNotorietySummary');
  const notBadge = document.getElementById('webNotorietyBadge');
  if (notSum && notBadge && notoriety) {
    const canIf = !!(notoriety.CanUseInterstellarFactors ?? notoriety.canUseInterstellarFactors);
    notSum.textContent = notoriety.Summary || notoriety.summary || '';
    notBadge.textContent = notoriety.StatusBadge || notoriety.statusBadge || '';
    notBadge.style.color = canIf ? 'var(--hud-ok)' : 'var(--hud-danger)';
  }

  const crewWarn = document.getElementById('webSlfCrewWarning');
  const crewSum = document.getElementById('webSlfCrewSummary');
  const crewBody = document.getElementById('webSlfCrewTableBody');
  if (crewSum && crewBody && slfCrew) {
    const warnText = slfCrew.WarningBanner || slfCrew.warningBanner || '';
    if (crewWarn) {
      crewWarn.textContent = warnText;
      crewWarn.hidden = !warnText;
    }
    const summary = slfCrew.ActivePilotSummary || slfCrew.activePilotSummary || '';
    crewSum.textContent = summary;
    const rows = slfCrew.CrewMembers || slfCrew.crewMembers || [];
    const sig = `${langKey}|${summary}|` + rows.map(c => `${c.CrewId ?? c.crewId}:${c.RankName || c.rankName}:${c.StatusBadge || c.statusBadge}:${c.TotalWagesPaid ?? c.totalWagesPaid}:${c.FighterLaunches ?? c.fighterLaunches}:${c.FighterLosses ?? c.fighterLosses}`).join('|');
    renderMemoized('webSlfCrewTableBody', sig, () => {
      renderTableRows('webSlfCrewTableBody', rows, [
        c => c.Name || c.name || '',
        c => c.RankName || c.rankName || '',
        c => c.StatusBadge || c.statusBadge || '',
        c => c.TotalWagesDisplay || c.totalWagesDisplay || '0 CR',
        c => formatCount(c.FighterLaunches ?? c.fighterLaunches ?? 0),
        c => formatCount(c.FighterLosses ?? c.fighterLosses ?? 0)
      ], operations?.slfCrewEmpty || 'No NPC crew recorded yet.');
    });
  }
}

export function renderWebStoredModulesRows(payload = state.lastPayload) {
  if (!payload || !payload.state) return;
  const langKey = state.sectionLanguage || 'en-GB';
  const storedAnalysis = payload.storedModulesAnalysis;
  const sumEl = document.getElementById('webStoredModulesSummary');
  if (sumEl && storedAnalysis) {
    sumEl.textContent = storedAnalysis.Summary || storedAnalysis.summary || '';
  }
  const sourceRows = (storedAnalysis && (storedAnalysis.FilteredRows || storedAnalysis.filteredRows))
    || (Array.isArray(payload.state.StoredModules) ? payload.state.StoredModules : []);
  const rawQ = (document.getElementById('webStoredModulesSearch')?.value || '').trim();
  const q = rawQ ? rawQ.toLowerCase() : '';
  const engOnly = !!document.getElementById('chkWebStoredModEng')?.checked;
  const dupOnly = !!document.getElementById('chkWebStoredModDup')?.checked;

  let sig = `${langKey}|${q}|${engOnly ? 1 : 0}|${dupOnly ? 1 : 0}|`;
  for (let i = 0; i < sourceRows.length; i++) {
    const m = sourceRows[i];
    const eng = (m.Engineering ?? m.engineering ?? '').trim();
    const isEng = eng.length > 0 && eng !== '—';
    const isDup = !!(m.IsDuplicate ?? m.isDuplicate);
    if (engOnly && !isEng) continue;
    if (dupOnly && !isDup) continue;
    if (q) {
      const haystack = `${m.DisplayName || m.displayName || ''} ${m.Name || m.name || ''} ${eng} ${m.StarSystem || m.starSystem || ''} ${m.StationName || m.stationName || ''}`.toLowerCase();
      if (!haystack.includes(q)) continue;
    }
    sig += `${m.DisplayName || m.displayName || m.Name || m.name}:${m.Engineering || m.engineering || ''}:${m.Hot || m.hot ? 1 : 0}:${m.StarSystem || m.starSystem || ''}:${m.StationName || m.stationName || ''}:${m.IsCarrier ?? m.isCarrier ? 1 : 0}:${m.TransferDisplay || m.transferDisplay || ''}:${m.DuplicateBadge || m.duplicateBadge || ''}:${m.PriceDisplay || m.priceDisplay || ''}|`;
  }
  renderMemoized('webStoredModulesTableBody', sig, () => {
    const filtered = [];
    for (let i = 0; i < sourceRows.length; i++) {
      const m = sourceRows[i];
      const eng = (m.Engineering ?? m.engineering ?? '').trim();
      const isEng = eng.length > 0 && eng !== '—';
      const isDup = !!(m.IsDuplicate ?? m.isDuplicate);
      if (engOnly && !isEng) continue;
      if (dupOnly && !isDup) continue;
      if (q) {
        const haystack = `${m.DisplayName || m.displayName || ''} ${m.Name || m.name || ''} ${eng} ${m.StarSystem || m.starSystem || ''} ${m.StationName || m.stationName || ''}`.toLowerCase();
        if (!haystack.includes(q)) continue;
      }
      filtered.push(m);
    }
    renderTableRows('webStoredModulesTableBody', filtered, [
      m => m.DisplayName || m.displayName || m.Name || m.name || '---',
      m => (m.Engineering || m.engineering || '—') + (m.Hot || m.hot ? ' [HOT]' : ''),
      m => m.StarSystem || m.starSystem || '---',
      m => (m.IsCarrier ?? m.isCarrier) ? `🛸 ${m.StationName || m.stationName || '---'}` : (m.StationName || m.stationName || '---'),
      m => m.TransferDisplay || m.transferDisplay || '—',
      m => m.DuplicateBadge || m.duplicateBadge || '—',
      m => m.PriceDisplay || m.priceDisplay || '—'
    ], '');
  });
  setSubTabBadge('inv-outfitting', 'stored', countTableBodyRows('webStoredModulesTableBody'));
}

export function renderWebCombatPostMortem(pm, langKey, operations) {
  const sumEl = document.getElementById('webPostMortemSummary');
  const detEl = document.getElementById('webPostMortemDetails');
  const modEl = document.getElementById('webPostMortemModules');
  const tbody = document.getElementById('webPostMortemTimelineBody');
  if (!sumEl || !tbody) return;
  if (!pm) {
    sumEl.textContent = (operations && operations.postMortemEmptySummary) || 'No combat post-mortem incidents recorded.';
    if (detEl) detEl.hidden = true;
    if (modEl) modEl.hidden = true;
    renderMemoized('webPostMortemTimelineBody', `${langKey}|empty`, () => {
      renderTableRows('webPostMortemTimelineBody', [], [], '—');
    });
    return;
  }

  const summary = pm.Summary || pm.summary || '';
  sumEl.textContent = summary;
  const latest = pm.LatestReport || pm.latestReport || null;
  if (latest) {
    const ts = latest.TimestampDisplay || latest.timestampDisplay || formatUtcDateTime(latest.TimestampUtc || latest.timestampUtc);
    const sysName = latest.SystemName || latest.systemName || '—';
    const shipName = latest.ShipName || latest.shipName || '';
    const shipType = latest.ShipType || latest.shipType || '';
    const loc = latest.LocationShipDisplay || latest.locationShipDisplay || (shipType ? `${sysName} · ${shipName} (${shipType})` : sysName);
    const rebuy = formatCount(latest.RebuyCostCredits ?? latest.rebuyCostCredits ?? 0);
    const carto = formatCount(latest.LostCartographyCredits ?? latest.lostCartographyCredits ?? 0);
    const exo = formatCount(latest.LostExobiologyCredits ?? latest.lostExobiologyCredits ?? 0);
    const bounties = formatCount(latest.LostBountiesCredits ?? latest.lostBountiesCredits ?? 0);
    if (detEl) {
      detEl.textContent = formatText(
        (operations && operations.postMortemDetailsFmt) || '{0} · {1} · Rebuy: {2} CR · Carto: {3} CR · Exo: {4} CR · Bounties: {5} CR',
        ts, loc, rebuy, carto, exo, bounties);
      detEl.hidden = false;
    }
    const failedMods = latest.FailedModulesOrder || latest.failedModulesOrder || [];
    if (modEl) {
      modEl.textContent = failedMods.length > 0
        ? (latest.FailedModulesDisplay || latest.failedModulesDisplay || failedMods.join(' → '))
        : ((operations && operations.postMortemNoModules) || 'No degraded modules recorded');
      modEl.hidden = false;
    }
    const timeline = latest.Timeline || latest.timeline || [];
    const entryTimeOf = e => e.TimeDisplay || e.timeDisplay || formatUtcTimeHms(e.TimestampUtc || e.timestampUtc);
    const entryValueOf = e => {
      const explicit = e.ValueDisplay || e.valueDisplay;
      if (explicit) return explicit;
      const val = e.ValuePercent ?? e.valuePercent;
      return val != null ? `${Math.round(Number(val))}%` : '—';
    };
    const sig = `${langKey}|${summary}|` + timeline.map(e => `${entryTimeOf(e)}:${e.EventType || e.eventType}:${e.Summary || e.summary}:${entryValueOf(e)}`).join('|');
    renderMemoized('webPostMortemTimelineBody', sig, () => {
      renderTableRows('webPostMortemTimelineBody', timeline, [
        entryTimeOf,
        e => e.EventType || e.eventType || '—',
        e => e.Summary || e.summary || '',
        entryValueOf
      ], '—');
    });
  } else {
    if (detEl) detEl.hidden = true;
    if (modEl) modEl.hidden = true;
    renderMemoized('webPostMortemTimelineBody', `${langKey}|empty`, () => {
      renderTableRows('webPostMortemTimelineBody', [], [], '—');
    });
  }
}

export function renderWebUnlockRoadmap(roadmap, langKey, operations) {
  const sumEl = document.getElementById('webUnlockRoadmapSummary');
  const tbody = document.getElementById('webUnlockRoadmapTableBody');
  if (!sumEl || !tbody) return;
  if (!roadmap) {
    sumEl.textContent = '';
    renderMemoized('webUnlockRoadmapTableBody', `${langKey}|empty`, () => {
      renderTableRows('webUnlockRoadmapTableBody', [], [], '—');
    });
    return;
  }

  const summary = roadmap.Summary || roadmap.summary || '';
  sumEl.textContent = summary;
  const rows = roadmap.Rows || roadmap.rows || [];
  const sig = `${langKey}|${summary}|` + rows.map(r => `${r.Id || r.id}:${r.StatusBadge || r.statusBadge}:${r.CompletionDisplay || r.completionDisplay}:${r.MissingDisplay || r.missingDisplay || ''}:${r.PrereqDisplay || r.prereqDisplay || ''}`).join('|');
  renderMemoized('webUnlockRoadmapTableBody', sig, () => {
    renderTableRows('webUnlockRoadmapTableBody', rows, [
      r => r.Category || r.category || '',
      r => r.TargetName || r.targetName || '',
      r => r.RegionOrBroker || r.regionOrBroker || '',
      r => r.StatusBadge || r.statusBadge || '',
      r => r.CompletionDisplay || r.completionDisplay || '0%',
      r => r.MissingDisplay || r.missingDisplay || '—',
      r => r.PrereqDisplay || r.prereqDisplay || '—'
    ], (operations && operations.engineersEmpty) || '—');
  });
}

let _webAfkPrevAlarmActive = false;

export function renderWebAfkGuardian(afk) {
  const badge = document.getElementById('webAfkGuardianBadge');
  const sum = document.getElementById('webAfkGuardianSummary');
  const reasons = document.getElementById('webAfkGuardianReasons');
  const ackBtn = document.getElementById('btnWebAfkAck');
  const toggleBtn = document.getElementById('btnWebAfkToggle');
  if (!sum || !badge) return;
  if (!afk) {
    sum.textContent = '';
    badge.textContent = (state.flightTranslations && state.flightTranslations.afkStandbyBadge) || 'STANDBY';
    if (ackBtn) ackBtn.hidden = true;
    if (reasons) { reasons.textContent = ''; reasons.hidden = true; }
    _webAfkPrevAlarmActive = false;
    return;
  }

  const enabled = !!(afk.Enabled ?? afk.enabled);
  const alarm = !!(afk.AlarmActive ?? afk.alarmActive);
  badge.textContent = afk.StatusBadge || afk.statusBadge || (state.flightTranslations && state.flightTranslations.afkStandbyBadge) || 'STANDBY';
  badge.style.color = alarm ? 'var(--hud-danger)' : (enabled ? 'var(--hud-ok)' : 'var(--hud-secondary)');
  sum.textContent = afk.Summary || afk.summary || '';
  if (toggleBtn) toggleBtn.style.opacity = enabled ? '1' : '0.78';
  if (ackBtn) ackBtn.hidden = !alarm;

  const list = afk.TriggeredReasons || afk.triggeredReasons || [];
  if (reasons) {
    reasons.textContent = list.join(' · ');
    reasons.hidden = list.length === 0;
  }
  if (alarm && !_webAfkPrevAlarmActive) {
    playWebAfkSirenBeep();
    triggerWebHaptic('warn');
  }
  _webAfkPrevAlarmActive = alarm;
}

export function renderWebQuickFlip(qf, langKey, operations) {
  const sum = document.getElementById('webQuickFlipSummary');
  const tbody = document.getElementById('webQuickFlipTableBody');
  const btn = document.getElementById('btnWebQuickFlipArdent');
  if (!sum || !tbody) return;
  if (!qf) {
    sum.textContent = '';
    if (btn) btn.disabled = true;
    renderMemoized('webQuickFlipTableBody', `${langKey}|empty`, () => {
      renderTableRows('webQuickFlipTableBody', [], [], '—');
    });
    return;
  }
  const rows = qf.Items || qf.items || [];
  if (btn) btn.disabled = rows.length === 0;
  const summary = qf.Summary || qf.summary || '';
  sum.textContent = summary;
  const sig = `${langKey}|${summary}|` + rows.map(r => `${r.CommodityKey || r.commodityKey}:${r.BuyPrice ?? r.buyPrice}:${r.MeanPriceDisplay || r.meanPriceDisplay || ''}:${r.DiscountDisplay || r.discountDisplay || ''}:${r.ProfitDisplay || r.profitDisplay || ''}`).join('|');
  renderMemoized('webQuickFlipTableBody', sig, () => {
    renderTableRows('webQuickFlipTableBody', rows, [
      r => r.DisplayName || r.displayName || '',
      r => r.BuyPriceDisplay || r.buyPriceDisplay || '',
      r => r.MeanPriceDisplay || r.meanPriceDisplay || '',
      r => r.DiscountDisplay || r.discountDisplay || '',
      r => r.ProfitDisplay || r.profitDisplay || ''
    ], (operations && operations.quickFlipEmptySummary) || 'No bargains');
  });
}

export function renderWebCadetTutor(cadet, langKey) {
  const chkEn = document.getElementById('chkWebCadetEnable');
  const chkTts = document.getElementById('chkWebCadetTts');
  const sum = document.getElementById('webCadetSummary');
  const latest = document.getElementById('webCadetLatestTip');
  const tbody = document.getElementById('webCadetTipsTableBody');
  if (!sum || !tbody) return;
  if (!cadet) {
    sum.textContent = '';
    if (latest) latest.textContent = '';
    return;
  }
  if (chkEn) chkEn.checked = !!(cadet.Enabled ?? cadet.enabled);
  if (chkTts) chkTts.checked = !!(cadet.SpeakTts ?? cadet.speakTts);
  const summary = cadet.Summary || cadet.summary || '';
  sum.textContent = summary;
  const ltTitle = cadet.LatestTipTitle || cadet.latestTipTitle || '';
  const ltBody = cadet.LatestTipText || cadet.latestTipText || '';
  if (latest) latest.textContent = ltTitle ? `${ltTitle}: ${ltBody}` : '';
  const rows = cadet.RecentTips || cadet.recentTips || [];
  const tipTimeOf = t => t.TimeDisplay || t.timeDisplay || formatLocalTimeHms(t.TriggeredAtUtc || t.triggeredAtUtc);
  const sig = `${langKey}|${summary}|` + rows.map(t => `${t.MilestoneId || t.milestoneId}:${t.TriggeredAtUtc || t.triggeredAtUtc}`).join('|');
  renderMemoized('webCadetTipsTableBody', sig, () => {
    renderTableRows('webCadetTipsTableBody', rows, [
      tipTimeOf,
      t => t.Title || t.title || '',
      t => t.Explanation || t.explanation || ''
    ], '—');
  });
}

export function renderWebCqcTracker(cqc, langKey, operations) {
  const sum = document.getElementById('webCqcSummary');
  const det = document.getElementById('webCqcDetails');
  const tbody = document.getElementById('webCqcMatchesTableBody');
  if (!sum || !tbody) return;
  if (!cqc) {
    sum.textContent = '';
    if (det) det.textContent = '';
    return;
  }
  const summary = cqc.Summary || cqc.summary || '';
  sum.textContent = summary;
  const cr = formatCount(cqc.CreditsEarned ?? cqc.creditsEarned ?? 0);
  const tm = cqc.TimePlayedDisplay || cqc.timePlayedDisplay || '0h 00m';
  const sk = cqc.SessionKills ?? cqc.sessionKills ?? 0;
  const sd = cqc.SessionDeaths ?? cqc.sessionDeaths ?? 0;
  const live = (cqc.InCqcSessionNow ?? cqc.inCqcSessionNow)
    ? ((operations && operations.cqcLiveArenaSuffix) || ' · LIVE ARENA')
    : '';
  if (det) {
    det.textContent = formatText(
      (operations && operations.cqcDetailsFmt) || 'Credits: {0} CR · Time: {1} · Session: {2}K/{3}D',
      cr, tm, sk, sd) + live;
  }
  const rows = cqc.RecentMatches || cqc.recentMatches || [];
  const matchTimeOf = m => m.TimeDisplay || m.timeDisplay || formatLocalDateTime(m.TimestampUtc || m.timestampUtc);
  const matchScoreOf = m => m.ScoreDisplay || m.scoreDisplay || `${m.Kills ?? m.kills ?? 0}K / ${m.Deaths ?? m.deaths ?? 0}D`;
  const matchOutcomeOf = m => m.OutcomeDisplay || m.outcomeDisplay || ((m.Won ?? m.won) ? 'WIN' : 'LOSS');
  const sig = `${langKey}|${summary}|` + rows.map(m => `${matchTimeOf(m)}:${m.MapName || m.mapName}:${m.Kills ?? m.kills}:${m.Deaths ?? m.deaths}:${m.Won ?? m.won}`).join('|');
  renderMemoized('webCqcMatchesTableBody', sig, () => {
    renderTableRows('webCqcMatchesTableBody', rows, [
      matchTimeOf,
      m => m.ModeName || m.modeName || 'CQC',
      m => m.MapName || m.mapName || '',
      matchScoreOf,
      matchOutcomeOf
    ], (operations && operations.cqcEmptyMatches) || 'No CQC match notes recorded');
  });
}
