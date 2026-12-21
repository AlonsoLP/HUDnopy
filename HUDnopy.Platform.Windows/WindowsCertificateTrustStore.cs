// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Windows/WindowsCertificateTrustStore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Windows CurrentUser Root X.509 certificate trust store adapter.
// -----------------------------------------------------------------------------

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HUDnopy.Abstractions;
using HUDnopy.Services;

namespace HUDnopy.Platform.Windows;

/// <summary>
/// Manages the HUDnopy local HTTPS root certificate in <c>CurrentUser\Root</c> on Windows.
/// </summary>
public sealed class WindowsCertificateTrustStore : ICertificateTrustStore
{
    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <inheritdoc />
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

    /// <inheritdoc />
    public bool TryInstallRootCertificate(byte[] derCertBytes, out string message)
    {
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
            AppDiagnosticsLogger.Warn("WindowsCertStore", $"Failed to trust cert: {ex.Message}");
            message = $"Could not trust certificate: {ex.Message}";
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryRemoveRootCertificate(string thumbprint, out string message)
    {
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
            AppDiagnosticsLogger.Warn("WindowsCertStore", $"Failed to remove cert: {ex.Message}");
            message = $"Could not remove certificate: {ex.Message}";
            return false;
        }
    }

    private static void DisposeAll(X509Certificate2Collection collection)
    {
        foreach (var cert in collection)
            cert.Dispose();
    }
}
