// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxUinputDevice.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Direct Linux /dev/uinput virtual keyboard implementation via
//              source-generated [LibraryImport] calls to libc ioctl/write.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Minimal virtual keyboard sink used by <see cref="LinuxInputInjector"/> for direct evdev injection
/// (implemented by <see cref="LinuxUinputDevice"/> in production and fakes in unit tests).
/// </summary>
internal interface IUinputDevice : IDisposable
{
    /// <summary>Gets whether the underlying virtual device is currently open and writable.</summary>
    bool IsOpen { get; }

    /// <summary>Emits a single <c>EV_KEY</c> press (<c>1</c>) or release (<c>0</c>) event.</summary>
    bool EmitKey(int evdevCode, bool pressed);

    /// <summary>Emits an <c>EV_SYN / SYN_REPORT</c> frame separator.</summary>
    bool EmitSyn();
}

/// <summary>
/// Wraps a kernel-managed <c>/dev/uinput</c> virtual USB keyboard on 64-bit Linux (x86_64 / arm64).
/// Avoids spawning external <c>xdotool</c>/<c>ydotool</c> processes and works natively on Wayland,
/// X11, and SteamOS gamescope when the current user has write access to <c>/dev/uinput</c>.
/// </summary>
internal sealed partial class LinuxUinputDevice : IUinputDevice
{
    // Linux input-event-codes.h
    internal const ushort EvSyn = 0x00;
    internal const ushort EvKey = 0x01;
    internal const ushort SynReport = 0x00;

    // Linux input.h virtual USB ID (pid.codes open-source VID 0x1209, local virtual HID marker)
    internal const ushort BusUsb = 0x03;
    internal const ushort VendorId = 0x1209;
    internal const ushort ProductId = 0x4844;
    internal const ushort DeviceVersion = 1;

    internal const int UinputMaxNameSize = 80;
    internal const int MaxEvdevKeyCode = 767; // KEY_MAX

    // Linux asm-generic/ioctl.h + linux/uinput.h ('U' = 0x55)
    // Identical across 64-bit x86_64 and arm64 Linux ABIs.
    internal const nuint UiDevCreate = 0x00005501;  // _IO('U', 1)
    internal const nuint UiDevDestroy = 0x00005502; // _IO('U', 2)
    internal const nuint UiDevSetup = 0x405C5503;   // _IOW('U', 3, struct uinput_setup [92 bytes])
    internal const nuint UiSetEvBit = 0x40045564;   // _IOW('U', 100, int)
    internal const nuint UiSetKeyBit = 0x40045565;  // _IOW('U', 101, int)

    private const int Eintr = 4;

    private static readonly string[] CandidateDevicePaths = ["/dev/uinput", "/dev/input/uinput"];

    /// <summary>Matches Linux <c>struct input_id</c> (8 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct InputId
    {
        public ushort BusType;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    /// <summary>Matches Linux <c>struct uinput_setup</c> (92 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct UinputSetup
    {
        public InputId Id;
        public fixed byte Name[UinputMaxNameSize];
        public uint FfEffectsMax;
    }

    /// <summary>Matches 64-bit Linux <c>struct input_event</c> (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct InputEvent64
    {
        public long TvSec;
        public long TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    private readonly Lock _ioLock = new();
    private SafeFileHandle? _handle;
    private int _disposed;

    private LinuxUinputDevice(SafeFileHandle handle)
    {
        _handle = handle;
    }

    /// <inheritdoc />
    public bool IsOpen
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            lock (_ioLock)
                return _handle is { IsInvalid: false, IsClosed: false };
        }
    }

    private const int MaxEintrRetries = 16;

    private static bool IsSupportedLinuxArchitecture =>
        OperatingSystem.IsLinux() &&
        Environment.Is64BitProcess &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 or Architecture.RiscV64 or Architecture.LoongArch64;

    /// <summary>
    /// Probes <c>/dev/uinput</c> (then <c>/dev/input/uinput</c>) for write permission without issuing
    /// any <c>ioctl</c>, so no phantom virtual keyboard is created during backend detection.
    /// </summary>
    internal static string? FindWritableDevicePath()
    {
        if (!IsSupportedLinuxArchitecture)
            return null;

        foreach (string path in CandidateDevicePaths)
        {
            try
            {
                using SafeFileHandle probe = File.OpenHandle(
                    path,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.ReadWrite);
                if (!probe.IsInvalid)
                    return path;
            }
            catch
            {
                // Missing node or EACCES/ENOENT/ENODEV — try next candidate.
            }
        }

        return null;
    }

    /// <summary>Builds a NUL-terminated <see cref="UinputSetup"/> descriptor safely truncated to 79 UTF-8 bytes.</summary>
    internal static unsafe UinputSetup CreateSetupStruct(string? deviceName)
    {
        var setup = new UinputSetup
        {
            Id = new InputId
            {
                BusType = BusUsb,
                Vendor = VendorId,
                Product = ProductId,
                Version = DeviceVersion
            },
            FfEffectsMax = 0
        };

        string name = string.IsNullOrWhiteSpace(deviceName) ? "HUDnopy Virtual Keyboard" : deviceName.Trim();
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        int copyLen = Math.Min(utf8.Length, UinputMaxNameSize - 1);

        // Avoid splitting a multi-byte UTF-8 character at the truncation boundary:
        // in valid UTF-8, a prefix ends cleanly iff the first excluded byte is not a continuation byte (10xxxxxx).
        if (copyLen < utf8.Length)
        {
            while (copyLen > 0 && (utf8[copyLen] & 0xC0) == 0x80)
                copyLen--;
        }

        for (int i = 0; i < copyLen; i++)
            setup.Name[i] = utf8[i];
        setup.Name[copyLen] = 0;

        return setup;
    }

    /// <summary>Safe managed projection of <see cref="CreateSetupStruct"/> for unit testing without <c>/unsafe</c>.</summary>
    internal static unsafe (InputId Id, byte[] NameBytes) BuildSetupDescriptor(string? deviceName)
    {
        UinputSetup setup = CreateSetupStruct(deviceName);
        byte[] name = new byte[UinputMaxNameSize];
        for (int i = 0; i < UinputMaxNameSize; i++)
            name[i] = setup.Name[i];
        return (setup.Id, name);
    }

    /// <summary>Builds a zero-timestamped <see cref="InputEvent64"/> packet (kernel overwrites timestamps on injection).</summary>
    internal static InputEvent64 CreateInputEvent(ushort type, ushort code, int value) => new()
    {
        TvSec = 0,
        TvUsec = 0,
        Type = type,
        Code = code,
        Value = value
    };

    /// <summary>
    /// Opens <c>/dev/uinput</c>, declares <c>EV_SYN</c>/<c>EV_KEY</c> capabilities for
    /// <paramref name="supportedKeyCodes"/>, and registers the virtual keyboard via <c>UI_DEV_CREATE</c>.
    /// Returns <see langword="null"/> cleanly on unsupported platforms, missing permissions, or ioctl errors.
    /// </summary>
    public static unsafe LinuxUinputDevice? TryCreate(
        IEnumerable<int> supportedKeyCodes,
        string deviceName = "HUDnopy Virtual Keyboard")
    {
        if (!IsSupportedLinuxArchitecture || supportedKeyCodes is null)
            return null;

        SafeFileHandle? handle = null;
        bool created = false;
        try
        {
            foreach (string path in CandidateDevicePaths)
            {
                try
                {
                    handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    if (!handle.IsInvalid)
                        break;
                    handle.Dispose();
                    handle = null;
                }
                catch
                {
                    handle?.Dispose();
                    handle = null;
                }
            }

            if (handle is null || handle.IsInvalid)
                return null;

            SafeFileHandle activeHandle = handle;
            bool refAdded = false;
            try
            {
                activeHandle.DangerousAddRef(ref refAdded);
                int fd = activeHandle.DangerousGetHandle().ToInt32();

                if (IoctlUlongRetry(fd, UiSetEvBit, EvSyn) < 0 ||
                    IoctlUlongRetry(fd, UiSetEvBit, EvKey) < 0)
                {
                    return null;
                }

                var registered = new HashSet<int>();
                foreach (int code in supportedKeyCodes)
                {
                    if (code is <= 0 or > MaxEvdevKeyCode || !registered.Add(code))
                        continue;

                    if (IoctlUlongRetry(fd, UiSetKeyBit, (nuint)code) < 0)
                        return null;
                }

                if (registered.Count == 0)
                    return null;

                UinputSetup setup = CreateSetupStruct(deviceName);
                if (IoctlSetupRetry(fd, UiDevSetup, &setup) < 0)
                    return null;

                if (IoctlUlongRetry(fd, UiDevCreate, 0) < 0)
                    return null;

                created = true;
                var device = new LinuxUinputDevice(activeHandle);
                handle = null; // Ownership transferred to LinuxUinputDevice.
                return device;
            }
            finally
            {
                if (refAdded)
                    activeHandle.DangerousRelease();
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle is not null)
            {
                if (created)
                    TryDestroyHandle(handle);
                handle.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public bool EmitKey(int evdevCode, bool pressed)
    {
        if (evdevCode is <= 0 or > MaxEvdevKeyCode)
            return false;

        return WriteEvent(CreateInputEvent(EvKey, (ushort)evdevCode, pressed ? 1 : 0));
    }

    /// <inheritdoc />
    public bool EmitSyn() => WriteEvent(CreateInputEvent(EvSyn, SynReport, 0));

    private unsafe bool WriteEvent(InputEvent64 ev)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        lock (_ioLock)
        {
            SafeFileHandle? handle = _handle;
            if (handle is null || handle.IsInvalid || handle.IsClosed)
                return false;

            bool refAdded = false;
            try
            {
                handle.DangerousAddRef(ref refAdded);
                int fd = handle.DangerousGetHandle().ToInt32();
                byte* ptr = (byte*)&ev;
                nuint total = (nuint)sizeof(InputEvent64);
                nuint offset = 0;
                int eintrCount = 0;

                while (offset < total)
                {
                    nint written = WriteFd(fd, ptr + offset, total - offset);
                    if (written > 0)
                    {
                        offset += (nuint)written;
                        eintrCount = 0;
                        continue;
                    }

                    if (written < 0 && Marshal.GetLastPInvokeError() == Eintr && ++eintrCount < MaxEintrRetries)
                        continue;

                    // Fatal write error on virtual device — destroy/close cleanly so caller can react.
                    CloseHandleLocked(refAdded);
                    refAdded = false;
                    return false;
                }

                return true;
            }
            catch
            {
                CloseHandleLocked(refAdded);
                refAdded = false;
                return false;
            }
            finally
            {
                if (refAdded)
                    handle.DangerousRelease();
            }
        }
    }

    private void CloseHandleLocked(bool releaseRefFirst)
    {
        SafeFileHandle? handle = _handle;
        if (handle is null)
            return;

        if (releaseRefFirst)
            handle.DangerousRelease();

        _handle = null;
        TryDestroyHandle(handle);
        try { handle.Dispose(); } catch { }
    }

    private static void TryDestroyHandle(SafeFileHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
            return;

        bool refAdded = false;
        try
        {
            handle.DangerousAddRef(ref refAdded);
            int fd = handle.DangerousGetHandle().ToInt32();
            _ = IoctlUlongRetry(fd, UiDevDestroy, 0);
        }
        catch
        {
            // Best-effort teardown; closing the fd also causes the kernel to destroy the uinput device.
        }
        finally
        {
            if (refAdded)
                handle.DangerousRelease();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_ioLock)
        {
            CloseHandleLocked(releaseRefFirst: false);
        }
    }

    private static int IoctlUlongRetry(int fd, nuint request, nuint value)
    {
        for (int attempt = 0; attempt < MaxEintrRetries; attempt++)
        {
            int ret = IoctlUlong(fd, request, value);
            if (ret >= 0 || Marshal.GetLastPInvokeError() != Eintr)
                return ret;
        }
        return -1;
    }

    private static unsafe int IoctlSetupRetry(int fd, nuint request, UinputSetup* setup)
    {
        for (int attempt = 0; attempt < MaxEintrRetries; attempt++)
        {
            int ret = IoctlSetup(fd, request, setup);
            if (ret >= 0 || Marshal.GetLastPInvokeError() != Eintr)
                return ret;
        }
        return -1;
    }

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlUlong(int fd, nuint request, nuint value);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static unsafe partial int IoctlSetup(int fd, nuint request, UinputSetup* setup);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteFd(int fd, byte* buf, nuint count);
}
