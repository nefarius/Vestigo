using System.Net;
using System.Runtime.InteropServices;
using System.Security.Authentication;

using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

using Serilog;
using MudBlazor.Services;

using Vestigo.Configuration;
using Vestigo.Devices;
using Vestigo.Etws;
using Vestigo.Hosting;
using Vestigo.Modules;
using Vestigo.Processes;
using Vestigo.Plugins;
using Vestigo.Security;
using Vestigo.SystemInfo;
using Vestigo.Tunnel;
using Vestigo.Updates;

if (ServiceRestart.IsInvocation(args))
{
    Environment.ExitCode = ServiceRestart.Run(args);
    return;
}

// Presentation decoding runs in this child so a native ETW metadata fault cannot terminate the service.
if (args.Length > 0 && string.Equals(args[0], Vestigo.Etws.PresentationWorker.Flag, StringComparison.Ordinal))
{
    Environment.ExitCode = Vestigo.Etws.PresentationWorker.Run(args);
    return;
}

// Kernel ETW capture runs in this child so a native TraceEvent fault cannot terminate the service.
if (args.Length > 0 && string.Equals(args[0], Vestigo.Performance.KernelEtwWorker.Flag, StringComparison.Ordinal))
{
    Environment.ExitCode = Vestigo.Performance.KernelEtwWorker.Run(args);
    return;
}

// Session helper: started by the service inside the console user's session; must not boot the web host.
if (SessionHelper.IsInvocation(args))
{
    Environment.ExitCode = SessionHelper.Run(args);
    return;
}

WebApplicationOptions webOptions = new()
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
};

Directory.SetCurrentDirectory(AppContext.BaseDirectory);
IReadOnlyList<string> stateRepairs = StateDirectories.EnsureSecure();

WebApplicationBuilder builder = WebApplication.CreateBuilder(webOptions);
builder.WebHost.UseStaticWebAssets();
builder.Configuration.AddJsonFile(VestigoPaths.SettingsFilePath, optional: true, reloadOnChange: false);

VestigoOptions vestigo = builder.Configuration.GetSection(VestigoOptions.SectionName).Get<VestigoOptions>() ?? new VestigoOptions();
if (vestigo.Tunnel.IsEnabled && !vestigo.AuthenticationEnabled)
    Console.Error.WriteLine(vestigo.GetExposureWarning());
vestigo.Validate();

builder.Host.UseSerilog((context, _, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(VestigoPaths.LogDirectory, "vestigo-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14));

if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    builder.Host.UseWindowsService(options => options.ServiceName = "Vestigo");
}

ListenEndpoint.RejectConflictingKestrelEndpoints(builder.Configuration);
ListenBinding listenBinding = ListenEndpoint.Resolve(
    vestigo.ListenAddress,
    vestigo.ListenPort,
    System.Net.Sockets.Socket.OSSupportsIPv6,
    vestigo.Tls.IsEnabled);
TlsCertificateLoad tls = TlsCertificateProvider.Load(vestigo);
TlsCertificateLoad tunnelTls = TlsCertificateProvider.LoadTunnel(vestigo, tls);
using var localCertificate = tls.Certificate;
using var dedicatedTunnelCertificate = ReferenceEquals(tunnelTls.Certificate, tls.Certificate) ? null : tunnelTls.Certificate;
TunnelRuntimeStatus tunnelStatus = new(tunnelTls.Info.SpkiPin);
builder.Services.AddSingleton<ITunnelRuntimeStatus>(tunnelStatus);
TunnelConnectionListener? tunnelListener = null;
if (vestigo.Tunnel.IsEnabled)
{
    // Code-defined listeners own the binding; hosting URLs must not substitute a public endpoint.
    builder.WebHost.PreferHostingUrls(false);
    tunnelListener = new TunnelConnectionListener(vestigo.Tunnel, tunnelStatus);
    builder.Services.AddSingleton(vestigo.Tunnel);
    builder.Services.AddSingleton(tunnelStatus);
    builder.Services.AddSingleton(tunnelListener);
    builder.Services.AddSingleton<IConnectionListenerFactory, TunnelConnectionListenerFactory>();
    builder.Services.AddHostedService<TunnelClientService>();
}

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(listenBinding.BindAddress, listenBinding.Port, listen =>
    {
        if (tls.Certificate is null)
        {
            return;
        }

        listen.UseHttps(https =>
        {
            https.ServerCertificate = tls.Certificate;
            https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            https.ClientCertificateMode = ClientCertificateMode.NoCertificate;
        });
    });

    if (tunnelListener is not null)
    {
        kestrel.Listen(tunnelListener.EndPoint, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            if (tunnelTls.Certificate is not null)
            {
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = tunnelTls.Certificate;
                    https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    https.ClientCertificateMode = ClientCertificateMode.NoCertificate;
                });
            }
        });
    }
});
builder.Services.AddSingleton(vestigo);
builder.Services.AddSingleton(tls.Info);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddSingleton<ConfigurationEditor>();
builder.Services.AddSingleton<ServiceRestart>();
builder.Services.AddSingleton<ApiTokenOwners>();

if (vestigo.AuthenticationEnabled)
{
    builder.Services.AddAuthentication(ApiTokenDefaults.Scheme)
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(
            ApiTokenDefaults.Scheme,
            null);
    builder.Services.AddAuthorization(options =>
    {
        options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    });
}

builder.Services.AddHealthChecks().AddCheck<VestigoHealthCheck>("vestigo");
builder.Services.AddSingleton<PathPolicy>();
builder.Services.AddSingleton<IVolumeEnumerator, DriveInfoVolumeEnumerator>();
builder.Services.AddSingleton<VolumeRootSource>();
builder.Services.AddSingleton<RootPolicy>();
builder.Services.AddDevices();

PluginManager plugins = new();
IReadOnlyList<VestigoModule> allModules = [.. ModuleRegistry.All, .. plugins.LoadModules(vestigo, builder.Configuration)];
builder.Services.AddSingleton(allModules);
// Emit diagnostics before validation: an explicitly enabled rejected plugin must fail startup visibly.
foreach (PluginDiagnostic diagnostic in plugins.Diagnostics)
{
    Console.Error.WriteLine($"Plugin {diagnostic.Plugin}: {diagnostic.Status}: {diagnostic.Detail}");
}
ModuleRegistry.ValidateConfiguration(vestigo, allModules);
IReadOnlyList<VestigoModule> modules = ModuleRegistry.Enabled(vestigo, allModules);
builder.Services.AddSingleton(new EnabledModules(modules.Select(module => module.Name)));
IReadOnlySet<string> staticToolNames = PluginToolValidation.CollectNames(modules);
List<string> providerOwners = [];
foreach (VestigoModule module in modules)
{
    int start = builder.Services.Count;
    module.ConfigureServices(builder.Services, vestigo);
    foreach (ServiceDescriptor descriptor in builder.Services.Skip(start).Where(item => item.ServiceType == typeof(Vestigo.Extensibility.IVestigoToolProvider)))
    {
        string owner = module is ExternalModuleAdapter external ? $"plugin '{external.PluginId}', module '{module.Name}'" : $"module '{module.Name}'";
        if (descriptor.Lifetime != ServiceLifetime.Singleton || descriptor.IsKeyedService)
            throw new InvalidOperationException($"provider_registration_invalid: {owner} must register an unkeyed singleton IVestigoToolProvider.");
        providerOwners.Add(owner);
    }
}

builder.Services.TryAddSingleton<IInstalledVersionSource, InstalledVersionReader>();
builder.Services.AddSingleton(new HostRuntimeMetadata(DateTimeOffset.UtcNow, allModules, modules));

if (modules.Any(module => module is ExternalModuleAdapter))
{
    // Validate constructor injection before serving any requests, using the one host provider.
    foreach (Type tool in modules.OfType<ExternalModuleAdapter>().SelectMany(module => module.ToolTypes))
        if (!tool.IsAbstract) builder.Services.TryAddTransient(tool);
    builder.Host.UseDefaultServiceProvider(options => options.ValidateOnBuild = true);
}

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .AddAuthorizationFilters()
    .WithTools(modules.SelectMany(module => module.ToolTypes));

if (providerOwners.Count > 0)
{
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<PluginRequestIdentity>();
    builder.Services.AddSingleton(new PluginToolRegistryOptions(providerOwners.ToArray(), staticToolNames));
    builder.Services.AddSingleton<PluginToolRegistry>();
    builder.Services.AddOptions<McpServerOptions>().Configure<PluginToolRegistry>((options, registry) =>
    {
#pragma warning disable MCPEXP002 // Reject the SDK's experimental alternate handler before assigning the host handler.
        if (options.Handlers.ListToolsHandler is not null || options.Handlers.CallToolHandler is not null || options.Handlers.CallToolWithAlternateHandler is not null)
#pragma warning restore MCPEXP002
            throw new InvalidOperationException("provider_registration_invalid: use IVestigoToolProvider instead of replacing the host's MCP handlers.");
        options.Handlers.ListToolsHandler = (request, cancellation) => registry.ListAsync(request.Params, cancellation);
        options.Handlers.CallToolHandler = (request, cancellation) => registry.CallAsync(request.Params, cancellation);
    });
}

WebApplication app = builder.Build();
app.UseMiddleware<LocalConfigurationAccess>();
app.UseMiddleware<TunnelRequestAccess>();
app.UseRouting();
if (providerOwners.Count > 0)
    _ = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<McpServerOptions>>().Value;
Log.Information("Vestigo modules enabled: {Modules}", string.Join(", ", modules.Select(module => module.Name)));
foreach (string repair in stateRepairs)
{
    app.Logger.LogWarning("{StateDirectoryRepair}", repair);
}

IReadOnlyList<RootDefinition> volumeRoots = app.Services.GetRequiredService<VolumeRootSource>().Current;
if (volumeRoots.Count > 0)
{
    app.Logger.LogInformation(
        "Vestigo volume roots ({Mode}): {VolumeRoots}",
        vestigo.VolumeRoots,
        string.Join(", ", volumeRoots.Select(root => $"{root.Name}={root.Path}")));
}

if (listenBinding.Warning is { } listenWarning)
{
    app.Logger.LogWarning("{ListenBindingWarning}", listenWarning);
}

if (vestigo.GetExposureWarning() is { } exposureWarning)
{
    app.Logger.LogWarning("{ExposureWarning}", exposureWarning);
}

if (tls.Info.Enabled)
{
    app.Logger.LogInformation(
        "Vestigo TLS {Mode} is enabled. SPKI pin {SpkiPin}. Certificate {Subject} expires {NotAfterUtc:u}.",
        tls.Info.Mode,
        tls.Info.SpkiPin,
        tls.Info.Subject,
        tls.Info.NotAfterUtc);
}
else if (vestigo.IsBoundBeyondLoopback)
{
    app.Logger.LogInformation(
        "Vestigo is listening on non-loopback address {Endpoint} over plain HTTP. Enable Vestigo:Tls or use a TLS-terminating proxy to encrypt LAN traffic.",
        vestigo.FormattedListenEndpoint);
}

if (vestigo.GetVolumeRootWarning() is { } volumeRootWarning)
{
    app.Logger.LogWarning("{VolumeRootWarning}", volumeRootWarning);
}

if (vestigo.GetTracesRootOverrideWarning() is { } tracesRootWarning)
{
    app.Logger.LogWarning("{TracesRootWarning}", tracesRootWarning);
}

if (vestigo.GetSymbolServerQueryWarning() is { } symbolQueryWarning)
{
    app.Logger.LogWarning("{SymbolServerQueryWarning}", symbolQueryWarning);
}
if (ModuleRegistry.GetPrivilegedModuleWarning(vestigo, allModules) is { } privilegedWarning)
{
    app.Logger.LogWarning("{PrivilegedWarning}", privilegedWarning);
}
foreach (VestigoModule module in modules)
{
    module.MapEndpoints(app, vestigo);
}

if (vestigo.AuthenticationEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

app.MapHealthChecks("/health", new HealthCheckOptions { AllowCachingResponses = false }).AllowAnonymous();
app.MapLandingPage();
app.UseAntiforgery();
app.MapStaticAssets().AllowAnonymous();
app.MapRazorComponents<Vestigo.Hosting.Components.ConfigApp>()
    .AddInteractiveServerRenderMode().AllowAnonymous();
IEndpointConventionBuilder mcp = app.MapMcp("/mcp");
if (vestigo.AuthenticationEnabled)
{
    mcp.RequireAuthorization();
}

await app.RunAsync();

/// <summary>Entry point marker used by the test host.</summary>
public partial class Program;

internal readonly record struct ListenBinding(string Url, string? Warning)
{
    public Uri ListenUri => new(Url, UriKind.Absolute);

    public IPAddress BindAddress => IPAddress.Parse(ListenUri.IdnHost);

    public int Port => ListenUri.IsDefaultPort
        ? ListenUri.Scheme == Uri.UriSchemeHttps ? 443 : 80
        : ListenUri.Port;
}

internal static class ListenEndpoint
{
    public static string Url(string address, int port, bool https = false)
    {
        System.Net.IPAddress ip = System.Net.IPAddress.Parse(address);
        string host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : ip.ToString();
        string scheme = https ? "https" : "http";
        return $"{scheme}://{host}:{port}";
    }

    /// <summary>
    ///     Resolves the Kestrel bind URL. Binding <c>::</c> uses dual-stack IPv6+IPv4 on Kestrel and falls back to
    ///     <c>0.0.0.0</c> with a warning when the host has IPv6 disabled. Explicit IPv6 addresses such as <c>::1</c>
    ///     keep their configured address without falling back.
    /// </summary>
    public static ListenBinding Resolve(string address, int port, bool osSupportsIPv6, bool https = false)
    {
        System.Net.IPAddress ip = System.Net.IPAddress.Parse(address);
        if (ip.Equals(System.Net.IPAddress.IPv6Any) && !osSupportsIPv6)
        {
            return new ListenBinding(
                Url("0.0.0.0", port, https),
                $"Vestigo:ListenAddress is '::', but IPv6 is not available on this host; falling back to 0.0.0.0:{port} (IPv4 only).");
        }

        return new ListenBinding(Url(address, port, https), null);
    }

    public static void RejectConflictingKestrelEndpoints(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        if (configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
        {
            throw new InvalidOperationException(
                "Kestrel:Endpoints is not supported. Set Vestigo:ListenAddress and Vestigo:ListenPort.");
        }
    }
}
