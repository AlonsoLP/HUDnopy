// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxInputInjector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Linux input injector supporting direct /dev/uinput (primary),
//              Wayland (ydotool), and X11 (xdotool) with safe ArgumentList calls.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Injects keyboard shortcuts and sanitized text into Elite Dangerous on Linux/SteamOS.
/// Prefers direct kernel <c>/dev/uinput</c> (zero external tool, zero per-key process spawn,
/// works on Wayland, X11, and gamescope) and falls back cleanly to <c>ydotool</c> or <c>xdotool</c>
/// with safe argument lists (no shell strings).
/// </summary>
public sealed class LinuxInputInjector : IInputInjector, IDisposable
{
    public const int MaxTextLength = 256;

    private const int KeyCodeLeftShift = 42;
    private const int DefaultAttachSettleDelayMs = 150;
    private const int DefaultInterKeyDelayMs = 12;

    /// <summary>Backend selected for Linux input injection.</summary>
    public enum LinuxInputBackend
    {
        None = 0,
        Xdotool = 1,
        Ydotool = 2,
        Uinput = 3
    }

    private static readonly FrozenDictionary<string, string> X11SpecialKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["LeftShift"] = "Shift_L",
        ["RightShift"] = "Shift_R",
        ["LeftControl"] = "Control_L",
        ["RightControl"] = "Control_R",
        ["LeftAlt"] = "Alt_L",
        ["RightAlt"] = "Alt_R",
        ["LeftWin"] = "Super_L",
        ["RightWin"] = "Super_R",
        ["Apps"] = "Menu",
        ["Space"] = "space",
        ["Enter"] = "Return",
        ["Return"] = "Return",
        ["Tab"] = "Tab",
        ["Escape"] = "Escape",
        ["Backspace"] = "BackSpace",
        ["Delete"] = "Delete",
        ["Insert"] = "Insert",
        ["Home"] = "Home",
        ["End"] = "End",
        ["PageUp"] = "Page_Up",
        ["PageDown"] = "Page_Down",
        ["UpArrow"] = "Up",
        ["DownArrow"] = "Down",
        ["LeftArrow"] = "Left",
        ["RightArrow"] = "Right",
        ["CapsLock"] = "Caps_Lock",
        ["NumLock"] = "Num_Lock",
        ["ScrollLock"] = "Scroll_Lock",
        ["Pause"] = "Pause",
        ["PrintScreen"] = "Print",
        ["SysRq"] = "Sys_Req",
        ["Minus"] = "minus",
        ["Equals"] = "equal",
        ["Plus"] = "plus",
        ["Comma"] = "comma",
        ["Period"] = "period",
        ["Slash"] = "slash",
        ["BackSlash"] = "backslash",
        ["SemiColon"] = "semicolon",
        ["Apostrophe"] = "apostrophe",
        ["Grave"] = "grave",
        ["Tilde"] = "asciitilde",
        ["Hash"] = "numbersign",
        ["LeftBracket"] = "bracketleft",
        ["RightBracket"] = "bracketright",
        ["OEM_102"] = "less",
        ["OEM102"] = "less",
        ["Numpad_Add"] = "KP_Add",
        ["Numpad_Subtract"] = "KP_Subtract",
        ["Numpad_Multiply"] = "KP_Multiply",
        ["Numpad_Divide"] = "KP_Divide",
        ["Numpad_Decimal"] = "KP_Decimal",
        ["Numpad_Enter"] = "KP_Enter",
        ["Numpad_Equals"] = "KP_Equal",
        ["Numpad_Comma"] = "KP_Separator"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, int> LinuxEvdevCodes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["Escape"] = 1,
        ["1"] = 2, ["2"] = 3, ["3"] = 4, ["4"] = 5, ["5"] = 6,
        ["6"] = 7, ["7"] = 8, ["8"] = 9, ["9"] = 10, ["0"] = 11,
        ["Minus"] = 12, ["Equals"] = 13, ["Plus"] = 13, ["Backspace"] = 14, ["Tab"] = 15,
        ["Q"] = 16, ["W"] = 17, ["E"] = 18, ["R"] = 19, ["T"] = 20,
        ["Y"] = 21, ["U"] = 22, ["I"] = 23, ["O"] = 24, ["P"] = 25,
        ["LeftBracket"] = 26, ["RightBracket"] = 27, ["Enter"] = 28, ["Return"] = 28,
        ["LeftControl"] = 29,
        ["A"] = 30, ["S"] = 31, ["D"] = 32, ["F"] = 33, ["G"] = 34,
        ["H"] = 35, ["J"] = 36, ["K"] = 37, ["L"] = 38,
        ["SemiColon"] = 39, ["Apostrophe"] = 40, ["Grave"] = 41, ["Tilde"] = 41, ["LeftShift"] = 42,
        ["BackSlash"] = 43, ["Hash"] = 43,
        ["Z"] = 44, ["X"] = 45, ["C"] = 46, ["V"] = 47, ["B"] = 48,
        ["N"] = 49, ["M"] = 50,
        ["Comma"] = 51, ["Period"] = 52, ["Slash"] = 53, ["RightShift"] = 54,
        ["Numpad_Multiply"] = 55, ["LeftAlt"] = 56, ["Space"] = 57, ["CapsLock"] = 58,
        ["F1"] = 59, ["F2"] = 60, ["F3"] = 61, ["F4"] = 62, ["F5"] = 63, ["F6"] = 64,
        ["F7"] = 65, ["F8"] = 66, ["F9"] = 67, ["F10"] = 68,
        ["NumLock"] = 69, ["ScrollLock"] = 70,
        ["Numpad_7"] = 71, ["Numpad_8"] = 72, ["Numpad_9"] = 73, ["Numpad_Subtract"] = 74,
        ["Numpad_4"] = 75, ["Numpad_5"] = 76, ["Numpad_6"] = 77, ["Numpad_Add"] = 78,
        ["Numpad_1"] = 79, ["Numpad_2"] = 80, ["Numpad_3"] = 81, ["Numpad_0"] = 82,
        ["Numpad_Decimal"] = 83, ["OEM_102"] = 86, ["OEM102"] = 86,
        ["F11"] = 87, ["F12"] = 88,
        ["Numpad_Enter"] = 96, ["RightControl"] = 97, ["Numpad_Divide"] = 98,
        ["SysRq"] = 99, ["PrintScreen"] = 99, ["RightAlt"] = 100,
        ["Home"] = 102, ["UpArrow"] = 103, ["PageUp"] = 104,
        ["LeftArrow"] = 105, ["RightArrow"] = 106,
        ["End"] = 107, ["DownArrow"] = 108, ["PageDown"] = 109,
        ["Insert"] = 110, ["Delete"] = 111,
        ["Numpad_Equals"] = 117, ["Pause"] = 119, ["Numpad_Comma"] = 121,
        ["LeftWin"] = 125, ["RightWin"] = 126, ["Apps"] = 127,
        ["F13"] = 183, ["F14"] = 184, ["F15"] = 185, ["F16"] = 186,
        ["F17"] = 187, ["F18"] = 188, ["F19"] = 189, ["F20"] = 190,
        ["F21"] = 191, ["F22"] = 192, ["F23"] = 193, ["F24"] = 194
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // US-ANSI printable ASCII (0x20..0x7E) -> (evdev keycode, LeftShift required).
    private static readonly FrozenDictionary<char, (int KeyCode, bool NeedsShift)> AsciiEvdevMap = BuildAsciiEvdevMap();

    private static readonly int[] SupportedEvdevCodes = LinuxEvdevCodes.Values
        .Concat(AsciiEvdevMap.Values.Select(static v => v.KeyCode))
        .Append(KeyCodeLeftShift)
        .Distinct()
        .Order()
        .ToArray();

    private readonly SemaphoreSlim _uinputLock = new(1, 1);
    private readonly Func<IUinputDevice?> _uinputFactory;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<bool>> _processRunner;
    private readonly LinuxInputBackend _fallbackBackend;
    private readonly bool _hasX11TextFallback;
    private readonly string? _xdotoolPath;
    private readonly string? _ydotoolPath;
    private readonly int _attachSettleDelayMs;
    private readonly int _interKeyDelayMs;

    private int _backend;
    private IUinputDevice? _uinputDevice;
    private int _disposed;

    /// <summary>Gets the active backend detected (or fallen back to) for this Linux session.</summary>
    public LinuxInputBackend ActiveBackend => (LinuxInputBackend)Volatile.Read(ref _backend);

    /// <inheritdoc />
    public bool IsSupported => Volatile.Read(ref _disposed) == 0 && ActiveBackend != LinuxInputBackend.None;

    /// <summary>Creates a production Linux injector preferring <c>/dev/uinput</c> over <c>ydotool</c>/<c>xdotool</c>.</summary>
    public LinuxInputInjector()
    {
        bool hasX11 = OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));
        LinuxInputBackend toolFallback = DetectToolBackend(hasX11, out bool hasXdotool, out _xdotoolPath, out _ydotoolPath);
        LinuxInputBackend primary = LinuxUinputDevice.FindWritableDevicePath() is not null
            ? LinuxInputBackend.Uinput
            : toolFallback;

        _backend = (int)primary;
        _fallbackBackend = primary == LinuxInputBackend.Uinput ? toolFallback : LinuxInputBackend.None;
        _hasX11TextFallback = hasX11 && hasXdotool;
        _uinputFactory = static () => LinuxUinputDevice.TryCreate(SupportedEvdevCodes);
        _processRunner = DefaultRunProcessAsync;
        _attachSettleDelayMs = DefaultAttachSettleDelayMs;
        _interKeyDelayMs = DefaultInterKeyDelayMs;
    }

    /// <summary>Creates an injector with an explicit backend and process runner (for deterministic unit testing).</summary>
    internal LinuxInputInjector(
        LinuxInputBackend backend,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<bool>> processRunner)
    {
        _backend = (int)backend;
        _fallbackBackend = LinuxInputBackend.None;
        _hasX11TextFallback = false;
        _uinputFactory = static () => null;
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _attachSettleDelayMs = 0;
        _interKeyDelayMs = 0;
    }

    /// <summary>Creates an injector with an injectable <c>uinput</c> factory (for deterministic unit testing).</summary>
    internal LinuxInputInjector(
        LinuxInputBackend backend,
        Func<IUinputDevice?> uinputFactory,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<bool>>? processRunner = null,
        LinuxInputBackend fallbackBackend = LinuxInputBackend.None,
        bool hasX11TextFallback = false,
        int attachSettleDelayMs = 0,
        int interKeyDelayMs = 0)
    {
        _backend = (int)backend;
        _fallbackBackend = fallbackBackend;
        _hasX11TextFallback = hasX11TextFallback;
        _uinputFactory = uinputFactory ?? throw new ArgumentNullException(nameof(uinputFactory));
        _processRunner = processRunner ?? DefaultRunProcessAsync;
        _attachSettleDelayMs = Math.Max(0, attachSettleDelayMs);
        _interKeyDelayMs = Math.Max(0, interKeyDelayMs);
    }

    /// <summary>Returns the deduplicated sorted set of evdev keycodes declared on the virtual <c>uinput</c> keyboard.</summary>
    public static IReadOnlyCollection<int> GetAllSupportedEvdevCodes() => SupportedEvdevCodes;

    /// <summary>Maps a printable US-ANSI ASCII character (<c>0x20..0x7E</c>) to its evdev keycode and Shift state.</summary>
    public static bool TryMapAsciiToEvdev(char ch, out int keyCode, out bool needsShift)
    {
        if (AsciiEvdevMap.TryGetValue(ch, out var mapping))
        {
            keyCode = mapping.KeyCode;
            needsShift = mapping.NeedsShift;
            return true;
        }

        keyCode = 0;
        needsShift = false;
        return false;
    }

    /// <inheritdoc />
    public bool IsGameWindowAvailable()
    {
        if (!IsSupported)
            return false;

        Process[] procs;
        try
        {
            procs = Process.GetProcesses();
        }
        catch
        {
            return false;
        }

        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (p.ProcessName.Contains("EliteDangerous", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // Ignore exiting or protected processes.
                }
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        return OperatingSystem.IsLinux() && HasLinuxEliteProcessByCmdline();
    }

    private static bool HasLinuxEliteProcessByCmdline()
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                    continue;

                string cmdlinePath = $"/proc/{pid}/cmdline";
                try
                {
                    if (!File.Exists(cmdlinePath))
                        continue;
                    using var fs = new FileStream(cmdlinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    int read = fs.Read(buf, 0, Math.Min(buf.Length, 4096));
                    if (read > 0 && ContainsEliteCmdlineBytes(buf.AsSpan(0, read)))
                        return true;
                }
                catch
                {
                    // Ignore exiting or unreadable /proc/<pid>/cmdline entries.
                }
            }
        }
        catch
        {
            // Ignore unreadable /proc directory.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        return false;
    }

    internal static bool ContainsEliteCmdlineBytes(ReadOnlySpan<byte> rawCmdline) =>
        ContainsAsciiIgnoreCase(rawCmdline, "EliteDangerous64.exe"u8) ||
        ContainsAsciiIgnoreCase(rawCmdline, "EliteDangerous32.exe"u8);

    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty || haystack.Length < needle.Length)
            return false;

        int maxStart = haystack.Length - needle.Length;
        for (int i = 0; i <= maxStart; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (ToLowerAscii(haystack[i + j]) != ToLowerAscii(needle[j]))
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;

        static byte ToLowerAscii(byte b) => (byte)(b is >= (byte)'A' and <= (byte)'Z' ? b + 32 : b);
    }

    /// <inheritdoc />
    public async Task<bool> SendKeyComboAsync(string keySpec, int holdMs, CancellationToken ct = default)
    {
        if (!IsSupported || string.IsNullOrWhiteSpace(keySpec))
            return false;

        int clampedHoldMs = Math.Clamp(holdMs, 10, 1000);
        string[] tokens = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        LinuxInputBackend backend = ActiveBackend;
        if (backend == LinuxInputBackend.Uinput)
        {
            var codes = new List<int>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!TryMapEvdevCode(token, out int code))
                    return false;
                if (!codes.Contains(code))
                    codes.Add(code);
            }

            var (uinputHandled, uinputOk, fallback) = await SendUinputKeyComboAsync(codes, clampedHoldMs, ct).ConfigureAwait(false);
            if (uinputHandled)
                return uinputOk;

            if (fallback == LinuxInputBackend.None)
                return false;

            backend = fallback;
        }

        return await SendToolKeyComboAsync(backend, tokens, clampedHoldMs, ct).ConfigureAwait(false);
    }

    private async Task<(bool Handled, bool Success, LinuxInputBackend Fallback)> SendUinputKeyComboAsync(
        List<int> codes,
        int clampedHoldMs,
        CancellationToken ct)
    {
        bool lockTaken = false;
        try
        {
            await _uinputLock.WaitAsync(ct).ConfigureAwait(false);
            lockTaken = true;
            if (Volatile.Read(ref _disposed) != 0)
                return (true, false, LinuxInputBackend.None);

            var (device, fallback) = await EnsureUinputDeviceLockedAsync(ct).ConfigureAwait(false);
            if (device is null)
                return (fallback == LinuxInputBackend.None, false, fallback);

            var pressedCodes = new List<int>(codes.Count);
            bool allEmitted = true;
            try
            {
                for (int i = 0; i < codes.Count; i++)
                {
                    int code = codes[i];
                    if (!device.EmitKey(code, pressed: true))
                    {
                        allEmitted = false;
                        break;
                    }
                    // Track immediately after EmitKey(down) so a subsequent EmitSyn failure still releases it in finally.
                    pressedCodes.Add(code);
                    if (!device.EmitSyn())
                    {
                        allEmitted = false;
                        break;
                    }

                    if (_interKeyDelayMs > 0 && i < codes.Count - 1)
                        await Task.Delay(_interKeyDelayMs, ct).ConfigureAwait(false);
                }

                if (allEmitted)
                    await Task.Delay(clampedHoldMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                allEmitted = false;
            }
            finally
            {
                // Release every pressed key in reverse order WITHOUT passing ct so cancellation never leaves a key stuck down.
                for (int i = pressedCodes.Count - 1; i >= 0; i--)
                {
                    int code = pressedCodes[i];
                    if (!device.EmitKey(code, pressed: false) || !device.EmitSyn())
                    {
                        allEmitted = false;
                        if (!device.IsOpen)
                            break;
                    }
                }
            }

            if (!device.IsOpen)
                DiscardUinputDeviceLocked();

            return (true, allEmitted, LinuxInputBackend.None);
        }
        catch (OperationCanceledException)
        {
            return (true, false, LinuxInputBackend.None);
        }
        catch (ObjectDisposedException)
        {
            return (true, false, LinuxInputBackend.None);
        }
        finally
        {
            if (lockTaken)
                ReleaseUinputLockSafely();
        }
    }

    private async Task<bool> SendToolKeyComboAsync(
        LinuxInputBackend backend,
        string[] tokens,
        int clampedHoldMs,
        CancellationToken ct)
    {
        if (backend == LinuxInputBackend.Xdotool)
        {
            var xKeys = new List<string>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!TryMapX11Keysym(token, out string keysym))
                    return false;
                xKeys.Add(keysym);
            }

            string combo = string.Join("+", xKeys);
            string[] args = ["key", "--clearmodifiers", "--delay", clampedHoldMs.ToString(CultureInfo.InvariantCulture), combo];
            return await _processRunner(_xdotoolPath ?? "xdotool", args, ct).ConfigureAwait(false);
        }

        if (backend == LinuxInputBackend.Ydotool)
        {
            var codes = new List<int>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!TryMapEvdevCode(token, out int code))
                    return false;
                if (!codes.Contains(code))
                    codes.Add(code);
            }

            var args = new List<string>(codes.Count * 2 + 3)
            {
                "key",
                "-d",
                clampedHoldMs.ToString(CultureInfo.InvariantCulture)
            };
            foreach (int code in codes)
                args.Add($"{code}:1");
            for (int i = codes.Count - 1; i >= 0; i--)
                args.Add($"{codes[i]}:0");

            return await _processRunner(_ydotoolPath ?? "ydotool", args, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<bool> SendUnicodeTextAsync(string text, CancellationToken ct = default)
    {
        if (!IsSupported)
            return false;

        string clean = SanitizeText(text);
        if (clean.Length == 0)
            return false;

        LinuxInputBackend backend = ActiveBackend;
        if (backend == LinuxInputBackend.Uinput)
        {
            var mapped = new List<(int KeyCode, bool NeedsShift)>(clean.Length);
            bool allAscii = true;
            foreach (char ch in clean)
            {
                if (TryMapAsciiToEvdev(ch, out int keyCode, out bool needsShift))
                {
                    mapped.Add((keyCode, needsShift));
                }
                else
                {
                    allAscii = false;
                    break;
                }
            }

            if (!allAscii)
            {
                if (_hasX11TextFallback)
                    return await _processRunner(_xdotoolPath ?? "xdotool", ["type", "--clearmodifiers", "--delay", "12", "--", clean], ct).ConfigureAwait(false);
                return false;
            }

            var (handled, ok, fallback) = await SendUinputTextAsync(mapped, ct).ConfigureAwait(false);
            if (handled)
                return ok;

            if (fallback == LinuxInputBackend.None)
                return false;

            backend = fallback;
        }

        return backend switch
        {
            LinuxInputBackend.Xdotool => await _processRunner(_xdotoolPath ?? "xdotool", ["type", "--clearmodifiers", "--delay", "12", "--", clean], ct).ConfigureAwait(false),
            LinuxInputBackend.Ydotool => await _processRunner(_ydotoolPath ?? "ydotool", ["type", "--", clean], ct).ConfigureAwait(false),
            _ => false
        };
    }

    private async Task<(bool Handled, bool Success, LinuxInputBackend Fallback)> SendUinputTextAsync(
        List<(int KeyCode, bool NeedsShift)> mapped,
        CancellationToken ct)
    {
        bool lockTaken = false;
        try
        {
            await _uinputLock.WaitAsync(ct).ConfigureAwait(false);
            lockTaken = true;
            if (Volatile.Read(ref _disposed) != 0)
                return (true, false, LinuxInputBackend.None);

            var (device, fallback) = await EnsureUinputDeviceLockedAsync(ct).ConfigureAwait(false);
            if (device is null)
                return (fallback == LinuxInputBackend.None, false, fallback);

            bool shiftHeld = false;
            int? heldKey = null;
            bool allEmitted = true;
            try
            {
                for (int i = 0; i < mapped.Count; i++)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        allEmitted = false;
                        break;
                    }
                    ct.ThrowIfCancellationRequested();

                    var (keyCode, needsShift) = mapped[i];

                    if (needsShift != shiftHeld)
                    {
                        if (!device.EmitKey(KeyCodeLeftShift, pressed: needsShift))
                        {
                            allEmitted = false;
                            break;
                        }
                        // On press, track immediately after EmitKey so a failed EmitSyn still releases LeftShift in finally.
                        if (needsShift)
                            shiftHeld = true;
                        if (!device.EmitSyn())
                        {
                            allEmitted = false;
                            break;
                        }
                        // On release, clear only after EmitSyn succeeds so a failed sync triggers a retry in finally.
                        if (!needsShift)
                            shiftHeld = false;
                        if (_interKeyDelayMs > 0)
                            await Task.Delay(_interKeyDelayMs, ct).ConfigureAwait(false);
                    }

                    if (!device.EmitKey(keyCode, pressed: true))
                    {
                        allEmitted = false;
                        break;
                    }
                    heldKey = keyCode;
                    if (!device.EmitSyn())
                    {
                        allEmitted = false;
                        break;
                    }

                    if (_interKeyDelayMs > 0)
                        await Task.Delay(_interKeyDelayMs, ct).ConfigureAwait(false);

                    if (!device.EmitKey(keyCode, pressed: false))
                    {
                        allEmitted = false;
                        break;
                    }
                    if (!device.EmitSyn())
                    {
                        allEmitted = false;
                        break;
                    }
                    heldKey = null;

                    if (i + 1 < mapped.Count && _interKeyDelayMs > 0)
                        await Task.Delay(_interKeyDelayMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                allEmitted = false;
            }
            finally
            {
                // Release any active character key and LeftShift unconditionally (no ct).
                if (heldKey.HasValue)
                {
                    if (!device.EmitKey(heldKey.Value, pressed: false) || !device.EmitSyn())
                        allEmitted = false;
                }
                if (shiftHeld && device.IsOpen)
                {
                    if (!device.EmitKey(KeyCodeLeftShift, pressed: false) || !device.EmitSyn())
                        allEmitted = false;
                }
            }

            if (!device.IsOpen)
                DiscardUinputDeviceLocked();

            return (true, allEmitted, LinuxInputBackend.None);
        }
        catch (OperationCanceledException)
        {
            return (true, false, LinuxInputBackend.None);
        }
        catch (ObjectDisposedException)
        {
            return (true, false, LinuxInputBackend.None);
        }
        finally
        {
            if (lockTaken)
                ReleaseUinputLockSafely();
        }
    }

    private async Task<(IUinputDevice? Device, LinuxInputBackend Fallback)> EnsureUinputDeviceLockedAsync(CancellationToken ct)
    {
        LinuxInputBackend current = ActiveBackend;
        if (current != LinuxInputBackend.Uinput)
            return (null, current);

        if (_uinputDevice is { IsOpen: true } existing)
            return (existing, LinuxInputBackend.None);

        DiscardUinputDeviceLocked();

        IUinputDevice? created = _uinputFactory();
        if (Volatile.Read(ref _disposed) != 0)
        {
            try { created?.Dispose(); } catch { }
            return (null, LinuxInputBackend.None);
        }

        if (created is null || !created.IsOpen)
        {
            try { created?.Dispose(); } catch { }
            if (_fallbackBackend != LinuxInputBackend.None)
            {
                // Switch away permanently so subsequent calls don't repeatedly probe a failing uinput device.
                Volatile.Write(ref _backend, (int)_fallbackBackend);
                return (null, _fallbackBackend);
            }
            return (null, LinuxInputBackend.None);
        }

        _uinputDevice = created;
        if (_attachSettleDelayMs > 0)
            await Task.Delay(_attachSettleDelayMs, ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0)
        {
            DiscardUinputDeviceLocked();
            return (null, LinuxInputBackend.None);
        }

        return (created, LinuxInputBackend.None);
    }

    private void DiscardUinputDeviceLocked()
    {
        IUinputDevice? old = Interlocked.Exchange(ref _uinputDevice, null);
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
    }

    private void ReleaseUinputLockSafely()
    {
        try { _uinputLock.Release(); } catch (ObjectDisposedException) { }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Tear down any open virtual keyboard device; wait briefly for any in-flight emit to release keys first.
        bool lockTaken = false;
        try
        {
            lockTaken = _uinputLock.Wait(TimeSpan.FromSeconds(2));
            DiscardUinputDeviceLocked();
        }
        catch
        {
            DiscardUinputDeviceLocked();
        }
        finally
        {
            if (lockTaken)
                ReleaseUinputLockSafely();
            try { _uinputLock.Dispose(); } catch { }
        }
    }

    /// <summary>Strips control characters and caps length before dispatching text to input backends.</summary>
    public static string SanitizeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        var sb = new StringBuilder(Math.Min(raw.Length, MaxTextLength));
        foreach (char ch in raw)
        {
            if (sb.Length >= MaxTextLength)
                break;
            if (ch < 0x20 || ch == 0x7F)
                continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>Maps an Elite Dangerous <c>.binds</c> key token (e.g. <c>Key_LeftShift</c>, <c>Key_J</c>) to an X11 keysym.</summary>
    public static bool TryMapX11Keysym(string eliteToken, out string keysym)
    {
        string normalized = StripKeyPrefix(eliteToken);
        if (X11SpecialKeys.TryGetValue(normalized, out string? mapped))
        {
            keysym = mapped;
            return true;
        }
        if (normalized.Length == 1 && char.IsAsciiLetter(normalized[0]))
        {
            keysym = char.ToLowerInvariant(normalized[0]).ToString();
            return true;
        }
        if (normalized.Length == 1 && char.IsAsciiDigit(normalized[0]))
        {
            keysym = normalized;
            return true;
        }
        if (normalized.StartsWith("F", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(normalized.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn) &&
            fn is >= 1 and <= 24)
        {
            keysym = $"F{fn}";
            return true;
        }
        if (normalized.StartsWith("Numpad_", StringComparison.OrdinalIgnoreCase) &&
            normalized.Length == 8 && char.IsAsciiDigit(normalized[7]))
        {
            keysym = $"KP_{normalized[7]}";
            return true;
        }

        keysym = "";
        return false;
    }

    /// <summary>Maps an Elite Dangerous <c>.binds</c> key token to a Linux <c>input-event-codes</c> integer scancode.</summary>
    public static bool TryMapEvdevCode(string eliteToken, out int code)
    {
        string normalized = StripKeyPrefix(eliteToken);
        return LinuxEvdevCodes.TryGetValue(normalized, out code);
    }

    private static string StripKeyPrefix(string token)
    {
        string trimmed = (token ?? "").Trim();
        return trimmed.StartsWith("Key_", StringComparison.OrdinalIgnoreCase)
            ? trimmed[4..]
            : trimmed;
    }

    private static LinuxInputBackend DetectToolBackend(
        bool hasX11,
        out bool hasXdotool,
        out string? xdotoolPath,
        out string? ydotoolPath)
    {
        hasXdotool = false;
        xdotoolPath = null;
        ydotoolPath = null;
        if (!OperatingSystem.IsLinux())
            return LinuxInputBackend.None;

        bool isWayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        xdotoolPath = ResolveExecutableInPath("xdotool");
        ydotoolPath = ResolveExecutableInPath("ydotool");

        bool hasX = xdotoolPath is not null;
        bool hasY = ydotoolPath is not null;

        LinuxInputBackend result;
        if (isWayland && hasY)
            result = LinuxInputBackend.Ydotool;
        else if (hasX11 && hasX)
            result = LinuxInputBackend.Xdotool;
        else if (hasY)
            result = LinuxInputBackend.Ydotool;
        else if (hasX)
            result = LinuxInputBackend.Xdotool;
        else
            result = LinuxInputBackend.None;

        hasXdotool = hasX11 && hasX;
        return result;
    }

    private static FrozenDictionary<char, (int KeyCode, bool NeedsShift)> BuildAsciiEvdevMap()
    {
        var map = new Dictionary<char, (int, bool)>(95)
        {
            [' '] = (57, false),
            ['!'] = (2, true),
            ['"'] = (40, true),
            ['#'] = (4, true),
            ['$'] = (5, true),
            ['%'] = (6, true),
            ['&'] = (8, true),
            ['\''] = (40, false),
            ['('] = (10, true),
            [')'] = (11, true),
            ['*'] = (9, true),
            ['+'] = (13, true),
            [','] = (51, false),
            ['-'] = (12, false),
            ['.'] = (52, false),
            ['/'] = (53, false),
            ['0'] = (11, false),
            ['1'] = (2, false),
            ['2'] = (3, false),
            ['3'] = (4, false),
            ['4'] = (5, false),
            ['5'] = (6, false),
            ['6'] = (7, false),
            ['7'] = (8, false),
            ['8'] = (9, false),
            ['9'] = (10, false),
            [':'] = (39, true),
            [';'] = (39, false),
            ['<'] = (51, true),
            ['='] = (13, false),
            ['>'] = (52, true),
            ['?'] = (53, true),
            ['@'] = (3, true),
            ['['] = (26, false),
            ['\\'] = (43, false),
            [']'] = (27, false),
            ['^'] = (7, true),
            ['_'] = (12, true),
            ['`'] = (41, false),
            ['{'] = (26, true),
            ['|'] = (43, true),
            ['}'] = (27, true),
            ['~'] = (41, true)
        };

        for (char c = 'a'; c <= 'z'; c++)
        {
            int code = LinuxEvdevCodes[c.ToString()];
            map[c] = (code, false);
            map[char.ToUpperInvariant(c)] = (code, true);
        }

        return map.ToFrozenDictionary();
    }

    private const int MaxProcessDrainBytes = 64 * 1024;

    internal static string? ResolveExecutableInPath(string name, string? pathEnvOverride = null)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name.Contains(Path.DirectorySeparatorChar) ||
            name.Contains(Path.AltDirectorySeparatorChar))
        {
            return null;
        }

        string? pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = rawDir.Trim();
            // Reject relative PATH entries (e.g. ".") to prevent CWE-426 untrusted binary execution.
            if (dir.Length == 0 || !Path.IsPathRooted(dir))
                continue;

            string candidate = Path.Combine(dir, name);
            if (!File.Exists(candidate))
                continue;

            if (OperatingSystem.IsWindows())
                return candidate;

            try
            {
                var mode = File.GetUnixFileMode(candidate);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return candidate;
            }
            catch
            {
                // Ignore unreadable entries in PATH.
            }
        }
        return null;
    }

    private static async Task<bool> DefaultRunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !Path.IsPathRooted(fileName))
            return false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        Process? proc = null;
        Task? stdoutDrain = null;
        Task? stderrDrain = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            proc = Process.Start(psi);
            if (proc is null)
                return false;

            stdoutDrain = DrainBoundedAsync(proc.StandardOutput.BaseStream, MaxProcessDrainBytes, timeoutCts.Token);
            stderrDrain = DrainBoundedAsync(proc.StandardError.BaseStream, MaxProcessDrainBytes, timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await ObserveDrainTasksAsync(stdoutDrain, stderrDrain).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            try { proc?.WaitForExit(250); } catch { }
            await ObserveDrainTasksAsync(stdoutDrain, stderrDrain).ConfigureAwait(false);
            return false;
        }
        finally
        {
            try { proc?.Dispose(); } catch { }
        }
    }

    private static async Task DrainBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int drained = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (drained < maxBytes)
                    drained += Math.Min(read, maxBytes - drained);
            }
        }
        catch
        {
            // Ignore cancellation or closed-pipe exceptions during bounded drain.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ObserveDrainTasksAsync(Task? stdoutDrain, Task? stderrDrain)
    {
        try
        {
            if (stdoutDrain is not null && stderrDrain is not null)
                await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            else if (stdoutDrain is not null)
                await stdoutDrain.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            else if (stderrDrain is not null)
                await stderrDrain.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // Observe faults/timeouts so no unobserved task exceptions escape on process teardown.
        }
    }
}
