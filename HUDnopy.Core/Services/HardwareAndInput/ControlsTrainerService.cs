// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/HardwareAndInput/ControlsTrainerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive .binds Controls Trainer classifying all primary and
//              secondary HOTAS, keyboard, mouse, and gamepad bindings by game context.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Single row displayed by the interactive Controls Trainer (exposing both primary and secondary binds).
/// </summary>
public sealed record ControlsTrainerEntry(
    string ActionId,
    string DisplayName,
    string ContextKey,
    string Category,
    string PrimaryBind,
    string PrimaryDeviceKind,
    string SecondaryBind,
    string SecondaryDeviceKind,
    bool HasHotasBind);

/// <summary>
/// Filtered snapshot returned by <see cref="ControlsTrainerService.Build"/>.
/// </summary>
public sealed record ControlsTrainerSnapshot(
    string PresetName,
    bool UsingDefaults,
    int TotalCount,
    int ReturnedCount,
    IReadOnlyList<string> Devices,
    IReadOnlyList<ControlsTrainerEntry> Entries);

/// <summary>
/// Classifies parsed Elite Dangerous <c>.binds</c> entries by play context and formats
/// readable HOTAS, keyboard, mouse, and gamepad labels without hiding secondary bindings.
/// </summary>
public static class ControlsTrainerService
{
    public const string ContextAll = "all";
    public const string ContextFlight = "flight";
    public const string ContextCombat = "combat";
    public const string ContextSrv = "srv";
    public const string ContextOnFoot = "onfoot";
    public const string ContextFss = "fss";
    public const string ContextCamera = "camera";

    public const string DeviceAll = "all";
    public const string DeviceHotas = "hotas";
    public const string DeviceKeyboard = "keyboard";
    public const string DeviceMouse = "mouse";
    public const string DeviceGamepad = "gamepad";

    /// <summary>
    /// Builds a filtered <see cref="ControlsTrainerSnapshot"/> from the active <see cref="BindingsService"/>.
    /// </summary>
    public static ControlsTrainerSnapshot Build(
        BindingsService bindingsService,
        string? contextFilter = null,
        string? deviceFilter = null,
        string? query = null,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(bindingsService);
        var (source, presetName, usingDefaults) = bindingsService.GetTrainerSnapshot();
        return BuildFromList(
            source,
            presetName,
            usingDefaults,
            contextFilter,
            deviceFilter,
            query,
            language);
    }

    internal static ControlsTrainerSnapshot BuildFromList(
        IReadOnlyList<GameBinding> source,
        string presetName,
        bool usingDefaults,
        string? contextFilter = null,
        string? deviceFilter = null,
        string? query = null,
        string? language = null)
    {
        string ctx = NormalizeContext(contextFilter);
        string dev = NormalizeDevice(deviceFilter);
        string q = (query ?? "").Trim();

        var seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<ControlsTrainerEntry>(source.Count);
        int totalBound = 0;

        foreach (var b in source)
        {
            if (b is null || string.IsNullOrWhiteSpace(b.ActionId))
                continue;
            // Skip HUDnopy virtual macro buttons that do not map to .binds XML actions.
            if (b.ActionId.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
                continue;

            string primaryKind = ClassifyDevice(b.PrimaryDevice);
            string secondaryKind = ClassifyDevice(b.SecondaryDevice);
            string primaryText = FormatBindingSlot(b.PrimaryDevice, b.PrimaryKey, b.PrimaryModifiers, primaryKind);
            string secondaryText = FormatBindingSlot(b.SecondaryDevice, b.SecondaryKey, b.SecondaryModifiers, secondaryKind);
            if (primaryText.Length == 0)
                primaryKind = "";
            if (secondaryText.Length == 0)
                secondaryKind = "";

            if (primaryText.Length == 0 && secondaryText.Length == 0)
                continue;

            totalBound++;
            if (primaryKind.Length > 0)
                seenDevices.Add(primaryKind);
            if (secondaryKind.Length > 0)
                seenDevices.Add(secondaryKind);

            string entryCtx = ClassifyContext(b.ActionId, b.Category);
            if (ctx != ContextAll && !string.Equals(entryCtx, ctx, StringComparison.Ordinal))
                continue;

            bool matchesDevice = dev == DeviceAll ||
                                 string.Equals(primaryKind, dev, StringComparison.Ordinal) ||
                                 string.Equals(secondaryKind, dev, StringComparison.Ordinal);
            if (!matchesDevice)
                continue;

            string displayName = string.IsNullOrWhiteSpace(b.DisplayName) ? b.ActionId : b.DisplayName;
            string category = b.Category ?? "";
            if (!string.IsNullOrWhiteSpace(language))
            {
                var localized = DeckTranslations.Present(b, language);
                if (!string.IsNullOrWhiteSpace(localized.DisplayName))
                    displayName = localized.DisplayName;
                if (!string.IsNullOrWhiteSpace(localized.Category))
                    category = localized.Category;
            }

            if (q.Length > 0 &&
                !displayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(b.DisplayName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !b.ActionId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !category.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(b.Category ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !primaryText.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !secondaryText.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool hasHotas = string.Equals(primaryKind, DeviceHotas, StringComparison.Ordinal) ||
                            string.Equals(secondaryKind, DeviceHotas, StringComparison.Ordinal);

            results.Add(new ControlsTrainerEntry(
                ActionId: b.ActionId,
                DisplayName: displayName,
                ContextKey: entryCtx,
                Category: category,
                PrimaryBind: primaryText,
                PrimaryDeviceKind: primaryKind,
                SecondaryBind: secondaryText,
                SecondaryDeviceKind: secondaryKind,
                HasHotasBind: hasHotas));
        }

        results.Sort(static (a, b) =>
        {
            int c = string.Compare(a.ContextKey, b.ContextKey, StringComparison.Ordinal);
            return c != 0 ? c : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        var devices = seenDevices.OrderBy(static d => d, StringComparer.Ordinal).ToList();
        return new ControlsTrainerSnapshot(
            PresetName: presetName,
            UsingDefaults: usingDefaults,
            TotalCount: totalBound,
            ReturnedCount: results.Count,
            Devices: devices,
            Entries: results);
    }

    public static string ClassifyContext(string actionId, string? category = null)
    {
        if (actionId.StartsWith("Humanoid", StringComparison.OrdinalIgnoreCase))
            return ContextOnFoot;

        if (actionId.Contains("Buggy", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("ToggleDriveAssist", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("RecallDismissShip", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("VerticalThrustersButton", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("AutoBreakBuggyButton", StringComparison.OrdinalIgnoreCase))
            return ContextSrv;

        if (actionId.StartsWith("ExplorationFSS", StringComparison.OrdinalIgnoreCase) ||
            actionId.StartsWith("ExplorationSAA", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("PlayerHUDModeToggle", StringComparison.OrdinalIgnoreCase))
            return ContextFss;

        if (actionId.StartsWith("PhotoCamera", StringComparison.OrdinalIgnoreCase) ||
            actionId.StartsWith("FreeCam", StringComparison.OrdinalIgnoreCase) ||
            actionId.StartsWith("Cam", StringComparison.OrdinalIgnoreCase) ||
            actionId.StartsWith("HeadLook", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("VanityCamera", StringComparison.OrdinalIgnoreCase))
            return ContextCamera;

        if (actionId.Equals("TargetNextRouteSystem", StringComparison.OrdinalIgnoreCase))
            return ContextFlight;

        if (actionId.Contains("Fire", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Hardpoint", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Weapon", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Chaff", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("HeatSink", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("ShieldCell", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Target", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Subsystem", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("Hostile", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("SilentRunning", StringComparison.OrdinalIgnoreCase) ||
            actionId.Equals("ToggleButtonUpInput", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("CycleFireGroup", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("IncreaseSystemsPower", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("IncreaseEnginesPower", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("IncreaseWeaponsPower", StringComparison.OrdinalIgnoreCase) ||
            actionId.Contains("ResetPowerDistribution", StringComparison.OrdinalIgnoreCase))
            return ContextCombat;

        if (!string.IsNullOrWhiteSpace(category))
        {
            if (category.Contains("Combate", StringComparison.OrdinalIgnoreCase) ||
                category.Contains("Combat", StringComparison.OrdinalIgnoreCase))
                return ContextCombat;
            if (category.Contains("SRV", StringComparison.OrdinalIgnoreCase))
                return ContextSrv;
        }

        return ContextFlight;
    }

    public static string ClassifyDevice(string? device)
    {
        if (string.IsNullOrWhiteSpace(device) ||
            string.Equals(device, "{NoDevice}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(device, "Macro", StringComparison.OrdinalIgnoreCase))
            return "";

        if (string.Equals(device, "Keyboard", StringComparison.OrdinalIgnoreCase))
            return DeviceKeyboard;
        if (string.Equals(device, "Mouse", StringComparison.OrdinalIgnoreCase))
            return DeviceMouse;
        if (device.Contains("GamePad", StringComparison.OrdinalIgnoreCase) ||
            device.Contains("XInput", StringComparison.OrdinalIgnoreCase) ||
            device.Contains("DualShock", StringComparison.OrdinalIgnoreCase) ||
            device.Contains("DualSense", StringComparison.OrdinalIgnoreCase) ||
            device.Contains("045E", StringComparison.OrdinalIgnoreCase))
            return DeviceGamepad;

        return DeviceHotas;
    }

    public static string FormatBindingSlot(string? device, string? key, IReadOnlyList<string>? modifiers, string? deviceKind = null)
    {
        string kind = deviceKind ?? ClassifyDevice(device);
        if (kind.Length == 0 || string.IsNullOrWhiteSpace(key))
            return "";

        string keyLabel = FormatKeyLabel(key);
        bool hasMod = false;
        if (modifiers is { Count: > 0 })
        {
            var parts = new List<string>(modifiers.Count + 1);
            foreach (string mod in modifiers)
            {
                if (!string.IsNullOrWhiteSpace(mod))
                {
                    parts.Add(FormatKeyLabel(mod));
                    hasMod = true;
                }
            }
            parts.Add(keyLabel);
            keyLabel = string.Join(" + ", parts);
        }

        return kind switch
        {
            DeviceKeyboard => keyLabel,
            DeviceMouse => keyLabel.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase) ? keyLabel : $"Mouse {keyLabel}",
            DeviceGamepad => keyLabel.StartsWith("Pad", StringComparison.OrdinalIgnoreCase) ? keyLabel : $"Pad {keyLabel}",
            _ => hasMod ||
                 keyLabel.StartsWith("Joy", StringComparison.OrdinalIgnoreCase) ||
                 keyLabel.StartsWith("POV", StringComparison.OrdinalIgnoreCase)
                ? keyLabel
                : $"HOTAS {keyLabel}"
        };
    }

    public static string FormatKeyLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        string s = raw.Trim();
        // BindingsService encodes cross-device modifiers as "{device}:{key}"; strip the device prefix for display.
        int colonIdx = s.LastIndexOf(':');
        if (colonIdx >= 0 && colonIdx + 1 < s.Length)
            s = s[(colonIdx + 1)..];
        return s switch
        {
            "Key_LeftShift" => "LShift",
            "Key_RightShift" => "RShift",
            "Key_LeftControl" => "LCtrl",
            "Key_RightControl" => "RCtrl",
            "Key_LeftAlt" => "LAlt",
            "Key_RightAlt" => "RAlt",
            "Key_Space" => "Space",
            "Key_Escape" => "Esc",
            "Key_Return" => "Enter",
            "Key_Backspace" => "Bksp",
            "Key_UpArrow" => "↑",
            "Key_DownArrow" => "↓",
            "Key_LeftArrow" => "←",
            "Key_RightArrow" => "→",
            "Joy_POV1Up" => "POV1 ↑",
            "Joy_POV1Down" => "POV1 ↓",
            "Joy_POV1Left" => "POV1 ←",
            "Joy_POV1Right" => "POV1 →",
            "Joy_POV2Up" => "POV2 ↑",
            "Joy_POV2Down" => "POV2 ↓",
            "Joy_POV2Left" => "POV2 ←",
            "Joy_POV2Right" => "POV2 →",
            "Pad_LBumper" => "LB",
            "Pad_RBumper" => "RB",
            "Pad_LTrigger" => "LT",
            "Pad_RTrigger" => "RT",
            "Pad_DPadUp" => "D-Pad ↑",
            "Pad_DPadDown" => "D-Pad ↓",
            "Pad_DPadLeft" => "D-Pad ←",
            "Pad_DPadRight" => "D-Pad →",
            _ => s.StartsWith("Key_", StringComparison.Ordinal) ? s[4..]
               : s.StartsWith("Joy_", StringComparison.Ordinal) ? $"Joy {s[4..]}"
               : s.StartsWith("Mouse_", StringComparison.Ordinal) ? $"Mouse {s[6..]}"
               : s.StartsWith("Pad_", StringComparison.Ordinal) ? s[4..]
               : s
        };
    }

    private static string NormalizeContext(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            ContextFlight => ContextFlight,
            ContextCombat => ContextCombat,
            ContextSrv => ContextSrv,
            ContextOnFoot => ContextOnFoot,
            ContextFss => ContextFss,
            ContextCamera => ContextCamera,
            _ => ContextAll
        };

    private static string NormalizeDevice(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            DeviceHotas => DeviceHotas,
            DeviceKeyboard => DeviceKeyboard,
            DeviceMouse => DeviceMouse,
            DeviceGamepad => DeviceGamepad,
            _ => DeviceAll
        };
}
