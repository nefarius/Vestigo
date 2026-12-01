using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

using Vestigo.Configuration;
using Vestigo.Hosting;
using Vestigo.Security;
using Vestigo.SystemInfo;

namespace Vestigo.Server.Tests;

public class TlsOptionsTests
{
    [Fact]
    public void OffRejectsCertificateMaterial()
    {
        TlsOptions tls = new() { CertificatePath = @"C:\certs\server.pfx" };
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(tls.Validate);
        Assert.Contains("Off", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pfx", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AutoSelfSignedRejectsCertificateMaterial()
    {
        TlsOptions tls = new() { Mode = TlsMode.AutoSelfSigned, StoreThumbprint = "AA" + new string('B', 38) };
        Assert.Throws<InvalidOperationException>(tls.Validate);
    }

    [Fact]
    public void CertificateRequiresPathOrThumbprint()
    {
        TlsOptions tls = new() { Mode = TlsMode.Certificate };
        Assert.Throws<InvalidOperationException>(tls.Validate);
    }

    [Fact]
    public void CertificateRejectsRelativePathsAndPasswordPair()
    {
        TlsOptions relative = new() { Mode = TlsMode.Certificate, CertificatePath = "server.pfx" };
        Assert.Throws<InvalidOperationException>(relative.Validate);
        TlsOptions both = new()
        {
            Mode = TlsMode.Certificate,
            CertificatePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "server.pfx")),
            CertificatePassword = "secret",
            CertificatePasswordFile = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pw.txt"))
        };
        Assert.Throws<InvalidOperationException>(both.Validate);
    }

    [Fact]
    public void SansRejectWildcards()
    {
        TlsOptions tls = new() { AdditionalSubjectAlternativeNames = ["*.example.test"] };
        Assert.Throws<InvalidOperationException>(tls.Validate);
    }

    [Fact]
    public void PasswordFileIsReadOnce()
    {
        string directory = Directory.CreateTempSubdirectory("vestigo-tls-pw").FullName;
        string file = Path.Combine(directory, "pw.txt");
        File.WriteAllText(file, "s3cret\n");
        string pfx = Path.Combine(directory, "server.pfx");
        TlsOptions tls = new()
        {
            Mode = TlsMode.Certificate,
            CertificatePath = pfx,
            CertificatePasswordFile = file
        };
        tls.Validate();
        Assert.Equal("s3cret", tls.ResolvedPassword);
    }

    [Fact]
    public void WhitespaceCertificatePasswordIsPreservedAndValidated()
    {
        string pfx = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "server.pfx"));
        string pwFile = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pw.txt"));

        TlsOptions valid = new()
        {
            Mode = TlsMode.Certificate,
            CertificatePath = pfx,
            CertificatePassword = " "
        };
        valid.Validate();
        Assert.Equal(" ", valid.ResolvedPassword);

        Assert.Throws<InvalidOperationException>(() => new TlsOptions
        {
            Mode = TlsMode.Certificate,
            CertificatePath = pfx,
            CertificatePassword = " ",
            CertificatePasswordFile = pwFile
        }.Validate());

        Assert.Throws<InvalidOperationException>(() => new TlsOptions
        {
            Mode = TlsMode.Certificate,
            StoreThumbprint = "AA" + new string('B', 38),
            CertificatePassword = " "
        }.Validate());

        Assert.Throws<InvalidOperationException>(() => new TlsOptions
        {
            Mode = TlsMode.Off,
            CertificatePassword = " "
        }.Validate());

        Assert.Throws<InvalidOperationException>(() => new TlsOptions
        {
            Mode = TlsMode.AutoSelfSigned,
            CertificatePassword = " "
        }.Validate());
    }

    [Theory]
    [InlineData("127.0.0.1", "http://127.0.0.1:5098", false)]
    [InlineData("::1", "http://[::1]:5098", false)]
    [InlineData("0.0.0.0", "https://0.0.0.0:5098", true)]
    public void PublicOriginFollowsTlsMode(string address, string origin, bool tls)
    {
        VestigoOptions options = new() { ListenAddress = address, ListenPort = 5098 };
        if (tls)
        {
            options.Tls.Mode = TlsMode.AutoSelfSigned;
        }

        options.Validate();
        Assert.Equal(origin, options.PublicOrigin);
    }
}

[Collection("VestigoHost")]
public sealed class TlsCertificateProviderTests : IDisposable
{
    private readonly string _settings = Directory.CreateTempSubdirectory("vestigo-tls-cert").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("VESTIGO_SETTINGS_DIR");

    public TlsCertificateProviderTests()
    {
        Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _settings);
        StateDirectories.EnsureSecure();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _previous);
        try
        {
            Directory.Delete(_settings, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void AutoSelfSignedPersistsAndReusesTheSameSpkiPin()
    {
        VestigoOptions options = new() { Tls = { Mode = TlsMode.AutoSelfSigned } };
        options.Validate();
        TlsCertificateLoad first = TlsCertificateProvider.Load(options);
        Assert.NotNull(first.Certificate);
        Assert.True(first.Info.Enabled);
        Assert.StartsWith("sha256:", first.Info.SpkiPin);
        Assert.True(File.Exists(Path.Combine(VestigoPaths.TlsDirectory, TlsCertificateProvider.CertificateFileName)));
        string pin = first.Info.SpkiPin!;
        first.Certificate.Dispose();

        TlsCertificateLoad second = TlsCertificateProvider.Load(options);
        Assert.Equal(pin, second.Info.SpkiPin);
        second.Certificate!.Dispose();
    }

    [Fact]
    public void FingerprintWriteFailureDoesNotReplaceTheKey()
    {
        VestigoOptions options = new() { Tls = { Mode = TlsMode.AutoSelfSigned } };
        options.Validate();
        TlsCertificateLoad first = TlsCertificateProvider.Load(options);
        string pin = first.Info.SpkiPin!;
        first.Certificate!.Dispose();
        string fingerprint = Path.Combine(VestigoPaths.TlsDirectory, TlsCertificateProvider.FingerprintFileName);
        File.Delete(fingerprint);
        Directory.CreateDirectory(fingerprint);
        try
        {
            Assert.ThrowsAny<Exception>(() => TlsCertificateProvider.Load(options));
        }
        finally
        {
            Directory.Delete(fingerprint, recursive: true);
        }

        TlsCertificateLoad again = TlsCertificateProvider.Load(options);
        Assert.Equal(pin, again.Info.SpkiPin);
        again.Certificate!.Dispose();
    }

    [Fact]
    public void AutoSelfSignedDoesNotReplaceUnreadableKey()
    {
        VestigoOptions options = new() { Tls = { Mode = TlsMode.AutoSelfSigned } };
        options.Validate();
        TlsCertificateLoad first = TlsCertificateProvider.Load(options);
        string pin = first.Info.SpkiPin!;
        first.Certificate!.Dispose();
        string pfx = Path.Combine(VestigoPaths.TlsDirectory, TlsCertificateProvider.CertificateFileName);
        byte[] original = File.ReadAllBytes(pfx);
        File.WriteAllBytes(pfx, [0x00, 0x01, 0x02]);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => TlsCertificateProvider.Load(options));
        Assert.Contains("could not be loaded", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02 }, File.ReadAllBytes(pfx));
        File.WriteAllBytes(pfx, original);
        TlsCertificateLoad again = TlsCertificateProvider.Load(options);
        Assert.Equal(pin, again.Info.SpkiPin);
        again.Certificate!.Dispose();
    }

    [Fact]
    public void AutoSelfSignedRenewalKeepsThePrivateKey()
    {
        VestigoOptions options = new() { Tls = { Mode = TlsMode.AutoSelfSigned } };
        TlsCertificateLoad loaded = TlsCertificateProvider.Load(options);
        using X509Certificate2 existing = loaded.Certificate!;
        string pin = TlsPin.SpkiSha256(existing);
        IReadOnlyList<string> sans = SubjectAlternativeNames.Collect(options);
        using X509Certificate2 renewed = TlsCertificateProvider.Create(sans, existing.GetECDsaPrivateKey());
        Assert.Equal(pin, TlsPin.SpkiSha256(renewed));
        Assert.False(TlsCertificateProvider.IsReusable(existing, ["only-this-name.example.test"]));
    }

    [Fact]
    public void LoadsPasswordProtectedPfxAndPem()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=byo", ecdsa, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        string pfxPath = Path.Combine(_settings, "byo.pfx");
        File.WriteAllBytes(pfxPath, created.Export(X509ContentType.Pfx, "pw"));
        TlsOptions pfx = new()
        {
            Mode = TlsMode.Certificate,
            CertificatePath = pfxPath,
            CertificatePassword = "pw"
        };
        pfx.Validate();
        using X509Certificate2 loadedPfx = TlsCertificateProvider.Load(new VestigoOptions { Tls = pfx }).Certificate!;
        Assert.True(loadedPfx.HasPrivateKey);

        string pemPath = Path.Combine(_settings, "byo.pem");
        string keyPath = Path.Combine(_settings, "byo.key");
        File.WriteAllText(pemPath, created.ExportCertificatePem());
        File.WriteAllText(keyPath, ecdsa.ExportPkcs8PrivateKeyPem());
        TlsOptions pem = new()
        {
            Mode = TlsMode.Certificate,
            CertificatePath = pemPath,
            PrivateKeyPath = keyPath
        };
        pem.Validate();
        using X509Certificate2 loadedPem = TlsCertificateProvider.Load(new VestigoOptions { Tls = pem }).Certificate!;
        Assert.True(loadedPem.HasPrivateKey);
        Assert.Equal(TlsPin.SpkiSha256(loadedPfx), TlsPin.SpkiSha256(loadedPem));
    }

    [Fact]
    public async Task LiveKestrelHttpsAcceptsAPinnedClient()
    {
        VestigoOptions options = new() { ListenAddress = "127.0.0.1", Tls = { Mode = TlsMode.AutoSelfSigned } };
        TlsCertificateLoad tls = TlsCertificateProvider.Load(options);
        using X509Certificate2 certificate = tls.Certificate!;
        string pin = tls.Info.SpkiPin!;
        int port = ReservePort();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.UseHttps(https =>
            {
                https.ServerCertificate = certificate;
                https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                     System.Security.Authentication.SslProtocols.Tls13;
                https.ClientCertificateMode = ClientCertificateMode.NoCertificate;
            });
        }));
        WebApplication app = builder.Build();
        app.MapPost("/mcp", async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");
        });
        await app.StartAsync();
        try
        {
            using HttpClient client = new(new SocketsHttpHandler
            {
                SslOptions =
                {
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        cert is not null && TlsPin.EqualsFixed(pin, TlsPin.SpkiSha256(cert))
                }
            });
            using HttpResponseMessage response = await client.PostAsync(
                $"https://127.0.0.1:{port}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("ok", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void LoopbackConfigGateAllowsHttpsLocalhost()
    {
        DefaultHttpContext context = new();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalPort = 5098;
        context.Request.Host = new HostString("localhost:5098");
        context.Request.Scheme = "https";
        context.Request.Path = "/config";
        Assert.True(LocalConfigurationAccess.IsAllowed(context));
    }

    [Fact]
    public void LogonConsentHttpWarningClearsOnHttps()
    {
        DefaultHttpContext http = new();
        http.Request.Scheme = "http";
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        Assert.True(LogonConsentEndpoint.HttpWarning(http));

        DefaultHttpContext https = new();
        https.Request.Scheme = "https";
        https.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        Assert.False(LogonConsentEndpoint.HttpWarning(https));
    }

    [Fact]
    public void FileLinksUseHttpsWhenTlsIsEnabled()
    {
        VestigoOptions options = new() { ListenAddress = "192.0.2.10", ListenPort = 6000, Tls = { Mode = TlsMode.AutoSelfSigned } };
        Assert.Equal("https://192.0.2.10:6000", options.PublicOrigin);
    }

    private static int ReservePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
