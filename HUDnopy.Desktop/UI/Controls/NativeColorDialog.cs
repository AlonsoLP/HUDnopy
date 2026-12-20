// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/NativeColorDialog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Native Win32 ChooseColorW dialog wrapper for HUD theme color pickers.
// -----------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Lightweight Win32 <c>ChooseColorW</c> wrapper so theme color pickers work
/// cleanly in pure WPF without a <c>System.Windows.Forms</c> dependency.
/// </summary>
internal static partial class NativeColorDialog
{
    private const uint CcRgbInit = 0x00000001;
    private const uint CcFullOpen = 0x00000002;
    private const uint CcAnyColor = 0x00000100;

    [LibraryImport("comdlg32.dll", EntryPoint = "ChooseColorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ChooseColor(CHOOSECOLOR* lpcc);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CHOOSECOLOR
    {
        public uint lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public uint rgbResult;
        public uint* lpCustColors;
        public uint Flags;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public char* lpTemplateName;
    }

    public static unsafe bool TryPickColor(
        Window? owner,
        Color initialColor,
        int[]? customColorsRgbBgr,
        out Color selectedColor)
    {
        uint* custColors = stackalloc uint[16];
        for (int i = 0; i < 16; i++)
        {
            custColors[i] = customColorsRgbBgr is not null && i < customColorsRgbBgr.Length
                ? unchecked((uint)customColorsRgbBgr[i]) & 0x00FFFFFFu
                : 0x00FFFFFFu;
        }

        var cc = new CHOOSECOLOR
        {
            lStructSize = (uint)sizeof(CHOOSECOLOR),
            hwndOwner = owner is not null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero,
            rgbResult = (uint)(initialColor.R | (initialColor.G << 8) | (initialColor.B << 16)),
            lpCustColors = custColors,
            Flags = CcRgbInit | CcFullOpen | CcAnyColor
        };

        bool accepted = ChooseColor(&cc);
        if (customColorsRgbBgr is not null)
        {
            int copyCount = Math.Min(16, customColorsRgbBgr.Length);
            for (int i = 0; i < copyCount; i++)
                customColorsRgbBgr[i] = unchecked((int)(custColors[i] & 0x00FFFFFFu));
        }

        if (!accepted)
        {
            selectedColor = default;
            return false;
        }

        selectedColor = Color.FromRgb(
            (byte)(cc.rgbResult & 0xFF),
            (byte)((cc.rgbResult >> 8) & 0xFF),
            (byte)((cc.rgbResult >> 16) & 0xFF));
        return true;
    }
}
