// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/WpfTrayIcon.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Lightweight native Win32 Shell_NotifyIconW system tray host with
//              themed WPF ContextMenu, Explorer restart recovery, and balloons.
// -----------------------------------------------------------------------------

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using HUDnopy.Services;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Balloon icon style displayed by <see cref="WpfTrayIcon.ShowBalloonTip"/>.
/// </summary>
internal enum TrayBalloonIcon : uint
{
    None = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

/// <summary>
/// Encapsulated Win32 <c>Shell_NotifyIconW</c> tray host paired with a themed WPF <see cref="ContextMenu"/>.
/// Uses its own hidden top-level <see cref="HwndSource"/> so tray registration works cleanly even before
/// the main window handle is shown and survives <c>explorer.exe</c> taskbar restarts.
/// </summary>
internal sealed partial class WpfTrayIcon : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const int WsExToolWindow = 0x00000080;
    private const int WmNull = 0x0000;
    private const int WmContextMenu = 0x007B;
    private const int WmTrayCallback = 0x8001; // WM_APP + 1
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const uint MsgfltAllow = 1;

    private const uint TrayIconId = 1;

    private readonly Icon _icon;
    private readonly HwndSource _hwndSource;
    private readonly IntPtr _windowHandle;
    private readonly int _taskbarCreatedMessage;
    private volatile string _toolTipText;
    private volatile bool _iconAdded;
    private int _disposed;

    public ContextMenu? ContextMenu { get; set; }

    public string ToolTipText
    {
        get => _toolTipText;
        set
        {
            string normalized = value ?? "";
            if (string.Equals(_toolTipText, normalized, StringComparison.Ordinal))
                return;
            _toolTipText = normalized;
            if (Volatile.Read(ref _disposed) != 0)
                return;
            var disp = _hwndSource.Dispatcher;
            if (!disp.CheckAccess())
            {
                if (!disp.HasShutdownFinished)
                    disp.BeginInvoke(() => { if (Volatile.Read(ref _disposed) == 0 && _iconAdded) ModifyToolTip(); });
                return;
            }
            if (_iconAdded)
                ModifyToolTip();
        }
    }

    public event EventHandler? DoubleClick;

    public WpfTrayIcon(Icon icon, string initialToolTip = "HUDnopy")
    {
        _icon = icon ?? throw new ArgumentNullException(nameof(icon));
        _toolTipText = initialToolTip ?? "HUDnopy";
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        var parameters = new HwndSourceParameters("HUDnopyTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = WsExToolWindow
        };
        _hwndSource = new HwndSource(parameters);
        _windowHandle = _hwndSource.Handle;
        _hwndSource.AddHook(WndProc);
        if (_taskbarCreatedMessage != 0 && _windowHandle != IntPtr.Zero)
            ChangeWindowMessageFilterEx(_windowHandle, unchecked((uint)_taskbarCreatedMessage), MsgfltAllow, IntPtr.Zero);

        AddTrayIcon();
    }

    public unsafe void ShowBalloonTip(string title, string message, TrayBalloonIcon icon = TrayBalloonIcon.Info)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_iconAdded)
            return;

        var disp = _hwndSource.Dispatcher;
        if (!disp.CheckAccess())
        {
            if (!disp.HasShutdownFinished)
                disp.BeginInvoke(() => ShowBalloonTip(title, message, icon));
            return;
        }

        NOTIFYICONDATAW nid = CreateBaseData(NifInfo);
        nid.dwInfoFlags = (uint)icon;
        nid.uTimeoutOrVersion = 4000;
        WriteFixedString(title, new Span<char>(nid.szInfoTitle, 64));
        WriteFixedString(message, new Span<char>(nid.szInfo, 256));
        ShellNotifyIcon(NimModify, &nid);
    }

    public unsafe void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var disp = _hwndSource.Dispatcher;
        if (!disp.CheckAccess() && !disp.HasShutdownStarted && !disp.HasShutdownFinished)
        {
            try
            {
                disp.Invoke(Dispose, DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromSeconds(2));
                if (Volatile.Read(ref _disposed) != 0)
                    return;
            }
            catch
            {
            }
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_windowHandle != IntPtr.Zero)
        {
            NOTIFYICONDATAW nid = CreateBaseData(0);
            ShellNotifyIcon(NimDelete, &nid);
        }
        _iconAdded = false;

        if (disp.CheckAccess())
        {
            if (ContextMenu is { IsOpen: true } menu)
                menu.IsOpen = false;
            ContextMenu = null;

            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
        else
        {
            ContextMenu = null;
        }

        _icon.Dispose();
    }

    private unsafe void AddTrayIcon(bool deleteFirst = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || _windowHandle == IntPtr.Zero)
            return;

        if (deleteFirst)
        {
            NOTIFYICONDATAW del = CreateBaseData(0);
            ShellNotifyIcon(NimDelete, &del);
        }

        NOTIFYICONDATAW nid = CreateBaseData(NifMessage | NifIcon | NifTip);
        nid.uCallbackMessage = WmTrayCallback;
        nid.hIcon = _icon.Handle;
        WriteFixedString(_toolTipText, new Span<char>(nid.szTip, 128));
        _iconAdded = ShellNotifyIcon(NimAdd, &nid) || ShellNotifyIcon(NimModify, &nid);
    }

    private unsafe void ModifyToolTip()
    {
        NOTIFYICONDATAW nid = CreateBaseData(NifTip);
        WriteFixedString(_toolTipText, new Span<char>(nid.szTip, 128));
        ShellNotifyIcon(NimModify, &nid);
    }

    private unsafe NOTIFYICONDATAW CreateBaseData(uint flags) => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _windowHandle,
        uID = TrayIconId,
        uFlags = flags
    };

    private static void WriteFixedString(string? source, Span<char> destination)
    {
        destination.Clear();
        if (string.IsNullOrEmpty(source) || destination.Length == 0)
            return;
        int copyLen = Math.Min(source.Length, destination.Length - 1);
        if (copyLen > 0 && char.IsHighSurrogate(source[copyLen - 1]))
            copyLen--;
        if (copyLen > 0)
            source.AsSpan(0, copyLen).CopyTo(destination);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return IntPtr.Zero;

        try
        {
            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                AddTrayIcon(deleteFirst: true);
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WmTrayCallback)
            {
                int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
                if (mouseMsg == WmLButtonDblClk)
                {
                    DoubleClick?.Invoke(this, EventArgs.Empty);
                    handled = true;
                }
                else if (mouseMsg is WmRButtonUp or WmContextMenu)
                {
                    ShowContextMenu();
                    handled = true;
                }
            }
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Error("WpfTrayIcon", "Tray WndProc error.", ex);
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (ContextMenu is not { } menu)
            return;

        if (menu.IsOpen)
            menu.IsOpen = false;

        SetForegroundWindow(_hwndSource.Handle);
        menu.PlacementTarget = null;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        if (System.Windows.PresentationSource.FromVisual(menu) is HwndSource popupSource && popupSource.Handle != IntPtr.Zero)
            SetForegroundWindow(popupSource.Handle);
        PostMessage(_hwndSource.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ShellNotifyIcon(uint dwMessage, NOTIFYICONDATAW* lpData);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr pChangeFilterStruct);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterWindowMessage(string lpString);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }
}
