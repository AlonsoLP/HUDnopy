// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/JournalEventHelpers.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared JSON parsing helpers for Elite Dangerous Journal events.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Shared JSON parsing helpers for Elite Dangerous Journal events.
/// </summary>
internal static class JournalEventHelpers
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    internal const double StandardGravityMs2 = 9.80665;

    internal static bool IsPlanetaryRing(ExplorationRingItem? ring)
    {
        if (ring is null)
            return false;
        return !((ring.Name?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false) ||
                 (ring.RingClass?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    /// <summary>
    /// Trims whitespace and truncates a string to at most <paramref name="maxLen"/> UTF-16 chars without splitting surrogate pairs.
    /// </summary>
    internal static string TruncateSafe(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLen <= 0)
            return "";
        string trimmed = text.Trim();
        if (trimmed.Length <= maxLen)
            return trimmed;
        int end = maxLen;
        if (end > 0 && char.IsHighSurrogate(trimmed[end - 1]))
            end--;
        return end > 0 ? trimmed[..end] : "";
    }

    /// <summary>
    /// Adds up to five non-negative credit values while saturating at <see cref="long.MaxValue"/> instead of overflowing.
    /// </summary>
    internal static long SaturatingAdd(long a, long b, long c, long d, long e = 0)
    {
        decimal sum = (decimal)Math.Max(0, a) + Math.Max(0, b) + Math.Max(0, c) + Math.Max(0, d) + Math.Max(0, e);
        return sum >= long.MaxValue ? long.MaxValue : (long)sum;
    }

    /// <summary>
    /// Multiplies two non-negative values while saturating at <see cref="long.MaxValue"/> instead of overflowing.
    /// </summary>
    internal static long SaturatingMultiply(long a, long b)
    {
        if (a <= 0 || b <= 0)
            return 0;
        decimal product = (decimal)a * b;
        return product >= long.MaxValue ? long.MaxValue : (long)product;
    }

    /// <summary>
    /// Safely rounds a floating-point value to <see cref="long"/>, returning 0 for non-finite values
    /// and clamping out-of-range magnitudes to <see cref="long.MinValue"/> / <see cref="long.MaxValue"/>.
    /// </summary>
    internal static long ClampDoubleToInt64(double value)
    {
        if (!double.IsFinite(value))
            return 0;
        if (value >= long.MaxValue)
            return long.MaxValue;
        if (value <= long.MinValue)
            return long.MinValue;
        return (long)Math.Round(value);
    }

    internal static bool IsReparsePointPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var attrs = new FileInfo(path).Attributes;
            return (int)attrs != -1 && (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return false;
    }

    internal static bool IsFileInfoReparsePoint(FileInfo info)
    {
        try
        {
            var attrs = info.Attributes;
            return (int)attrs != -1 && (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Walks <paramref name="path"/> and its ancestors (up to 128 levels) returning <see langword="true"/>
    /// if any segment is a symbolic link or reparse point.
    /// </summary>
    internal static bool HasReparsePointInPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string? ancestor = Path.GetFullPath(path);
        for (int depth = 0; depth < 128 && !string.IsNullOrEmpty(ancestor); depth++)
        {
            if (IsReparsePointPath(ancestor))
                return true;
            string? next = Path.GetDirectoryName(ancestor);
            if (string.Equals(next, ancestor, StringComparison.Ordinal))
                break;
            ancestor = next;
        }
        return false;
    }

    internal static bool IsLifeSupportRepair(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        static bool MatchesLifeSupport(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string trimmed = name.Trim();
            if (trimmed.Equals("canopy", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
                return true;

            string normalized = trimmed
                .Replace("_", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal);
            return normalized.Contains("lifesupport", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Contains("canopy", StringComparison.OrdinalIgnoreCase);
        }

        if (root.TryGetProperty("Item", out var itemProp) &&
            itemProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(itemProp.GetString()))
            return true;

        if (root.TryGetProperty("Module", out var moduleProp) &&
            moduleProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(moduleProp.GetString()))
            return true;

        if (root.TryGetProperty("Item_Localised", out var locProp) &&
            locProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(locProp.GetString()))
            return true;

        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && MatchesLifeSupport(entry.GetString()))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Escapes a CSV cell with RFC 4180 quoting and neutralizes leading formula prefixes (<c>CWE-1236</c>).
    /// </summary>
    internal static string EscapeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "\"\"";

        string clean = value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');

        var trimmed = clean.AsSpan().TrimStart();
        if (clean[0] is '=' or '+' or '-' or '@' or '\t' ||
            (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\t'))
            clean = "'" + clean;

        return $"\"{clean.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>
    /// Atomically persists UTF-8 text via a temporary sibling file and atomic replace.
    /// </summary>
    internal static void AtomicWriteUtf8File(string filePath, string content)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            if (HasReparsePointInPath(dir))
                throw new IOException($"Refusing to write into reparse-point directory '{dir}'.");
            Directory.CreateDirectory(dir);
        }
        if (HasReparsePointInPath(filePath))
            throw new IOException($"Refusing to overwrite reparse-point file '{filePath}'.");

        string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch { }
        }
    }
}
