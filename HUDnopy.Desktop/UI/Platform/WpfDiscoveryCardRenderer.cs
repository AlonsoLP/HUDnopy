// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/WpfDiscoveryCardRenderer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Native WPF/WIC compositor producing shareable Discovery Card PNGs
//              with Elite-themed telemetry overlays without System.Drawing.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Native WPF <see cref="IDiscoveryCardRenderer"/> generating shareable PNG Discovery Cards.
/// Automatically marshals onto the UI Dispatcher or a short-lived STA thread when invoked off-UI.
/// </summary>
public sealed class WpfDiscoveryCardRenderer : IDiscoveryCardRenderer
{
    private static readonly SolidColorBrush BannerBgBrush = CreateFrozenBrush(Color.FromArgb(212, 8, 12, 18));
    private static readonly SolidColorBrush BannerTextBrush = CreateFrozenBrush(Color.FromRgb(236, 241, 248));
    private static readonly Typeface TitleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface SubtitleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <inheritdoc/>
    public bool RenderDiscoveryCard(
        string sourceImagePath,
        string outputPngPath,
        DiscoveryCardOverlayData overlay,
        out string errorMessage)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return RenderCore(sourceImagePath, outputPngPath, overlay, out errorMessage);

        bool staOk = false;
        string staErr = "";
        var staThread = new Thread(() =>
        {
            try
            {
                staOk = RenderCore(sourceImagePath, outputPngPath, overlay, out staErr);
            }
            finally
            {
                System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
            }
        })
        {
            IsBackground = true
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        errorMessage = staErr;
        return staOk;
    }

    private static bool RenderCore(
        string sourceImagePath,
        string outputPngPath,
        DiscoveryCardOverlayData overlay,
        out string errorMessage)
    {
        errorMessage = "";
        try
        {
            if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            {
                errorMessage = "Source screenshot file not found.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(outputPngPath))
            {
                errorMessage = "Output discovery card path is empty.";
                return false;
            }
            if (JournalEventHelpers.IsReparsePointPath(sourceImagePath))
            {
                errorMessage = "Source screenshot path cannot be a symbolic link or reparse point.";
                return false;
            }
            string? outputDirCheck = Path.GetDirectoryName(outputPngPath);
            if (JournalEventHelpers.IsReparsePointPath(outputPngPath) ||
                (!string.IsNullOrEmpty(outputDirCheck) && JournalEventHelpers.IsReparsePointPath(outputDirCheck)))
            {
                errorMessage = "Output discovery card path cannot traverse a symbolic link or reparse point.";
                return false;
            }

            BitmapSource src;
            using (var fs = new FileStream(sourceImagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                {
                    errorMessage = "Source screenshot contains no image frames.";
                    return false;
                }
                src = decoder.Frames[0];
                src.Freeze();
            }

            double srcW = Math.Max(1.0, src.PixelWidth);
            double srcH = Math.Max(1.0, src.PixelHeight);
            double scale = 1.0;
            if (srcW > 3840.0 || srcH > 2160.0)
                scale = Math.Min(3840.0 / srcW, 2160.0 / srcH);
            else if (srcW < 320.0 || srcH < 240.0)
                scale = Math.Min(Math.Max(320.0 / srcW, 240.0 / srcH), Math.Min(3840.0 / srcW, 2160.0 / srcH));

            int width = Math.Clamp((int)Math.Round(srcW * scale), 320, 3840);
            int height = Math.Clamp((int)Math.Round(srcH * scale), 240, 2160);
            double footerHeight = Math.Max(78.0, Math.Round(height * 0.14));

            Color accent = ParseAccentColor(overlay.AccentHex);
            var accentBrush = CreateFrozenBrush(accent);

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(src, new Rect(0, 0, width, height));
                double bannerY = height - footerHeight;
                dc.DrawRectangle(BannerBgBrush, null, new Rect(0, bannerY, width, footerHeight));
                dc.DrawRectangle(accentBrush, null, new Rect(0, bannerY, width, 3.5));

                double titleSize = Math.Max(15.0, Math.Round(footerHeight * 0.25));
                double subSize = Math.Max(11.5, Math.Round(footerHeight * 0.175));

                string headline = string.IsNullOrWhiteSpace(overlay.BodyName)
                    ? overlay.SystemName
                    : $"{overlay.SystemName}  //  {overlay.BodyName}";
                var titleFt = new FormattedText(
                    headline,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    TitleTypeface,
                    titleSize,
                    accentBrush,
                    1.0);
                titleFt.MaxTextWidth = Math.Max(100.0, width - 48.0);
                titleFt.MaxLineCount = 1;
                titleFt.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(titleFt, new Point(24.0, bannerY + 12.0));

                string grav = overlay.GravityG is double gravVal && double.IsFinite(gravVal)
                    ? string.Create(CultureInfo.InvariantCulture, $" · {gravVal:0.00} G")
                    : "";
                string sol = overlay.DistanceToSolLy is double solVal && double.IsFinite(solVal)
                    ? string.Create(CultureInfo.InvariantCulture, $" · {solVal:N0} LY from Sol")
                    : "";
                string bio = string.IsNullOrWhiteSpace(overlay.PrimarySpecies) ? "" : $" · {overlay.PrimarySpecies}";
                string bClass = string.IsNullOrWhiteSpace(overlay.BodyClass) ? "" : $" ({overlay.BodyClass})";
                string metaLine = $"CMDR {overlay.CommanderName} · {overlay.ShipName}{bClass}{grav}{sol}{bio} · {overlay.TimestampUtc:yyyy-MM-dd HH:mm} UTC";

                var subFt = new FormattedText(
                    metaLine,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    SubtitleTypeface,
                    subSize,
                    BannerTextBrush,
                    1.0);
                subFt.MaxTextWidth = Math.Max(100.0, width - 48.0);
                subFt.MaxLineCount = 2;
                subFt.Trimming = TextTrimming.CharacterEllipsis;
                subFt.MaxTextHeight = Math.Max(subSize * 1.2, footerHeight - titleFt.Height - 24.0);
                dc.DrawText(subFt, new Point(24.0, bannerY + 18.0 + titleFt.Height));
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            string? dir = Path.GetDirectoryName(outputPngPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            string tempPath = $"{outputPngPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(fs);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tempPath, outputPngPath, overwrite: true);
                return true;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static Color ParseAccentColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(hex.Trim()) is Color parsed)
                    return parsed;
            }
            catch
            {
                // Fallback to standard Elite orange
            }
        }
        return Color.FromRgb(255, 113, 0);
    }
}
