// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/InputSimulatorService.cs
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
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Low-level Windows SendInput keyboard/macro dispatcher targeting Elite Dangerous.
/// </summary>
public partial class InputSimulatorService
{
    private const int MaxMacroSteps = 32;
    private const int MaxTotalDelayMs = 15000;

    private readonly BindingsService _bindingsService;
    private readonly ConfigService _configService;
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    internal readonly record struct KeySpec(ushort Vk, ushort ScanCode, bool Extended);

    public Func<bool> IsGameDetected { get; set; } = static () => false;
    public event Action<string, string>? CommandExecuted;

    public InputSimulatorService(BindingsService bindingsService, ConfigService configService)
    {
        _bindingsService = bindingsService;
        _configService = configService;
    }

    public async Task<(bool Success, string Message)> ExecuteActionAsync(string? actionId, CancellationToken ct = default)
    {
        var language = _configService.Current.InterfaceLanguage;
        var text = InputTranslations.ForLanguage(language);
        if (string.IsNullOrWhiteSpace(actionId))
            return (false, string.Format(text["actionMissing"], actionId ?? ""));

        if (!IsGameDetected())
            return (false, text["gameInactive"]);

        await _executionLock.WaitAsync(ct);
        try
        {
            return await ExecuteActionCoreAsync(actionId.Trim(), language, text, depth: 0, ct);
        }
        finally
        {
            _executionLock.Release();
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
            return await ExecuteMacroAsync(actionId, language, text, depth + 1, ct);
        }

        if (actionId.Contains(',', StringComparison.Ordinal) ||
            actionId.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase))
        {
            if (depth > 0)
                return (false, string.Format(text["actionMissing"], actionId));
            return await ExecuteInlineSequenceAsync(actionId, language, text, depth + 1, ct);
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
        bool resolved = primaryIsKeyboard && TryResolveKeyboardCombo(
            binding.PrimaryDevice, binding.PrimaryKey, binding.PrimaryModifiers,
            out mainKey, out modKeys, out failedToken);

        if (!resolved && secondaryIsKeyboard)
        {
            resolved = TryResolveKeyboardCombo(
                binding.SecondaryDevice, binding.SecondaryKey, binding.SecondaryModifiers,
                out mainKey, out modKeys, out string? secondaryFailed);
            failedToken ??= secondaryFailed;
        }

        if (!resolved)
        {
            if (failedToken is not null)
                return (false, string.Format(text["unknownKey"], failedToken));
            return (false, string.Format(text["noKey"], presentation.DisplayName));
        }

        if (_configService.Current.FocusGameWindowOnInput)
        {
            var (focused, focusMessage) = await FocusEliteDangerousWindowAsync(text, ct);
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
                await Task.Delay(25, ct);
            }

            // Press main key and hold 55ms so Elite Dangerous DirectInput reliably detects it
            if (!SendKey(mainKey, keyUp: false, out int keyDownError))
            {
                modifierReleaseError = ReleaseModifiers(pressedModifiers, text);
                pressedModifiers.Clear();
                return (false, FormatInputError(string.Format(text["inputRejected"], keyDownError), modifierReleaseError));
            }

            mainKeyPressed = true;
            await Task.Delay(55, ct);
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

        CommandExecuted?.Invoke(binding.ActionId, binding.DisplayName);
        return (true, string.Format(text["sent"], presentation.DisplayName, presentation.FormattedBind));
    }

    private async Task<(bool Success, string Message)> ExecuteMacroAsync(
        string actionId,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        string[] steps = actionId.ToLowerInvariant() switch
        {
            "macro:combatposture" => new[] { "ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseWeaponsPower", "IncreaseWeaponsPower", "DeployHardpointToggle" },
            "macro:escapeposture" => new[] { "ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseEnginesPower", "IncreaseEnginesPower", "UseBoostJuice" },
            "macro:explorationposture" => new[] { "ResetPowerDistribution", "IncreaseEnginesPower", "IncreaseEnginesPower", "PlayerHUDModeToggle" },
            "macro:silentescape" => new[] { "ToggleButtonUpInput", "DeployHeatSink", "UseBoostJuice" },
            _ => (_configService.Current.CustomMacros ?? Enumerable.Empty<DeckMacroDefinition>())
                .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m?.Id) && string.Equals(
                    m.Id.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ? m.Id : "Macro:" + m.Id,
                    actionId,
                    StringComparison.OrdinalIgnoreCase))?.Steps?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                ?? Array.Empty<string>()
        };

        if (steps.Length == 0)
            return (false, string.Format(text["actionMissing"], actionId));

        int executedSteps = 0;
        int totalDelayMs = 0;
        foreach (string step in steps.Take(MaxMacroSteps))
        {
            ct.ThrowIfCancellationRequested();

            if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(step[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                {
                    int remaining = MaxTotalDelayMs - totalDelayMs;
                    int delayMs = Math.Min(Math.Clamp(ms, 20, 3000), remaining);
                    if (delayMs > 0)
                    {
                        totalDelayMs += delayMs;
                        await Task.Delay(delayMs, ct);
                    }
                }
                continue;
            }

            if (step.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ||
                step.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ||
                step.Contains(',', StringComparison.Ordinal))
                continue;

            var (ok, msg) = await ExecuteActionCoreAsync(step, language, text, depth, ct);
            if (!ok)
                return (false, msg);
            executedSteps++;
            await Task.Delay(90, ct);
        }

        if (executedSteps == 0)
            return (false, string.Format(text["actionMissing"], actionId));

        string label = _bindingsService.Bindings.FirstOrDefault(b =>
            string.Equals(b.ActionId, actionId, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? actionId;
        CommandExecuted?.Invoke(actionId, label);
        return (true, string.Format(text["sent"], label, "MACRO"));
    }

    private async Task<(bool Success, string Message)> ExecuteInlineSequenceAsync(
        string sequence,
        string language,
        IReadOnlyDictionary<string, string> text,
        int depth,
        CancellationToken ct)
    {
        string raw = sequence.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase)
            ? sequence[4..]
            : sequence;
        string[] steps = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (steps.Length == 0)
            return (false, string.Format(text["actionMissing"], sequence));

        int executedSteps = 0;
        int totalDelayMs = 0;
        foreach (string step in steps.Take(MaxMacroSteps))
        {
            ct.ThrowIfCancellationRequested();

            if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(step[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                {
                    int remaining = MaxTotalDelayMs - totalDelayMs;
                    int delayMs = Math.Min(Math.Clamp(ms, 20, 3000), remaining);
                    if (delayMs > 0)
                    {
                        totalDelayMs += delayMs;
                        await Task.Delay(delayMs, ct);
                    }
                }
                continue;
            }

            if (step.Contains(',', StringComparison.Ordinal) ||
                step.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ||
                step.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
                continue;

            var (ok, msg) = await ExecuteActionCoreAsync(step, language, text, depth, ct);
            if (!ok)
                return (false, msg);
            executedSteps++;
            await Task.Delay(90, ct);
        }

        if (executedSteps == 0)
            return (false, string.Format(text["actionMissing"], sequence));

        CommandExecuted?.Invoke(sequence, "Custom Macro");
        return (true, string.Format(text["sent"], "Custom Macro", "MACRO"));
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
                modKeys.Add(modKey);
            }
        }

        return true;
    }

    private static async Task<(bool Success, string Message)> FocusEliteDangerousWindowAsync(
        IReadOnlyDictionary<string, string> text,
        CancellationToken ct)
    {
        IntPtr windowHandle = FindEliteDangerousWindow();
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
        await Task.Delay(100, ct);

        if (GetForegroundWindow() != windowHandle)
        {
            _cachedWindowHandle = IntPtr.Zero;
            return (false, text["focusDenied"]);
        }

        return (true, "");
    }

    private static IntPtr _cachedWindowHandle;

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
        IntPtr cached = _cachedWindowHandle;
        if (cached != IntPtr.Zero && IsValidEliteWindowHandle(cached))
            return cached;

        _cachedWindowHandle = IntPtr.Zero;

        IntPtr processMatch = IntPtr.Zero;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (processMatch != IntPtr.Zero)
                    continue;

                try
                {
                    IntPtr windowHandle = process.MainWindowHandle;
                    if (windowHandle == IntPtr.Zero)
                        continue;

                    if (EliteFileWatcherService.IsEliteProcessName(process.ProcessName))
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

        _cachedWindowHandle = processMatch;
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

        bool sent = SendInput(1, in input, Marshal.SizeOf<INPUT>()) == 1;
        error = sent ? 0 : Marshal.GetLastWin32Error();
        return sent;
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
            default:
                return false;
        }
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const int SW_RESTORE = 9;

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint nInputs, in INPUT pInputs, int cbSize);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint uCode, uint uMapType);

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
