using System.Text.Json.Nodes;

using Bunit;

using Microsoft.Extensions.DependencyInjection;

using MudBlazor.Services;

using Vestigo.Hosting.Components;

namespace Vestigo.Server.Tests;

public class ConfigLogonFieldsTests
{
    [Fact]
    public async Task SystemLogonGatesRenderHints()
    {
        await using BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        JsonObject values = new()
        {
            ["AllowAutoLogonChanges"] = false,
            ["AllowInteractiveLogon"] = false,
            ["LogonConsentLifetime"] = "00:05:00"
        };

        IRenderedComponent<ConfigFields> cut = context.Render<ConfigFields>(parameters => parameters
            .Add(field => field.Values, values)
            .Add(field => field.Prefix, "System"));

        Assert.Contains("consent", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Credential Provider", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("System:AllowAutoLogonChanges", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("System:AllowInteractiveLogon", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("System:LogonConsentLifetime", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListenAddressRendersDualStackHintAndEditsToIpv6Wildcard()
    {
        await using BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        JsonObject values = new() { ["ListenAddress"] = "0.0.0.0" };

        IRenderedComponent<ConfigFields> cut = context.Render<ConfigFields>(parameters => parameters
            .Add(field => field.Values, values));

        Assert.Contains("ListenAddress", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("IPv4 and IPv6", cut.Markup, StringComparison.Ordinal);
        cut.Find("input").Input("::");
        Assert.Equal("::", values["ListenAddress"]!.GetValue<string>());
    }

    [Fact]
    public async Task TlsCertificatePasswordIsMaskedAndHintsRender()
    {
        await using BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        JsonObject values = new()
        {
            ["Mode"] = "Certificate",
            ["CertificatePath"] = @"C:\certs\server.pfx",
            ["CertificatePassword"] = "secret-password",
            ["CertificatePasswordFile"] = @"C:\certs\pw.txt",
            ["AdditionalSubjectAlternativeNames"] = new JsonArray()
        };

        IRenderedComponent<ConfigFields> cut = context.Render<ConfigFields>(parameters => parameters
            .Add(field => field.Values, values)
            .Add(field => field.Prefix, "Tls"));

        Assert.Contains("AutoSelfSigned", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("settings tls folder", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("type=\"password\"", cut.Markup, StringComparison.Ordinal);
        Assert.NotNull(cut.Find("input[type=password]"));
        Assert.Contains("Tls:CertificatePassword", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("CertificatePasswordFile", cut.Markup, StringComparison.Ordinal);
    }
}
