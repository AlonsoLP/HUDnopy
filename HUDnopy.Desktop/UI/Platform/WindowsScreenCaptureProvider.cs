// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/WindowsScreenCaptureProvider.cs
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
    private const int EnumCurrentSettings = -1;

    private static readonly System.Drawing.Imaging.ImageCodecInfo? JpegCodec =
        System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(static c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DEVMODEW
    {
        public fixed char dmDeviceName[32];
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        public fixed char dmFormName[32];
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, DEVMODEW* lpDevMode);

    private static unsafe (int Width, int Height) GetPrimaryPhysicalScreenSize()
    {
        DEVMODEW dm = default;
        dm.dmSize = (ushort)sizeof(DEVMODEW);
        if (EnumDisplaySettingsW(null, EnumCurrentSettings, &dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
            return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight);

        int screenW = GetSystemMetrics(SmCxScreen);
        int screenH = GetSystemMetrics(SmCyScreen);
        return screenW > 0 && screenH > 0 ? (screenW, screenH) : (1920, 1080);
    }

    public byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78)
    {
        try
        {
            jpegQuality = Math.Clamp(jpegQuality, 1L, 100L);
            (int screenW, int screenH) = GetPrimaryPhysicalScreenSize();
            var bounds = new System.Drawing.Rectangle(0, 0, screenW, screenH);

            using var fullBmp = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(fullBmp))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, System.Drawing.CopyPixelOperation.SourceCopy);
            }

            System.Drawing.Bitmap targetBmp = fullBmp;
            System.Drawing.Bitmap? resized = null;
            try
            {
                if (maxWidth > 0 && bounds.Width > maxWidth)
                {
                    int newW = maxWidth;
                    int newH = Math.Max(1, (int)Math.Round(bounds.Height * ((double)maxWidth / bounds.Width)));
                    resized = new System.Drawing.Bitmap(newW, newH, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using (var g2 = System.Drawing.Graphics.FromImage(resized))
                    {
                        g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g2.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g2.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                        g2.DrawImage(fullBmp, 0, 0, newW, newH);
                    }
                    targetBmp = resized;
                }

                using var ms = new MemoryStream();
                if (JpegCodec is not null)
                {
                    using var ep = new System.Drawing.Imaging.EncoderParameters(1);
                    using var qualityParam = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, jpegQuality);
                    ep.Param[0] = qualityParam;
                    targetBmp.Save(ms, JpegCodec, ep);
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
