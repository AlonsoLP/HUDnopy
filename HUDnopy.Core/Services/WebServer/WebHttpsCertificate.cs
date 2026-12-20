// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebHttpsCertificate.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Self-signed HTTPS certificate generator and DPAPI-protected store for the Web HUD.
// -----------------------------------------------------------------------------

using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;

namespace HUDnopy.Services;

/// <summary>
/// Self-signed HTTPS certificate generator and DPAPI-protected store for the Web HUD.
/// </summary>
internal static class WebHttpsCertificate
{
    private const long MaxCertFileBytes = 256L * 1024;
    private sealed record StoredCertificate(string Pfx, string[] Addresses);
    private static readonly Lock CertCacheLock = new();
    private static (X509Certificate2 Cert, string[] Addresses)? _inMemoryCachedCert;
    private static readonly List<X509Certificate2> RetiredCerts = new();
    private static string? _resolvedCertificatePath;
    private static int _activeServerLeaseCount;

    private static void CacheCertificateLocked(X509Certificate2 cert, string[] addresses)
    {
        if (_inMemoryCachedCert is { } prev && !ReferenceEquals(prev.Cert, cert))
            RetiredCerts.Add(prev.Cert);
        _inMemoryCachedCert = (cert, addresses);
    }

    private static void DisposeCachedCertificateLocked()
    {
        if (_inMemoryCachedCert is { } cached)
        {
            try { cached.Cert.Dispose(); } catch { }
            _inMemoryCachedCert = null;
        }
        foreach (var retired in RetiredCerts)
        {
            try { retired.Dispose(); } catch { }
        }
        RetiredCerts.Clear();
    }

    internal static void AcquireServerLease()
    {
        lock (CertCacheLock)
            _activeServerLeaseCount++;
    }

    internal static void ReleaseServerLease()
    {
        lock (CertCacheLock)
        {
            if (_activeServerLeaseCount > 0)
                _activeServerLeaseCount--;
            if (_activeServerLeaseCount == 0)
                DisposeCachedCertificateLocked();
        }
    }

    internal static void DisposeCachedCertificateIfIdle()
    {
        lock (CertCacheLock)
        {
            if (_activeServerLeaseCount == 0)
                DisposeCachedCertificateLocked();
        }
    }

    internal static void DisposeCachedCertificate()
    {
        lock (CertCacheLock)
            DisposeCachedCertificateLocked();
    }

    private static void DisposeCertificates(X509Certificate2Collection? collection)
    {
        if (collection is null)
            return;
        foreach (var cert in collection)
        {
            try { cert.Dispose(); } catch { }
        }
    }

    private static string ResolveCertificatePath(bool forWrite = false)
    {
        if (!forWrite && _resolvedCertificatePath is { } cached)
            return cached;

        string basePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web-certificate.dat");
        bool baseWritable = ConfigService.IsDirectoryWritable(AppDomain.CurrentDomain.BaseDirectory);
        if ((!forWrite && File.Exists(basePath)) || baseWritable)
        {
            _resolvedCertificatePath = basePath;
            return basePath;
        }

        string localDir = HttpClientHeaderDefaults.GetLocalDataPath();
        Directory.CreateDirectory(localDir);
        string resolved = Path.Combine(localDir, "web-certificate.dat");
        _resolvedCertificatePath = resolved;
        return resolved;
    }

    internal static string GetResolvedCertificatePathForTest()
    {
        lock (CertCacheLock)
            return ResolveCertificatePath();
    }

    internal static void ClearResolvedPathCacheForTest()
    {
        lock (CertCacheLock)
            _resolvedCertificatePath = null;
    }

    internal static bool HasSavedCertificate()
    {
        lock (CertCacheLock)
        {
            if (_inMemoryCachedCert is not null)
                return true;
            return File.Exists(ResolveCertificatePath());
        }
    }

    /// <summary>
    /// Attempts to load an existing valid certificate from cache or disk without deleting,
    /// regenerating, or mutating <c>web-certificate.dat</c>.
    /// </summary>
    public static X509Certificate2? TryLoadExistingWithoutRegenerating()
    {
        lock (CertCacheLock)
        {
            if (_inMemoryCachedCert is { } cached &&
                cached.Cert.HasPrivateKey &&
                cached.Cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                cached.Cert.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(7))
            {
                return X509CertificateLoader.LoadCertificate(cached.Cert.RawData);
            }

            string path = ResolveCertificatePath();
            if (!File.Exists(path))
                return null;

            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxCertFileBytes)
                    return null;
                byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                try
                {
                    var stored = JsonSerializer.Deserialize<StoredCertificate>(plaintext);
                    if (stored is null || string.IsNullOrWhiteSpace(stored.Pfx))
                        return null;

                    byte[] pfx = Convert.FromBase64String(stored.Pfx);
                    try
                    {
                        using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
                        if (certificate.HasPrivateKey &&
                            certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                            certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(7))
                            return X509CertificateLoader.LoadCertificate(certificate.RawData);
                        return null;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(pfx);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public static X509Certificate2 LoadOrCreate(IEnumerable<IPAddress> addresses)
    {
        string[] required = addresses.Select(address => address.ToString()).Distinct(StringComparer.Ordinal).ToArray();
        lock (CertCacheLock)
        {
            if (_inMemoryCachedCert is { } cached &&
                cached.Cert.HasPrivateKey &&
                cached.Cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                cached.Cert.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(7) &&
                required.All(address => cached.Addresses.Contains(address, StringComparer.Ordinal)))
            {
                return cached.Cert;
            }

            string path = ResolveCertificatePath();
            if (File.Exists(path))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length <= 0 || info.Length > MaxCertFileBytes)
                        throw new InvalidDataException("Saved HTTPS certificate exceeds allowed size.");
                    byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                    try
                    {
                        var stored = JsonSerializer.Deserialize<StoredCertificate>(plaintext)
                            ?? throw new InvalidDataException("Saved HTTPS certificate is invalid.");
                        byte[] pfx = Convert.FromBase64String(stored.Pfx);
                        try
                        {
                            var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
                            if (certificate.HasPrivateKey &&
                                certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                                certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(7) &&
                                required.All(address => stored.Addresses.Contains(address, StringComparer.Ordinal)))
                            {
                                CacheCertificateLocked(certificate, stored.Addresses);
                                return certificate;
                            }
                            certificate.Dispose();
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(pfx);
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("WebHttpsCertificate", $"Saved HTTPS certificate is unreadable or corrupt; regenerating: {ex.Message}");
                    try { File.Delete(path); } catch { }
                }
            }

            string writePath = ResolveCertificatePath(forWrite: true);
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=HUDnopy", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
            foreach (var address in addresses.Distinct())
            {
                if (!IPAddress.IsLoopback(address))
                    names.AddIpAddress(address);
            }
            request.CertificateExtensions.Add(names.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
            byte[] exported = created.Export(X509ContentType.Pfx);
            try
            {
                byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(new StoredCertificate(Convert.ToBase64String(exported), required));
                try
                {
                    byte[] protectedBytes = ProtectedData.Protect(serialized, null, DataProtectionScope.CurrentUser);
                    string tempPath = $"{writePath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllBytes(tempPath, protectedBytes);
                        File.Move(tempPath, writePath, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                        throw;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(serialized);
                }
                var loadedCert = X509CertificateLoader.LoadPkcs12(exported, null, X509KeyStorageFlags.UserKeySet);
                CacheCertificateLocked(loadedCert, required);
                return loadedCert;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(exported);
            }
        }
    }

    public static bool IsTrustedInCurrentUserRoot(X509Certificate2? certificate)
    {
        if (certificate is null)
            return false;
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            var all = store.Certificates;
            var matches = all.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, validOnly: false);
            try
            {
                return matches.Count > 0;
            }
            finally
            {
                DisposeCertificates(matches);
                DisposeCertificates(all);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool TrustInCurrentUserRoot(X509Certificate2 certificate, out string message)
    {
        try
        {
            // Export public certificate ONLY (no private key) and install into CurrentUser\Root
            byte[] publicBytes = certificate.Export(X509ContentType.Cert);
            using var publicCert = X509CertificateLoader.LoadCertificate(publicBytes);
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
                DisposeCertificates(matches);
                DisposeCertificates(all);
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
            message = $"Could not trust certificate: {ex.Message}";
            return false;
        }
    }

    public static bool UntrustFromCurrentUserRoot(X509Certificate2 certificate, out string message)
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
                    bool thumbMatch = string.Equals(match.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase);
                    bool legacyHudnopyLeaf = string.Equals(match.Subject, "CN=HUDnopy", StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(match.Issuer, "CN=HUDnopy", StringComparison.OrdinalIgnoreCase) &&
                                             match.Extensions.OfType<X509BasicConstraintsExtension>().Any(static bc => !bc.CertificateAuthority);
                    if (thumbMatch || legacyHudnopyLeaf)
                        store.Remove(match);
                }
            }
            finally
            {
                DisposeCertificates(all);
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
            message = $"Could not remove certificate: {ex.Message}";
            return false;
        }
    }
}
