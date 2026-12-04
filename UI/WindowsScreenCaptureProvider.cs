// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/WindowsScreenCaptureProvider.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Win32 / GDI+ screen capture implementation of IScreenCaptureProvider.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Captures the primary Windows desktop screen as a resized JPEG for COVAS vision and Discord sharing.
/// </summary>
public sealed partial class WindowsScreenCaptureProvider : IScreenCaptureProvider
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    public byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78)
    {
        try
        {
            int screenW = GetSystemMetrics(SmCxScreen);
            int screenH = GetSystemMetrics(SmCyScreen);
            if (screenW <= 0 || screenH <= 0)
            {
                screenW = 1920;
                screenH = 1080;
            }
            var bounds = new System.Drawing.Rectangle(0, 0, screenW, screenH);

            using var fullBmp = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(fullBmp))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, System.Drawing.CopyPixelOperation.SourceCopy);
            }

            System.Drawing.Bitmap targetBmp = fullBmp;
            System.Drawing.Bitmap? resized = null;
            if (bounds.Width > maxWidth)
            {
                int newW = maxWidth;
                int newH = Math.Max(1, (int)Math.Round(bounds.Height * ((double)maxWidth / bounds.Width)));
                resized = new System.Drawing.Bitmap(newW, newH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g2 = System.Drawing.Graphics.FromImage(resized))
                {
                    g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g2.DrawImage(fullBmp, 0, 0, newW, newH);
                }
                targetBmp = resized;
            }

            try
            {
                using var ms = new MemoryStream();
                var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .FirstOrDefault(static c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                if (jpegCodec is not null)
                {
                    using var ep = new System.Drawing.Imaging.EncoderParameters(1);
                    ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, jpegQuality);
                    targetBmp.Save(ms, jpegCodec, ep);
                }
                else
                {
                    targetBmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Vision", $"Primary screen capture failed: {ex.Message}");
            return null;
        }
    }
}
