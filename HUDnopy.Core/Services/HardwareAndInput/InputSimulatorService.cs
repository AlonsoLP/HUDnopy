// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/InputSimulatorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Low-level Windows SendInput keyboard/macro dispatcher targeting Elite Dangerous.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Low-level Windows SendInput keyboard/macro dispatcher targeting Elite Dangerous.
/// </summary>
public partial class InputSimulatorService : IDisposable
{
    private const int MaxMacroSteps = 32;
    private const int MaxStepDelayMs = 5000;
    private const int MaxTotalDelayMs = 25000;
    private static readonly int InputStructSize = Marshal.SizeOf<INPUT>();

    private readonly BindingsService _bindingsService;
    private readonly ConfigService _configService;
    private readonly SemaphoreSlim _executionLock = new(1, 1);
    private readonly Lock _macroSync = new();
    private CancellationTokenSource? _activeMacroCts;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly CancellationToken _shutdownToken;
    private int _macroRunningFlag;
    private int _disposed;

    internal readonly record struct KeySpec(ushort Vk, ushort ScanCode, bool Extended);

    public Func<bool> IsGameDetected { get; set; } = static () => false;
    public bool IsMacroRunning => Volatile.Read(ref _macroRunningFlag) != 0;
    internal IInputInjector? InputInjectorOverride { get; set; }
    internal Func<string, string, CancellationToken, Task<(bool Ok, string Status)>>? CommsChatDispatcherOverride { get; set; }
    public event Action<string, string>? CommandExecuted;
    public event Action<bool>? MacroRunningChanged;

    /// <summary>
    /// Cancels any currently executing timed macro or inline sequence cleanly.
    /// </summary>
    public bool CancelActiveMacro()
    {
        CancellationTokenSource? cts;
        lock (_macroSync)
            cts = _activeMacroCts;
        if (cts is null)
            return false;
        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public InputSimulatorService(BindingsService bindingsService, ConfigService configService)
    {
        _bindingsService = bindingsService;
        _configService = configService;
        _shutdownToken = _shutdownCts.Token;
    }

    public async Task<(bool Success, string Message)> ExecuteActionAsync(string? actionId, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Input simulator disposed.");

        string language;
        lock (ConfigService.StateSyncRoot)
            language = _configService.Current.InterfaceLanguage;
        var text = InputTranslations.ForLanguage(language);
        if (string.IsNullOrWhiteSpace(actionId))
            return (false, string.Format(text["actionMissing"], actionId ?? ""));

        if (!IsGameDetected())
            return (false, text["gameInactive"]);

        CancellationTokenSource? linkedCts = null;
        bool lockAcquired = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownToken);
            CancellationToken effectiveCt = linkedCts.Token;

            await _executionLock.WaitAsync(effectiveCt).ConfigureAwait(false);
            lockAcquired = true;
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Input simulator disposed.");

            return await ExecuteActionCoreAsync(actionId.Trim(), language, text, depth: 0, effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Input simulator disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Input simulator disposed.");
        }
        finally
        {
            if (lockAcquired)
            {
                try { _executionLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
        }
    }

    public static string SanitizeCommsMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "";
        var sb = new System.Text.StringBuilder(Math.Min(message.Length, 160));
        foreach (char c in message)
        {
            if (c is '\r' or '\n' or '\t' or ' ')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
            if (sb.Length >= 160)
                break;
        }
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
            sb.Length--;
        return sb.ToString().Trim();
    }

    public static string NormalizeCommsChannel(string? channel)
    {
        if (channel is null)
            return "/l";
        string c = channel.Trim().ToLowerInvariant();
        if (c.Length == 0)
            return "";
        return c switch
        {
            "/l" or "l" or "local" or "player" => "/l",
            "/s" or "s" or "squadron" or "squad" => "/s",
            "/w" or "w" or "wing" => "/w",
            "/sy" or "sy" or "system" or "starsystem" => "/sy",
            "/t" or "t" or "target" => "/t",
            _ => "/l"
        };
    }

    /// <summary>
    /// Opens in-game Quick Comms, injects a sanitized Unicode chat line, and submits with Enter.
    /// </summary>
    public async Task<(bool Ok, string Status)> SendCommsChatAsync(string? channel, string message, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Input simulator disposed.");

        string cleanMsg = SanitizeCommsMessage(message);
        if (cleanMsg.Length == 0)
            return (false, SettingsLoc("inputEmptyMessageMsg"));

        string normChannel = NormalizeCommsChannel(channel);
        string payload = string.IsNullOrEmpty(normChannel) ? cleanMsg : $"{normChannel} {cleanMsg}";

        if (CommsChatDispatcherOverride is { } overrideFn)
        {
            var ovRes = await overrideFn(normChannel, cleanMsg, ct).ConfigureAwait(false);
            if (ovRes.Ok)
                RaiseCommandExecuted("CommsQuickReply", payload);
            return ovRes;
        }

        string language;
        lock (ConfigService.StateSyncRoot)
            language = _configService.Current.InterfaceLanguage;
        var text = InputTranslations.ForLanguage(language);

        if (!IsGameDetected())
            return (false, text["gameInactive"]);

        CancellationTokenSource? linkedCts = null;
        bool lockAcquired = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownToken);
            CancellationToken effectiveCt = linkedCts.Token;

            await _executionLock.WaitAsync(effectiveCt).ConfigureAwait(false);
            lockAcquired = true;
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Input simulator disposed.");

            if (InputInjectorOverride is not null || !OperatingSystem.IsWindows())
            {
                IInputInjector injector = InputInjectorOverride ?? PlatformServices.InputInjector;
                if (!injector.IsSupported)
                    return (false, SettingsTranslations.ForLanguage(language)["inputUnsupportedPlatformMsg"]);

                string openSpec = "Key_Enter";
                var commsBind = _bindingsService.Bindings.FirstOrDefault(b =>
                    string.Equals(b.ActionId, "QuickCommsPanel", StringComparison.OrdinalIgnoreCase));
                if (commsBind is not null)
                {
                    bool primaryIsKbd = string.Equals(commsBind.PrimaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrWhiteSpace(commsBind.PrimaryKey);
                    bool secondaryIsKbd = string.Equals(commsBind.SecondaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) &&
                                          !string.IsNullOrWhiteSpace(commsBind.SecondaryKey);
                    if (primaryIsKbd && TryResolveKeyboardCombo(commsBind.PrimaryDevice, commsBind.PrimaryKey, commsBind.PrimaryModifiers, out _, out _, out _))
                    {
                        openSpec = FormatRawKeySpec(commsBind.PrimaryKey, commsBind.PrimaryModifiers);
                    }
                    else if (secondaryIsKbd && TryResolveKeyboardCombo(commsBind.SecondaryDevice, commsBind.SecondaryKey, commsBind.SecondaryModifiers, out _, out _, out _))
                    {
                        openSpec = FormatRawKeySpec(commsBind.SecondaryKey, commsBind.SecondaryModifiers);
                    }
                }

                if (!await injector.SendKeyComboAsync(openSpec, 35, effectiveCt).ConfigureAwait(false))
                    return (false, string.Format(text["inputRejected"], "injector"));

                await Task.Delay(90, effectiveCt).ConfigureAwait(false);
                if (!await injector.SendUnicodeTextAsync(payload, effectiveCt).ConfigureAwait(false))
                    return (false, string.Format(text["inputRejected"], "injector"));

                await Task.Delay(60, effectiveCt).ConfigureAwait(false);
                if (!await injector.SendKeyComboAsync("Key_Enter", 35, effectiveCt).ConfigureAwait(false))
                    return (false, string.Format(text["inputRejected"], "injector"));

                RaiseCommandExecuted("CommsQuickReply", payload);
                return (true, payload);
            }

            var (focused, focusMsg) = await FocusEliteDangerousWindowAsync(text, effectiveCt).ConfigureAwait(false);
            if (!focused)
                return (false, focusMsg);

            // Focus quick comms box (prefer bound QuickCommsPanel with modifiers/secondary fallback, else Enter)
            KeySpec openKey = new(0x0D, 0x1C, false);
            List<KeySpec> openMods = new();
            var commsBinding = _bindingsService.Bindings.FirstOrDefault(b =>
                string.Equals(b.ActionId, "QuickCommsPanel", StringComparison.OrdinalIgnoreCase));
            if (commsBinding is not null)
            {
                bool resolvedComms = TryResolveKeyboardCombo(
                    commsBinding.PrimaryDevice,
                    commsBinding.PrimaryKey,
                    commsBinding.PrimaryModifiers,
                    out var pKey,
                    out var pMods,
                    out _);
                if (!resolvedComms)
                {
                    resolvedComms = TryResolveKeyboardCombo(
                        commsBinding.SecondaryDevice,
                        commsBinding.SecondaryKey,
                        commsBinding.SecondaryModifiers,
                        out pKey,
                        out pMods,
                        out _);
                }

                if (resolvedComms)
                {
                    openKey = pKey;
                    openMods = pMods;
                }
            }

            var (openedOk, openError) = await SendKeyComboHeldAsync(openKey, openMods, 35, effectiveCt).ConfigureAwait(false);
            if (!openedOk)
                return (false, string.Format(text["inputRejected"], openError));

            await Task.Delay(90, effectiveCt).ConfigureAwait(false);

            foreach (char ch in payload)
            {
                effectiveCt.ThrowIfCancellationRequested();
                if (!SendUnicodeChar(ch, keyUp: false))
                    return (false, string.Format(text["inputRejected"], Marshal.GetLastWin32Error()));
                if (!SendUnicodeChar(ch, keyUp: true))
                    return (false, string.Format(text["releaseKey"], Marshal.GetLastWin32Error()));
            }

            await Task.Delay(60, effectiveCt).ConfigureAwait(false);
            var submitKey = new KeySpec(0x0D, 0x1C, false);
            var (submitOk, submitError) = await SendKeyComboHeldAsync(submitKey, Array.Empty<KeySpec>(), 35, effectiveCt).ConfigureAwait(false);
            if (!submitOk)
                return (false, string.Format(text["inputRejected"], submitError));

            RaiseCommandExecuted("CommsQuickReply", payload);
            return (true, payload);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Input simulator disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Input simulator disposed.");
        }
        catch (OperationCanceledException)
        {
            return (false, SettingsTranslations.ForLanguage(language)["inputCommsCancelledMsg"]);
        }
        finally
        {
            if (lockAcquired)
            {
                try { _executionLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
        }
    }

    private string SettingsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private static async Task<(bool Ok, int Error)> SendKeyComboHeldAsync(
        KeySpec mainKey,
        IReadOnlyList<KeySpec> modKeys,
        int holdMs,
        CancellationToken ct)
    {
        var pressedModifiers = new List<KeySpec>(modKeys.Count);
        bool mainKeyPressed = false;
        try
        {
            foreach (var mod in modKeys)
            {
                if (!SendKey(mod, keyUp: false, out int err))
                    return (false, err);
                pressedModifiers.Add(mod);
            }

            if (pressedModifiers.Count > 0)
                await Task.Delay(20, ct).ConfigureAwait(false);

            if (!SendKey(mainKey, keyUp: false, out int mainErr))
                return (false, mainErr);

            mainKeyPressed = true;
            await Task.Delay(holdMs, ct).ConfigureAwait(false);
            return (true, 0);
        }
        finally
        {
            if (mainKeyPressed)
                SendKey(mainKey, keyUp: true, out _);

            for (int i = pressedModifiers.Count - 1; i >= 0; i--)
                SendKey(pressedModifiers[i], keyUp: true, out _);
        }
    }

    private async Task<(bool Success, string Message)> ExecuteActionCoreAsync(
        string actionId,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGameDetected())
            return (false, text["gameInactive"]);

        if (actionId.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
        {
            if (depth > 0)
                return (false, string.Format(text["actionMissing"], actionId));
            return await ExecuteMacroAsync(actionId, language, text, depth + 1, ct).ConfigureAwait(false);
        }

        if (actionId.Contains(',', StringComparison.Ordinal) ||
            actionId.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase))
        {
            if (depth > 0)
                return (false, string.Format(text["actionMissing"], actionId));
            return await ExecuteInlineSequenceAsync(actionId, language, text, depth + 1, ct).ConfigureAwait(false);
        }

        var binding = _bindingsService.Bindings.FirstOrDefault(b =>
            string.Equals(b.ActionId, actionId, StringComparison.OrdinalIgnoreCase));

        if (binding == null)
        {
            return (false, string.Format(text["actionMissing"], actionId));
        }

        var presentation = DeckTranslations.Present(binding, language);
        KeySpec mainKey = default;
        List<KeySpec> modKeys = new();

        bool primaryIsKeyboard = string.Equals(binding.PrimaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) &&
                                 !string.IsNullOrEmpty(binding.PrimaryKey);
        bool secondaryIsKeyboard = string.Equals(binding.SecondaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) &&
                                   !string.IsNullOrEmpty(binding.SecondaryKey);

        string? failedToken = null;
        string sentComboLabel = presentation.FormattedBind;
        string selectedMainKey = "";
        List<string>? selectedModifiers = null;
        bool resolved = primaryIsKeyboard && TryResolveKeyboardCombo(
            binding.PrimaryDevice, binding.PrimaryKey, binding.PrimaryModifiers,
            out mainKey, out modKeys, out failedToken);
        if (resolved)
        {
            sentComboLabel = FormatComboLabel(binding.PrimaryKey, binding.PrimaryModifiers);
            selectedMainKey = binding.PrimaryKey;
            selectedModifiers = binding.PrimaryModifiers;
        }

        if (!resolved && secondaryIsKeyboard)
        {
            resolved = TryResolveKeyboardCombo(
                binding.SecondaryDevice, binding.SecondaryKey, binding.SecondaryModifiers,
                out mainKey, out modKeys, out string? secondaryFailed);
            failedToken ??= secondaryFailed;
            if (resolved)
            {
                sentComboLabel = FormatComboLabel(binding.SecondaryKey, binding.SecondaryModifiers);
                selectedMainKey = binding.SecondaryKey;
                selectedModifiers = binding.SecondaryModifiers;
            }
        }

        if (!resolved)
        {
            if (failedToken is not null)
                return (false, string.Format(text["unknownKey"], failedToken));
            return (false, string.Format(text["noKey"], presentation.DisplayName));
        }

        if (InputInjectorOverride is not null || !OperatingSystem.IsWindows())
        {
            IInputInjector injector = InputInjectorOverride ?? PlatformServices.InputInjector;
            if (!injector.IsSupported)
                return (false, SettingsLoc("inputUnsupportedPlatformMsg"));

            string rawSpec = FormatRawKeySpec(selectedMainKey, selectedModifiers);
            bool injected = await injector.SendKeyComboAsync(rawSpec, 55, ct).ConfigureAwait(false);
            if (!injected)
                return (false, string.Format(text["inputRejected"], "injector"));

            RaiseCommandExecuted(binding.ActionId, binding.DisplayName);
            return (true, string.Format(text["sent"], presentation.DisplayName, sentComboLabel));
        }

        bool focusGameWindow;
        lock (ConfigService.StateSyncRoot)
            focusGameWindow = _configService.Current.FocusGameWindowOnInput;

        if (focusGameWindow)
        {
            var (focused, focusMessage) = await FocusEliteDangerousWindowAsync(text, ct).ConfigureAwait(false);
            if (!focused)
                return (false, focusMessage);
        }

        var pressedModifiers = new List<KeySpec>(modKeys.Count);
        bool mainKeyPressed = false;
        bool keyReleased = true;
        int keyUpError = 0;
        string modifierReleaseError = "";

        try
        {
            // Press modifiers in order
            foreach (var modKey in modKeys)
            {
                if (!SendKey(modKey, keyUp: false, out int error))
                {
                    modifierReleaseError = ReleaseModifiers(pressedModifiers, text);
                    pressedModifiers.Clear();
                    return (false, FormatInputError(string.Format(text["inputRejected"], error), modifierReleaseError));
                }
                pressedModifiers.Add(modKey);
            }

            if (pressedModifiers.Count > 0)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }

            // Press main key and hold 55ms so Elite Dangerous DirectInput reliably detects it
            if (!SendKey(mainKey, keyUp: false, out int keyDownError))
            {
                modifierReleaseError = ReleaseModifiers(pressedModifiers, text);
                pressedModifiers.Clear();
                return (false, FormatInputError(string.Format(text["inputRejected"], keyDownError), modifierReleaseError));
            }

            mainKeyPressed = true;
            await Task.Delay(55, ct).ConfigureAwait(false);
        }
        finally
        {
            // Always release held keys even on cancellation or exception so no key remains stuck down
            if (mainKeyPressed)
            {
                keyReleased = SendKey(mainKey, keyUp: true, out keyUpError);
            }

            if (pressedModifiers.Count > 0)
            {
                modifierReleaseError = ReleaseModifiers(pressedModifiers, text);
            }
        }

        if (!keyReleased)
        {
            return (false, FormatInputError(string.Format(text["releaseKey"], keyUpError), modifierReleaseError));
        }
        if (!string.IsNullOrEmpty(modifierReleaseError))
            return (false, modifierReleaseError);

        RaiseCommandExecuted(binding.ActionId, binding.DisplayName);
        return (true, string.Format(text["sent"], presentation.DisplayName, sentComboLabel));
    }

    private static string FormatComboLabel(string mainKey, List<string>? modifiers)
    {
        static string Clean(string token) =>
            token.StartsWith("Key_", StringComparison.OrdinalIgnoreCase) ? token[4..] : token;
        string trimmedMain = mainKey.Trim();
        if (modifiers is null || modifiers.Count == 0)
            return Clean(trimmedMain);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { trimmedMain };
        var parts = new List<string>(modifiers.Count + 1);
        foreach (string rawMod in modifiers)
        {
            if (string.IsNullOrWhiteSpace(rawMod))
                continue;
            string mod = rawMod.Trim();
            if (seen.Add(mod))
                parts.Add(Clean(mod));
        }
        parts.Add(Clean(trimmedMain));
        return string.Join(" + ", parts);
    }

    private static string FormatRawKeySpec(string mainKey, List<string>? modifiers)
    {
        string trimmedMain = mainKey.Trim();
        if (modifiers is null || modifiers.Count == 0)
            return trimmedMain;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { trimmedMain };
        var parts = new List<string>(modifiers.Count + 1);
        foreach (string rawMod in modifiers)
        {
            if (string.IsNullOrWhiteSpace(rawMod))
                continue;
            string mod = rawMod.Trim();
            if (seen.Add(mod))
                parts.Add(mod);
        }
        parts.Add(trimmedMain);
        return string.Join("+", parts);
    }

    private async Task<(bool Success, string Message)> ExecuteMacroAsync(
        string actionId,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        string[] rawSteps = actionId.ToLowerInvariant() switch
        {
            "macro:combatposture" => new[] { "ResetPowerDistribution", "IncreaseSystemsPower*2", "IncreaseWeaponsPower*2", "DeployHardpointToggle" },
            "macro:escapeposture" => new[] { "ResetPowerDistribution", "IncreaseSystemsPower*2", "IncreaseEnginesPower*2", "UseBoostJuice" },
            "macro:explorationposture" => new[] { "ResetPowerDistribution", "IncreaseEnginesPower*2", "PlayerHUDModeToggle" },
            "macro:silentescape" => new[] { "ToggleButtonUpInput", "DeployHeatSink", "UseBoostJuice" },
            "macro:takeoffsequence" => new[] { "LandingGearToggle", "DELAY:2000", "ResetPowerDistribution", "IncreaseEnginesPower*4", "UseBoostJuice" },
            "macro:landingprep" => new[] { "SetSpeedZero", "DELAY:150", "LandingGearToggle", "DELAY:150", "ShipSpotLightToggle" },
            "macro:explorationfss" => new[] { "SetSpeedZero", "DELAY:200", "PlayerHUDModeToggle", "DELAY:150", "ExplorationFSSEnter" },
            _ => ResolveCustomMacroSteps(actionId)
        };

        string label = _bindingsService.Bindings.FirstOrDefault(b =>
            string.Equals(b.ActionId, actionId, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? actionId;

        return await ExecuteStepsSequenceAsync(actionId, label, ExpandSteps(rawSteps), language, text, depth, ct).ConfigureAwait(false);
    }

    private string[] ResolveCustomMacroSteps(string actionId)
    {
        string? rawSteps;
        lock (ConfigService.StateSyncRoot)
        {
            rawSteps = (_configService.Current.CustomMacros ?? Enumerable.Empty<DeckMacroDefinition>())
                .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m?.Id) && string.Equals(
                    m.Id.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ? m.Id : "Macro:" + m.Id,
                    actionId,
                    StringComparison.OrdinalIgnoreCase))?.Steps;
        }

        return rawSteps?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               ?? Array.Empty<string>();
    }

    private Task<(bool Success, string Message)> ExecuteInlineSequenceAsync(
        string sequence,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        string raw = sequence.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase)
            ? sequence[4..]
            : sequence;
        string[] rawSteps = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return ExecuteStepsSequenceAsync(sequence, "Custom Macro", ExpandSteps(rawSteps), language, text, depth, ct);
    }

    private async Task<(bool Success, string Message)> ExecuteStepsSequenceAsync(
        string commandId,
        string commandLabel,
        IReadOnlyList<string> steps,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        if (steps.Count == 0)
            return (false, string.Format(text["actionMissing"], commandId));

        using var macroCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_macroSync)
            _activeMacroCts = macroCts;

        int executedSteps = 0;
        int totalDelayMs = 0;
        try
        {
            Volatile.Write(ref _macroRunningFlag, 1);
            RaiseMacroRunningChanged(true);

            foreach (string step in steps.Take(MaxMacroSteps))
            {
                macroCts.Token.ThrowIfCancellationRequested();

                if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(step[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                    {
                        int remaining = MaxTotalDelayMs - totalDelayMs;
                        int delayMs = Math.Min(Math.Clamp(ms, 20, MaxStepDelayMs), remaining);
                        if (delayMs > 0)
                        {
                            totalDelayMs += delayMs;
                            await Task.Delay(delayMs, macroCts.Token).ConfigureAwait(false);
                        }
                    }
                    continue;
                }

                if (step.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ||
                    step.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ||
                    step.Contains(',', StringComparison.Ordinal))
                    continue;

                if (executedSteps > 0)
                    await Task.Delay(90, macroCts.Token).ConfigureAwait(false);

                var (ok, msg) = await ExecuteActionCoreAsync(step, language, text, depth, macroCts.Token).ConfigureAwait(false);
                if (!ok)
                    return (false, msg);
                executedSteps++;
            }

            if (executedSteps == 0)
                return (false, string.Format(text["actionMissing"], commandId));

            RaiseCommandExecuted(commandId, commandLabel);
            return (true, string.Format(text["sent"], commandLabel, "MACRO"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, SettingsLoc("inputMacroCancelledMsg"));
        }
        finally
        {
            lock (_macroSync)
            {
                if (ReferenceEquals(_activeMacroCts, macroCts))
                    _activeMacroCts = null;
            }
            Volatile.Write(ref _macroRunningFlag, 0);
            RaiseMacroRunningChanged(false);
        }
    }

    private void RaiseCommandExecuted(string actionId, string label)
    {
        foreach (var h in Delegate.EnumerateInvocationList(CommandExecuted))
        {
            try { h(actionId, label); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("InputSimulator", "CommandExecuted subscriber failed.", ex); }
        }
    }

    private void RaiseMacroRunningChanged(bool isRunning)
    {
        foreach (var h in Delegate.EnumerateInvocationList(MacroRunningChanged))
        {
            try { h(isRunning); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("InputSimulator", "MacroRunningChanged subscriber failed.", ex); }
        }
    }

    /// <summary>
    /// Expands repeat tokens such as <c>IncreaseEnginesPower*4</c> (2..6) up to <see cref="MaxMacroSteps"/>.
    /// </summary>
    internal static List<string> ExpandSteps(IEnumerable<string> rawSteps)
    {
        var expanded = new List<string>(MaxMacroSteps);
        foreach (string raw in rawSteps)
        {
            string step = raw.Trim();
            if (string.IsNullOrEmpty(step))
                continue;

            int starIdx = step.LastIndexOf('*');
            if (starIdx > 0 &&
                !step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(step[(starIdx + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int repeat))
            {
                string action = step[..starIdx].Trim();
                int count = Math.Clamp(repeat, 1, 6);
                for (int i = 0; i < count && expanded.Count < MaxMacroSteps; i++)
                    expanded.Add(action);
            }
            else
            {
                expanded.Add(step);
            }

            if (expanded.Count >= MaxMacroSteps)
                break;
        }
        return expanded;
    }

    /// <summary>
    /// Validates and normalizes comma-separated macro steps (supporting <c>DELAY:ms</c>, <c>Macro:Id</c>,
    /// and <c>Action*N</c> repeats) with safety bounds for total steps and delay.
    /// </summary>
    public static (bool Valid, string Normalized, string Error) ValidateAndNormalizeMacroSteps(string? rawSteps)
    {
        if (string.IsNullOrWhiteSpace(rawSteps))
            return (false, "", "Macro steps cannot be empty.");

        string[] tokens = rawSteps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return (false, "", "Macro steps cannot be empty.");

        var normalized = new List<string>(tokens.Length);
        int expandedCount = 0;
        int totalDelayMs = 0;

        foreach (string token in tokens)
        {
            if (token.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(token[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) ||
                    ms < 20 || ms > MaxStepDelayMs)
                {
                    return (false, "", $"Invalid delay '{token}' (allowed: 20..{MaxStepDelayMs} ms).");
                }
                totalDelayMs += ms;
                if (totalDelayMs > MaxTotalDelayMs)
                    return (false, "", $"Total macro delay exceeds {MaxTotalDelayMs} ms.");
                normalized.Add($"DELAY:{ms}");
                expandedCount++;
            }
            else
            {
                string actionPart = token;
                int repeat = 1;
                int starIdx = token.LastIndexOf('*');
                if (starIdx > 0)
                {
                    if (!int.TryParse(token[(starIdx + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out repeat) ||
                        repeat < 1 || repeat > 6)
                    {
                        return (false, "", $"Invalid repeat count in '{token}' (allowed: 1..6).");
                    }
                    actionPart = token[..starIdx].Trim();
                }

                if (string.IsNullOrWhiteSpace(actionPart) || actionPart.Length > 80)
                    return (false, "", $"Invalid action token '{token}'.");

                if (actionPart.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ||
                    actionPart.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "", $"Nested macro or sequence token '{token}' is not allowed inside macro steps.");
                }

                foreach (char ch in actionPart)
                {
                    if (!char.IsLetterOrDigit(ch) && ch is not ('_' or ':' or '-'))
                        return (false, "", $"Unsupported character in action '{token}'.");
                }

                expandedCount += repeat;
                normalized.Add(repeat > 1 ? $"{actionPart}*{repeat}" : actionPart);
            }

            if (expandedCount > MaxMacroSteps)
                return (false, "", $"Macro exceeds maximum of {MaxMacroSteps} expanded steps.");
        }

        return (true, string.Join(", ", normalized), "");
    }

    internal static bool TryResolveKeyboardCombo(
        string? device,
        string? key,
        List<string>? modifiers,
        out KeySpec mainKey,
        out List<KeySpec> modKeys,
        out string? failedToken)
    {
        mainKey = default;
        modKeys = new List<KeySpec>();
        failedToken = null;

        if (!string.Equals(device, "Keyboard", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(key))
            return false;

        if (!TryGetKeySpec(key, out mainKey))
        {
            failedToken = key;
            return false;
        }

        if (modifiers is not null)
        {
            var seenMods = new HashSet<KeySpec> { mainKey };
            foreach (string mod in modifiers)
            {
                if (string.IsNullOrWhiteSpace(mod))
                    continue;
                if (!TryGetKeySpec(mod, out KeySpec modKey))
                {
                    modKeys.Clear();
                    failedToken = mod;
                    return false;
                }
                if (seenMods.Add(modKey))
                    modKeys.Add(modKey);
            }
        }

        return true;
    }

    private static async Task<(bool Success, string Message)> FocusEliteDangerousWindowAsync(
        IReadOnlyDictionary<string, string> text,
        CancellationToken ct)
    {
        IntPtr windowHandle = await Task.Run(FindEliteDangerousWindow, ct).ConfigureAwait(false);
        if (windowHandle == IntPtr.Zero)
        {
            return (false, text["gameWindowMissing"]);
        }

        if (GetForegroundWindow() == windowHandle && !IsIconic(windowHandle))
        {
            return (true, "");
        }

        if (IsIconic(windowHandle))
            ShowWindow(windowHandle, SW_RESTORE);

        SetForegroundWindow(windowHandle);
        await Task.Delay(100, ct).ConfigureAwait(false);

        if (GetForegroundWindow() != windowHandle)
        {
            if (!IsWindow(windowHandle))
                Volatile.Write(ref _cachedWindowHandle, IntPtr.Zero);
            return (false, text["focusDenied"]);
        }

        return (true, "");
    }

    private static nint _cachedWindowHandle;

    private static bool IsValidEliteWindowHandle(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            return false;

        _ = GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == 0)
            return false;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return EliteFileWatcherService.IsEliteProcessName(process.ProcessName);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static IntPtr FindEliteDangerousWindow()
    {
        nint cached = Volatile.Read(ref _cachedWindowHandle);
        if (cached != 0 && IsValidEliteWindowHandle(cached))
            return cached;

        Volatile.Write(ref _cachedWindowHandle, 0);

        nint processMatch = 0;
        ReadOnlySpan<string> processNames = ["EliteDangerous64", "EliteDangerous32", "EliteDangerous"];
        foreach (string procName in processNames)
        {
            Process[] matches;
            try
            {
                matches = Process.GetProcessesByName(procName);
            }
            catch
            {
                continue;
            }

            foreach (var process in matches)
            {
                using (process)
                {
                    if (processMatch != 0)
                        continue;

                    try
                    {
                        nint windowHandle = process.MainWindowHandle;
                        if (windowHandle != 0)
                            processMatch = windowHandle;
                    }
                    catch (InvalidOperationException)
                    {
                        // Process may have exited while enumerating its windows.
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // Windows may deny access to protected process information.
                    }
                }
            }

            if (processMatch != 0)
                break;
        }

        Volatile.Write(ref _cachedWindowHandle, processMatch);
        return processMatch;
    }

    private static string ReleaseModifiers(List<KeySpec> pressedModifiers, IReadOnlyDictionary<string, string> text)
    {
        string firstError = "";
        for (int i = pressedModifiers.Count - 1; i >= 0; i--)
        {
            if (!SendKey(pressedModifiers[i], keyUp: true, out int error) && string.IsNullOrEmpty(firstError))
            {
                firstError = string.Format(text["releaseModifier"], error);
            }
        }

        return firstError;
    }

    private static string FormatInputError(string message, string releaseError)
    {
        return string.IsNullOrEmpty(releaseError) ? message : $"{message} {releaseError}";
    }

    private static bool SendKey(KeySpec key, bool keyUp, out int error)
    {
        ushort scanCode = key.ScanCode != 0
            ? key.ScanCode
            : (ushort)MapVirtualKey(key.Vk, MAPVK_VK_TO_VSC);

        uint flags = scanCode != 0 ? KEYEVENTF_SCANCODE : 0u;
        if (key.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;

        INPUT input = default;
        input.type = INPUT_KEYBOARD;
        input.U.ki.wVk = scanCode != 0 ? (ushort)0 : key.Vk;
        input.U.ki.wScan = scanCode;
        input.U.ki.dwFlags = flags;
        input.U.ki.time = 0;
        input.U.ki.dwExtraInfo = IntPtr.Zero;

        bool sent = SendInput(1, in input, InputStructSize) == 1;
        error = sent ? 0 : Marshal.GetLastWin32Error();
        return sent;
    }

    private static bool SendUnicodeChar(char ch, bool keyUp)
    {
        INPUT input = default;
        input.type = INPUT_KEYBOARD;
        input.U.ki.wVk = 0;
        input.U.ki.wScan = ch;
        input.U.ki.dwFlags = keyUp ? (KEYEVENTF_UNICODE | KEYEVENTF_KEYUP) : KEYEVENTF_UNICODE;
        input.U.ki.time = 0;
        input.U.ki.dwExtraInfo = IntPtr.Zero;
        return SendInput(1, in input, InputStructSize) == 1;
    }

    /// <summary>
    /// Maps an Elite Dangerous DirectInput key name (e.g. Key_J, Key_Apostrophe, Key_RightShift)
    /// to its Set-1 hardware scan code and virtual key so non-US / ISO Windows layouts work reliably.
    /// </summary>
    private static bool TryGetKeySpec(string edKey, out KeySpec spec)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(edKey))
            return false;

        string clean = edKey.StartsWith("Key_", StringComparison.OrdinalIgnoreCase)
            ? edKey[4..]
            : edKey;

        if (clean.Length == 1)
        {
            char c = char.ToUpperInvariant(clean[0]);
            ushort sc = c switch
            {
                '1' => 0x02, '2' => 0x03, '3' => 0x04, '4' => 0x05, '5' => 0x06,
                '6' => 0x07, '7' => 0x08, '8' => 0x09, '9' => 0x0A, '0' => 0x0B,
                'Q' => 0x10, 'W' => 0x11, 'E' => 0x12, 'R' => 0x13, 'T' => 0x14,
                'Y' => 0x15, 'U' => 0x16, 'I' => 0x17, 'O' => 0x18, 'P' => 0x19,
                'A' => 0x1E, 'S' => 0x1F, 'D' => 0x20, 'F' => 0x21, 'G' => 0x22,
                'H' => 0x23, 'J' => 0x24, 'K' => 0x25, 'L' => 0x26,
                'Z' => 0x2C, 'X' => 0x2D, 'C' => 0x2E, 'V' => 0x2F, 'B' => 0x30,
                'N' => 0x31, 'M' => 0x32,
                _ => 0
            };
            if (sc != 0)
            {
                spec = new KeySpec(c, sc, false);
                return true;
            }
        }

        switch (clean.ToLowerInvariant())
        {
            case "leftshift": spec = new KeySpec(0xA0, 0x2A, false); return true;
            case "rightshift": spec = new KeySpec(0xA1, 0x36, false); return true;
            case "leftcontrol": spec = new KeySpec(0xA2, 0x1D, false); return true;
            case "rightcontrol": spec = new KeySpec(0xA3, 0x1D, true); return true;
            case "leftalt": spec = new KeySpec(0xA4, 0x38, false); return true;
            case "rightalt": spec = new KeySpec(0xA5, 0x38, true); return true;
            case "leftwin": spec = new KeySpec(0x5B, 0x5B, true); return true;
            case "rightwin": spec = new KeySpec(0x5C, 0x5C, true); return true;
            case "space": spec = new KeySpec(0x20, 0x39, false); return true;
            case "enter":
            case "return": spec = new KeySpec(0x0D, 0x1C, false); return true;
            case "backspace": spec = new KeySpec(0x08, 0x0E, false); return true;
            case "tab": spec = new KeySpec(0x09, 0x0F, false); return true;
            case "escape": spec = new KeySpec(0x1B, 0x01, false); return true;
            case "capslock": spec = new KeySpec(0x14, 0x3A, false); return true;
            case "numlock": spec = new KeySpec(0x90, 0x45, true); return true;
            case "scrolllock": spec = new KeySpec(0x91, 0x46, false); return true;
            case "pause": spec = new KeySpec(0x13, 0x00, false); return true;
            case "printscreen":
            case "sysrq": spec = new KeySpec(0x2C, 0x37, true); return true;
            case "insert": spec = new KeySpec(0x2D, 0x52, true); return true;
            case "delete": spec = new KeySpec(0x2E, 0x53, true); return true;
            case "home": spec = new KeySpec(0x24, 0x47, true); return true;
            case "end": spec = new KeySpec(0x23, 0x4F, true); return true;
            case "pageup": spec = new KeySpec(0x21, 0x49, true); return true;
            case "pagedown": spec = new KeySpec(0x22, 0x51, true); return true;
            case "uparrow": spec = new KeySpec(0x26, 0x48, true); return true;
            case "downarrow": spec = new KeySpec(0x28, 0x50, true); return true;
            case "leftarrow": spec = new KeySpec(0x25, 0x4B, true); return true;
            case "rightarrow": spec = new KeySpec(0x27, 0x4D, true); return true;
            case "minus": spec = new KeySpec(0xBD, 0x0C, false); return true;
            case "equals": spec = new KeySpec(0xBB, 0x0D, false); return true;
            case "leftbracket": spec = new KeySpec(0xDB, 0x1A, false); return true;
            case "rightbracket": spec = new KeySpec(0xDD, 0x1B, false); return true;
            case "semicolon": spec = new KeySpec(0xBA, 0x27, false); return true;
            case "apostrophe": spec = new KeySpec(0xDE, 0x28, false); return true;
            case "grave": spec = new KeySpec(0xC0, 0x29, false); return true;
            case "backslash": spec = new KeySpec(0xDC, 0x2B, false); return true;
            case "comma": spec = new KeySpec(0xBC, 0x33, false); return true;
            case "period": spec = new KeySpec(0xBE, 0x34, false); return true;
            case "slash": spec = new KeySpec(0xBF, 0x35, false); return true;
            case "oem_102":
            case "oem102": spec = new KeySpec(0xE2, 0x56, false); return true;
            case "hash": spec = new KeySpec(0xDF, 0x2B, false); return true;
            case "tilde": spec = new KeySpec(0xC0, 0x29, false); return true;
            case "plus": spec = new KeySpec(0xBB, 0x0D, false); return true;
            case "circumflex": spec = new KeySpec(0xDC, 0x29, false); return true;
            case "acute": spec = new KeySpec(0xDD, 0x0D, false); return true;
            case "apps": spec = new KeySpec(0x5D, 0x5D, true); return true;
            case "numpad_equals": spec = new KeySpec(0x92, 0x59, false); return true;
            case "numpad_comma": spec = new KeySpec(0xB0, 0x7E, false); return true;
            case "numpad_0": spec = new KeySpec(0x60, 0x52, false); return true;
            case "numpad_1": spec = new KeySpec(0x61, 0x4F, false); return true;
            case "numpad_2": spec = new KeySpec(0x62, 0x50, false); return true;
            case "numpad_3": spec = new KeySpec(0x63, 0x51, false); return true;
            case "numpad_4": spec = new KeySpec(0x64, 0x4B, false); return true;
            case "numpad_5": spec = new KeySpec(0x65, 0x4C, false); return true;
            case "numpad_6": spec = new KeySpec(0x66, 0x4D, false); return true;
            case "numpad_7": spec = new KeySpec(0x67, 0x47, false); return true;
            case "numpad_8": spec = new KeySpec(0x68, 0x48, false); return true;
            case "numpad_9": spec = new KeySpec(0x69, 0x49, false); return true;
            case "numpad_add": spec = new KeySpec(0x6B, 0x4E, false); return true;
            case "numpad_subtract": spec = new KeySpec(0x6D, 0x4A, false); return true;
            case "numpad_multiply": spec = new KeySpec(0x6A, 0x37, false); return true;
            case "numpad_divide": spec = new KeySpec(0x6F, 0x35, true); return true;
            case "numpad_decimal": spec = new KeySpec(0x6E, 0x53, false); return true;
            case "numpad_enter": spec = new KeySpec(0x0D, 0x1C, true); return true;
            case "f1": spec = new KeySpec(0x70, 0x3B, false); return true;
            case "f2": spec = new KeySpec(0x71, 0x3C, false); return true;
            case "f3": spec = new KeySpec(0x72, 0x3D, false); return true;
            case "f4": spec = new KeySpec(0x73, 0x3E, false); return true;
            case "f5": spec = new KeySpec(0x74, 0x3F, false); return true;
            case "f6": spec = new KeySpec(0x75, 0x40, false); return true;
            case "f7": spec = new KeySpec(0x76, 0x41, false); return true;
            case "f8": spec = new KeySpec(0x77, 0x42, false); return true;
            case "f9": spec = new KeySpec(0x78, 0x43, false); return true;
            case "f10": spec = new KeySpec(0x79, 0x44, false); return true;
            case "f11": spec = new KeySpec(0x7A, 0x57, false); return true;
            case "f12": spec = new KeySpec(0x7B, 0x58, false); return true;
            case "f13": spec = new KeySpec(0x7C, 0x64, false); return true;
            case "f14": spec = new KeySpec(0x7D, 0x65, false); return true;
            case "f15": spec = new KeySpec(0x7E, 0x66, false); return true;
            case "f16": spec = new KeySpec(0x7F, 0x67, false); return true;
            case "f17": spec = new KeySpec(0x80, 0x68, false); return true;
            case "f18": spec = new KeySpec(0x81, 0x69, false); return true;
            case "f19": spec = new KeySpec(0x82, 0x6A, false); return true;
            case "f20": spec = new KeySpec(0x83, 0x6B, false); return true;
            case "f21": spec = new KeySpec(0x84, 0x6C, false); return true;
            case "f22": spec = new KeySpec(0x85, 0x6D, false); return true;
            case "f23": spec = new KeySpec(0x86, 0x6E, false); return true;
            case "f24": spec = new KeySpec(0x87, 0x76, false); return true;
            default:
                if (clean.Length == 1 && OperatingSystem.IsWindows())
                {
                    IntPtr hkl = GetKeyboardLayout(0);
                    short vkAndShift = VkKeyScanEx((ushort)clean[0], hkl);
                    if ((vkAndShift & 0xFF) != 0xFF && vkAndShift != -1)
                    {
                        ushort vk = (ushort)(vkAndShift & 0xFF);
                        uint vscEx = MapVirtualKeyEx(vk, 4 /* MAPVK_VK_TO_VSC_EX */, hkl);
                        if (vscEx == 0)
                            vscEx = MapVirtualKeyEx(vk, MAPVK_VK_TO_VSC, hkl);
                        ushort scanCode = (ushort)(vscEx & 0xFF);
                        bool extended = (vscEx & 0xFF00) == 0xE000 || (vscEx & 0xFF00) == 0xE100;
                        if (scanCode != 0)
                        {
                            spec = new KeySpec(vk, scanCode, extended);
                            return true;
                        }
                    }
                }
                return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancelActiveMacro();
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        bool acquired = false;
        try
        {
            acquired = _executionLock.Wait(250);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquired)
            {
                try { _executionLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        try { _executionLock.Dispose(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const int SW_RESTORE = 9;

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint nInputs, in INPUT pInputs, int cbSize);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint uCode, uint uMapType);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetKeyboardLayout(uint idThread);

    [LibraryImport("user32.dll", EntryPoint = "VkKeyScanExW")]
    private static partial short VkKeyScanEx(ushort ch, IntPtr dwhkl);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static partial uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KEYBDINPUT ki;
        [FieldOffset(0)]
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
