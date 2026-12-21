// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/ISecretProtector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform secret encryption boundary (Windows DPAPI, Linux keyring/cipher).
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Abstractions;

/// <summary>
/// Platform boundary for encrypting and decrypting persisted secrets at rest (API keys, OAuth tokens, webhooks).
/// Implementations must fail closed rather than returning plaintext on encryption errors.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Encrypts raw bytes using the current OS user's credential store.</summary>
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    /// <summary>Decrypts raw bytes previously encrypted by <see cref="Protect"/>.</summary>
    byte[] Unprotect(ReadOnlySpan<byte> ciphertext);

    /// <summary>Encrypts a UTF-8 string into an encoded representation suitable for config storage.</summary>
    string ProtectString(string plaintext);

    /// <summary>Attempts to decrypt a string produced by <see cref="ProtectString"/>.</summary>
    bool TryUnprotectString(string protectedValue, out string plaintext);
}
