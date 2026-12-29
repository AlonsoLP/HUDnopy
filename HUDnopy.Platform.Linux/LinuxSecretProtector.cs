// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxSecretProtector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: AES-256-GCM secret protector backed by a 0600 per-user keystore file.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HUDnopy.Abstractions;
using HUDnopy.Services;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Cross-platform <see cref="ISecretProtector"/> implementation using AES-256-GCM with a
/// per-user 256-bit key stored under <c>$XDG_CONFIG_HOME/HUDnopy/.keystore.key</c> (<c>0600</c>).
/// Fails closed on encryption or decryption errors.
/// </summary>
public sealed class LinuxSecretProtector : ISecretProtector
{
    public const string Prefix = "enc:v1:";
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly string _keyFilePath;
    private readonly Lock _keyLock = new();

    /// <summary>Creates a protector using the default XDG keystore location or an explicit test override path.</summary>
    public LinuxSecretProtector(string? keyFilePath = null)
    {
        _keyFilePath = string.IsNullOrWhiteSpace(keyFilePath)
            ? ResolveDefaultKeyPath()
            : Path.GetFullPath(keyFilePath.Trim());
    }

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        byte[] key = LoadOrCreateKey();
        try
        {
            byte[] output = new byte[NonceBytes + TagBytes + plaintext.Length];
            Span<byte> nonce = output.AsSpan(0, NonceBytes);
            Span<byte> tag = output.AsSpan(NonceBytes, TagBytes);
            Span<byte> cipher = output.AsSpan(NonceBytes + TagBytes);
            RandomNumberGenerator.Fill(nonce);

            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plaintext, cipher, tag);
            return output;
        }
        catch (Exception ex) when (ex is not CryptographicException)
        {
            throw new CryptographicException("AES-256-GCM secret encryption failed.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < NonceBytes + TagBytes)
            throw new CryptographicException("Encrypted payload is truncated or invalid.");

        byte[] key = LoadExistingKey();
        try
        {
            ReadOnlySpan<byte> nonce = ciphertext[..NonceBytes];
            ReadOnlySpan<byte> tag = ciphertext.Slice(NonceBytes, TagBytes);
            ReadOnlySpan<byte> cipher = ciphertext[(NonceBytes + TagBytes)..];
            byte[] plaintext = new byte[cipher.Length];

            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plaintext);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    public string ProtectString(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return "";

        byte[] plain = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            byte[] encrypted = Protect(plain);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <inheritdoc />
    public bool TryUnprotectString(string protectedValue, out string plaintext)
    {
        plaintext = "";
        if (string.IsNullOrEmpty(protectedValue) || !protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        try
        {
            byte[] encrypted = Convert.FromBase64String(protectedValue[Prefix.Length..]);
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

    private static bool HasReparsePointInPath(string path)
    {
        string? ancestor = Path.GetFullPath(path);
        for (int depth = 0; depth < 128 && !string.IsNullOrEmpty(ancestor); depth++)
        {
            if (JournalEventHelpers.IsReparsePointPath(ancestor))
                return true;
            string? next = Path.GetDirectoryName(ancestor);
            if (string.Equals(next, ancestor, StringComparison.Ordinal))
                break;
            ancestor = next;
        }
        return false;
    }

    private byte[] LoadOrCreateKey()
    {
        lock (_keyLock)
        {
            if (HasReparsePointInPath(_keyFilePath) || HasReparsePointInPath(_keyFilePath + ".lock"))
                throw new CryptographicException("Linux keystore path cannot traverse a symbolic link or reparse point.");

            if (File.Exists(_keyFilePath))
                return ReadValidatedKeyFile();

            string? dir = Path.GetDirectoryName(_keyFilePath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            {
                if (!OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(
                        dir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                else
                {
                    Directory.CreateDirectory(dir);
                }
            }

            using var lockStream = OpenInterProcessLock(_keyFilePath + ".lock");
            if (File.Exists(_keyFilePath))
                return ReadValidatedKeyFile();

            byte[] key = new byte[KeyBytes];
            RandomNumberGenerator.Fill(key);

            string tempPath = $"{_keyFilePath}.{Guid.NewGuid():N}.tmp";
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
                    fs.Write(key);
                    fs.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(tempPath, _keyFilePath, overwrite: false);
                    return key;
                }
                catch (IOException) when (File.Exists(_keyFilePath))
                {
                    CryptographicOperations.ZeroMemory(key);
                    return ReadValidatedKeyFile();
                }
            }
            catch
            {
                CryptographicOperations.ZeroMemory(key);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
    }

    private byte[] ReadValidatedKeyFile()
    {
        if (HasReparsePointInPath(_keyFilePath))
            throw new CryptographicException("Linux keystore path cannot traverse a symbolic link or reparse point.");

        byte[] existing = File.ReadAllBytes(_keyFilePath);
        if (existing.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(existing);
            throw new CryptographicException($"Keystore file '{_keyFilePath}' has invalid length.");
        }
        return existing;
    }

    private static FileStream OpenInterProcessLock(string lockPath)
    {
        var opts = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        const int maxAttempts = 20;
        IOException? lastError = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return new FileStream(lockPath, opts);
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (attempt < maxAttempts - 1)
                    Thread.Sleep(15);
            }
        }

        throw lastError!;
    }

    private byte[] LoadExistingKey()
    {
        lock (_keyLock)
        {
            if (HasReparsePointInPath(_keyFilePath))
                throw new CryptographicException("Linux keystore path cannot traverse a symbolic link or reparse point.");

            if (!File.Exists(_keyFilePath))
                throw new CryptographicException("Linux keystore file does not exist.");

            return ReadValidatedKeyFile();
        }
    }

    private static string ResolveDefaultKeyPath()
    {
        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
            return Path.Combine(xdg.Trim(), "HUDnopy", ".keystore.key");

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "HUDnopy", ".keystore.key");
    }
}
