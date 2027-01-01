using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Vestigo.Configuration;

namespace Vestigo.Security;

/// <summary>Runtime TLS facts shown on /config and logged at startup. Public-key digests are not secrets.</summary>
public interface ITlsRuntimeInfo
{
    bool Enabled { get; }

    TlsMode Mode { get; }

    string? SpkiPin { get; }

    string? CertSha256 { get; }

    string? Subject { get; }

    DateTimeOffset? NotAfterUtc { get; }
}

public sealed record TlsRuntimeInfo(
    bool Enabled,
    TlsMode Mode,
    string? SpkiPin,
    string? CertSha256,
    string? Subject,
    DateTimeOffset? NotAfterUtc) : ITlsRuntimeInfo
{
    public static TlsRuntimeInfo Disabled { get; } = new(false, TlsMode.Off, null, null, null, null);

    public static TlsRuntimeInfo From(TlsMode mode, X509Certificate2 certificate) =>
        new(true, mode, TlsPin.SpkiSha256(certificate), TlsPin.CertificateSha256(certificate), certificate.Subject, certificate.NotAfter.ToUniversalTime());
}

public sealed record TlsCertificateLoad(X509Certificate2? Certificate, ITlsRuntimeInfo Info);

/// <summary>Loads or generates the Kestrel HTTPS certificate from <see cref="TlsOptions" />.</summary>
public static class TlsCertificateProvider
{
    internal const int ValidityDays = 397;
    internal const int RenewWhenDaysRemaining = 30;
    internal const string CertificateFileName = "server.pfx";
    internal const string FingerprintFileName = "fingerprint.txt";

    public static TlsCertificateLoad Load(VestigoOptions options)
    {
        TlsOptions tls = options.Tls;
        if (!tls.IsEnabled)
        {
            return new TlsCertificateLoad(null, TlsRuntimeInfo.Disabled);
        }

        X509Certificate2 certificate = tls.Mode == TlsMode.AutoSelfSigned
            ? LoadOrCreateAuto(options)
            : LoadConfigured(tls);
        return new TlsCertificateLoad(certificate, TlsRuntimeInfo.From(tls.Mode, certificate));
    }

    /// <summary>Reuses local TLS material or provisions the same persisted automatic certificate when local TLS is off.</summary>
    internal static TlsCertificateLoad LoadTunnel(VestigoOptions options, TlsCertificateLoad local)
    {
        if (options.Tunnel.Mode != TunnelMode.EndToEndTls)
            return new TlsCertificateLoad(null, TlsRuntimeInfo.Disabled);
        if (local.Certificate is not null)
            return local;

        X509Certificate2 certificate = LoadOrCreateAuto(options);
        return new TlsCertificateLoad(certificate, TlsRuntimeInfo.From(TlsMode.AutoSelfSigned, certificate));
    }

    private static X509Certificate2 LoadConfigured(TlsOptions tls)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(tls.StoreThumbprint))
            {
                return LoadFromStore(tls);
            }

            string path = tls.CertificatePath!;
            if (LooksLikePem(path, tls.PrivateKeyPath))
            {
                return ForKestrel(LoadPem(path, tls.PrivateKeyPath));
            }

            return ForKestrel(X509CertificateLoader.LoadPkcs12FromFile(
                path,
                tls.ResolvedPassword,
                KestrelStorageFlags));
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"Vestigo:Tls certificate could not be loaded: {ex.GetType().Name}.");
        }
    }

    private static X509Certificate2 LoadFromStore(TlsOptions tls)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Vestigo:Tls:StoreThumbprint is only supported on Windows.");
        }

        string thumbprint = TlsOptions.NormalizeThumbprint(tls.StoreThumbprint)!;
        using X509Store store = new(StoreName.My, tls.StoreLocation);
        store.Open(OpenFlags.ReadOnly);
        X509Certificate2Collection matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        X509Certificate2? chosen = matches.Cast<X509Certificate2>().FirstOrDefault(item => item.HasPrivateKey);
        if (chosen is null)
        {
            throw new InvalidOperationException("Vestigo:Tls:StoreThumbprint did not match a certificate with a private key.");
        }

        return chosen;
    }

    private static X509Certificate2 LoadPem(string certificatePath, string? keyPath)
    {
        X509Certificate2 loaded = string.IsNullOrWhiteSpace(keyPath)
            ? X509Certificate2.CreateFromPemFile(certificatePath)
            : X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
        if (!loaded.HasPrivateKey)
        {
            loaded.Dispose();
            throw new InvalidOperationException(
                "Vestigo:Tls:CertificatePath is PEM without a private key. Set Vestigo:Tls:PrivateKeyPath.");
        }

        return loaded;
    }

    private static bool LooksLikePem(string certificatePath, string? keyPath)
    {
        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            return true;
        }

        string extension = Path.GetExtension(certificatePath);
        if (extension.Equals(".pem", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".crt", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".cer", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using StreamReader reader = new(certificatePath);
            string? line = reader.ReadLine();
            return line is not null && line.StartsWith("-----BEGIN ", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Vestigo:Tls:CertificatePath could not be read: {ex.GetType().Name}.");
        }
    }

    /// <summary>
    ///     Schannel cannot complete a Kestrel handshake with <see cref="X509KeyStorageFlags.EphemeralKeySet" />.
    ///     Linux OpenSSL can, so ephemeral keys stay the default off Windows.
    /// </summary>
    private static X509KeyStorageFlags KestrelStorageFlags =>
        OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;

    private static X509Certificate2 ForKestrel(X509Certificate2 loaded)
    {
        byte[] pfx = loaded.Export(X509ContentType.Pfx);
        loaded.Dispose();
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, KestrelStorageFlags);
    }

    private static X509Certificate2 LoadOrCreateAuto(VestigoOptions options)
    {
        StateDirectories.EnsureSubdirectory(VestigoPaths.TlsDirectory);
        string pfxPath = Path.Combine(VestigoPaths.TlsDirectory, CertificateFileName);
        string fingerprintPath = Path.Combine(VestigoPaths.TlsDirectory, FingerprintFileName);
        IReadOnlyList<string> sans = SubjectAlternativeNames.Collect(options);
        if (File.Exists(pfxPath))
        {
            X509Certificate2 existing;
            try
            {
                existing = X509CertificateLoader.LoadPkcs12FromFile(
                    pfxPath,
                    password: null,
                    KestrelStorageFlags);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Vestigo:Tls AutoSelfSigned certificate could not be loaded: {ex.GetType().Name}.");
            }

            if (IsReusable(existing, sans))
            {
                WriteFingerprint(fingerprintPath, existing, sans);
                return existing;
            }

            X509Certificate2 renewed = Renew(existing, sans);
            existing.Dispose();
            Persist(pfxPath, fingerprintPath, renewed, sans);
            return renewed;
        }

        X509Certificate2 created = Create(sans, key: null);
        Persist(pfxPath, fingerprintPath, created, sans);
        return created;
    }

    internal static bool IsReusable(X509Certificate2 certificate, IReadOnlyList<string> sans)
    {
        DateTimeOffset notAfter = certificate.NotAfter.ToUniversalTime();
        if (notAfter <= DateTimeOffset.UtcNow.AddDays(RenewWhenDaysRemaining))
        {
            return false;
        }

        return SubjectAlternativeNames.Match(certificate, sans);
    }

    private static X509Certificate2 Renew(X509Certificate2 existing, IReadOnlyList<string> sans)
    {
        using ECDsa? ecdsa = existing.GetECDsaPrivateKey();
        if (ecdsa is null)
        {
            return Create(sans, key: null);
        }

        return Create(sans, ecdsa);
    }

    internal static X509Certificate2 Create(IReadOnlyList<string> sans, ECDsa? key)
    {
        ECDsa ecdsa = key ?? ECDsa.Create(ECCurve.NamedCurves.nistP256);
        bool ownsKey = key is null;
        try
        {
            CertificateRequest request = new("CN=Vestigo", ecdsa, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            OidCollection usages = new();
            usages.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(SubjectAlternativeNames.Build(sans));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            X509Certificate2 created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(ValidityDays));
            return ForKestrel(created);
        }
        finally
        {
            if (ownsKey)
            {
                ecdsa.Dispose();
            }
        }
    }

    private static void Persist(string pfxPath, string fingerprintPath, X509Certificate2 certificate, IReadOnlyList<string> sans)
    {
        byte[] pfx = certificate.Export(X509ContentType.Pfx);
        AtomicWrite(pfxPath, pfx);
        WriteFingerprint(fingerprintPath, certificate, sans);
    }

    private static void WriteFingerprint(string path, X509Certificate2 certificate, IReadOnlyList<string> sans)
    {
        StringBuilder builder = new();
        builder.Append("spki-sha256=").Append(TlsPin.SpkiSha256(certificate)).Append('\n');
        builder.Append("cert-sha256=").Append(TlsPin.CertificateSha256(certificate)).Append('\n');
        builder.Append("subject=").Append(certificate.Subject).Append('\n');
        builder.Append("not-after=").Append(certificate.NotAfter.ToUniversalTime().ToString("O")).Append('\n');
        builder.Append("sans=").Append(string.Join(',', sans)).Append('\n');
        AtomicWrite(path, Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static void AtomicWrite(string path, byte[] content)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        if (File.Exists(path))
        {
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        else
        {
            File.Move(temporary, path);
        }
    }
}

/// <summary>SPKI and certificate SHA-256 helpers shared with vestigo-connect pinning.</summary>
public static class TlsPin
{
    public static string SpkiSha256(X509Certificate2 certificate)
    {
        byte[] spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        return "sha256:" + Convert.ToBase64String(SHA256.HashData(spki));
    }

    public static string SpkiSha256(X509Certificate certificate)
    {
        using X509Certificate2 copy = new(certificate);
        return SpkiSha256(copy);
    }

    public static string CertificateSha256(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

    public static bool EqualsFixed(string expected, string actual)
    {
        byte[] left = Encoding.UTF8.GetBytes(expected.Trim());
        byte[] right = Encoding.UTF8.GetBytes(actual.Trim());
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}

internal static class SubjectAlternativeNames
{
    public static IReadOnlyList<string> Collect(VestigoOptions options)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            IPAddress.Loopback.ToString(),
            IPAddress.IPv6Loopback.ToString()
        };

        AddHost(names, Environment.MachineName);
        try
        {
            AddHost(names, Dns.GetHostName());
            AddHost(names, Dns.GetHostEntry(Dns.GetHostName()).HostName);
        }
        catch (SocketException)
        {
        }

        if (IPAddress.TryParse(options.ListenAddress, out IPAddress? listen) &&
            !listen.Equals(IPAddress.Any) &&
            !listen.Equals(IPAddress.IPv6Any) &&
            !listen.Equals(IPAddress.None))
        {
            names.Add(Format(listen));
        }

        foreach (string extra in options.Tls.AdditionalSubjectAlternativeNames)
        {
            if (TlsOptions.IsValidSan(extra))
            {
                names.Add(Normalize(extra.Trim()));
            }
        }

        return names.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static X509Extension Build(IReadOnlyList<string> sans)
    {
        SubjectAlternativeNameBuilder builder = new();
        foreach (string name in sans)
        {
            if (IPAddress.TryParse(name, out IPAddress? ip))
            {
                builder.AddIpAddress(ip);
            }
            else
            {
                builder.AddDnsName(name);
            }
        }

        return builder.Build();
    }

    public static bool Match(X509Certificate2 certificate, IReadOnlyList<string> expected)
    {
        HashSet<string> actual = new(StringComparer.OrdinalIgnoreCase);
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension is not X509SubjectAlternativeNameExtension san)
            {
                continue;
            }

            foreach (string dns in san.EnumerateDnsNames())
            {
                actual.Add(dns);
            }

            foreach (IPAddress ip in san.EnumerateIPAddresses())
            {
                actual.Add(Format(ip));
            }
        }

        if (actual.Count != expected.Count)
        {
            return false;
        }

        return expected.All(actual.Contains);
    }

    private static void AddHost(HashSet<string> names, string? host)
    {
        if (TlsOptions.IsValidSan(host))
        {
            names.Add(Normalize(host!.Trim()));
        }
    }

    private static string Normalize(string name) =>
        IPAddress.TryParse(name, out IPAddress? ip) ? Format(ip) : name;

    private static string Format(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
}
