// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxInputInjector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Linux X11 (xdotool) and Wayland (ydotool) input injector using
//              ArgumentList execution (zero shell interpolation).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Injects keyboard shortcuts and sanitized Unicode chat text into Elite Dangerous on Linux/SteamOS
/// using <c>ydotool</c> (Wayland) or <c>xdotool</c> (X11) with safe argument lists (no shell strings).
/// </summary>
public sealed class LinuxInputInjector : IInputInjector
{
    public const int MaxTextLength = 256;

    /// <summary>Backend selected for Linux input injection.</summary>
    public enum LinuxInputBackend
    {
        None = 0,
        Xdotool = 1,
        Ydotool = 2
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

    private readonly LinuxInputBackend _backend;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<bool>> _processRunner;

    /// <summary>Gets the active backend detected for this Linux session.</summary>
    public LinuxInputBackend ActiveBackend => _backend;

    /// <inheritdoc />
    public bool IsSupported => _backend != LinuxInputBackend.None;

    /// <summary>Creates a production Linux injector that auto-detects Wayland/X11 tooling.</summary>
    public LinuxInputInjector()
        : this(DetectBackend(), DefaultRunProcessAsync)
    {
    }

    /// <summary>Creates an injector with an explicit backend and process runner (for deterministic unit testing).</summary>
    internal LinuxInputInjector(
        LinuxInputBackend backend,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<bool>> processRunner)
    {
        _backend = backend;
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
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
                    byte[] buf = new byte[512];
                    int read = fs.Read(buf, 0, buf.Length);
                    if (read <= 0)
                        continue;
                    string cmd = Encoding.UTF8.GetString(buf, 0, read);
                    if (cmd.Contains("EliteDangerous64.exe", StringComparison.OrdinalIgnoreCase) ||
                        cmd.Contains("EliteDangerous32.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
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

        return false;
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

        if (_backend == LinuxInputBackend.Xdotool)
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
            return await _processRunner("xdotool", args, ct).ConfigureAwait(false);
        }

        if (_backend == LinuxInputBackend.Ydotool)
        {
            var codes = new List<int>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!TryMapEvdevCode(token, out int code))
                    return false;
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

            return await _processRunner("ydotool", args, ct).ConfigureAwait(false);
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

        return _backend switch
        {
            LinuxInputBackend.Xdotool => await _processRunner("xdotool", ["type", "--clearmodifiers", "--delay", "12", "--", clean], ct).ConfigureAwait(false),
            LinuxInputBackend.Ydotool => await _processRunner("ydotool", ["type", "--", clean], ct).ConfigureAwait(false),
            _ => false
        };
    }

    /// <summary>Strips control characters and caps length before dispatching text to external input tools.</summary>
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

    private static LinuxInputBackend DetectBackend()
    {
        if (!OperatingSystem.IsLinux())
            return LinuxInputBackend.None;

        bool isWayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        bool hasX11 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));

        if (isWayland && IsExecutableInPath("ydotool"))
            return LinuxInputBackend.Ydotool;
        if (hasX11 && IsExecutableInPath("xdotool"))
            return LinuxInputBackend.Xdotool;
        if (IsExecutableInPath("ydotool"))
            return LinuxInputBackend.Ydotool;
        if (IsExecutableInPath("xdotool"))
            return LinuxInputBackend.Xdotool;

        return LinuxInputBackend.None;
    }

    private static bool IsExecutableInPath(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return false;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, name);
            if (!File.Exists(candidate))
                continue;

            if (OperatingSystem.IsWindows())
                return true;

            try
            {
                var mode = File.GetUnixFileMode(candidate);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return true;
            }
            catch
            {
                // Ignore unreadable entries in PATH.
            }
        }
        return false;
    }

    private static async Task<bool> DefaultRunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        Process? proc = null;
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

            Task stdoutDrain = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task stderrDrain = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            try { await Task.WhenAll(stdoutDrain, stderrDrain).ConfigureAwait(false); } catch { }
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            return false;
        }
        catch
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            return false;
        }
        finally
        {
            try { proc?.Dispose(); } catch { }
        }
    }
}
