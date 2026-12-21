// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/ICertificateTrustStore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform local root certificate trust store boundary for HTTPS Web MFD / PWA.
// -----------------------------------------------------------------------------

namespace HUDnopy.Abstractions;

/// <summary>
/// Platform boundary for installing, verifying, and removing the self-signed Web MFD root certificate.
/// </summary>
public interface ICertificateTrustStore
{
    /// <summary>Gets whether automated root certificate trust management is supported on the current OS.</summary>
    bool IsSupported { get; }

    /// <summary>Checks whether a root certificate matching <paramref name="thumbprint"/> is currently trusted.</summary>
    bool IsRootTrusted(string thumbprint);

    /// <summary>Attempts to install a DER-encoded root CA certificate into the current user's trust store.</summary>
    bool TryInstallRootCertificate(byte[] derCertBytes, out string message);

    /// <summary>Attempts to remove a previously installed root CA certificate matching <paramref name="thumbprint"/>.</summary>
    bool TryRemoveRootCertificate(string thumbprint, out string message);
}
