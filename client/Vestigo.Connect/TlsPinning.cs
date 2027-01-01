using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vestigo.Connect;

internal static class TlsPinning
{
    public static string SpkiSha256(X509Certificate certificate)
    {
        if (certificate is X509Certificate2 ready)
        {
            return Format(ready);
        }

        using X509Certificate2 copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return Format(copy);
    }

    private static string Format(X509Certificate2 certificate)
    {
        byte[] spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        return "sha256:" + Convert.ToBase64String(SHA256.HashData(spki));
    }

    public static bool EqualsFixed(string expected, string actual)
    {
        byte[] left = Encoding.UTF8.GetBytes(expected.Trim());
        byte[] right = Encoding.UTF8.GetBytes(actual.Trim());
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    public static HttpMessageHandler CreateHandler(ConnectOptions options, PinProbe probe)
    {
        X509Certificate2? ca = null;
        if (options.CaCertPath is not null)
        {
            ca = X509CertificateLoader.LoadCertificateFromFile(options.CaCertPath);
        }

        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            UseCookies = options.Listen is null && options.Relay is null,
            SslOptions =
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                      System.Security.Authentication.SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    Validate(options, probe, ca, certificate, chain, errors)
            }
        };
        if (options.Relay is not null)
        {
            // Only the outer WSS connection uses system proxy settings, never the inner TLS connection.
            handler.UseProxy = false;
            handler.ConnectTimeout = TimeSpan.FromSeconds(30);
            handler.ConnectCallback = (context, cancellation) => RelayTransport.ConnectAsync(options, context, cancellation);
        }

        return handler;
    }

    internal static bool Validate(
        ConnectOptions options,
        PinProbe probe,
        X509Certificate2? ca,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors) => Validate(options.Pins, probe, ca, certificate, chain, errors);

    internal static bool Validate(
        IReadOnlyList<string> pins,
        PinProbe probe,
        X509Certificate2? ca,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            probe.ObservedPin = null;
            probe.Error = "The server did not present a certificate.";
            return false;
        }

        string pin = SpkiSha256(certificate);
        probe.ObservedPin = pin;

        if (pins.Count > 0)
        {
            foreach (string expected in pins)
            {
                if (EqualsFixed(expected, pin))
                {
                    probe.Error = null;
                    return true;
                }
            }

            probe.Error = $"TLS pin mismatch. Observed SPKI pin {pin}.";
            return false;
        }

        if (ca is not null)
        {
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            {
                probe.Error = "The server certificate name does not match the host.";
                return false;
            }

            bool trusted = MatchesCustomCa(ca, certificate, chain);
            probe.Error = trusted ? null : "The server certificate is not signed by the configured CA.";
            return trusted;
        }

        bool system = errors == SslPolicyErrors.None;
        probe.Error = system ? null : $"TLS validation failed ({errors}).";
        return system;
    }

    private static bool MatchesCustomCa(X509Certificate2 ca, X509Certificate certificate, X509Chain? presented)
    {
        X509Certificate2 server = certificate as X509Certificate2 ??
                                  X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            using X509Chain custom = new();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.DisableCertificateDownloads = true;
            custom.ChainPolicy.CustomTrustStore.Add(ca);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            if (presented is not null)
            {
                foreach (X509Certificate2 extra in presented.ChainPolicy.ExtraStore)
                {
                    custom.ChainPolicy.ExtraStore.Add(extra);
                }
            }

            if (!custom.Build(server))
            {
                return false;
            }

            foreach (X509ChainStatus status in custom.ChainStatus)
            {
                if (status.Status.HasFlag(X509ChainStatusFlags.NotTimeValid))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            if (certificate is not X509Certificate2)
            {
                server.Dispose();
            }
        }
    }
}

internal sealed class PinProbe
{
    public string? ObservedPin { get; set; }

    public string? Error { get; set; }
}
