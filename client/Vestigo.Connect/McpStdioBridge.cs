using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vestigo.Connect;

internal sealed class McpStdioBridge(
    HttpClient client,
    Uri mcpUrl,
    ConnectOptions options,
    PinProbe probe,
    Uri? rewriteOrigin)
{
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? request;
            try
            {
                request = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                await WriteError(output, id: null, "Parse error", -32700).ConfigureAwait(false);
                continue;
            }

            JsonNode? id = request is JsonObject obj && obj.TryGetPropertyValue("id", out JsonNode? found) ? found : null;
            try
            {
                using HttpRequestMessage http = new(HttpMethod.Post, mcpUrl)
                {
                    Content = new StringContent(line, Encoding.UTF8, "application/json")
                };
                http.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                http.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (!string.IsNullOrWhiteSpace(options.Token))
                {
                    http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
                }

                if (!string.IsNullOrWhiteSpace(options.SessionId))
                {
                    http.Headers.TryAddWithoutValidation("X-Vestigo-Session-Id", options.SessionId);
                }

                using HttpResponseMessage response = await client.SendAsync(
                    http,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    continue;
                }

                string payload = await ReadPayload(response, cancellation).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(payload))
                {
                    continue;
                }

                if (rewriteOrigin is not null)
                {
                    payload = UrlRewriter.RewriteJson(payload, options.Url, rewriteOrigin);
                }

                await output.WriteLineAsync(payload).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                string message = probe.Error ?? ex.Message;
                await WriteError(output, id, message, -32000).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                await WriteError(output, id, ex.Message, -32000).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadPayload(HttpResponseMessage response, CancellationToken cancellation)
    {
        string media = response.Content.Headers.ContentType?.MediaType ?? "";
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        if (!media.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return body.TrimEnd('\r', '\n');
        }

        StringBuilder builder = new();
        using StringReader reader = new(body);
        while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(line["data:".Length..].TrimStart());
            }
        }

        return builder.ToString();
    }

    private static async Task WriteError(TextWriter output, JsonNode? id, string message, int code)
    {
        JsonObject error = new()
        {
            ["jsonrpc"] = "2.0",
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        if (id is not null)
        {
            error["id"] = id.DeepClone();
        }
        else
        {
            error["id"] = null;
        }

        await output.WriteLineAsync(error.ToJsonString()).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }
}
