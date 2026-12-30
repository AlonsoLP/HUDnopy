// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/covas.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: COVAS AI chat, vision analysis, speech recognition, GalNet speech, and proposal popups.
// -----------------------------------------------------------------------------

import { state, hooks } from './state.js';
import { copyWebQuickText, fetchWithTimeout, formatText, postWebJson, showToast } from './utils.js';
import { triggerWebHaptic } from './audio-radio.js';

export async function refreshWebGalnet() {
  return postWebJson('/api/galnet/refresh', {});
}

export function setWebAiControlsBusy(busy) {
  state.webAiBusy = !!busy;
  const sendBtn = document.getElementById('btnWebAiSend');
  const visionBtn = document.getElementById('btnWebAiVision');
  if (sendBtn) sendBtn.disabled = state.webAiBusy;
  if (visionBtn) visionBtn.disabled = state.webAiBusy;
  document.querySelectorAll('#tab-activity [data-action="ai-quick"]').forEach(b => {
    if (b.dataset.arg !== 'clear') b.disabled = state.webAiBusy;
  });
  hooks.onCovasBusyChange?.();
  if (!state.webAiBusy && state.webAiHandsFreeActive && !state.webAiRecognition && !document.hidden) {
    scheduleWebAiHandsFreeRestart(250);
  }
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
  let touchStartX = 0;
  let touchStartY = 0;
  let touchMoved = false;
  let lastTap = 0;
  let lastTouchCopyAt = 0;
  const copyThisBubble = () => copyWebQuickText(body.textContent || '');
  bubble.ondblclick = () => {
    if (Date.now() - lastTouchCopyAt < 500) return;
    copyThisBubble();
  };
  bubble.addEventListener('touchstart', ev => {
    const pt = ev.touches && ev.touches[0];
    touchMoved = false;
    if (pt) { touchStartX = pt.clientX; touchStartY = pt.clientY; }
  }, { passive: true });
  bubble.addEventListener('touchmove', ev => {
    const pt = ev.touches && ev.touches[0];
    if (pt && (Math.abs(pt.clientX - touchStartX) > 10 || Math.abs(pt.clientY - touchStartY) > 10)) {
      touchMoved = true;
    }
  }, { passive: true });
  bubble.addEventListener('touchcancel', () => { lastTap = 0; touchMoved = true; }, { passive: true });
  bubble.addEventListener('touchend', () => {
    if (touchMoved) { lastTap = 0; return; }
    const now = Date.now();
    if (now - lastTap <= 360) {
      lastTap = 0;
      lastTouchCopyAt = now;
      copyThisBubble();
    } else {
      lastTap = now;
    }
  }, { passive: true });
  log.append(bubble);
  while (log.children.length > 200 && log.firstElementChild) {
    log.firstElementChild.remove();
  }
  log.scrollTop = log.scrollHeight;
  state.webAiChatExportLines.push(`[${ts}] ${who}: ${String(msg).trim()}`);
  if (state.webAiChatExportLines.length > 500) {
    state.webAiChatExportLines.splice(0, state.webAiChatExportLines.length - 500);
  }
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
  const chatEpoch = state.webAiChatEpoch;
  appendWebAiChatBubble('CMDR', prompt ? `👁 ${prompt}` : '👁');
  setWebAiControlsBusy(true);
  try {
    const data = await postWebJson('/api/ai/vision', { prompt }, { timeoutMs: 90000 });
    if (chatEpoch === state.webAiChatEpoch) {
      if (typeof data?.reply === 'string' && data.reply.trim()) {
        appendWebAiChatBubble('COVAS', data.reply);
      } else if ((data?.success === false || data?.ok === false) && data?.message) {
        appendWebAiChatBubble('COVAS', `⚠ ${data.message}`);
      }
    }
  } catch (err) {
    if (chatEpoch === state.webAiChatEpoch) appendWebAiChatBubble('COVAS', String(err));
  } finally {
    setWebAiControlsBusy(false);
  }
}

export async function sendWebAiPrompt(overrideText, options) {
  if (state.webAiBusy) return;
  const input = document.getElementById('webAiPrompt');
  const prompt = (overrideText ?? input?.value ?? '').trim();
  if (!prompt) return;
  if ((overrideText === undefined || overrideText === null) && input) {
    input.value = '';
  }
  const chatEpoch = state.webAiChatEpoch;
  appendWebAiChatBubble('CMDR', prompt);
  setWebAiControlsBusy(true);
  try {
    const isHandsFree = !!(options && options.isHandsFree);
    const data = await postWebJson('/api/ai/ask', { prompt, isHandsFree }, { timeoutMs: 90000 });
    if (chatEpoch === state.webAiChatEpoch) {
      if (typeof data?.reply === 'string' && data.reply.trim()) {
        appendWebAiChatBubble('COVAS', data.reply);
      } else if ((data?.success === false || data?.ok === false) && data?.message) {
        appendWebAiChatBubble('COVAS', `⚠ ${data.message}`);
      }
    }
    if (Array.isArray(data?.proposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: data.proposals });
    }
  } catch (err) {
    if (chatEpoch === state.webAiChatEpoch) appendWebAiChatBubble('COVAS', String(err));
  } finally {
    setWebAiControlsBusy(false);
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
      hfConsecutiveErrors = 0;
      if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
      if (hfBtn) {
        hfBtn.textContent = '🎙';
        hfBtn.style.background = '';
        hfBtn.style.color = '';
      }
      setWebAiVisualizerListening(false);
      hooks.onCovasBusyChange?.();
    }
    if (state.webAiRecognition) {
      detachWebAiRecognition();
      if (micBtn) micBtn.textContent = '🎤';
      setWebAiVisualizerListening(false);
    }
    if (state.webOfflineRecState || _offlineRecStarting) {
      cancelWebOfflineCapture();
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
  document.addEventListener('visibilitychange', () => {
    if (document.hidden && (state.webOfflineRecState || _offlineRecStarting)) {
      cancelWebOfflineCapture();
    }
    if (document.hidden && state.webAiHandsFreeActive) {
      if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
      detachWebAiRecognition();
    } else if (!document.hidden && state.webAiHandsFreeActive && !state.webAiRecognition) {
      startWebAiHandsFreeLoop();
    }
  });
  window.addEventListener('pagehide', () => {
    if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
    state.webAiHandsFreeActive = false;
    hfConsecutiveErrors = 0;
    const hfBtn = document.getElementById('btnWebAiHandsFree');
    if (hfBtn) {
      hfBtn.textContent = '🎙';
      hfBtn.style.background = '';
      hfBtn.style.color = '';
      hfBtn.title = state.operationsTranslations?.aiHandsFreeBtn || 'Hands-free';
    }
    if (state.webOfflineRecState || _offlineRecStarting) {
      cancelWebOfflineCapture();
    }
    if (state.webAiRecognition) {
      detachWebAiRecognition();
      const micBtn = document.getElementById('btnWebAiMic');
      if (micBtn) micBtn.textContent = '🎤';
    }
    setWebAiVisualizerListening(false);
  });
}

function encodeFloatChunksToWav16k(chunks, sourceSampleRate) {
  let totalLen = 0;
  for (let i = 0; i < chunks.length; i++) totalLen += chunks[i].length;
  if (totalLen === 0) return null;
  const merged = new Float32Array(totalLen);
  let offset = 0;
  for (let i = 0; i < chunks.length; i++) {
    merged.set(chunks[i], offset);
    offset += chunks[i].length;
  }
  const targetRate = 16000;
  let mono16k;
  if (sourceSampleRate === targetRate) {
    mono16k = merged;
  } else {
    const ratio = sourceSampleRate / targetRate;
    const outLen = Math.max(1, Math.min(targetRate * 15, Math.floor(totalLen / ratio)));
    mono16k = new Float32Array(outLen);
    for (let i = 0; i < outLen; i++) {
      const pos = i * ratio;
      const idx = Math.floor(pos);
      const frac = pos - idx;
      const s0 = merged[Math.min(idx, totalLen - 1)];
      const s1 = merged[Math.min(idx + 1, totalLen - 1)];
      mono16k[i] = s0 + (s1 - s0) * frac;
    }
  }
  const numSamples = Math.min(targetRate * 15, mono16k.length);
  const buffer = new ArrayBuffer(44 + numSamples * 2);
  const view = new DataView(buffer);
  const writeStr = (off, s) => { for (let i = 0; i < s.length; i++) view.setUint8(off + i, s.charCodeAt(i)); };
  writeStr(0, 'RIFF');
  view.setUint32(4, 36 + numSamples * 2, true);
  writeStr(8, 'WAVE');
  writeStr(12, 'fmt ');
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true);
  view.setUint16(22, 1, true);
  view.setUint32(24, targetRate, true);
  view.setUint32(28, targetRate * 2, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  writeStr(36, 'data');
  view.setUint32(40, numSamples * 2, true);
  let p = 44;
  for (let i = 0; i < numSamples; i++) {
    const s = Math.max(-1, Math.min(1, mono16k[i]));
    view.setInt16(p, s < 0 ? Math.round(s * 32768) : Math.round(s * 32767), true);
    p += 2;
  }
  return new Uint8Array(buffer);
}

let _offlineRecEpoch = 0;
let _offlineRecStarting = false;

function cancelWebOfflineCapture() {
  _offlineRecEpoch++;
  _offlineRecStarting = false;
  cleanupWebOfflineCapture(false);
}

function cleanupWebOfflineCapture(returnWav) {
  const rec = state.webOfflineRecState;
  state.webOfflineRecState = null;
  const btn = document.getElementById('btnWebAiMic');
  if (btn) btn.textContent = '🎤';
  if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
  if (!rec) return null;
  if (rec.autoStopTimer) { clearTimeout(rec.autoStopTimer); rec.autoStopTimer = null; }
  try { if (rec.processor) { rec.processor.onaudioprocess = null; rec.processor.disconnect(); } } catch { }
  try { if (rec.source) rec.source.disconnect(); } catch { }
  try { if (rec.zeroGain) rec.zeroGain.disconnect(); } catch { }
  try { if (rec.stream) rec.stream.getTracks().forEach(t => t.stop()); } catch { }
  const sr = rec.audioCtx ? rec.audioCtx.sampleRate : 16000;
  try { if (rec.audioCtx && typeof rec.audioCtx.close === 'function') rec.audioCtx.close(); } catch { }
  return returnWav ? encodeFloatChunksToWav16k(rec.chunks, sr) : null;
}

async function stopWebOfflineVoiceCaptureAndSend() {
  _offlineRecEpoch++;
  _offlineRecStarting = false;
  const wav = cleanupWebOfflineCapture(true);
  if (!wav || wav.byteLength <= 44 || state.webAiBusy) return;
  const chatEpoch = state.webAiChatEpoch;
  setWebAiControlsBusy(true);
  try {
    const res = await fetchWithTimeout('/api/ai/voice', {
      method: 'POST',
      headers: { 'Content-Type': 'audio/wav' },
      body: wav
    }, 90000);
    if (res.status === 401) {
      location.replace('/login');
      return;
    }
    const data = await res.json().catch(() => null);
    if (!res.ok || data?.success === false || data?.ok === false) {
      const errMsg = data?.reply || data?.message || `HTTP ${res.status}`;
      showToast(`⚠ ${errMsg}`);
      if (chatEpoch === state.webAiChatEpoch && errMsg)
        appendWebAiChatBubble('COVAS', `⚠ ${errMsg}`);
      return;
    }
    if (chatEpoch === state.webAiChatEpoch && data) {
      if (typeof data.transcript === 'string' && data.transcript.trim())
        appendWebAiChatBubble('CMDR', data.transcript);
      if (typeof data.reply === 'string' && data.reply.trim())
        appendWebAiChatBubble('COVAS', data.reply);
    }
    if (Array.isArray(data?.proposals))
      renderWebCovasProposalPopup({ pendingAiProposals: data.proposals });
  } catch (err) {
    if (chatEpoch === state.webAiChatEpoch)
      appendWebAiChatBubble('COVAS', String(err));
  } finally {
    setWebAiControlsBusy(false);
  }
}

async function startWebOfflineVoiceCapture() {
  if (_offlineRecStarting) {
    cancelWebOfflineCapture();
    return;
  }
  if (!navigator.mediaDevices || typeof navigator.mediaDevices.getUserMedia !== 'function') {
    showToast(state.inputTranslations?.webSpeechUnsupported || 'Microphone capture is not supported in this browser');
    return;
  }
  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  if (!AudioCtx) {
    showToast(state.inputTranslations?.webSpeechUnsupported || 'Audio capture is not supported in this browser');
    return;
  }
  if (state.webAiBusy) {
    showToast(state.operationsTranslations?.webCovasStillAnsweringToast || '⏳ COVAS is still answering...');
    return;
  }
  const myEpoch = ++_offlineRecEpoch;
  _offlineRecStarting = true;
  const btn = document.getElementById('btnWebAiMic');
  let stream = null;
  let audioCtx = null;
  try {
    // Create AudioContext synchronously inside the user gesture so iOS Safari does not stay suspended.
    audioCtx = new AudioCtx();
    stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    if (myEpoch !== _offlineRecEpoch || state.webAiBusy || document.hidden) {
      if (myEpoch === _offlineRecEpoch) _offlineRecStarting = false;
      try { stream.getTracks().forEach(t => t.stop()); } catch { }
      try { if (typeof audioCtx.close === 'function') audioCtx.close(); } catch { }
      return;
    }
    if (audioCtx.state === 'suspended' && typeof audioCtx.resume === 'function') {
      await audioCtx.resume();
    }
    if (myEpoch !== _offlineRecEpoch || state.webAiBusy || document.hidden) {
      if (myEpoch === _offlineRecEpoch) _offlineRecStarting = false;
      try { stream.getTracks().forEach(t => t.stop()); } catch { }
      try { if (typeof audioCtx.close === 'function') audioCtx.close(); } catch { }
      return;
    }
    const source = audioCtx.createMediaStreamSource(stream);
    const processor = audioCtx.createScriptProcessor(4096, 1, 1);
    const zeroGain = audioCtx.createGain();
    zeroGain.gain.value = 0;
    const chunks = [];
    let totalSamples = 0;
    const maxSamples = Math.floor(audioCtx.sampleRate * 15);
    const rec = { stream, audioCtx, source, processor, zeroGain, chunks, autoStopTimer: null };
    processor.onaudioprocess = ev => {
      if (state.webOfflineRecState !== rec) return;
      const ch = ev.inputBuffer.getChannelData(0);
      chunks.push(new Float32Array(ch));
      totalSamples += ch.length;
      if (totalSamples >= maxSamples)
        void stopWebOfflineVoiceCaptureAndSend();
    };
    source.connect(processor);
    processor.connect(zeroGain);
    zeroGain.connect(audioCtx.destination);
    rec.autoStopTimer = setTimeout(() => {
      if (state.webOfflineRecState === rec)
        void stopWebOfflineVoiceCaptureAndSend();
    }, 15200);
    _offlineRecStarting = false;
    state.webOfflineRecState = rec;
    if (btn) btn.textContent = '⏹';
    setWebAiVisualizerListening(true);
  } catch (err) {
    try { if (stream) stream.getTracks().forEach(t => t.stop()); } catch { }
    try { if (audioCtx && typeof audioCtx.close === 'function') audioCtx.close(); } catch { }
    if (myEpoch === _offlineRecEpoch) {
      _offlineRecStarting = false;
      cleanupWebOfflineCapture(false);
      showToast(`⚠ ${err?.message || state.inputTranslations?.webMicDenied || 'Microphone access denied'}`);
    }
  }
}

function detachWebAiRecognition() {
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
    hfConsecutiveErrors = 0;
    if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
    detachWebAiRecognition();
    if (btn) {
      btn.textContent = '🎙';
      btn.style.background = '';
      btn.style.color = '';
      btn.title = state.operationsTranslations?.aiHandsFreeBtn || 'Hands-free';
    }
    hooks.onCovasBusyChange?.();
    setWebAiVisualizerListening(false);
    return;
  }
  detachWebAiRecognition();
  cancelWebOfflineCapture();
  if (micBtn) micBtn.textContent = '🎤';
  state.webAiHandsFreeActive = true;
  if (btn) {
    btn.textContent = '🟢';
    btn.style.background = 'var(--hud-accent)';
    btn.style.color = '#080A0E';
    btn.title = state.operationsTranslations?.aiHandsFreeListening || 'Listening...';
  }
  hooks.onCovasBusyChange?.();
  setWebAiVisualizerListening(true);
  startWebAiHandsFreeLoop();
}



function scheduleWebAiHandsFreeRestart(delayMs) {
  if (!state.webAiHandsFreeActive) return;
  if (state.webAiHandsFreeRestartTimer) clearTimeout(state.webAiHandsFreeRestartTimer);
  state.webAiHandsFreeRestartTimer = setTimeout(() => {
    state.webAiHandsFreeRestartTimer = null;
    startWebAiHandsFreeLoop();
  }, delayMs);
}

let hfConsecutiveErrors = 0;

function startWebAiHandsFreeLoop() {
  if (!state.webAiHandsFreeActive || state.webAiRecognition || document.hidden) return;
  if (state.webAiHandsFreeRestartTimer) { clearTimeout(state.webAiHandsFreeRestartTimer); state.webAiHandsFreeRestartTimer = null; }
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) return;
  if (state.webAiBusy) {
    scheduleWebAiHandsFreeRestart(600);
    return;
  }
  const rec = new SR();
  state.webAiRecognition = rec;
  rec.lang = state.sectionLanguage || 'en-GB';
  rec.interimResults = false;
  let hadRecoverableError = false;
  rec.onresult = e => {
    if (state.webAiRecognition !== rec) return;
    hfConsecutiveErrors = 0;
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
    if (state.webAiBusy) {
      showToast(state.operationsTranslations?.webCovasStillAnsweringToast || '⏳ COVAS is still answering...');
      return;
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
    if (state.webAiHandsFreeActive && !hadRecoverableError && !document.hidden && !state.webAiHandsFreeRestartTimer) {
      hfConsecutiveErrors = 0;
      scheduleWebAiHandsFreeRestart(400);
    }
  };
  rec.onerror = ev => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    const errCode = ev && ev.error ? String(ev.error) : '';
    if (errCode === 'no-speech' || errCode === 'aborted') {
      if (state.webAiHandsFreeActive && !document.hidden) {
        hadRecoverableError = true;
        scheduleWebAiHandsFreeRestart(400);
      }
      return;
    }
    if (errCode === 'not-allowed' || errCode === 'service-not-allowed' || errCode === 'audio-capture' || errCode === 'language-not-supported') {
      hfConsecutiveErrors = 0;
      if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
      showToast(`⚠ ${errCode}`);
      return;
    }
    hadRecoverableError = true;
    hfConsecutiveErrors++;
    if (hfConsecutiveErrors > 5) {
      hfConsecutiveErrors = 0;
      if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
      showToast(formatText(state.operationsTranslations?.webHandsFreePausedFmt || '⚠ Hands-free paused ({0})', errCode || 'speech error'));
      return;
    }
    if (state.webAiHandsFreeActive && !document.hidden) {
      const backoff = Math.min(16000, 1000 * (2 ** (hfConsecutiveErrors - 1)));
      scheduleWebAiHandsFreeRestart(backoff);
    }
  };
  try {
    rec.start();
  } catch (err) {
    if (state.webAiRecognition === rec) state.webAiRecognition = null;
    if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
    showToast(`⚠ ${err?.message || state.inputTranslations?.webSpeechFailed || 'Speech recognition failed'}`);
  }
}

function setWebAiVisualizerListening(active) {
  const aiBox = document.getElementById('webAiVisualizer');
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  if (!aiBox || !aiBeacon || !aiSub) return;
  clearTimeout(state.webAiVizIdleTimer);
  state.webAiVizIdleTimer = null;
  aiBox.classList.remove('live-fft');
  const aiBars = document.getElementById('webAiVizBars');
  if (aiBars) {
    for (let i = 0; i < aiBars.children.length; i++)
      aiBars.children[i].style.transform = '';
  }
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
  if (_offlineRecStarting) {
    cancelWebOfflineCapture();
    return;
  }
  if (state.webOfflineRecState) {
    void stopWebOfflineVoiceCaptureAndSend();
    return;
  }
  const btn = document.getElementById('btnWebAiMic');
  if (!state.webAiHandsFreeActive && state.webAiRecognition) {
    detachWebAiRecognition();
    if (btn) btn.textContent = '🎤';
    setWebAiVisualizerListening(false);
    return;
  }
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  const whisperReady = !!(state.lastPayload?.aiSttEngine === 'whisper_local' && state.lastPayload?.whisperOfflineReady);
  if (whisperReady || !SR) {
    if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
    void startWebOfflineVoiceCapture();
    return;
  }
  if (state.webAiHandsFreeActive) toggleWebAiHandsFree();
  if (state.webAiBusy) {
    showToast(state.operationsTranslations?.webCovasStillAnsweringToast || '⏳ COVAS is still answering...');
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
  rec.onerror = ev => {
    if (state.webAiRecognition !== rec) return;
    state.webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
    const code = ev && ev.error ? String(ev.error) : '';
    if (code && code !== 'aborted') showToast(`⚠ ${code}`);
  };
  try {
    rec.start();
  } catch (err) {
    if (state.webAiRecognition === rec) state.webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!state.webAiHandsFreeActive) setWebAiVisualizerListening(false);
    showToast(`⚠ ${err?.message || state.inputTranslations?.webSpeechFailed || 'Speech recognition failed'}`);
  }
}


export async function runWebAiQuick(action) {
  const log = document.getElementById('webAiChatLog');
  if (action === 'clear') {
    state.webAiChatEpoch++;
    try {
      const res = await postWebJson('/api/ai/quick', { action: 'clear' });
      if (res && res.success) {
        state.webAiChatExportLines.length = 0;
        if (log) log.replaceChildren();
      }
    } catch (err) {
      showToast(`⚠ ${String(err)}`);
    }
    return;
  }
  if (state.webAiBusy) return;
  const chatEpoch = state.webAiChatEpoch;
  setWebAiControlsBusy(true);
  try {
    appendWebAiChatBubble('CMDR', `⚡ ${action}`);
    const data = await postWebJson('/api/ai/quick', { action }, { timeoutMs: 90000 });
    if (chatEpoch === state.webAiChatEpoch) {
      if (typeof data?.reply === 'string' && data.reply.trim()) {
        appendWebAiChatBubble('COVAS', data.reply);
      } else if ((data?.success === false || data?.ok === false) && data?.message) {
        appendWebAiChatBubble('COVAS', `⚠ ${data.message}`);
      }
    }
  } catch (err) {
    if (chatEpoch === state.webAiChatEpoch) appendWebAiChatBubble('COVAS', `⚠ ${err}`);
  } finally {
    setWebAiControlsBusy(false);
  }
}

export async function speakWebGalnet(stop) {
  try {
    await postWebJson('/api/galnet/speak', stop ? { stop: true } : { index: state.selectedGalnetIndex || 0 });
  } catch { }
}

function setWebCovasProposalButtonsDisabled(disabled) {
  const allBtn = document.getElementById('btnWebApplyAllCovasProposals');
  const applyBtn = document.getElementById('btnWebApplyCovasProposal');
  const dismissBtn = document.querySelector('#webCovasProposalPopup [data-action="dismiss-covas-proposal"]');
  if (allBtn) allBtn.disabled = !!disabled;
  if (applyBtn) applyBtn.disabled = !!disabled;
  if (dismissBtn) dismissBtn.disabled = !!disabled;
}

export function renderWebCovasProposalPopup(payload, forceUpdate = false) {
  if (state.webCovasProposalBusy && !forceUpdate) return;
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
  if (state.webCovasProposalBusy) return;
  state.webCovasProposalBusy = true;
  setWebCovasProposalButtonsDisabled(true);
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply-all', {}, { silent: true });
    triggerWebHaptic(res?.success ? 'confirm' : 'warn');
    showToast(res?.success ? `✓ ${res.message || ''}` : `⚠ ${res?.message || 'Error'}`);
    if (Array.isArray(res?.pendingAiProposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: res.pendingAiProposals }, true);
    }
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    state.webCovasProposalBusy = false;
    setWebCovasProposalButtonsDisabled(false);
  }
}

export async function applyWebCovasProposalPopup() {
  if (state.webCovasProposalBusy || !state.activeWebCovasProposalId) return;
  const id = state.activeWebCovasProposalId;
  state.webCovasProposalBusy = true;
  setWebCovasProposalButtonsDisabled(true);
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply', { id }, { silent: true });
    triggerWebHaptic(res?.success ? 'confirm' : 'warn');
    showToast(res?.success ? `✓ ${res.message || ''}` : `⚠ ${res?.message || 'Error'}`);
    if (Array.isArray(res?.pendingAiProposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: res.pendingAiProposals }, true);
    }
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    state.webCovasProposalBusy = false;
    setWebCovasProposalButtonsDisabled(false);
  }
}

export async function dismissWebCovasProposalPopup() {
  if (state.webCovasProposalBusy) return;
  const id = state.activeWebCovasProposalId;
  if (!id) {
    renderWebCovasProposalPopup({ pendingAiProposals: [] }, true);
    return;
  }
  state.webCovasProposalBusy = true;
  setWebCovasProposalButtonsDisabled(true);
  try {
    const res = await postWebJson('/api/ai/config-proposal/dismiss', { id }, { silent: true });
    if (Array.isArray(res?.pendingAiProposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: res.pendingAiProposals }, true);
    } else if (res && res.success === false && res.message) {
      showToast(`⚠ ${res.message}`);
    }
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    state.webCovasProposalBusy = false;
    setWebCovasProposalButtonsDisabled(false);
  }
}

