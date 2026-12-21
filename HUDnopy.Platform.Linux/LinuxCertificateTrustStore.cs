// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxCertificateTrustStore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Linux user-level NSS trust store adapter (certutil) for HTTPS Web MFD.
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Manages HUDnopy's local HTTPS certificate inside the user's NSS database
/// (<c>$HOME/.pki/nssdb</c>) via <c>certutil</c> without requiring root privileges.
/// </summary>
public sealed class LinuxCertificateTrustStore : ICertificateTrustStore
{
    private const string CertNickname = "HUDnopy Local HTTPS";
    private const int CertUtilTimeoutMs = 10_000;
    private static readonly string? CachedCertUtilPath = ResolveCertUtilPath();

    private readonly string _nssDbPath;

    /// <summary>Creates an NSS trust store adapter using <c>$HOME/.pki/nssdb</c> or an explicit override path.</summary>
    public LinuxCertificateTrustStore(string? nssDbPath = null)
    {
        if (!string.IsNullOrWhiteSpace(nssDbPath))
        {
            _nssDbPath = Path.GetFullPath(nssDbPath.Trim());
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _nssDbPath = Path.Combine(home, ".pki", "nssdb");
        }
    }

    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsLinux() && CachedCertUtilPath is not null;

    /// <inheritdoc />
    public bool IsRootTrusted(string thumbprint)
    {
        if (!IsSupported || string.IsNullOrWhiteSpace(thumbprint) || !Directory.Exists(_nssDbPath))
            return false;

        string cert9Path = Path.Combine(_nssDbPath, "cert9.db");
        if (!File.Exists(cert9Path))
            return false;

        byte[]? derBytes = RunCertUtilForBytes("-L", "-d", $"sql:{_nssDbPath}", "-n", CertNickname, "-r");
        if (derBytes is null || derBytes.Length == 0)
            return false;

        string actualThumbprint = Convert.ToHexString(SHA1.HashData(derBytes));
        string expectedThumbprint = thumbprint.Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        return string.Equals(actualThumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public bool TryInstallRootCertificate(byte[] derCertBytes, out string message)
    {
        if (!IsSupported)
        {
            message = "Install 'libnss3-tools' (certutil) to auto-trust the HUDnopy HTTPS certificate in Linux browsers.";
            return false;
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"hudnopy-cert-{Guid.NewGuid():N}.cer");
        try
        {
            Directory.CreateDirectory(_nssDbPath);
            string cert9Path = Path.Combine(_nssDbPath, "cert9.db");
            if (!File.Exists(cert9Path))
            {
                if (!RunCertUtil("-N", "-d", $"sql:{_nssDbPath}", "--empty-password"))
                {
                    message = "Failed to initialize NSS certificate database in ~/.pki/nssdb.";
                    return false;
                }
            }

            string trustFlag = "P,,";
            using (var cert = X509CertificateLoader.LoadCertificate(derCertBytes))
            {
                if (cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(static bc => bc.CertificateAuthority))
                    trustFlag = "C,,";
            }

            File.WriteAllBytes(tempFile, derCertBytes);
            // Remove any stale certificate under the same nickname before installing the new one.
            RunCertUtil("-D", "-d", $"sql:{_nssDbPath}", "-n", CertNickname);
            bool ok = RunCertUtil("-A", "-d", $"sql:{_nssDbPath}", "-n", CertNickname, "-t", trustFlag, "-i", tempFile);
            message = ok
                ? "HTTPS certificate trusted in ~/.pki/nssdb (restart browser once)."
                : "Failed to import HTTPS certificate into ~/.pki/nssdb.";
            return ok;
        }
        catch (Exception ex)
        {
            message = $"Could not trust certificate: {ex.Message}";
            return false;
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    /// <inheritdoc />
    public bool TryRemoveRootCertificate(string thumbprint, out string message)
    {
        if (!IsSupported || !Directory.Exists(_nssDbPath))
        {
            message = "certutil or ~/.pki/nssdb is not available on this system.";
            return false;
        }

        bool ok = RunCertUtil("-D", "-d", $"sql:{_nssDbPath}", "-n", CertNickname);
        message = ok
            ? "HTTPS certificate removed from ~/.pki/nssdb."
            : "HTTPS certificate was not present in ~/.pki/nssdb.";
        return ok;
    }

    private static string? ResolveCertUtilPath()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, "certutil");
            if (!File.Exists(candidate))
                continue;
            try
            {
                var mode = File.GetUnixFileMode(candidate);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return candidate;
            }
            catch
            {
                // Ignore unreadable directories/entries in PATH.
            }
        }
        return null;
    }

    private static bool RunCertUtil(params string[] args) =>
        RunCertUtilForBytes(args) is not null;

    private static byte[]? RunCertUtilForBytes(params string[] args)
    {
        string? exe = CachedCertUtilPath;
        if (exe is null)
            return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            try { proc.StandardInput.Close(); } catch { }

            using var stdoutMs = new MemoryStream();
            Task stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
            Task stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(CertUtilTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2));
            return proc.ExitCode == 0 ? stdoutMs.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }
}
