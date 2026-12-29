// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebHttpsCertificate.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Self-signed ECDSA P-256 HTTPS certificate generator and protected store for the Web HUD.
// -----------------------------------------------------------------------------

using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HUDnopy.Abstractions;
using System.Threading;

namespace HUDnopy.Services;

/// <summary>
/// Self-signed ECDSA P-256 HTTPS certificate generator and protected store for the Web HUD.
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

    internal static string ResolveCertificatePathForDirectory(string baseDir, bool forWrite = false)
    {
        if (!ConfigService.IsManagedInstallDirectory(baseDir))
        {
            string basePath = Path.Combine(baseDir, "web-certificate.dat");
            bool baseWritable = ConfigService.IsDirectoryWritable(baseDir);
            if ((!forWrite && File.Exists(basePath)) || baseWritable)
                return basePath;
        }

        string localDir = HttpClientHeaderDefaults.GetLocalDataPath();
        if (JournalEventHelpers.HasReparsePointInPath(localDir))
        {
            if (forWrite)
                throw new IOException($"Refusing to use reparse-point certificate directory '{localDir}'.");
            return Path.Combine(localDir, "web-certificate.dat");
        }
        Directory.CreateDirectory(localDir);
        return Path.Combine(localDir, "web-certificate.dat");
    }

    private static string ResolveCertificatePath(bool forWrite = false)
    {
        if (!forWrite && _resolvedCertificatePath is { } cached)
            return cached;

        string resolved = ResolveCertificatePathForDirectory(AppDomain.CurrentDomain.BaseDirectory, forWrite);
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
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;

            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxCertFileBytes)
                    return null;
                byte[] plaintext = PlatformServices.SecretProtector.Unprotect(File.ReadAllBytes(path));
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
                if (JournalEventHelpers.HasReparsePointInPath(path))
                    throw new IOException($"Refusing to load or overwrite reparse-point certificate file '{path}'.");
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length <= 0 || info.Length > MaxCertFileBytes)
                        throw new InvalidDataException("Saved HTTPS certificate exceeds allowed size.");
                    byte[] plaintext = PlatformServices.SecretProtector.Unprotect(File.ReadAllBytes(path));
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
                    try
                    {
                        if (!JournalEventHelpers.HasReparsePointInPath(path))
                            File.Delete(path);
                    }
                    catch { }
                }
            }

            string writePath = ResolveCertificatePath(forWrite: true);
            string? writeDir = Path.GetDirectoryName(writePath);
            if ((!string.IsNullOrEmpty(writeDir) && JournalEventHelpers.HasReparsePointInPath(writeDir)) ||
                JournalEventHelpers.HasReparsePointInPath(writePath))
            {
                throw new IOException($"Refusing to write HTTPS certificate to reparse-point path '{writePath}'.");
            }
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=HUDnopy", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature,
                true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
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
                    byte[] protectedBytes = PlatformServices.SecretProtector.Protect(serialized);
                    string tempPath = $"{writePath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        var options = new FileStreamOptions
                        {
                            Mode = FileMode.CreateNew,
                            Access = FileAccess.Write,
                            Share = FileShare.None
                        };
                        if (!OperatingSystem.IsWindows())
                            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                        using (var fs = new FileStream(tempPath, options))
                        {
                            fs.Write(protectedBytes);
                            fs.Flush(flushToDisk: true);
                        }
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
        return PlatformServices.CertificateTrustStore.IsRootTrusted(certificate.Thumbprint);
    }

    public static bool TrustInCurrentUserRoot(X509Certificate2 certificate, out string message)
    {
        // Export public certificate ONLY (no private key) and install via active platform trust store
        byte[] publicBytes = certificate.Export(X509ContentType.Cert);
        return PlatformServices.CertificateTrustStore.TryInstallRootCertificate(publicBytes, out message);
    }

    public static bool UntrustFromCurrentUserRoot(X509Certificate2 certificate, out string message)
    {
        return PlatformServices.CertificateTrustStore.TryRemoveRootCertificate(certificate.Thumbprint, out message);
    }
}
