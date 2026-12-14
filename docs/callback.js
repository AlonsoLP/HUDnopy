// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        docs/callback.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Hardened static OAuth 2.0 callback relay script forwarding
//              Frontier cAPI responses only to validated loopback listeners.
// -----------------------------------------------------------------------------

(function () {
  var i18n = {
    es: {
      htmlLang: "es",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Devolviendo la autorización a HUDnopy en tu PC…",
      fallbackPrefix: "Si HUDnopy no recibe la respuesta automáticamente, ",
      fallbackLink: "pulsa aquí",
      fallbackSuffix: ".",
      missingCode: "No se ha recibido ningún código de autorización de Frontier. Vuelve a HUDnopy y pulsa «Conectar con Frontier».",
      invalidState: "El parámetro de estado OAuth es inválido o falta. Vuelve a HUDnopy e inicia de nuevo la conexión con Frontier.",
      framedError: "Por seguridad, esta página no puede ejecutarse dentro de un marco incrustado."
    },
    en: {
      htmlLang: "en",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Returning authorization to HUDnopy on your PC…",
      fallbackPrefix: "If HUDnopy does not receive the response automatically, ",
      fallbackLink: "click here",
      fallbackSuffix: ".",
      missingCode: "No authorization code was received from Frontier. Return to HUDnopy and click \"Connect to Frontier\".",
      invalidState: "Missing or invalid OAuth state token. Return to HUDnopy and start the Frontier sign-in flow again.",
      framedError: "For security reasons, this OAuth callback page cannot run inside an embedded frame."
    },
    fr: {
      htmlLang: "fr",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Renvoi de l’autorisation vers HUDnopy sur votre PC…",
      fallbackPrefix: "Si HUDnopy ne reçoit pas la réponse automatiquement, ",
      fallbackLink: "cliquez ici",
      fallbackSuffix: ".",
      missingCode: "Aucun code d’autorisation n’a été reçu de Frontier. Revenez dans HUDnopy et cliquez sur « Connecter à Frontier ».",
      invalidState: "Le jeton d’état OAuth est manquant ou invalide. Revenez dans HUDnopy et relancez la connexion Frontier.",
      framedError: "Pour des raisons de sécurité, cette page ne peut pas s’exécuter dans un cadre intégré."
    },
    de: {
      htmlLang: "de",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Autorisierung wird an HUDnopy auf deinem PC zurückgeleitet…",
      fallbackPrefix: "Falls HUDnopy die Antwort nicht automatisch erhält, ",
      fallbackLink: "klicke hier",
      fallbackSuffix: ".",
      missingCode: "Es wurde kein Autorisierungscode von Frontier empfangen. Kehre zu HUDnopy zurück und klicke auf „Mit Frontier verbinden“.",
      invalidState: "Ungültiger oder fehlender OAuth-State-Parameter. Kehre zu HUDnopy zurück und starte die Anmeldung erneut.",
      framedError: "Aus Sicherheitsgründen kann diese Callback-Seite nicht in einem eingebetteten Frame ausgeführt werden."
    },
    ru: {
      htmlLang: "ru",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Передача авторизации в HUDnopy на вашем ПК…",
      fallbackPrefix: "Если HUDnopy не получил ответ автоматически, ",
      fallbackLink: "нажмите здесь",
      fallbackSuffix: ".",
      missingCode: "Код авторизации от Frontier не получен. Вернитесь в HUDnopy и нажмите «Подключить Frontier».",
      invalidState: "Отсутствует или некорректен параметр состояния OAuth. Вернитесь в HUDnopy и повторите вход в Frontier.",
      framedError: "В целях безопасности эта страница не может выполняться внутри встроенного фрейма."
    },
    pt: {
      htmlLang: "pt-BR",
      title: "HUDnopy — Frontier Companion API",
      redirecting: "Devolvendo a autorização para o HUDnopy no seu PC…",
      fallbackPrefix: "Se o HUDnopy não receber a resposta automaticamente, ",
      fallbackLink: "clique aqui",
      fallbackSuffix: ".",
      missingCode: "Nenhum código de autorização foi recebido da Frontier. Volte ao HUDnopy e clique em «Conectar à Frontier».",
      invalidState: "Parâmetro de estado OAuth ausente ou inválido. Volte ao HUDnopy e reinicie a conexão com a Frontier.",
      framedError: "Por segurança, esta página não pode ser executada dentro de um quadro incorporado."
    }
  };

  function detectLang() {
    var langs = (navigator.languages && navigator.languages.length)
      ? navigator.languages
      : [navigator.language || navigator.userLanguage || "en"];
    for (var i = 0; i < langs.length; i++) {
      var code = String(langs[i] || "").toLowerCase().split(/[-_]/)[0];
      if (Object.prototype.hasOwnProperty.call(i18n, code)) return code;
    }
    return "en";
  }

  var t = i18n[detectLang()];
  document.documentElement.lang = t.htmlLang;
  document.title = t.title;
  document.getElementById("title").textContent = t.title;

  var msg = document.getElementById("msg");

  if (window.self !== window.top) {
    msg.className = "err";
    msg.textContent = t.framedError;
    return;
  }

  msg.textContent = t.redirecting;

  var params = new URLSearchParams(window.location.search);
  var rawCode = params.get("code") || "";
  var rawError = params.get("error") || "";
  if (!rawCode && !rawError) {
    msg.className = "err";
    msg.textContent = t.missingCode;
    return;
  }

  var state = params.get("state") || "";
  var stateMatch = /^([1-9]\d{3,4})\.([A-Za-z0-9_-]{24,128})$/.exec(state);
  if (!stateMatch) {
    msg.className = "err";
    msg.textContent = t.invalidState;
    return;
  }

  var port = Number(stateMatch[1]);
  if (!Number.isInteger(port) || port < 1024 || port > 65535) {
    msg.className = "err";
    msg.textContent = t.invalidState;
    return;
  }

  var safeParams = new URLSearchParams();
  ["code", "state", "error", "error_description"].forEach(function (key) {
    if (params.has(key)) {
      safeParams.set(key, String(params.get(key) || "").slice(0, 2048));
    }
  });
  var qs = safeParams.toString();
  var target = "http://127.0.0.1:" + port + "/callback" + (qs ? ("?" + qs) : "");

  document.getElementById("fallbackPrefix").textContent = t.fallbackPrefix;
  var link = document.getElementById("link");
  link.textContent = t.fallbackLink;
  link.href = target;
  document.getElementById("fallbackSuffix").textContent = t.fallbackSuffix;
  document.getElementById("fallback").style.display = "block";

  try {
    if (window.history && typeof window.history.replaceState === "function") {
      window.history.replaceState(null, "", window.location.pathname);
    }
  } catch (_) {}

  window.setTimeout(function () {
    window.location.assign(target);
  }, 50);
})();
