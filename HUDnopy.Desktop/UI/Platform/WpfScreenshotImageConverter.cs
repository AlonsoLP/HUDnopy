// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/WpfScreenshotImageConverter.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF/WIC image converter for transforming Elite Dangerous BMP screenshots
//              into PNG or JPEG with embedded telemetry metadata without System.Drawing.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Converts Elite Dangerous BMP screenshots to PNG or JPEG using native WPF/WIC encoders.
/// </summary>
public sealed class WpfScreenshotImageConverter : IScreenshotImageConverter
{
    /// <inheritdoc/>
    public bool ConvertBmp(
        string sourceBmpPath,
        string targetPath,
        string format,
        int jpegQuality,
        ScreenshotMetadata metadata,
        out string errorMessage)
    {
        errorMessage = "";
        try
        {
            if (string.IsNullOrWhiteSpace(sourceBmpPath) || !File.Exists(sourceBmpPath))
            {
                errorMessage = "Source screenshot file not found.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                errorMessage = "Output screenshot path is empty.";
                return false;
            }
            if (JournalEventHelpers.IsReparsePointPath(sourceBmpPath))
            {
                errorMessage = "Source screenshot path cannot be a symbolic link or reparse point.";
                return false;
            }
            string? targetDirCheck = Path.GetDirectoryName(targetPath);
            if (JournalEventHelpers.IsReparsePointPath(targetPath) ||
                (!string.IsNullOrEmpty(targetDirCheck) && JournalEventHelpers.IsReparsePointPath(targetDirCheck)))
            {
                errorMessage = "Output screenshot path cannot traverse a symbolic link or reparse point.";
                return false;
            }

            BitmapSource decodedFrame;
            using (var srcStream = new FileStream(sourceBmpPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var decoder = BitmapDecoder.Create(srcStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                {
                    errorMessage = "Source BMP contains no image frames.";
                    return false;
                }
                decodedFrame = decoder.Frames[0];
                decodedFrame.Freeze();
            }

            bool isJpg = string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase);

            string comment = BuildMetadataComment(metadata);
            BitmapMetadata? meta = null;
            try
            {
                meta = new BitmapMetadata(isJpg ? "jpg" : "png");
                if (isJpg)
                {
                    meta.Comment = comment;
                    meta.ApplicationName = "HUDnopy";
                }
                else
                {
                    meta.SetQuery("/tEXt/{str=Description}", comment);
                    meta.SetQuery("/tEXt/{str=Software}", "HUDnopy");
                }
            }
            catch
            {
                meta = null;
            }

            BitmapEncoder encoder = isJpg
                ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 50, 100) }
                : new PngBitmapEncoder();

            encoder.Frames.Add(BitmapFrame.Create(decodedFrame, thumbnail: null, metadata: meta, colorContexts: null));

            string? targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            string tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var outStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(outStream);
                    outStream.Flush(flushToDisk: true);
                }
                File.Move(tempPath, targetPath, overwrite: true);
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

    private static string BuildMetadataComment(ScreenshotMetadata m)
    {
        string coords = m.Latitude is double lat && double.IsFinite(lat) && m.Longitude is double lon && double.IsFinite(lon)
            ? $" ({lat.ToString("0.000", CultureInfo.InvariantCulture)}, {lon.ToString("0.000", CultureInfo.InvariantCulture)})"
            : "";
        string body = string.IsNullOrWhiteSpace(m.BodyName) ? "" : $" | Body: {m.BodyName}";
        return $"CMDR {m.CommanderName} | Ship: {m.ShipName} | System: {m.SystemName}{body}{coords} | UTC: {m.TimestampUtc:yyyy-MM-dd HH:mm:ss}";
    }
}
