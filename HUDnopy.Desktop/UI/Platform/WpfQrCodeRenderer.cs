// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/WpfQrCodeRenderer.cs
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

        var bgBrush = FreezeSafe(background ?? System.Windows.Media.Brushes.White);
        var fgBrush = FreezeSafe(foreground ?? System.Windows.Media.Brushes.Black);

        var group = new DrawingGroup();
        var bgRect = new RectangleGeometry(new Rect(0, 0, total, total));
        bgRect.Freeze();
        var bgDrawing = new GeometryDrawing(bgBrush, null, bgRect);
        if (bgDrawing.CanFreeze)
            bgDrawing.Freeze();
        group.Children.Add(bgDrawing);

        // Merge contiguous horizontal dark-module runs per row into one StreamGeometry to eliminate anti-alias seams.
        var modules = new StreamGeometry();
        using (var ctx = modules.Open())
        {
            for (int y = 0; y < size; y++)
            {
                int x = 0;
                while (x < size)
                {
                    if (!matrix[y, x])
                    {
                        x++;
                        continue;
                    }
                    int startX = x;
                    while (x < size && matrix[y, x])
                        x++;

                    double rx = startX + quiet;
                    double ry = y + quiet;
                    double rw = x - startX;
                    ctx.BeginFigure(new System.Windows.Point(rx, ry), isFilled: true, isClosed: true);
                    ctx.LineTo(new System.Windows.Point(rx + rw, ry), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new System.Windows.Point(rx + rw, ry + 1), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new System.Windows.Point(rx, ry + 1), isStroked: false, isSmoothJoin: false);
                }
            }
        }
        modules.Freeze();

        var fgDrawing = new GeometryDrawing(fgBrush, null, modules);
        if (fgDrawing.CanFreeze)
            fgDrawing.Freeze();
        group.Children.Add(fgDrawing);
        if (group.CanFreeze)
            group.Freeze();

        var image = new DrawingImage(group);
        if (image.CanFreeze)
            image.Freeze();
        return image;
    }

    private static System.Windows.Media.Brush FreezeSafe(System.Windows.Media.Brush brush) =>
        brush.IsFrozen
            ? brush
            : brush.CanFreeze
                ? (System.Windows.Media.Brush)brush.GetAsFrozen()
                : brush.CloneCurrentValue();
}
