// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/covas.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: COVAS AI chat, vision analysis, speech recognition, GalNet speech, and proposal popups.
// -----------------------------------------------------------------------------

import { state, hooks } from './state.js';
import { copyWebQuickText, postWebJson, showToast } from './utils.js';
import { triggerWebHaptic } from './audio-radio.js';

export async function refreshWebGalnet() {
  try { await fetch('/api/galnet/refresh', { method: 'POST' }); } catch { }
}



export function appendWebAiChatBubble(who, msg) {
  const log = document.getElementById('webAiChatLog');
  if (!log || !msg) return;
  const ts = new Date().toLocaleTimeString();
  const isUser = String(who || '').toUpperCase() === 'CMDR';
  const bubble = document.createElement('div');
  bubble.className = isUser ? 'ai-chat-bubble user' : 'ai-chat-bubble covas';
  const meta = document.createElement('div');
  meta.className = 'ai-chat-bubble-meta';
  meta.textContent = `${who} · ${ts}`;
  const body = document.createElement('div');
  body.textContent = String(msg).trim();
  bubble.append(meta, body);
  let lastTap = 0;
  const copyThisBubble = () => copyWebQuickText(body.textContent || '');
  bubble.ondblclick = copyThisBubble;
  bubble.addEventListener('touchend', () => {
    const now = Date.now();
    if (now - lastTap <= 360) { lastTap = 0; copyThisBubble(); }
    else { lastTap = now; }
  }, { passive: true });
  log.append(bubble);
  log.scrollTop = log.scrollHeight;
  state.webAiChatExportLines.push(`[${ts}] ${who}: ${String(msg).trim()}`);
}

export function copyWebAiChat() {
  if (!state.webAiChatExportLines.length) return;
  copyWebQuickText(state.webAiChatExportLines.join('\n\n'));
}

export function exportWebAiChat() {
  if (!state.webAiChatExportLines.length) return;
  const blob = new Blob(['# HUDnopy COVAS Chat Log\n\n' + state.webAiChatExportLines.join('\n\n')], { type: 'text/markdown;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `HUDnopy-COVAS-${new Date().toISOString().slice(0, 10)}.md`;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}


export async function sendWebAiVision() {
  if (state.webAiBusy) return;
  const input = document.getElementById('webAiPrompt');
  const prompt = (input?.value || '').trim();
  if (input) input.value = '';
  const append = (who, msg) => appendWebAiChatBubble(who, msg);
  append('CMDR', prompt ? `👁 ${prompt}` : '👁');
  const btn = document.getElementById('btnWebAiVision');
  const sendBtn = document.getElementById('btnWebAiSend');
  state.webAiBusy = true;
  if (btn) btn.disabled = true;
  if (sendBtn) sendBtn.disabled = true;
  hooks.onCovasBusyChange?.();
  try {
    const data = await postWebJson('/api/ai/vision', { prompt });
    append('COVAS', data.reply || '---');
  } catch (err) {
    append('COVAS', String(err));
  } finally {
    state.webAiBusy = false;
    if (btn) btn.disabled = false;
    if (sendBtn) sendBtn.disabled = false;
    hooks.onCovasBusyChange?.();
  }
}

export async function sendWebAiPrompt(overrideText, options) {
  if (state.webAiBusy) return;
  const input = document.getElementById('webAiPrompt');
  const prompt = (overrideText ?? input.value).trim();
  if (!prompt) return;
  if (overrideText === undefined || overrideText === null) {
    input.value = '';
  }
  const append = (who, msg) => appendWebAiChatBubble(who, msg);
  append('CMDR', prompt);
  const btn = document.getElementById('btnWebAiSend');
  state.webAiBusy = true;
  hooks.onCovasBusyChange?.();
  if (btn) btn.disabled = true;
  try {
    const isHandsFree = !!(options && options.isHandsFree);
    const data = await postWebJson('/api/ai/ask', { prompt, isHandsFree });
    if (typeof data.reply === 'string' && data.reply.trim()) {
      append('COVAS', data.reply);
    }
    if (Array.isArray(data.proposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: data.proposals });
    }
  } catch (err) {
    append('COVAS', String(err));
  } finally {
    state.webAiBusy = false;
    if (btn) btn.disabled = false;
    hooks.onCovasBusyChange?.();
  }
}





export function refreshWebMicButtonsState() {
  const micBtn = document.getElementById('btnWebAiMic');
  const hfBtn = document.getElementById('btnWebAiHandsFree');
  if (!micBtn && !hfBtn) return;
  const autoDisable = state.lastPayload && typeof state.lastPayload.aiAutoDisableWhenNoMic === 'boolean'
    ? state.lastPayload.aiAutoDisableWhenNoMic
    : true;
  const disableForNoMic = autoDisable && !state.webHasMicrophone;
  const noMicTip = state.operationsTranslations?.aiNoMicTooltip || 'No microphone connected';
  if (disableForNoMic) {
    if (state.webAiHandsFreeActive) {
      state.webAiHandsFreeActive = false;
      if (state.webAiRecognition) { try { state.webAiRecognition.stop(); } catch { } }
      if (hfBtn) {
        hfBtn.textContent = '🎙';
        hfBtn.style.background = '';
        hfBtn.style.color = '';
      }
      hooks.onCovasBusyChange?.();
    }
    if (micBtn) { micBtn.disabled = true; micBtn.title = noMicTip; }
    if (hfBtn) { hfBtn.disabled = true; hfBtn.title = noMicTip; }
  } else {
    if (micBtn) { micBtn.disabled = false; micBtn.title = state.operationsTranslations?.aiVoiceBtn || 'Speak'; }
    if (hfBtn) {
      hfBtn.disabled = false;
      hfBtn.title = state.webAiHandsFreeActive
        ? (state.operationsTranslations?.aiHandsFreeListening || 'Listening...')
        : (state.operationsTranslations?.aiHandsFreeBtn || 'Hands-free');
    }
  }
}

export async function checkWebMicrophoneAvailability() {
  try {
    if (!navigator.mediaDevices || typeof navigator.mediaDevices.enumerateDevices !== 'function') {
      state.webHasMicrophone = true;
      refreshWebMicButtonsState();
      return;
    }
    const devices = await navigator.mediaDevices.enumerateDevices();
    if (Array.isArray(devices) && devices.length > 0) {
      state.webHasMicrophone = devices.some(d => d && d.kind === 'audioinput');
    } else {
      // Empty list usually means the browser is hiding devices until permission is granted (Safari/Firefox/Brave)
      state.webHasMicrophone = true;
    }
  } catch {
    state.webHasMicrophone = true;
  }
  refreshWebMicButtonsState();
}


export function initMicrophoneDeviceListener() {

if (navigator.mediaDevices && typeof navigator.mediaDevices.addEventListener === 'function') {
  navigator.mediaDevices.addEventListener('devicechange', () => { checkWebMicrophoneAvailability(); });
}


}

export function detachWebAiRecognition() {
  const prev = state.webAiRecognition;
  state.webAiRecognition = null;
  if (!prev) return;
  prev.onresult = null;
  prev.onend = null;
  prev.onerror = null;
  try {
    if (typeof prev.abort === 'function') prev.abort();
    else prev.stop();
  } catch { }
}

export function toggleWebAiHandsFree() {
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) { showToast(state.inputTranslations?.webSpeechUnsupported || 'Web Speech API is not supported in this browser'); return; }
  const btn = document.getElementById('btnWebAiHandsFree');
  const micBtn = document.getElementById('btnWebAiMic');
  if (state.webAiHandsFreeActive) {
    state.webAiHandsFreeActive = false;
    if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
    detachWebAiRecognition();
    if (btn) {
      btn.textContent = '🎙';
      btn.style.background = '';
      btn.style.color = '';
      btn.title = state.operationsTranslations?.aiHandsFreeBtn || 'Hands-free';
    }
    hooks.onCovasBusyChange?.();
    if (typeof setWebAiVisualizerListening === 'function') setWebAiVisualizerListening(false);
    return;
  }
  detachWebAiRecognition();
  if (micBtn) micBtn.textContent = '🎤';
  state.webAiHandsFreeActive = true;
  if (btn) {
    btn.textContent = '🟢';
    btn.style.background = 'var(--hud-accent)';
    btn.style.color = '#080A0E';
    btn.title = state.operationsTranslations?.aiHandsFreeListening || 'Listening...';
  }
  hooks.onCovasBusyChange?.();
  if (typeof setWebAiVisualizerListening === 'function') setWebAiVisualizerListening(true);
  startWebAiHandsFreeLoop();
}



export function scheduleWebAiHandsFreeRestart(delayMs) {
  if (!state.webAiHandsFreeActive) return;
  if (state.webAiHandsFreeRestartTimer) clearTimeout(state.webAiHandsFreeRestartTimer);
  state.webAiHandsFreeRestartTimer = setTimeout(() => {
    state.webAiHandsFreeRestartTimer = null;
    startWebAiHandsFreeLoop();
  }, delayMs);
}

export function startWebAiHandsFreeLoop() {
  if (!state.webAiHandsFreeActive || state.webAiRecognition) return;
  if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) return;
  const rec = new SR();
  state.webAiRecognition = rec;
  rec.lang = state.sectionLanguage || 'en-GB';
  rec.interimResults = false;
  let hadRecoverableError = false;
  rec.onresult = e => {
    if (state.webAiRecognition !== rec) return;
    const transcript = e.results?.[0]?.[0]?.transcript || '';
    if (!transcript) return;
    const requireWake = !!(state.lastPayload && state.lastPayload.aiRequireWakeWord);
    const followUpEnabled = !!(state.lastPayload && state.lastPayload.aiWakeWordFollowUpEnabled);
    const followUpSeconds = Math.max(5, Math.min(60, Number(state.lastPayload?.aiWakeWordFollowUpSeconds) || 15));
    const inFollowUp = followUpEnabled && Date.now() <= state.webWakeWordFollowUpUntilMs;
    const wakeWord = String((state.lastPayload && state.lastPayload.aiWakeWord) || 'COVAS').trim();
    if (requireWake && !inFollowUp && wakeWord) {
      const norm = s => s.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^\p{L}\p{N}\s]/gu, ' ').replace(/\s+/g, ' ').trim();
      const nt = norm(transcript);
      const hasWake = nt.includes(norm(wakeWord));
      const explicitProposalCmd = !!state.activeWebCovasProposalId && /^((tout|alle)\s+)?(confirmar|confirma|aceptar|acepta|aplicar|aplica|cancelar|cancela|descartar|descarta|rechazar|confirm|accept|apply|cancel|dismiss|reject|confirmer|accepter|appliquer|annuler|bestatigen|akzeptieren|anwenden|abbrechen|verwerfen|aceitar|подтвердить|применить|отменить|отклонить)(\s+(todo|todos|todas|all|tudo|все))?$/.test(nt);
      if (!hasWake && !explicitProposalCmd) return;
    }
    if (requireWake && followUpEnabled) {
      state.webWakeWordFollowUpUntilMs = Date.now() + followUpSeconds * 1000;
    } else {
      state.webWakeWordFollowUpUntilMs = 0;
    }
    sendWebAiPrompt(transcript, { isHandsFree: true });
  };
  rec.onend = () => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    if (state.webAiHandsFreeActive && !hadRecoverableError && !state.webAiHandsFreeRestartTimer)
      scheduleWebAiHandsFreeRestart(400);
  };
  rec.onerror = ev => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    const errCode = ev && ev.error ? String(ev.error) : '';
    if (errCode === 'not-allowed' || errCode === 'service-not-allowed' || errCode === 'audio-capture') {
      if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
      showToast(`⚠ ${errCode}`);
      return;
    }
    hadRecoverableError = true;
    if (state.webAiHandsFreeActive) scheduleWebAiHandsFreeRestart(1000);
  };
  try {
    rec.start();
  } catch (err) {
    if (state.webAiRecognition === rec) state.webAiRecognition = null;
    if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
    showToast(`⚠ ${err?.message || 'Speech recognition failed'}`);
  }
}

export function setWebAiVisualizerListening(active) {
  const aiBox = document.getElementById('webAiVisualizer');
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  if (!aiBox || !aiBeacon || !aiSub) return;
  const fl = (state.lastPayload && (state.lastPayload.flightTranslations || state.lastPayload.flight)) || {};
  if (active) {
    aiBox.classList.add('active');
    aiBeacon.textContent = fl.vizListening || '● LISTENING';
    aiSub.textContent = fl.vizMicActive || 'Microphone active';
  } else {
    aiBox.classList.remove('active');
    aiBeacon.textContent = fl.vizStandby || '● STANDBY';
    aiSub.textContent = fl.vizCovasReady || 'COVAS ready';
  }
}

export function toggleWebAiVoice() {
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) { showToast(state.inputTranslations?.webSpeechUnsupported || 'Web Speech API is not supported in this browser'); return; }
  if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
  const btn = document.getElementById('btnWebAiMic');
  if (state.webAiRecognition) {
    detachWebAiRecognition();
    if (btn) btn.textContent = '🎤';
    setWebAiVisualizerListening(false);
    return;
  }
  const rec = new SR();
  state.webAiRecognition = rec;
  rec.lang = state.sectionLanguage || 'en-GB';
  rec.interimResults = false;
  if (btn) btn.textContent = '⏹';
  setWebAiVisualizerListening(true);
  rec.onresult = e => {
    if (state.webAiRecognition !== rec) return;
    const transcript = e.results?.[0]?.[0]?.transcript || '';
    if (transcript) sendWebAiPrompt(transcript);
  };
  rec.onend = () => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
  };
  rec.onerror = () => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
  };
  try {
    rec.start();
  } catch {
    if (state.webAiRecognition === rec) state.webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
  }
}


export async function runWebAiQuick(action) {
  const log = document.getElementById('webAiChatLog');
  if (action === 'clear') {
    try {
      await postWebJson('/api/ai/quick', { action: 'clear' });
      state.webAiChatExportLines.length = 0;
      if (log) log.replaceChildren();
    } catch (err) {
      showToast(`⚠ ${String(err)}`);
    }
    return;
  }
  if (state.webAiBusy) return;
  state.webAiBusy = true;
  const sendBtn = document.getElementById('btnWebAiSend');
  const visionBtn = document.getElementById('btnWebAiVision');
  if (sendBtn) sendBtn.disabled = true;
  if (visionBtn) visionBtn.disabled = true;
  hooks.onCovasBusyChange?.();
  try {
    appendWebAiChatBubble('CMDR', `⚡ ${action}`);
    const data = await postWebJson('/api/ai/quick', { action });
    appendWebAiChatBubble('COVAS', data.reply || '---');
  } catch (err) {
    appendWebAiChatBubble('COVAS', `⚠ ${err}`);
  } finally {
    state.webAiBusy = false;
    if (sendBtn) sendBtn.disabled = false;
    if (visionBtn) visionBtn.disabled = false;
    hooks.onCovasBusyChange?.();
  }
}

export async function speakWebGalnet(stop) {
  try {
    await postWebJson('/api/galnet/speak', stop ? { stop: true } : { index: state.selectedGalnetIndex || 0 });
  } catch { }
}



export function renderWebCovasProposalPopup(payload) {
  const popup = document.getElementById('webCovasProposalPopup');
  const tagEl = document.getElementById('webCovasProposalTag');
  const qEl = document.getElementById('webCovasProposalQuestion');
  const allBtn = document.getElementById('btnWebApplyAllCovasProposals');
  if (!popup || !qEl) return;
  const list = Array.isArray(payload?.pendingAiProposals) ? payload.pendingAiProposals : [];
  if (!list.length) {
    state.activeWebCovasProposalId = '';
    popup.hidden = true;
    if (allBtn) allBtn.hidden = true;
    return;
  }
  const next = list[0];
  state.activeWebCovasProposalId = next.Id || next.id || '';
  if (tagEl) tagEl.textContent = list.length > 1 ? `🤖 COVAS · 1/${list.length}` : '🤖 COVAS';
  if (allBtn) allBtn.hidden = list.length <= 1;
  qEl.textContent = next.QuestionSummary || next.questionSummary || '';
  popup.hidden = !state.activeWebCovasProposalId;
}

export async function applyAllWebCovasProposals() {
  const btn = document.getElementById('btnWebApplyAllCovasProposals');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply-all', {});
    triggerWebHaptic(res.success ? 'confirm' : 'warn');
    showToast(res.success ? `✓ ${res.message || ''}` : `⚠ ${res.message || 'Error'}`);
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function applyWebCovasProposalPopup() {
  if (!state.activeWebCovasProposalId) return;
  const id = state.activeWebCovasProposalId;
  const btn = document.getElementById('btnWebApplyCovasProposal');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply', { id });
    triggerWebHaptic(res.success ? 'confirm' : 'warn');
    showToast(res.success ? `✓ ${res.message || ''}` : `⚠ ${res.message || 'Error'}`);
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function dismissWebCovasProposalPopup() {
  const id = state.activeWebCovasProposalId;
  if (!id) {
    renderWebCovasProposalPopup({ pendingAiProposals: [] });
    return;
  }
  try {
    const res = await postWebJson('/api/ai/config-proposal/dismiss', { id });
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch {
    renderWebCovasProposalPopup({ pendingAiProposals: [] });
  }
}

