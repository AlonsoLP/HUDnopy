// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HardwareTelemetryPngRenderer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency pure-C# 144×144 PNG raster LCD tile renderer
//              for legacy StreamDock / Mirabox / Ajazz hosts (NativeAOT-safe).
// -----------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace HUDnopy.Services;

/// <summary>
/// Renders 144×144 RGB24 PNG tiles and dial feedback images using a built-in 5×7
/// bitmap font and <see cref="ZLibStream"/> with zero GDI/Skia/WPF dependencies.
/// </summary>
public static class HardwareTelemetryPngRenderer
{
    private const int Size = 144;
    private const int Stride = Size * 3;
    private const int CornerRadius = 18;
    private const int BorderThickness = 5;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static readonly byte[] ActionAssetPng = RenderTilePng(new HardwareTileSpec("ACTION", "KEY", "#FF9E2C", "COCKPIT", false, HardwareBarKind.None, 0, 0, 0, 0, 0));
    private static readonly byte[] MonitorAssetPng = RenderTilePng(new HardwareTileSpec("TELEM", "LIVE", "#38BDF8", "MONITOR", false, HardwareBarKind.Horizontal, 75, 0, 0, 0, 0));
    private static readonly byte[] DialAssetPng = BuildDialPngIcon("DIAL", "ROTATE", 65, "#22C55E", nightMode: false);
    private static readonly byte[] AlertsAssetPng = RenderTilePng(new HardwareTileSpec("ALERTS", "!", "#FF2A2A", "PANEL", false, HardwareBarKind.None, 0, 0, 0, 0, 0));

    public static byte[] BuildPngIcon(string? key, in HardwareSvgData snap, string? customLabel = null)
    {
        var spec = HardwareTelemetrySvgRenderer.ResolveTileSpec(key, in snap, customLabel);
        return RenderTilePng(in spec);
    }

    public static byte[] BuildOfflinePngIcon(string? key, string? customLabel = null)
    {
        var spec = HardwareTelemetrySvgRenderer.ResolveOfflineTileSpec(key, customLabel);
        return RenderTilePng(in spec);
    }

    /// <summary>
    /// Returns a distinct 144×144 sidebar icon PNG for each universal OpenAction entry
    /// (<c>action</c>, <c>monitor</c>, <c>dial</c>, <c>alerts</c>), or <c>null</c> for plugin/category icons.
    /// </summary>
    public static byte[]? BuildActionAssetPng(string? assetPath)
    {
        string normalized = (assetPath ?? "").Trim().Replace('\\', '/').ToLowerInvariant();
        return normalized switch
        {
            "assets/action.png" => ActionAssetPng,
            "assets/monitor.png" => MonitorAssetPng,
            "assets/dial.png" => DialAssetPng,
            "assets/alerts.png" => AlertsAssetPng,
            _ => null
        };
    }

    public static byte[] BuildDialPngIcon(string? title, string? value, int indicatorPercent, string? accentHex = null, bool nightMode = false)
    {
        string safeAccent = HardwareTelemetrySvgRenderer.ResolveEffectiveDialAccent(accentHex, nightMode);
        var (ar, ag, ab) = ParseHex(safeAccent, 0xFF, 0x9E, 0x2C);
        var (bgR, bgG, bgB) = nightMode ? ((byte)0x0E, (byte)0x03, (byte)0x03) : ((byte)0x0B, (byte)0x10, (byte)0x18);
        var (valR, valG, valB) = nightMode ? ((byte)0xFF, (byte)0xCC, (byte)0xBB) : ((byte)0xF8, (byte)0xFA, (byte)0xFC);
        var (trkR, trkG, trkB) = nightMode ? ((byte)0x2B, (byte)0x0A, (byte)0x0A) : ((byte)0x1E, (byte)0x29, (byte)0x3B);

        byte[] pixels = new byte[Size * Stride];
        FillRoundedCard(pixels, bgR, bgG, bgB, ar, ag, ab);

        string t = (title ?? "").Trim();
        string v = (value ?? "").Trim();
        int titleScale = MeasureTextWidth(t, 2) <= Size - 20 ? 2 : 1;
        DrawCenteredText(pixels, t, 30, titleScale, ar, ag, ab);

        int valScale = MeasureTextWidth(v, 3) <= Size - 20 ? 3 : (MeasureTextWidth(v, 2) <= Size - 20 ? 2 : 1);
        DrawCenteredText(pixels, v, valScale == 3 ? 68 : 72, valScale, valR, valG, valB);

        int pct = Math.Clamp(indicatorPercent, 0, 100);
        FillRoundedRect(pixels, 20, 110, 104, 12, 6, trkR, trkG, trkB);
        int fillW = (int)Math.Round(104.0 * pct / 100.0);
        if (fillW > 0)
            FillRoundedRect(pixels, 20, 110, fillW, 12, Math.Min(6, fillW / 2), ar, ag, ab);

        return EncodePng(pixels);
    }

    public static string ToPngDataUri(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0)
            return "";
        return "data:image/png;base64," + Convert.ToBase64String(pngBytes);
    }

    private static byte[] RenderTilePng(in HardwareTileSpec spec)
    {
        var (ar, ag, ab) = ParseHex(spec.AccentHex, 0xFF, 0x71, 0x00);
        var (bgR, bgG, bgB) = spec.NightMode ? ((byte)0x0E, (byte)0x03, (byte)0x03) : ((byte)0x0B, (byte)0x10, (byte)0x18);
        var (valR, valG, valB) = spec.NightMode ? ((byte)0xFF, (byte)0xCC, (byte)0xBB) : ((byte)0xF8, (byte)0xFA, (byte)0xFC);
        var (subR, subG, subB) = spec.NightMode ? ((byte)0xB8, (byte)0x5A, (byte)0x5A) : ((byte)0x94, (byte)0xA3, (byte)0xB8);
        var (trkR, trkG, trkB) = spec.NightMode ? ((byte)0x2B, (byte)0x0A, (byte)0x0A) : ((byte)0x1E, (byte)0x29, (byte)0x3B);

        byte[] pixels = new byte[Size * Stride];
        FillRoundedCard(pixels, bgR, bgG, bgB, ar, ag, ab);

        bool hasBar = spec.BarKind != HardwareBarKind.None;
        int labelScale = MeasureTextWidth(spec.Label, 2) <= Size - 20 ? 2 : 1;
        DrawCenteredText(pixels, spec.Label, 28, labelScale, ar, ag, ab);

        int valScale = MeasureTextWidth(spec.Value, 3) <= Size - 20 ? 3 : (MeasureTextWidth(spec.Value, 2) <= Size - 20 ? 2 : 1);
        int valY = hasBar ? (valScale == 3 ? 60 : 65) : (valScale == 3 ? 68 : 73);
        DrawCenteredText(pixels, spec.Value, valY, valScale, valR, valG, valB);

        switch (spec.BarKind)
        {
            case HardwareBarKind.Horizontal:
            {
                FillRoundedRect(pixels, 20, 96, 104, 10, 5, trkR, trkG, trkB);
                int w = (int)Math.Round(104.0 * Math.Clamp(spec.BarPercent, 0, 100) / 100.0);
                if (w > 0)
                    FillRoundedRect(pixels, 20, 96, w, 10, Math.Min(5, w / 2), ar, ag, ab);
                break;
            }
            case HardwareBarKind.ExoSegments:
            {
                int filled = Math.Clamp(spec.ExoFilled, 0, 3);
                for (int i = 0; i < 3; i++)
                {
                    int x = 20 + i * 36;
                    if (i < filled)
                        FillRoundedRect(pixels, x, 96, 32, 10, 4, ar, ag, ab);
                    else
                        FillRoundedRect(pixels, x, 96, 32, 10, 4, trkR, trkG, trkB);
                }
                break;
            }
            case HardwareBarKind.Pips:
            {
                (byte sr, byte sg, byte sb) = spec.NightMode ? ((byte)0xE5, (byte)0x39, (byte)0x35) : ((byte)0x38, (byte)0xBD, (byte)0xF8);
                (byte er, byte eg, byte eb) = spec.NightMode ? ((byte)0xFF, (byte)0x57, (byte)0x22) : ((byte)0xF5, (byte)0x9E, (byte)0x0B);
                (byte wr, byte wg, byte wb) = spec.NightMode ? ((byte)0xFF, (byte)0x1A, (byte)0x1A) : ((byte)0xEF, (byte)0x44, (byte)0x44);
                DrawMiniBar(pixels, 20, spec.PipsSys, sr, sg, sb, trkR, trkG, trkB);
                DrawMiniBar(pixels, 56, spec.PipsEng, er, eg, eb, trkR, trkG, trkB);
                DrawMiniBar(pixels, 92, spec.PipsWep, wr, wg, wb, trkR, trkG, trkB);
                break;
            }
        }

        int subScale = MeasureTextWidth(spec.Sub, 2) <= Size - 20 ? 2 : 1;
        int subY = hasBar ? (subScale == 2 ? 116 : 120) : (subScale == 2 ? 112 : 116);
        DrawCenteredText(pixels, spec.Sub, subY, subScale, subR, subG, subB);

        return EncodePng(pixels);
    }

    private static void DrawMiniBar(byte[] pixels, int x, double pips, byte r, byte g, byte b, byte trkR, byte trkG, byte trkB)
    {
        FillRoundedRect(pixels, x, 96, 32, 10, 4, trkR, trkG, trkB);
        int w = (int)Math.Round(32.0 * Math.Clamp(pips, 0, 4) / 4.0);
        if (w > 0)
            FillRoundedRect(pixels, x, 96, w, 10, Math.Min(4, w / 2), r, g, b);
    }

    private static void FillRoundedCard(byte[] pixels, byte bgR, byte bgG, byte bgB, byte bdrR, byte bdrG, byte bdrB)
    {
        const float outerMax = CornerRadius;
        const float innerR = CornerRadius - BorderThickness;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                float dOuter = RoundedBoxSignedDistance(x + 0.5f, y + 0.5f, 0, 0, Size, Size, outerMax);
                if (dOuter > 0)
                {
                    // Transparent corners are flattened to dark bezel in RGB24 output.
                    SetPixel(pixels, x, y, 0x05, 0x07, 0x0B);
                    continue;
                }
                float dInner = RoundedBoxSignedDistance(x + 0.5f, y + 0.5f, BorderThickness, BorderThickness, Size - BorderThickness * 2, Size - BorderThickness * 2, Math.Max(0, innerR));
                if (dInner <= 0)
                    SetPixel(pixels, x, y, bgR, bgG, bgB);
                else
                    SetPixel(pixels, x, y, bdrR, bdrG, bdrB);
            }
        }
    }

    private static void FillRoundedRect(byte[] pixels, int rx, int ry, int rw, int rh, int rad, byte r, byte g, byte b)
    {
        int x0 = Math.Max(0, rx);
        int y0 = Math.Max(0, ry);
        int x1 = Math.Min(Size, rx + rw);
        int y1 = Math.Min(Size, ry + rh);
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                if (RoundedBoxSignedDistance(x + 0.5f, y + 0.5f, rx, ry, rw, rh, rad) <= 0)
                    SetPixel(pixels, x, y, r, g, b);
            }
        }
    }

    private static float RoundedBoxSignedDistance(float px, float py, float rx, float ry, float rw, float rh, float radius)
    {
        float cx = rx + rw * 0.5f;
        float cy = ry + rh * 0.5f;
        float qx = MathF.Abs(px - cx) - (rw * 0.5f - radius);
        float qy = MathF.Abs(py - cy) - (rh * 0.5f - radius);
        float ox = MathF.Max(qx, 0);
        float oy = MathF.Max(qy, 0);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0) - radius;
    }

    private static void SetPixel(byte[] pixels, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= Size || (uint)y >= Size)
            return;
        int idx = y * Stride + x * 3;
        pixels[idx] = r;
        pixels[idx + 1] = g;
        pixels[idx + 2] = b;
    }

    private static int MeasureTextWidth(string? text, int scale)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        return MeasureNormalizedTextWidth(NormalizeBitmapText(text), scale);
    }

    private static int MeasureNormalizedTextWidth(string normalized, int scale)
    {
        if (string.IsNullOrEmpty(normalized))
            return 0;
        return normalized.Length * (6 * scale) - scale;
    }

    private static string NormalizeBitmapText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        // Compose first so NFD Russian Cyrillic ('Е' + U+0308 / 'И' + U+0306) maps cleanly to 'Ё' / 'Й'.
        string composed = text.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(composed.Length);
        foreach (char ch in composed)
        {
            if (ch is 'ß' or 'ẞ')
            {
                sb.Append('S');
                continue;
            }
            if (ch is 'Ё' or 'ё')
            {
                sb.Append('Ё');
                continue;
            }
            if (ch is 'Й' or 'й')
            {
                sb.Append('Й');
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (ch <= 0x007F || ch is >= '\u0400' and <= '\u04FF')
            {
                sb.Append(ch);
                continue;
            }
            string decomposed = ch.ToString().Normalize(NormalizationForm.FormD);
            foreach (char dc in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(dc) != UnicodeCategory.NonSpacingMark)
                    sb.Append(dc);
            }
        }
        return sb.ToString();
    }

    private static void DrawCenteredText(byte[] pixels, string? text, int topY, int scale, byte r, byte g, byte b)
    {
        string normalized = NormalizeBitmapText(text);
        if (string.IsNullOrEmpty(normalized))
            return;
        int width = MeasureNormalizedTextWidth(normalized, scale);
        int x = (Size - width) / 2;
        if (x < 8)
            x = 8;
        int curX = x;
        int maxX = Size - 8;
        for (int i = 0; i < normalized.Length; i++)
        {
            if (curX + 5 * scale > maxX)
                break;
            byte[] glyph = GetGlyph(normalized[i]);
            for (int row = 0; row < 7; row++)
            {
                byte bits = glyph[row];
                for (int col = 0; col < 5; col++)
                {
                    if ((bits & (1 << (4 - col))) == 0)
                        continue;
                    int px0 = curX + col * scale;
                    int py0 = topY + row * scale;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        for (int dx = 0; dx < scale; dx++)
                            SetPixel(pixels, px0 + dx, py0 + dy, r, g, b);
                    }
                }
            }
            curX += 6 * scale;
        }
    }

    private static (byte R, byte G, byte B) ParseHex(string? hex, byte fr, byte fg, byte fb)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return (fr, fg, fb);
        ReadOnlySpan<char> h = hex.Trim();
        if (h.StartsWith('#'))
            h = h[1..];
        if (h.Length != 6)
            return (fr, fg, fb);
        if (byte.TryParse(h[..2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(h.Slice(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(h.Slice(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte b))
        {
            return (r, g, b);
        }
        return (fr, fg, fb);
    }

    private static byte[] EncodePng(byte[] rgbPixels)
    {
        byte[] idat;
        using (var zOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zOut, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte filterZero = 0;
                for (int y = 0; y < Size; y++)
                {
                    zlib.WriteByte(filterZero);
                    zlib.Write(rgbPixels, y * Stride, Stride);
                }
            }
            idat = zOut.ToArray();
        }

        using var ms = new MemoryStream(PngSignature.Length + 25 + 12 + idat.Length + 12);
        ms.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], Size);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), Size);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB color type
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // non-interlaced
        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IDAT"u8, idat);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        output.Write(lenBuf);
        output.Write(type);
        output.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        output.Write(lenBuf);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static readonly byte[] BlankGlyph = [0, 0, 0, 0, 0, 0, 0];

    private static byte[] GetGlyph(char raw)
    {
        char c = raw >= 'a' && raw <= 'z' ? (char)(raw - 32) : char.ToUpperInvariant(raw);
        c = c switch
        {
            'Á' or 'À' or 'Â' or 'Ã' or 'Ä' or 'Å' => 'A',
            'É' or 'È' or 'Ê' or 'Ë' => 'E',
            'Í' or 'Ì' or 'Î' or 'Ï' => 'I',
            'Ó' or 'Ò' or 'Ô' or 'Õ' or 'Ö' => 'O',
            'Ú' or 'Ù' or 'Û' or 'Ü' => 'U',
            'Ñ' => 'N',
            'Ç' => 'C',
            'Ý' or 'Ÿ' => 'Y',
            'ß' or 'ẞ' => 'S',
            // Map visually identical Russian Cyrillic uppercase letters to Latin glyphs.
            'А' => 'A',
            'В' => 'B',
            'Е' => 'E',
            'К' => 'K',
            'М' => 'M',
            'Н' => 'H',
            'О' => 'O',
            'Р' => 'P',
            'С' => 'C',
            'Т' => 'T',
            'Х' => 'X',
            _ => c
        };
        return c switch
        {
            // Distinct Russian Cyrillic 5×7 glyphs
            'Б' => [0x1F, 0x10, 0x10, 0x1E, 0x11, 0x11, 0x1E],
            'Г' => [0x1F, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10],
            'Д' => [0x06, 0x0A, 0x0A, 0x0A, 0x0A, 0x1F, 0x11],
            'Ё' => [0x0A, 0x1F, 0x10, 0x1E, 0x10, 0x10, 0x1F],
            'Ж' => [0x15, 0x15, 0x0E, 0x04, 0x0E, 0x15, 0x15],
            'З' => [0x0E, 0x11, 0x01, 0x06, 0x01, 0x11, 0x0E],
            'И' => [0x11, 0x11, 0x13, 0x15, 0x19, 0x11, 0x11],
            'Й' => [0x0A, 0x04, 0x11, 0x13, 0x15, 0x19, 0x11],
            'Л' => [0x07, 0x09, 0x09, 0x09, 0x09, 0x09, 0x11],
            'П' => [0x1F, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11],
            'У' => [0x11, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
            'Ф' => [0x04, 0x0E, 0x15, 0x15, 0x15, 0x0E, 0x04],
            'Ц' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x1F, 0x01],
            'Ч' => [0x11, 0x11, 0x11, 0x0F, 0x01, 0x01, 0x01],
            'Ш' => [0x15, 0x15, 0x15, 0x15, 0x15, 0x15, 0x1F],
            'Щ' => [0x15, 0x15, 0x15, 0x15, 0x15, 0x1F, 0x01],
            'Ъ' => [0x18, 0x08, 0x08, 0x0E, 0x09, 0x09, 0x0E],
            'Ы' => [0x11, 0x11, 0x11, 0x1D, 0x15, 0x15, 0x1D],
            'Ь' => [0x10, 0x10, 0x10, 0x1E, 0x11, 0x11, 0x1E],
            'Э' => [0x0E, 0x11, 0x01, 0x07, 0x01, 0x11, 0x0E],
            'Ю' => [0x12, 0x15, 0x15, 0x1D, 0x15, 0x15, 0x12],
            'Я' => [0x0F, 0x11, 0x11, 0x0F, 0x05, 0x09, 0x11],
            'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            'B' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
            'C' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
            'D' => [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
            'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
            'F' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
            'G' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
            'H' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            'I' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
            'J' => [0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C],
            'K' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
            'L' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
            'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
            'N' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
            'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
            'Q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
            'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
            'S' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
            'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
            'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            'V' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
            'W' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
            'X' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
            'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
            'Z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
            '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
            '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
            '2' => [0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F],
            '3' => [0x1F, 0x02, 0x04, 0x06, 0x01, 0x11, 0x0E],
            '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
            '5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
            '6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
            '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
            '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
            '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
            '%' => [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03],
            '/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
            '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
            '+' => [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
            ':' => [0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00],
            '.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
            '#' => [0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A],
            '(' => [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
            ')' => [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
            '!' => [0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04],
            '?' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04],
            '&' => [0x0C, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0D],
            '_' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F],
            '*' => [0x00, 0x04, 0x15, 0x0E, 0x15, 0x04, 0x00],
            '[' => [0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E],
            ']' => [0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E],
            ',' => [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
            '=' => [0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00],
            '\'' => [0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00],
            ' ' => BlankGlyph,
            _ => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04]
        };
    }
}
