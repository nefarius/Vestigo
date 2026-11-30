using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Vestigo.Configuration;

/// <summary>How Vestigo presents TLS on the listener.</summary>
public enum TlsMode
{
    Off = 0,
    AutoSelfSigned = 1,
    Certificate = 2
}

/// <summary>
///     Optional HTTPS for the Vestigo listener. Default is off so existing HTTP clients keep working.
/// </summary>
public sealed class TlsOptions
{
    private static readonly Regex DnsName = new(
        @"^[A-Za-z0-9_]([A-Za-z0-9._-]{0,251}[A-Za-z0-9_])?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public TlsMode Mode { get; set; } = TlsMode.Off;

    /// <summary>Absolute path of a <c>.pfx</c>/<c>.p12</c> or PEM certificate used in <see cref="TlsMode.Certificate" />.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>Absolute path of a PEM private key when <see cref="CertificatePath" /> is a PEM certificate.</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>Inline PFX password. Mutually exclusive with <see cref="CertificatePasswordFile" />. Never logged.</summary>
    public string? CertificatePassword { get; set; }

    /// <summary>Absolute path of a file whose contents are the PFX password. Read once at startup.</summary>
    public string? CertificatePasswordFile { get; set; }

    /// <summary>Windows certificate-store thumbprint when loading from <c>My</c>. Mutually exclusive with <see cref="CertificatePath" />.</summary>
    public string? StoreThumbprint { get; set; }

    /// <summary>Windows store location used with <see cref="StoreThumbprint" />.</summary>
    public StoreLocation StoreLocation { get; set; } = StoreLocation.LocalMachine;

    /// <summary>Extra DNS names or IP addresses included on an <see cref="TlsMode.AutoSelfSigned" /> certificate.</summary>
    public List<string> AdditionalSubjectAlternativeNames { get; set; } = [];

    public bool IsEnabled => Mode is TlsMode.AutoSelfSigned or TlsMode.Certificate;

    internal string? ResolvedPassword { get; private set; }

    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new InvalidOperationException($"Vestigo:Tls:Mode '{Mode}' is not recognised.");
        }

        if (!Enum.IsDefined(StoreLocation))
        {
            throw new InvalidOperationException($"Vestigo:Tls:StoreLocation '{StoreLocation}' is not recognised.");
        }

        if (!string.IsNullOrWhiteSpace(CertificatePassword) && !string.IsNullOrWhiteSpace(CertificatePasswordFile))
        {
            throw new InvalidOperationException("Vestigo:Tls cannot set both CertificatePassword and CertificatePasswordFile.");
        }

        foreach (string name in AdditionalSubjectAlternativeNames)
        {
            if (!IsValidSan(name))
            {
                throw new InvalidOperationException(
                    "Vestigo:Tls:AdditionalSubjectAlternativeNames entries must be DNS names or IP addresses without wildcards.");
            }
        }

        if (Mode == TlsMode.Off)
        {
            if (HasCertificateMaterial())
            {
                throw new InvalidOperationException(
                    "Vestigo:Tls:Mode is Off, so CertificatePath, PrivateKeyPath, CertificatePassword, CertificatePasswordFile, and StoreThumbprint must be empty.");
            }

            ResolvedPassword = null;
            return;
        }

        if (Mode == TlsMode.AutoSelfSigned)
        {
            if (HasCertificateMaterial())
            {
                throw new InvalidOperationException(
                    "Vestigo:Tls:Mode AutoSelfSigned generates a certificate; leave CertificatePath, PrivateKeyPath, CertificatePassword, CertificatePasswordFile, and StoreThumbprint empty.");
            }

            ResolvedPassword = null;
            return;
        }

        RequireAbsolute("CertificatePath", CertificatePath);
        RequireAbsolute("PrivateKeyPath", PrivateKeyPath);
        RequireAbsolute("CertificatePasswordFile", CertificatePasswordFile);

        bool hasPath = !string.IsNullOrWhiteSpace(CertificatePath);
        bool hasStore = !string.IsNullOrWhiteSpace(StoreThumbprint);
        if (hasPath == hasStore)
        {
            throw new InvalidOperationException(
                "Vestigo:Tls:Mode Certificate requires either CertificatePath or StoreThumbprint, not both.");
        }

        if (hasStore)
        {
            if (!string.IsNullOrWhiteSpace(PrivateKeyPath) ||
                !string.IsNullOrWhiteSpace(CertificatePassword) ||
                !string.IsNullOrWhiteSpace(CertificatePasswordFile))
            {
                throw new InvalidOperationException(
                    "Vestigo:Tls:StoreThumbprint cannot be combined with CertificatePath, PrivateKeyPath, or a certificate password.");
            }

            if (NormalizeThumbprint(StoreThumbprint) is null)
            {
                throw new InvalidOperationException("Vestigo:Tls:StoreThumbprint must be a hexadecimal SHA-1 thumbprint.");
            }
        }

        ResolvedPassword = ReadPassword();
    }

    internal static string? NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        string hex = thumbprint.Replace(" ", "", StringComparison.Ordinal)
            .Replace(":", "", StringComparison.Ordinal)
            .Trim();
        if (hex.Length is < 32 or > 64 || hex.Any(character => !Uri.IsHexDigit(character)))
        {
            return null;
        }

        return hex.ToUpperInvariant();
    }

    internal static bool IsValidSan(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string name = value.Trim();
        if (name.Length > 253 || name.Contains('*', StringComparison.Ordinal) || name.Contains(' ', StringComparison.Ordinal))
        {
            return false;
        }

        if (IPAddress.TryParse(name, out _))
        {
            return true;
        }

        return DnsName.IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);
    }

    private bool HasCertificateMaterial() =>
        !string.IsNullOrWhiteSpace(CertificatePath) ||
        !string.IsNullOrWhiteSpace(PrivateKeyPath) ||
        !string.IsNullOrWhiteSpace(CertificatePassword) ||
        !string.IsNullOrWhiteSpace(CertificatePasswordFile) ||
        !string.IsNullOrWhiteSpace(StoreThumbprint);

    private static void RequireAbsolute(string name, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException($"Vestigo:Tls:{name} must be an absolute path.");
        }
    }

    private string? ReadPassword()
    {
        if (!string.IsNullOrWhiteSpace(CertificatePassword))
        {
            return CertificatePassword;
        }

        if (string.IsNullOrWhiteSpace(CertificatePasswordFile))
        {
            return null;
        }

        try
        {
            string text = File.ReadAllText(CertificatePasswordFile).TrimEnd('\r', '\n');
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Vestigo:Tls:CertificatePasswordFile could not be read: {ex.GetType().Name}.");
        }
    }
}
