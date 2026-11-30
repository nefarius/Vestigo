using System.Net;

namespace Vestigo.Connect;

internal static class ConnectApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        Dictionary<string, string?> environment = new(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[entry.Key?.ToString() ?? ""] = entry.Value?.ToString();
        }

        ConnectOptions options;
        try
        {
            options = ConnectOptions.Parse(args, environment);
        }
        catch (ConnectUsageException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.Message == ConnectOptions.HelpText ? 0 : 2;
        }

        PinProbe probe = new();
        using HttpMessageHandler handler = TlsPinning.CreateHandler(options, probe);
        using HttpClient client = new(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestVersion = HttpVersion.Version11;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;

        CancellationTokenSource shutdown = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };

        LocalProxy? proxy = null;
        try
        {
            Uri? rewrite = null;
            if (options.LocalProxy)
            {
                proxy = await LocalProxy.StartAsync(options, handler, shutdown.Token).ConfigureAwait(false);
                rewrite = proxy.Origin;
                await Console.Error.WriteLineAsync($"vestigo-connect local proxy {proxy.Origin}").ConfigureAwait(false);
            }

            using StreamReader input = new(Console.OpenStandardInput(), leaveOpen: true);
            using StreamWriter output = new(Console.OpenStandardOutput()) { AutoFlush = true };
            McpStdioBridge bridge = new(client, options.Url, options, probe, rewrite);
            await bridge.RunAsync(input, output, shutdown.Token).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync(probe.Error ?? ex.Message).ConfigureAwait(false);
            return 1;
        }
        finally
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
