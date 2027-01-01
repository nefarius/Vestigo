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
        using CancellationTokenSource shutdown = new();
        ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            using HttpMessageHandler handler = TlsPinning.CreateHandler(options, probe);
            await using LocalProxy? proxy = options.LocalProxy || options.Listen is not null
                ? await LocalProxy.StartAsync(options, handler, shutdown.Token).ConfigureAwait(false)
                : null;

            if (options.Listen is not null)
            {
                await Console.Error.WriteLineAsync($"vestigo-connect listening at {new Uri(proxy!.Origin, "/mcp")}").ConfigureAwait(false);
                await proxy.WaitForShutdownAsync(shutdown.Token).ConfigureAwait(false);
                return 0;
            }

            if (proxy is not null)
            {
                await Console.Error.WriteLineAsync($"vestigo-connect local proxy {proxy.Origin}").ConfigureAwait(false);
            }

            using HttpClient client = new(handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromMinutes(10),
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = options.Relay is null
                    ? HttpVersionPolicy.RequestVersionOrHigher : HttpVersionPolicy.RequestVersionExact
            };
            using StreamReader input = new(Console.OpenStandardInput(), leaveOpen: true);
            using StreamWriter output = new(Console.OpenStandardOutput()) { AutoFlush = true };
            McpStdioBridge bridge = new(client, options.Url, options, probe, proxy?.Origin);
            await bridge.RunAsync(input, output, shutdown.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync(probe.Error ?? ex.Message).ConfigureAwait(false);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
