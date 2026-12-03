// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/WpfQrCodeRenderer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF vector DrawingImage renderer for ISO/IEC 18004 QR matrices built by QrCodeGenerator.
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Media;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Renders QR matrices produced by <see cref="QrCodeGenerator"/> as frozen WPF vector <see cref="DrawingImage"/> instances.
/// </summary>
internal static class WpfQrCodeRenderer
{
    public static DrawingImage? CreateQrImage(
        string text,
        System.Windows.Media.Brush? foreground = null,
        System.Windows.Media.Brush? background = null)
    {
        if (QrCodeGenerator.BuildMatrix(text) is not { } matrix)
            return null;

        int size = matrix.GetLength(0);
        int quiet = 4; // ISO/IEC 18004 standard 4-module quiet zone for reliable scanning on dark HUD themes
        int total = size + quiet * 2;

        var bgBrush = background ?? System.Windows.Media.Brushes.White;
        var fgBrush = foreground ?? System.Windows.Media.Brushes.Black;

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            bgBrush,
            null,
            new RectangleGeometry(new Rect(0, 0, total, total))));

        var modules = new GeometryGroup();
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (matrix[y, x])
                    modules.Children.Add(new RectangleGeometry(new Rect(x + quiet, y + quiet, 1, 1)));
            }
        }
        modules.Freeze();
        group.Children.Add(new GeometryDrawing(fgBrush, null, modules));
        group.Freeze();

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
