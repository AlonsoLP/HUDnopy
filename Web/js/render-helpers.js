// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-helpers.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared memoization, alerts, header telemetry mini-gauges, and bottom status bar renderers.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, escapeHtml, formatText, postWebJson, showToast, statusHealthClass } from './utils.js';
import { refreshWebMicButtonsState, renderWebCovasProposalPopup } from './covas.js';
import { closeWebIssuesOverlay, closeWebServiceHealthOverlay, refreshWebServicesHealth } from './operations.js';
import { closeWebRowDetail, openWebHeaderModuleDetail, openWebStandaloneDetail, refreshWebRowDetailCovasButtonState } from './detail-popup.js';
import { buildAvionicsArcPath } from './avionics-maps.js';

export function renderMemoized(key, sig, fn) {
  if (state.renderSigs.get(key) === sig) return false;
  state.renderSigs.set(key, sig);
  fn();
  return true;
}

export function applyNavigationMenuPosition(position) {
  const workspace = document.getElementById('workspace');
  if (!workspace) return;
  const allowedPositions = ['left', 'right', 'top', 'bottom'];
  const safePosition = allowedPositions.includes(position) ? position : 'left';
  const targetClass = `layout-${safePosition}`;
  if (state.lastNavMenuPos === safePosition && workspace.classList.contains(targetClass)) return;
  state.lastNavMenuPos = safePosition;
  workspace.classList.remove(...allowedPositions.map(value => `layout-${value}`));
  workspace.classList.add(targetClass);
}

function showAlertToast(alert) {
  state.alertToastId = alert.Id;
  const fallbackTitle = state.inputTranslations?.alertFallback || 'Alert';
  const titleEl = document.getElementById('alertToastTitle');
  const msgEl = document.getElementById('alertToastMessage');
  const toast = document.getElementById('alertToast');
  if (titleEl) titleEl.textContent = alert.Title || fallbackTitle;
  if (msgEl) msgEl.textContent = alert.Message || '';
  if (!toast) return;
  const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
  toast.className = `alert-${severity}`;
  toast.classList.add('show');
  clearTimeout(state.alertToastTimer);
  state.alertToastTimer = setTimeout(() => { toast.classList.remove('show'); state.alertToastId = null; }, state.webAlertToastDurationMs);
}

export function renderAlerts(payload) {
  const alerts = payload.alerts || [];
  const activeAlerts = payload.activeAlerts || [];
  const bannerAlertIds = new Set(payload.bannerAlertIds || []);
  const fallbackTitle = state.inputTranslations?.alertFallback || 'Alert';
  const toastSec = Number(payload.alertToastDurationSeconds);
  state.webAlertToastDurationMs = (Number.isFinite(toastSec) ? Math.min(15, Math.max(3, toastSec)) : 10) * 1000;

  const activeBanner = document.getElementById('activeAlertBanner');
  if (activeBanner) {
    if (activeAlerts.length > 0) {
      const current = activeAlerts[0];
      state.activeAlertBannerTopId = current.Id || null;
      const activeBannerSig = `${state.sectionLanguage || ''}|${activeAlerts.length}|${current.Id || ''}|${current.Severity ?? ''}|${current.Title || ''}|${current.Message || ''}`;
      if (state.renderSigs.get('activeAlertBanner') !== activeBannerSig) {
        state.renderSigs.set('activeAlertBanner', activeBannerSig);
        const severityName = ['information', 'warning', 'critical'][current.Severity] || 'information';
        activeBanner.className = `alert-${severityName}`;
        const args = activeAlerts.length === 1 ? [current.Title] : [activeAlerts.length, current.Title];
        const template = activeAlerts.length === 1 ? state.coreAlertTranslations.activeOne : state.coreAlertTranslations.activeMany;
        const bTitle = document.getElementById('activeAlertBannerTitle');
        const bMsg = document.getElementById('activeAlertBannerMessage');
        if (bTitle) bTitle.textContent = formatText(template, ...args);
        if (bMsg) bMsg.textContent = current.Message || '';
        activeBanner.hidden = false;
      }
    } else {
      state.activeAlertBannerTopId = null;
      if (state.renderSigs.get('activeAlertBanner') !== 'none') {
        state.renderSigs.set('activeAlertBanner', 'none');
        activeBanner.hidden = true;
      }
    }
  }

  const toastEl = document.getElementById('alertToast');
  const currentToast = alerts.find(alert => alert.Id === state.alertToastId);
  if (currentToast && toastEl && toastEl.classList.contains('show')) {
    const tTitle = document.getElementById('alertToastTitle');
    const tMsg = document.getElementById('alertToastMessage');
    if (tTitle) tTitle.textContent = currentToast.Title || fallbackTitle;
    if (tMsg) tMsg.textContent = currentToast.Message;
  }

  const listSig = `${state.sectionLanguage || ''}|${alerts.length}|` +
    alerts.slice(0, 8).map(a => `${a.Id}:${a.Severity}:${a.Title}:${a.Message}`).join('|');
  renderMemoized('alertList', listSig, () => {
    const list = document.getElementById('alertList');
    if (!list) return;
    list.replaceChildren();
    if (alerts.length === 0) {
      list.textContent = state.dashboardTranslations.noAlerts;
      return;
    }
    alerts.slice(0, 8).forEach(alert => {
      const item = document.createElement('div');
      const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
      item.className = `alert-item alert-${severity}`;
      const heading = document.createElement('div');
      heading.className = 'alert-item-title';
      heading.textContent = alert.Title || fallbackTitle;
      const time = document.createElement('span');
      time.className = 'alert-time';
      const d = alert.Timestamp ? new Date(alert.Timestamp) : null;
      time.textContent = d && !Number.isNaN(d.getTime()) ? d.toLocaleTimeString(state.sectionLanguage || undefined) : '';
      heading.append(time);
      const message = document.createElement('div');
      message.className = 'alert-item-message';
      message.textContent = alert.Message || '';
      item.append(heading, message);
      list.append(item);
    });
  });

  alerts.slice(0, 8).forEach(alert => {
    if (!state.seenAlertIds.has(alert.Id)) {
      state.seenAlertIds.add(alert.Id);
      if (state.hasAlertSnapshot && alerts[0].Id === alert.Id && !bannerAlertIds.has(alert.AlertId))
        showAlertToast(alert);
    }
  });
  if (state.seenAlertIds.size > 200) {
    const currentIds = new Set(alerts.map(a => a.Id));
    for (const id of state.seenAlertIds) {
      if (!currentIds.has(id)) state.seenAlertIds.delete(id);
    }
  }
  state.hasAlertSnapshot = true;
}

function buildHeaderMiniGaugeSvg(module) {
  const pct = Math.min(100, Math.max(0, Number(module.Percent) || 0));
  const track = 'rgba(138,150,168,0.22)';
  const pctHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.94)" stroke-width="2.6" stroke-linejoin="round"';
  if (module.GaugeKind === 'pips') {
    const rawParts = String(module.ModeTag || '0|0|0|SYS|ENG|WEP').split('|');
    const vals = rawParts.slice(0, 3).map(v => Math.min(4, Math.max(0, parseFloat(v) || 0)));
    const cols = [
      { lbl: rawParts[3] || 'SYS', val: vals[0] || 0, col: 'var(--hud-secondary)' },
      { lbl: rawParts[4] || 'ENG', val: vals[1] || 0, col: 'var(--hud-ok)' },
      { lbl: rawParts[5] || 'WEP', val: vals[2] || 0, col: 'var(--hud-accent)' }
    ];
    let bars = '';
    cols.forEach((col, c) => {
      const colX = 4 + c * 20;
      for (let slot = 0; slot < 4; slot++) {
        const fill = Math.min(1, Math.max(0, col.val - slot));
        const sy = 25.5 - slot * 7.5;
        bars += `<rect x="${colX}" y="${sy}" width="14" height="5.5" rx="1.2" fill="rgba(138,150,168,0.16)" stroke="rgba(138,150,168,0.3)" stroke-width="0.6" />`;
        if (fill > 0.05) {
          const fillH = 5.5 * fill;
          const fillY = sy + (5.5 - fillH);
          bars += `<rect x="${colX}" y="${fillY.toFixed(1)}" width="14" height="${fillH.toFixed(1)}" rx="1.2" fill="${col.col}" fill-opacity="0.92" />`;
        }
      }
      bars += `<text x="${colX + 7}" y="41.5" text-anchor="middle" fill="var(--hud-muted)" font-family="Consolas,monospace" font-size="7.5" font-weight="700">${escapeHtml(col.lbl)}</text>`;
    });
    return `<svg viewBox="0 0 62 44" width="62" height="44" aria-hidden="true" style="display:block;">${bars}</svg>`;
  }
  let inner = '';
  if (module.GaugeKind === 'hullShield') {
    const shdUp = Boolean(module.SecondaryActive);
    const shdCol = shdUp ? 'var(--hud-secondary)' : 'var(--hud-danger)';
    const hullCol = pct <= 30 ? 'var(--hud-danger)' : (pct <= 65 ? 'var(--hud-accent)' : 'var(--hud-ok)');
    const silD = module.ModeTag === 'SRV'
      ? 'M 15,25 L 18,18 L 26,18 L 29,25 Z M 14,26 L 17,26 L 17,28 L 14,28 Z M 27,26 L 30,26 L 30,28 L 27,28 Z'
      : module.ModeTag === 'FOOT'
        ? 'M 22,15 A 3,3 0 1 1 21.9,15 Z M 17,28 C 17,22 27,22 27,28 Z'
        : 'M 22,13 L 30,27 L 24.5,25.5 L 22,28 L 19.5,25.5 L 14,27 Z';
    inner =
      `<circle cx="22" cy="22" r="19.5" fill="none" stroke="${track}" stroke-width="2.5" />` +
      `<circle cx="22" cy="22" r="15.2" fill="none" stroke="${track}" stroke-width="3" />` +
      `<path d="${buildAvionicsArcPath(22, 22, 19.5, 210, 300)}" fill="none" stroke="${shdCol}" stroke-width="${shdUp ? 2.5 : 1.8}" stroke-linecap="round" ${shdUp ? '' : 'stroke-dasharray="2 2"'} />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 15.2, 210, 300 * pct / 100)}" fill="none" stroke="${hullCol}" stroke-width="3" stroke-linecap="round" />` : '') +
      `<path d="${silD}" fill="var(--hud-accent)" fill-opacity="0.20" stroke="var(--hud-text)" stroke-opacity="0.28" stroke-width="0.65" />`;
  } else if (module.GaugeKind === 'fuel') {
    const fuelCol = pct <= 15 ? 'var(--hud-danger)' : (pct <= 35 ? 'var(--hud-accent)' : 'var(--hud-secondary)');
    const fuelIconD = 'M 22,12 C 22,12 29,19.5 29,23.5 A 7,7 0 1 1 15,23.5 C 15,19.5 22,12 22,12 Z';
    inner =
      `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300)}" fill="none" stroke="${track}" stroke-width="3.2" stroke-linecap="round" />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300 * pct / 100)}" fill="none" stroke="${fuelCol}" stroke-width="3.2" stroke-linecap="round" />` : '') +
      `<path d="${fuelIconD}" fill="${fuelCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.65" />`;
  } else if (module.GaugeKind === 'cargo') {
    const cargoCol = pct >= 95 ? 'var(--hud-accent)' : 'var(--hud-ok)';
    const cargoIconD = 'M 22,13 L 29.5,17 L 29.5,26 L 22,30 L 14.5,26 L 14.5,17 Z M 14.5,17 L 22,21.5 L 29.5,17 M 22,21.5 L 22,30';
    inner =
      `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300)}" fill="none" stroke="${track}" stroke-width="3.2" stroke-linecap="round" />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300 * pct / 100)}" fill="none" stroke="${cargoCol}" stroke-width="3.2" stroke-linecap="round" />` : '') +
      `<path d="${cargoIconD}" fill="${cargoCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.65" />`;
  }
  const displayPct = module.GaugeKind === 'hullShield'
    ? (pct > 0 && pct < 1 ? 1 : Math.floor(pct))
    : Math.round(pct);
  return `<svg viewBox="0 0 44 44" width="44" height="44" aria-hidden="true" style="display:block;">` +
    inner +
    `<text x="22" y="25.5" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="9.5" font-weight="900">${displayPct}%</text>` +
    `</svg>`;
}

export function renderHeaderModules(modules) {
  if (!Array.isArray(modules)) return;
  const enabledModules = modules.filter(item => item && item.Enabled);
  const renderKey = enabledModules.map(m => `${m.Id || ''}:${m.Label || ''}:${m.Value || ''}:${m.GaugeKind || ''}:${m.Percent ?? ''}:${m.SecondaryActive ? 1 : 0}:${m.ModeTag || ''}`).join('|');
  if (renderKey === state.lastHeaderModulesKey) return;
  state.lastHeaderModulesKey = renderKey;
  const telemetry = document.getElementById('headerTelemetry');
  if (!telemetry) return;
  telemetry.replaceChildren();
  const bindPillActivate = (pill, module) => {
    pill.setAttribute('role', 'button');
    pill.setAttribute('tabindex', '0');
    pill.onclick = () => openWebHeaderModuleDetail(module);
    pill.onkeydown = (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        openWebHeaderModuleDetail(module);
      }
    };
  };
  for (const module of enabledModules) {
    if (module.GaugeKind === 'hullShield' || module.GaugeKind === 'fuel' || module.GaugeKind === 'cargo' || module.GaugeKind === 'pips') {
      const pill = document.createElement('div');
      pill.className = 'telemetry-pill telemetry-gauge-pill';
      pill.title = `${module.Label}: ${module.Value}`;
      pill.setAttribute('aria-label', `${module.Label}: ${module.Value}`);
      pill.innerHTML = buildHeaderMiniGaugeSvg(module);
      bindPillActivate(pill, module);
      telemetry.append(pill);
      continue;
    }
    const pill = document.createElement('div');
    pill.className = 'telemetry-pill';
    const label = document.createElement('span');
    label.className = 'lbl';
    label.textContent = module.Label;
    const value = document.createElement('span');
    value.className = 'val';
    value.textContent = module.Value;
    pill.append(label, value);
    bindPillActivate(pill, module);
    telemetry.append(pill);
  }
}


export function dismissActiveAlertBanner() {
  if (!state.activeAlertBannerTopId) return;
  const id = state.activeAlertBannerTopId;
  void postWebJson('/api/alerts/dismiss', { id });
}

export function renderWebBottomStatusBar(payload) {
  refreshWebRowDetailCovasButtonState();
  refreshWebMicButtonsState();
  renderWebCovasProposalPopup(payload);
  const leftEl = document.getElementById('webStatusBarLeft');
  if (leftEl && typeof payload.statusBarText === 'string' && payload.statusBarText.trim()) {
    const msg = payload.statusBarText.trim();
    if (leftEl.dataset.lastMsg !== msg) {
      leftEl.dataset.lastMsg = msg;
      leftEl.textContent = msg;
      leftEl.title = msg;
      leftEl.style.cursor = 'pointer';
      leftEl.onclick = () => {
        const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
        const statusLabel = dp.statusBar || 'STATUS';
        openWebStandaloneDetail(
          statusLabel,
          statusLabel,
          [{ label: dp.message || 'Message', value: msg }],
          [{ label: `📋 ${statusLabel}`, onClick: () => copyWebQuickText(msg) }]
        );
      };
      if (msg.startsWith('⚠')) {
        leftEl.style.color = 'var(--hud-danger)';
      } else if (msg.startsWith('✓') || msg.startsWith('⬆')) {
        leftEl.style.color = 'var(--hud-ok)';
      } else {
        leftEl.style.color = 'var(--hud-muted)';
      }
    }
  }

  const procStrip = document.getElementById('webProcessHealthStrip');
  const sysHealth = payload.systemHealth;
  if (procStrip) {
    if (!sysHealth || !sysHealth.Enabled) {
      procStrip.hidden = true;
    } else {
      const sig = `${sysHealth.SummaryText}|${sysHealth.NetworkStatus}|${sysHealth.GameRunning}`;
      if (sig !== state.lastWebProcessHealthSignature) {
        state.lastWebProcessHealthSignature = sig;
        procStrip.textContent = sysHealth.SummaryText || 'ED Offline';
        let cls = 'status-off';
        if (sysHealth.NetworkStatus === 'degraded' || sysHealth.NetworkStatus === 'offline') {
          cls = 'status-error';
        } else if (sysHealth.NetworkStatus === 'warn') {
          cls = 'status-warn';
        } else if (sysHealth.GameRunning) {
          cls = 'status-ok';
        }
        procStrip.className = `process-health-strip ${cls}`;
        procStrip.title = sysHealth.GameRunning
          ? `${sysHealth.ProcessName} (PID ${sysHealth.ProcessId}) · CPU ${Number(sysHealth.CpuPercent || 0).toFixed(1)}% · RAM ${Math.round(Number(sysHealth.WorkingSetMb || 0))} MB`
          : (sysHealth.SummaryText || 'ED Offline');
      }
      procStrip.hidden = false;
    }
  }

  const healthStrip = document.getElementById('webServiceHealthStrip');
  const healthGrid = document.getElementById('webServiceHealthCardsGrid');
  if (healthStrip && Array.isArray(payload.serviceHealth)) {
    const items = payload.serviceHealth;
    const sig = `${state.sectionLanguage}|` + items.map(i => `${i.Id}:${i.Enabled}:${i.Status}:${i.Detail}`).join('|');
    if (sig !== state.lastWebServiceHealthSignature) {
      state.lastWebServiceHealthSignature = sig;
      const enabled = items.filter(i => i.Enabled);
      healthStrip.replaceChildren();
      if (enabled.length === 0) {
        const offPill = document.createElement('span');
        offPill.className = 'service-health-pill status-off';
        offPill.textContent = state.flightTranslations?.webApisOff || 'APIs: OFF';
        healthStrip.append(offPill);
      } else {
        enabled.forEach(item => {
          const pill = document.createElement('span');
          pill.className = `service-health-pill ${statusHealthClass(item.Status, true)}`;
          pill.title = `${item.Name}: ${item.Detail}`;
          pill.textContent = item.Name;
          healthStrip.append(pill);
        });
      }

      if (healthGrid) {
        healthGrid.replaceChildren();
        items.forEach(item => {
          const card = document.createElement('div');
          card.className = `service-health-card ${statusHealthClass(item.Status, item.Enabled)}`;
          card.style.cursor = 'pointer';
          card.onclick = () => {
            closeWebServiceHealthOverlay();
            const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
            const svcFields = [
              { label: dp.state || 'State', value: item.Enabled ? (dp.serviceEnabled || 'Enabled') : (dp.serviceDisabled || 'Disabled') },
              { label: dp.details || 'Details', value: item.Detail || '—' }
            ];
            const svcActions = [];
            if (item.Enabled) {
              svcActions.push({
                label: `🔄 ${dp.syncNow || 'Sync now'}`,
                onClick: () => {
                  closeWebRowDetail();
                  refreshWebServicesHealth();
                }
              });
            }
            openWebStandaloneDetail(dp.externalService || 'EXTERNAL SERVICE', item.Name || '—', svcFields, svcActions);
          };
          const nameEl = document.createElement('div');
          nameEl.className = 'service-health-card-name';
          nameEl.textContent = item.Name || '';
          const detEl = document.createElement('div');
          detEl.className = 'service-health-card-detail';
          detEl.textContent = item.Detail || '';
          card.append(nameEl, detEl);
          healthGrid.append(card);
        });
      }
    }
  }

  const issuesPill = document.getElementById('webStatusBarIssuesPill');
  const issuesList = document.getElementById('webIssuesList');
  if (issuesPill && Array.isArray(payload.diagnosticIssues)) {
    const issues = payload.diagnosticIssues;
    const sig = issues.map(i => `${i.TimestampUtc}:${i.Level}:${i.Category}:${i.Occurrences}:${i.Message}`).join('|');
    if (sig !== state.lastWebIssuesSignature) {
      state.lastWebIssuesSignature = sig;
      if (issues.length === 0) {
        issuesPill.hidden = true;
      } else {
        const totalOccurrences = issues.reduce((acc, i) => acc + Math.max(1, Number(i.Occurrences) || 1), 0);
        const hasError = issues.some(i => String(i.Level || '').toUpperCase() === 'ERROR');
        issuesPill.className = hasError ? 'status-issues-pill' : 'status-issues-pill level-warn';
        issuesPill.textContent = totalOccurrences > issues.length
          ? `🐛 ${issues.length} (${totalOccurrences})`
          : `🐛 ${issues.length}`;
        const first = issues[0];
        issuesPill.title = `${first.Level} [${first.Category}]: ${first.Message}`;
        issuesPill.hidden = false;
      }

      if (issuesList) {
        issuesList.replaceChildren();
        if (issues.length === 0) {
          const emptyEl = document.createElement('div');
          emptyEl.style.color = 'var(--hud-muted)';
          emptyEl.textContent = '✓ 0';
          issuesList.append(emptyEl);
        } else {
          issues.forEach(issue => {
            const isWarn = String(issue.Level || '').toUpperCase() !== 'ERROR';
            const row = document.createElement('div');
            row.className = isWarn ? 'web-issue-row level-warn' : 'web-issue-row';
            row.style.cursor = 'pointer';
            row.onclick = () => {
              closeWebIssuesOverlay();
              const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
              const issueFields = [
                { label: dp.time || 'Time', value: issue.TimestampUtc || '—' },
                { label: dp.type || 'Type', value: issue.Level || 'WARN' },
                { label: dp.source || 'Source', value: issue.Category || 'General' },
                { label: dp.occurrences || 'Occurrences', value: String(Math.max(1, Number(issue.Occurrences) || 1)) },
                { label: dp.details || 'Details', value: issue.Message || '—' }
              ];
              if (issue.Details) issueFields.push({ label: dp.fullTrace || 'Full trace', value: issue.Details });
              openWebStandaloneDetail(dp.diagnostics || 'DIAGNOSTICS', `${issue.Level || 'WARN'} · ${issue.Category || 'General'}`, issueFields, []);
            };
            const meta = document.createElement('div');
            meta.className = 'web-issue-meta';
            const leftMeta = document.createElement('span');
            const countSuffix = (Number(issue.Occurrences) || 1) > 1 ? ` ×${issue.Occurrences}` : '';
            leftMeta.textContent = `${issue.Level || 'WARN'} [${issue.Category || 'General'}]${countSuffix}`;
            const rightMeta = document.createElement('span');
            rightMeta.textContent = issue.TimestampUtc || '';
            meta.append(leftMeta, rightMeta);
            const msgEl = document.createElement('div');
            msgEl.className = 'web-issue-msg';
            msgEl.textContent = issue.Message || '';
            row.append(meta, msgEl);
            issuesList.append(row);
          });
        }
      }
    }
  }
}

export function showWebProcessHealthDetail() {
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  const h = (state.lastPayload && state.lastPayload.systemHealth) || {};
  const running = Boolean(h.GameRunning ?? h.gameRunning);
  const procName = h.ProcessName ?? h.processName ?? '';
  const pid = h.ProcessId ?? h.processId ?? 0;
  const cpu = Number(h.CpuPercent ?? h.cpuPercent ?? 0);
  const wsMb = Number(h.WorkingSetMb ?? h.workingSetMb ?? 0);
  const privMb = Number(h.PrivateMemoryMb ?? h.privateMemoryMb ?? 0);
  const probeOn = Boolean(h.NetworkProbeEnabled ?? h.networkProbeEnabled);
  const lat = h.FrontierLatencyMs ?? h.frontierLatencyMs;
  const netStatus = h.NetworkStatus ?? h.networkStatus ?? 'off';
  const summary = h.SummaryText ?? h.summaryText ?? 'ED Offline';
  const sampledAt = h.SampledAtUtc ?? h.sampledAtUtc ?? '—';

  const procVal = running ? `${procName} (PID ${pid})` : 'Offline';
  const netVal = !probeOn ? 'OFF (Opt-in)' : (typeof lat === 'number' ? `${lat} ms (${netStatus})` : `Unreachable (${netStatus})`);
  const rawReport = `${summary} | Process=${procVal} | CPU=${cpu.toFixed(1)}% | WS=${Math.round(wsMb)} MB | Priv=${Math.round(privMb)} MB | Net=${netVal}`;

  const fields = [
    { label: 'Process', value: procVal },
    { label: 'CPU', value: `${cpu.toFixed(1)}%` },
    { label: 'Working Set', value: `${Math.round(wsMb)} MB` },
    { label: 'Private RAM', value: `${Math.round(privMb)} MB` },
    { label: 'Frontier Ping', value: netVal },
    { label: 'Sample UTC', value: sampledAt || '—' }
  ];

  const actions = [
    {
      label: `📡 ${dp.syncNow || 'Sample now'}`,
      onClick: async () => {
        closeWebRowDetail();
        try {
          const res = await postWebJson('/api/system/health/sample', {});
          if (res?.ok && state.lastPayload && res.health) {
            state.lastPayload.systemHealth = {
              Enabled: res.health.enabled,
              NetworkProbeEnabled: res.health.networkProbeEnabled,
              GameRunning: res.health.gameRunning,
              ProcessName: res.health.processName,
              ProcessId: res.health.processId,
              CpuPercent: res.health.cpuPercent,
              WorkingSetMb: res.health.workingSetMb,
              PrivateMemoryMb: res.health.privateMemoryMb,
              FrontierLatencyMs: res.health.frontierLatencyMs,
              FrontierProbeEndpoint: res.health.frontierProbeEndpoint,
              NetworkStatus: res.health.networkStatus,
              SummaryText: res.health.summaryText,
              SampledAtUtc: res.health.sampledAtUtc
            };
            renderWebBottomStatusBar(state.lastPayload);
            showToast(`✓ ${res.health.summaryText || 'Sampled'}`);
          }
        } catch (err) {
          showToast(`⚠ ${String(err)}`);
        }
      }
    },
    {
      label: '📋 Copy',
      onClick: () => copyWebQuickText(rawReport)
    }
  ];

  openWebStandaloneDetail(dp.statusBar || 'STATUS', 'Elite Process & Network Health', fields, actions);
}

