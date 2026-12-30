// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/PlatformServices.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Thread-safe static registry for cross-platform OS service adapters
//              with safe standalone defaults for Windows and non-Windows hosts.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Services;
using NAudio.Wave;

namespace HUDnopy.Abstractions;

/// <summary>
/// Holds active OS-specific implementations of Core platform boundaries.
/// Platform bootstrap projects (<c>HUDnopy.Platform.Windows</c>, <c>HUDnopy.Platform.Linux</c>)
/// register concrete providers at startup; safe defaults allow standalone Core usage and tests.
/// </summary>
public static class PlatformServices
{
    private static ISecretProtector _secretProtector = new DefaultSecretProtector();
    private static IInputInjector _inputInjector = new DefaultInputInjector();
    private static ICertificateTrustStore _certificateTrustStore = new DefaultCertificateTrustStore();
    private static IElitePathResolver _elitePathResolver = new DefaultElitePathResolver();
    private static IAudioOutputBackend _audioOutput = new DefaultAudioOutputBackend();

    /// <summary>Gets or sets the active secret encryption adapter.</summary>
    public static ISecretProtector SecretProtector
    {
        get => Volatile.Read(ref _secretProtector);
        set => Volatile.Write(ref _secretProtector, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the active game input injection adapter.</summary>
    public static IInputInjector InputInjector
    {
        get => Volatile.Read(ref _inputInjector);
        set => Volatile.Write(ref _inputInjector, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the active local HTTPS root certificate trust store adapter.</summary>
    public static ICertificateTrustStore CertificateTrustStore
    {
        get => Volatile.Read(ref _certificateTrustStore);
        set => Volatile.Write(ref _certificateTrustStore, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the active Elite Dangerous default directory resolver.</summary>
    public static IElitePathResolver ElitePathResolver
    {
        get => Volatile.Read(ref _elitePathResolver);
        set => Volatile.Write(ref _elitePathResolver, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the active local audio output and radio stream decoder backend.</summary>
    public static IAudioOutputBackend AudioOutput
    {
        get => Volatile.Read(ref _audioOutput);
        set => Volatile.Write(ref _audioOutput, value ?? throw new ArgumentNullException(nameof(value)));
    }

    private sealed class DefaultSecretProtector : ISecretProtector
    {
        private const string DpapiPrefix = "dpapi:";

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            if (OperatingSystem.IsWindows())
            {
                byte[] buffer = plaintext.ToArray();
                try
                {
                    return ProtectedData.Protect(buffer, optionalEntropy: null, DataProtectionScope.CurrentUser);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(buffer);
                }
            }

            throw new PlatformNotSupportedException("No ISecretProtector is registered for this operating system.");
        }

        public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
        {
            if (OperatingSystem.IsWindows())
            {
                byte[] buffer = ciphertext.ToArray();
                try
                {
                    return ProtectedData.Unprotect(buffer, optionalEntropy: null, DataProtectionScope.CurrentUser);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(buffer);
                }
            }

            throw new PlatformNotSupportedException("No ISecretProtector is registered for this operating system.");
        }

        public string ProtectString(string plaintext)
        {
            if (string.IsNullOrEmpty(plaintext))
                return "";

            byte[] plain = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                byte[] encrypted = Protect(plain);
                return DpapiPrefix + Convert.ToBase64String(encrypted);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        public bool TryUnprotectString(string protectedValue, out string plaintext)
        {
            plaintext = "";
            if (string.IsNullOrEmpty(protectedValue) || !protectedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                return false;

            try
            {
                byte[] encrypted = Convert.FromBase64String(protectedValue[DpapiPrefix.Length..]);
                byte[] plain = Unprotect(encrypted);
                try
                {
                    plaintext = Encoding.UTF8.GetString(plain);
                    return true;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            catch
            {
                return false;
            }
        }
    }

    private sealed class DefaultInputInjector : IInputInjector
    {
        public bool IsSupported => false;
        public bool IsGameWindowAvailable() => false;
        public Task<bool> SendKeyComboAsync(string keySpec, int holdMs, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> SendUnicodeTextAsync(string text, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class DefaultCertificateTrustStore : ICertificateTrustStore
    {
        public bool IsSupported => OperatingSystem.IsWindows();

        public bool IsRootTrusted(string thumbprint)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(thumbprint))
                return false;

            try
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadOnly);
                var all = store.Certificates;
                var matches = all.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
                try
                {
                    return matches.Count > 0;
                }
                finally
                {
                    DisposeAll(matches);
                    DisposeAll(all);
                }
            }
            catch
            {
                return false;
            }
        }

        public bool TryInstallRootCertificate(byte[] derCertBytes, out string message)
        {
            if (!OperatingSystem.IsWindows())
            {
                message = "Automatic root certificate installation is only supported when a platform trust store is registered.";
                return false;
            }

            try
            {
                using var publicCert = X509CertificateLoader.LoadCertificate(derCertBytes);
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                var all = store.Certificates;
                var matches = all.Find(X509FindType.FindByThumbprint, publicCert.Thumbprint, validOnly: false);
                try
                {
                    if (matches.Count == 0)
                        store.Add(publicCert);
                }
                finally
                {
                    DisposeAll(matches);
                    DisposeAll(all);
                }
                message = "HTTPS certificate trusted in Windows (restart browser/PWA once to clear cached warning).";
                return true;
            }
            catch (CryptographicException)
            {
                message = "Certificate trust cancelled by user.";
                return false;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("WebHttpsCertificate", $"Failed to trust cert: {ex.Message}");
                message = $"Could not trust certificate: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
                return false;
            }
        }

        public bool TryRemoveRootCertificate(string thumbprint, out string message)
        {
            if (!OperatingSystem.IsWindows())
            {
                message = "Automatic root certificate removal is only supported when a platform trust store is registered.";
                return false;
            }

            try
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                var all = store.Certificates;
                try
                {
                    foreach (var match in all)
                    {
                        bool thumbMatch = !string.IsNullOrWhiteSpace(thumbprint) &&
                                          string.Equals(match.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase);
                        bool legacyHudnopyLeaf = string.Equals(match.Subject, "CN=HUDnopy", StringComparison.OrdinalIgnoreCase) &&
                                                 string.Equals(match.Issuer, "CN=HUDnopy", StringComparison.OrdinalIgnoreCase) &&
                                                 match.Extensions.OfType<X509BasicConstraintsExtension>().Any(static bc => !bc.CertificateAuthority);
                        if (thumbMatch || legacyHudnopyLeaf)
                            store.Remove(match);
                    }
                }
                finally
                {
                    DisposeAll(all);
                }
                message = "HTTPS certificate removed from Windows CurrentUser Root store.";
                return true;
            }
            catch (CryptographicException)
            {
                message = "Certificate removal cancelled by user.";
                return false;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("WebHttpsCertificate", $"Failed to remove cert: {ex.Message}");
                message = $"Could not remove certificate: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
                return false;
            }
        }

        private static void DisposeAll(X509Certificate2Collection collection)
        {
            foreach (var cert in collection)
                cert.Dispose();
        }
    }

    private sealed class DefaultElitePathResolver : IElitePathResolver
    {
        public bool IsSteamProtonEnvironment => false;

        public string GetDefaultJournalPath()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(userProfile, "Saved Games", "Frontier Developments", "Elite Dangerous");
        }

        public string GetDefaultBindingsPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "Frontier Developments", "Elite Dangerous", "Options", "Bindings");
        }

        public string GetDefaultScreenshotsPath()
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            return Path.Combine(pictures, "Frontier Developments", "Elite Dangerous");
        }
    }

    private sealed class DefaultAudioOutputBackend : IAudioOutputBackend
    {
        public bool IsSupported => OperatingSystem.IsWindows();
        public bool IsStreamDecoderSupported => OperatingSystem.IsWindows();

        public IReadOnlyList<AudioDeviceOption> GetOutputDevices(string defaultLabel = "System Default") =>
            AudioPlaybackHelper.GetWindowsOutputDevices(defaultLabel);

        public IWavePlayer CreateAndInitOutputPlayer(
            ISampleProvider source,
            int latencyMs = 80,
            string? deviceId = null,
            bool allowDefaultFallback = true) =>
            AudioPlaybackHelper.CreateWindowsOutputPlayer(source, latencyMs, deviceId, allowDefaultFallback);

        public WaveStream CreateRadioStreamReader(
            string resolvedStreamUrl,
            Stream? validatedHttpStream = null,
            IDisposable? ownedHttpResource = null)
        {
            if (OperatingSystem.IsWindows())
            {
                try { validatedHttpStream?.Dispose(); } catch { }
                try { ownedHttpResource?.Dispose(); } catch { }
                return new MediaFoundationReader(resolvedStreamUrl);
            }

            try { validatedHttpStream?.Dispose(); } catch { }
            try { ownedHttpResource?.Dispose(); } catch { }
            throw new PlatformNotSupportedException(
                "Radio stream decoding requires a platform audio decoder backend (e.g. MediaFoundation on Windows or ffmpeg on Linux).");
        }
    }
}
