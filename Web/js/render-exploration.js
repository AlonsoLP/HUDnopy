// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-exploration.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Web HUD exploration, astrophoto, codex, lore radar, buckyball, jump sandbox, and pad guard renderers.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { formatText, renderTableRows } from './utils.js';
import { renderMemoized } from './render-helpers.js';

export function renderWebAstrophotography(astro, langKey) {
  const card = document.getElementById('webAstrophotographyCard');
  const sumEl = document.getElementById('webAstrophotographySummary');
  const tbody = document.getElementById('webAstrophotographyTableBody');
  if (!card || !sumEl || !tbody) return;
  const opps = astro ? (astro.Opportunities || astro.opportunities || []) : [];
  card.hidden = false;
  if (opps.length === 0) {
    sumEl.textContent = '';
    renderMemoized('webAstrophotographyTableBody', `${langKey}|empty`, () => {
      renderTableRows('webAstrophotographyTableBody', [], [], '—');
    });
    return;
  }
  card.hidden = false;
  const summaryText = astro.Summary || astro.summary || '';
  sumEl.textContent = summaryText;
  const sig = `${langKey}|${summaryText}|` + opps.map(o => `${o.Kind || o.kind}:${o.PrimaryBody || o.primaryBody}:${o.SecondaryBody || o.secondaryBody}:${o.SeparationDisplay || o.separationDisplay || ''}:${o.EtaDisplay || o.etaDisplay}:${o.ScoreDisplay || o.scoreDisplay}:${o.Summary || o.summary || ''}`).join('|');
  renderMemoized('webAstrophotographyTableBody', sig, () => {
    renderTableRows('webAstrophotographyTableBody', opps, [
      o => o.KindBadge || o.kindBadge || o.Kind || o.kind || '',
      o => o.PrimaryBody || o.primaryBody || '',
      o => o.SecondaryBody || o.secondaryBody || '',
      o => o.SeparationDisplay || o.separationDisplay || '',
      o => o.EtaDisplay || o.etaDisplay || '—',
      o => o.ScoreDisplay || o.scoreDisplay || '',
      o => o.Summary || o.summary || ''
    ], '');
  });
}

export function renderWebCodexTracker(codex, langKey) {
  const sumEl = document.getElementById('webCodexSummary');
  const tbody = document.getElementById('webCodexRegionsTableBody');
  if (!sumEl || !tbody) return;
  const summary = codex ? (codex.Summary || codex.summary || '') : '';
  sumEl.textContent = summary;
  const regions = codex ? (codex.Regions || codex.regions || []) : [];
  const sig = `${langKey}|${summary}|` + regions.map(r => `${r.RegionName || r.regionName}:${r.DiscoveredCount ?? r.discoveredCount ?? 0}:${r.IsCurrentRegion ?? r.isCurrentRegion}:${r.MissingHighlights || r.missingHighlights || ''}`).join('|');
  renderMemoized('webCodexRegionsTableBody', sig, () => {
    renderTableRows('webCodexRegionsTableBody', regions, [
      r => (r.IsCurrentRegion ?? r.isCurrentRegion ? '★ ' : '') + (r.RegionName || r.regionName || ''),
      r => `${r.DiscoveredCount ?? r.discoveredCount ?? 0} (${Math.round(Number(r.CompletionPercent ?? r.completionPercent ?? 0))}%)`,
      r => r.MissingHighlights || r.missingHighlights || ''
    ], '—');
  });
}

export function renderWebLoreRadar(lore, langKey) {
  const sumEl = document.getElementById('webLoreSummary');
  const alertEl = document.getElementById('webLoreAlertBanner');
  const tbody = document.getElementById('webLoreRadarTableBody');
  if (!sumEl || !tbody) return;
  const summary = lore ? (lore.Summary || lore.summary || '') : '';
  sumEl.textContent = summary;
  const banner = lore ? (lore.AlertBanner || lore.alertBanner || '') : '';
  if (alertEl) {
    alertEl.hidden = !banner;
    alertEl.textContent = banner;
  }
  const rows = lore ? (lore.NearestLandmarks || lore.nearestLandmarks || []) : [];
  const sig = `${langKey}|${summary}|${banner}|` + rows.map(r => `${r.Id || r.id}:${r.SystemName || r.systemName}:${r.DistanceLy ?? r.distanceLy}:${r.IsVisited ?? r.isVisited}:${r.WithinAlertRadius ?? r.withinAlertRadius}`).join('|');
  renderMemoized('webLoreRadarTableBody', sig, () => {
    tbody.replaceChildren();
    if (rows.length === 0) {
      const tr = document.createElement('tr');
      const td = document.createElement('td');
      td.colSpan = 6;
      td.textContent = '—';
      tr.append(td);
      tbody.append(tr);
      return;
    }
    rows.forEach(r => {
      const tr = document.createElement('tr');
      const distRaw = Number(r.DistanceLy ?? r.distanceLy ?? 999999);
      const distText = Number.isFinite(distRaw) && distRaw < 999999 ? `${distRaw.toFixed(1)} LY` : '—';
      const isVisited = !!(r.IsVisited ?? r.isVisited);
      const isNear = !!(r.WithinAlertRadius ?? r.withinAlertRadius);
      const badge = isVisited ? '✓ Visited' : (isNear ? '📡 NEARBY (<50 LY)' : 'Unvisited');

      [r.Category || r.category || '', r.Name || r.name || '', r.SystemName || r.systemName || '', distText].forEach(val => {
        const td = document.createElement('td');
        td.textContent = val;
        tr.append(td);
      });

      const statusTd = document.createElement('td');
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'deck-button';
      btn.style.minHeight = '38px';
      btn.style.padding = '0 10px';
      btn.dataset.action = 'toggle-lore-visited';
      btn.dataset.arg = String(r.Id || r.id || '');
      btn.dataset.visited = isVisited ? 'true' : 'false';
      btn.textContent = badge;
      statusTd.append(btn);
      tr.append(statusTd);

      const detailTd = document.createElement('td');
      detailTd.textContent = r.LoreTeaser || r.loreTeaser || '';
      tr.append(detailTd);

      tbody.append(tr);
    });
  });
}

export function renderWebBuckyballTimer(bucky, langKey, flight) {
  const badgeEl = document.getElementById('webBuckyballBadge');
  const sumEl = document.getElementById('webBuckyballSummary');
  const dockEl = document.getElementById('webBuckyballDockingInfo');
  const splitsBody = document.getElementById('webBuckyballSplitsBody');
  const pbsBody = document.getElementById('webBuckyballPbsBody');
  if (!sumEl || !splitsBody || !pbsBody) return;
  if (!bucky) {
    sumEl.textContent = '';
    if (badgeEl) badgeEl.textContent = state.flightTranslations?.buckyballIdleBadge || 'IDLE';
    if (dockEl) dockEl.textContent = '';
    renderMemoized('webBuckyballSplitsBody', `${langKey}|empty`, () => renderTableRows('webBuckyballSplitsBody', [], [], '—'));
    renderMemoized('webBuckyballPbsBody', `${langKey}|empty`, () => renderTableRows('webBuckyballPbsBody', [], [], '—'));
    return;
  }

  if (badgeEl) badgeEl.textContent = bucky.RunStatusBadge || bucky.runStatusBadge || state.flightTranslations?.buckyballIdleBadge || 'IDLE';
  const summary = bucky.Summary || bucky.summary || '';
  sumEl.textContent = summary;
  if (dockEl) {
    const ship = bucky.CurrentShipType || bucky.currentShipType || '—';
    const station = bucky.ActiveStationTarget || bucky.activeStationTarget || '—';
    const dockDisp = bucky.CurrentDockingDisplay || bucky.currentDockingDisplay || '0.0 s';
    dockEl.textContent = formatText(state.flightTranslations?.buckyballDockMetaFmt || '{0} · {1} · Dock: {2}', ship, station, dockDisp);
  }

  const formatBuckySec = sec => `${Math.max(0, Number(sec || 0)).toFixed(1)} s`;
  const formatBuckyElapsed = sec => {
    const safe = Math.max(0, Number.isFinite(Number(sec)) ? Number(sec) : 0);
    const totalTenths = Math.floor(safe * 10 + 1e-6);
    const tenths = totalTenths % 10;
    const totalSec = Math.floor(totalTenths / 10);
    const whole = totalSec % 60;
    const mins = Math.floor(totalSec / 60) % 60;
    const hrs = Math.floor(totalSec / 3600);
    return `${String(hrs).padStart(2, '0')}:${String(mins).padStart(2, '0')}:${String(whole).padStart(2, '0')}.${tenths}`;
  };
  const splitDisplayOf = sp => sp.SplitDisplay || sp.splitDisplay || formatBuckySec(sp.SplitSeconds ?? sp.splitSeconds);
  const elapsedDisplayOf = sp => sp.ElapsedDisplay || sp.elapsedDisplay || formatBuckyElapsed(sp.ElapsedSeconds ?? sp.elapsedSeconds);
  const pbScopeOf = pb => {
    const raw = pb.ScopeDisplay || pb.scopeDisplay;
    if (raw) return raw;
    const ship = pb.ShipType || pb.shipType || '';
    const st = pb.StationType || pb.stationType || '';
    return st ? `${ship} · ${st}` : ship;
  };
  const pbBestTimeOf = pb => pb.BestTimeDisplay || pb.bestTimeDisplay || formatBuckySec(pb.BestDockingSeconds ?? pb.bestDockingSeconds);

  const splits = bucky.CurrentSplits || bucky.currentSplits || [];
  const splitsSig = `${langKey}|${summary}|` + splits.map(sp => `${sp.JumpIndex ?? sp.jumpIndex}:${sp.SystemName || sp.systemName}:${splitDisplayOf(sp)}:${elapsedDisplayOf(sp)}`).join('|');
  renderMemoized('webBuckyballSplitsBody', splitsSig, () => {
    renderTableRows('webBuckyballSplitsBody', splits, [
      sp => String(sp.JumpIndex ?? sp.jumpIndex ?? ''),
      sp => sp.SystemName || sp.systemName || '—',
      sp => sp.StarClass || sp.starClass || '—',
      splitDisplayOf,
      elapsedDisplayOf
    ], (flight && flight.buckyballEmptySplits) || 'No splits recorded yet');
  });

  const pbs = bucky.PersonalBests || bucky.personalBests || [];
  const pbsSig = `${langKey}|` + pbs.map(pb => `${pbScopeOf(pb)}:${pb.BestStationName || pb.bestStationName}:${pbBestTimeOf(pb)}`).join('|');
  renderMemoized('webBuckyballPbsBody', pbsSig, () => {
    renderTableRows('webBuckyballPbsBody', pbs, [
      pbScopeOf,
      pb => pb.BestStationName || pb.bestStationName || '—',
      pb => pb.BestSystemName || pb.bestSystemName || '—',
      pbBestTimeOf
    ], (flight && flight.buckyballEmptyPbs) || 'No docking records saved yet');
  });
}

export function renderWebJumpSandbox(sandbox, langKey, flight) {
  const cargoInp = document.getElementById('webJumpSandboxCargo');
  const fuelInp = document.getElementById('webJumpSandboxFuel');
  const resEl = document.getElementById('webJumpSandboxResult');
  if (!cargoInp || !fuelInp || !resEl) return;
  if (!sandbox) {
    resEl.textContent = '';
    return;
  }
  state.lastJumpSandboxTelemetry = sandbox;
  const maxCargo = Math.max(1, Number(sandbox.CargoCapacityTons ?? sandbox.cargoCapacityTons ?? 64));
  const maxFuel = Math.max(1, Number(sandbox.FuelMaxTons ?? sandbox.fuelMaxTons ?? 32));
  const prevCap = Number(cargoInp.dataset.prevCap || 0);
  const prevFuelMax = Number(fuelInp.dataset.prevFuelMax || 0);
  cargoInp.max = String(maxCargo);
  fuelInp.max = String(maxFuel);
  if (prevCap !== maxCargo || prevFuelMax !== maxFuel) {
    cargoInp.value = String(Math.min(maxCargo, Math.max(0, Number(sandbox.CurrentCargoTons ?? sandbox.currentCargoTons ?? 0))));
    fuelInp.value = String(Math.min(maxFuel, Math.max(0, Number(sandbox.FuelMainTons ?? sandbox.fuelMainTons ?? 8))));
    cargoInp.dataset.prevCap = String(maxCargo);
    fuelInp.dataset.prevFuelMax = String(maxFuel);
  }
  recalculateWebJumpSandbox(flight);
}

export function recalculateWebJumpSandbox(flight = state.flightTranslations) {
  const tel = state.lastJumpSandboxTelemetry;
  const cargoInp = document.getElementById('webJumpSandboxCargo');
  const fuelInp = document.getElementById('webJumpSandboxFuel');
  const boostSel = document.getElementById('webJumpSandboxBoost');
  const cargoValEl = document.getElementById('webJumpSandboxCargoVal');
  const fuelValEl = document.getElementById('webJumpSandboxFuelVal');
  const resEl = document.getElementById('webJumpSandboxResult');
  if (!cargoInp || !fuelInp || !resEl) return;

  const cargo = Math.max(0, Number(cargoInp.value || 0));
  const fuel = Math.max(0, Number(fuelInp.value || 0));
  const boost = boostSel ? boostSel.value : 'none';
  const sandboxSig = !tel
    ? `${state.sectionLanguage || ''}|${cargo}|${fuel}|${boost}|none`
    : `${state.sectionLanguage || ''}|${cargo}|${fuel}|${boost}|${flight?.jumpSandboxResultFmt || ''}|${tel.UnladenMassTons ?? tel.unladenMassTons ?? ''}|${tel.MaxJumpRangeLy ?? tel.maxJumpRangeLy ?? ''}|${tel.FuelReserveTons ?? tel.fuelReserveTons ?? ''}|${tel.FsdMaxFuelPerJumpTons ?? tel.fsdMaxFuelPerJumpTons ?? ''}|${tel.FsdBoosterBonusLy ?? tel.fsdBoosterBonusLy ?? ''}|${tel.NextRouteJumpLy ?? tel.nextRouteJumpLy ?? ''}|${tel.FuelMaxTons ?? tel.fuelMaxTons ?? ''}|${tel.CargoCapacityTons ?? tel.cargoCapacityTons ?? ''}`;
  if (state.renderSigs.get('webJumpSandbox') === sandboxSig) return;
  state.renderSigs.set('webJumpSandbox', sandboxSig);
  if (cargoValEl) cargoValEl.textContent = `${Math.round(cargo)} t`;
  if (fuelValEl) fuelValEl.textContent = `${fuel.toFixed(1)} t`;
  if (!tel) {
    resEl.textContent = '';
    return;
  }

  const rawUnladen = Number(tel.UnladenMassTons ?? tel.unladenMassTons);
  const unladen = Number.isFinite(rawUnladen) ? Math.max(0, rawUnladen) : 0;
  const rawMaxUnladen = Number(tel.MaxJumpRangeLy ?? tel.maxJumpRangeLy);
  const maxUnladenLy = Number.isFinite(rawMaxUnladen) ? Math.max(0, rawMaxUnladen) : 0;
  const rawResFuel = Number(tel.FuelReserveTons ?? tel.fuelReserveTons);
  const resFuel = Number.isFinite(rawResFuel) ? Math.max(0, rawResFuel) : 0;
  const rawMaxPerJump = Number(tel.FsdMaxFuelPerJumpTons ?? tel.fsdMaxFuelPerJumpTons);
  const maxPerJump = Number.isFinite(rawMaxPerJump) && rawMaxPerJump > 0.1 ? rawMaxPerJump : 5.0;
  const rawBooster = Number(tel.FsdBoosterBonusLy ?? tel.fsdBoosterBonusLy);
  const boosterBonus = Number.isFinite(rawBooster) ? Math.max(0, rawBooster) : 0;
  const rawNextRoute = Number(tel.NextRouteJumpLy ?? tel.nextRouteJumpLy);
  const nextRouteLy = Number.isFinite(rawNextRoute) ? Math.max(0, rawNextRoute) : 0;
  const rawFuelMax = Number(tel.FuelMaxTons ?? tel.fuelMaxTons);
  const safeMaxFuel = Number.isFinite(rawFuelMax) ? Math.max(0, rawFuelMax) : 0;
  const rawCargoCap = Number(tel.CargoCapacityTons ?? tel.cargoCapacityTons);
  const safeCargoCap = Number.isFinite(rawCargoCap) ? Math.max(1000, rawCargoCap) : 1000;
  const safeCargo = Math.max(0, Math.min(safeCargoCap, Number.isFinite(Number(cargo)) ? Number(cargo) : 0));
  const safeFuel = safeMaxFuel > 0
    ? Math.max(0, Math.min(safeMaxFuel, Number.isFinite(Number(fuel)) ? Number(fuel) : 0))
    : Math.max(0, Number.isFinite(Number(fuel)) ? Number(fuel) : 0);

  const calcSingle = (mFuel) => {
    if (unladen <= 0 || maxUnladenLy <= 0 || mFuel + resFuel <= 0.05) return 0;
    const baseRange = Math.max(0, maxUnladenLy - boosterBonus);
    const refMass = unladen + maxPerJump;
    const actMass = unladen + mFuel + resFuel + safeCargo;
    const massRatio = refMass / Math.max(1, actMass);
    const pFactor = mFuel > 0 && mFuel < maxPerJump ? Math.pow(mFuel / maxPerJump, 1 / 2.35) : (mFuel <= 0 ? 0 : 1);
    let ly = baseRange * massRatio * pFactor;
    if (mFuel >= 0.05 && boosterBonus > 0) ly += boosterBonus * (mFuel < maxPerJump ? pFactor : 1);
    return Math.max(0, Math.round(ly * 100) / 100);
  };

  let rem = safeFuel;
  let jumps = 0;
  let totalLy = 0;
  while (rem >= maxPerJump - 0.0001 && jumps < 100) {
    const step = calcSingle(rem);
    if (step <= 0) break;
    totalLy += step;
    jumps++;
    rem -= maxPerJump;
  }
  if (rem > 0.1) {
    const frac = calcSingle(rem);
    totalLy += frac;
    if (jumps === 0 && frac > 0) jumps = 1;
  }

  const mult = boost === 'fsd25' ? 1.25 : boost === 'fsd50' ? 1.5 : boost === 'fsd100' ? 2.0 : boost === 'neutron' ? 4.0 : 1.0;
  const baseSingle = calcSingle(safeFuel);
  const singleLy = baseSingle * mult;
  const adjustedTotalLy = singleLy > 0 && singleLy > baseSingle ? totalLy + (singleLy - baseSingle) : totalLy;
  const reaches = nextRouteLy <= 0 || singleLy >= nextRouteLy;
  const routeNote = nextRouteLy > 0
    ? (reaches ? ` · ✓ >= ${nextRouteLy.toFixed(1)} LY` : ` · ⚠ < ${nextRouteLy.toFixed(1)} LY`)
    : '';
  const fmt = (flight && flight.jumpSandboxResultFmt) || 'Jump: {0} LY · Jumps left: {1} ({2} LY total){3}';
  resEl.textContent = formatText(fmt, singleLy.toFixed(2), String(jumps), adjustedTotalLy.toFixed(1), routeNote);
  resEl.style.color = reaches ? 'var(--hud-secondary)' : 'var(--hud-danger)';
}

export function renderWebPadSizeGuard(guard, langKey) {
  const badge = document.getElementById('webPadGuardBadge');
  const sum = document.getElementById('webPadGuardSummary');
  const tbody = document.getElementById('webPadConflictsBody');
  if (!sum || !badge || !tbody) return;
  if (!guard) {
    sum.textContent = '';
    badge.textContent = 'PAD ?';
    const sc = tbody.closest('.table-scroll');
    if (sc) sc.hidden = true;
    return;
  }
  const hasConf = !!(guard.HasConflicts ?? guard.hasConflicts);
  badge.textContent = guard.StatusBadge || guard.statusBadge || 'PAD ?';
  badge.style.color = hasConf ? 'var(--hud-danger)' : 'var(--hud-ok)';
  sum.textContent = guard.Summary || guard.summary || '';
  const rows = guard.Conflicts || guard.conflicts || [];
  const sc = tbody.closest('.table-scroll');
  if (sc) sc.hidden = rows.length === 0;
  const sig = `${langKey}|` + rows.map(c => `${c.Context || c.context}:${c.TargetSystem || c.targetSystem || ''}:${c.TargetStation || c.targetStation}:${c.StationMaxPad || c.stationMaxPad || ''}:${c.Detail || c.detail || ''}`).join('|');
  renderMemoized('webPadConflictsBody', sig, () => {
    renderTableRows('webPadConflictsBody', rows, [
      c => c.Context || c.context || '',
      c => c.TargetSystem || c.targetSystem || '',
      c => c.TargetStation || c.targetStation || '',
      c => c.StationMaxPad || c.stationMaxPad || '',
      c => c.Detail || c.detail || ''
    ], '');
  });
}
