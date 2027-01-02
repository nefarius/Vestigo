using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.RateLimiting;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            RelayCommand.Help();
            return 0;
        }

        if (args is ["profile", ..])
            return ProfileCommand.Run(args);

        bool command = args.Length > 0 && args[0] is "node" or "invite";
        string[] hostArgs = command ? [] : args is ["serve", ..] ? args[1..] : args;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(hostArgs);
        // Request targets may carry one-time tickets. Never enable the default
        // diagnostics providers, even when the host log level is set to Debug.
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration()
            .ConfigureKestrel(server => server.AddServerHeader = false);
        RelayOptions options;
        NodeRegistry registry;
        try
        {
            options = new RelayOptions(builder.Configuration);
            registry = new NodeRegistry(options);
            if (!command)
                _ = registry.Read();
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Invalid Relay:", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex) when (NodeRegistry.IsReadFailure(ex))
        {
            Console.Error.WriteLine("Unable to read the relay registry; check its format and access permissions.");
            return 1;
        }
        if (command)
            return RelayCommand.Run(args, options, registry);
        if (options.AllowEnrollment && options.PublicOrigin is null)
        {
            Console.Error.WriteLine("Relay:PublicOrigin is required when invitation enrollment is enabled.");
            return 1;
        }

        AgentHub hub = new(options, registry);
        builder.Services.AddSingleton(hub);
        builder.Services.AddHostedService<RegistryWatcher>();
        await using WebApplication app = builder.Build();
        app.UseWebSockets();
        ClientBridgeEndpoint bridge = new(registry, hub);
        DirectHttpProxy proxy = new(options, registry, hub);
        // Bound total enrollment work, regardless of ingress. No client-address header
        // is part of the relay's trust contract.
        using FixedWindowRateLimiter enrollment = new(new FixedWindowRateLimiterOptions
        {
            AutoReplenishment = true,
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });

        app.Run(async context =>
        {
            try
            {
                if (!options.IsSecureIngress(context))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                string path = context.Request.Path.Value ?? "";
                switch (path)
                {
                    case "/tunnel/agent":
                        await hub.HandleAsync(context);
                        return;
                    case "/api/v1/enroll":
                        await EnrollAsync(context, registry, options, enrollment);
                        return;
                    default:
                        const string prefix = "/tunnel/client/";
                        if (path.StartsWith(prefix, StringComparison.Ordinal))
                            await bridge.HandleAsync(context, path[prefix.Length..]);
                        else
                            await proxy.HandleAsync(context);
                        return;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Deliberately omit the upstream/peer exception and all request data.
                if (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted)
                    context.Abort();
                else
                {
                    context.Response.Clear();
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                }
            }
        });
        await app.RunAsync();
        return 0;
    }

    private static async Task EnrollAsync(HttpContext context, NodeRegistry registry, RelayOptions options, RateLimiter limiter)
    {
        if (!options.AllowEnrollment)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST";
            return;
        }
        string? invite = RelayHttp.Bearer(context.Request);
        if (!TunnelPairingCode.IsSecret(invite))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        using RateLimitLease lease = limiter.AttemptAcquire();
        if (!lease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        IssuedNode? node;
        try
        {
            node = await registry.EnrollAsync(invite!, options.PublicOrigin!, context.RequestAborted);
        }
        catch (RegistryLockTimeoutException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "1";
            return;
        }
        catch (RelayCommandException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        if (node is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(context.Response.Body, node, RelayJson.Default.IssuedNode, context.RequestAborted);
    }
}

internal static class RelayHttp
{
    public static string? SingleHeader(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    public static string? Bearer(HttpRequest request) =>
        AuthenticationHeaderValue.TryParse(SingleHeader(request, "Authorization"), out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;
}
