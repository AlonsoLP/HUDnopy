// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Windows/WindowsDpapiSecretProtector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Windows CurrentUser DPAPI implementation of ISecretProtector.
// -----------------------------------------------------------------------------

using System;
using System.Security.Cryptography;
using System.Text;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Windows;

/// <summary>
/// Encrypts and decrypts HUDnopy secrets using Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>).
/// </summary>
public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    public const string Prefix = "dpapi:";

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext)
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

    /// <inheritdoc />
    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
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
}
