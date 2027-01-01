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
    internal const int MaxSseLineChars = 1_048_576;
    internal const int MaxSseEventChars = 4_194_304;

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

                await ForwardResponse(response, output, id, cancellation).ConfigureAwait(false);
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

    private async Task ForwardResponse(
        HttpResponseMessage response,
        TextWriter output,
        JsonNode? id,
        CancellationToken cancellation)
    {
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            return;
        }

        string media = response.Content.Headers.ContentType?.MediaType ?? "";
        bool sse = media.Contains("event-stream", StringComparison.OrdinalIgnoreCase);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            if (TryCompactJsonRpc(body, out string compacted))
            {
                await WriteLine(output, compacted).ConfigureAwait(false);
                return;
            }

            string status = $"{(int)response.StatusCode} {response.ReasonPhrase}".Trim();
            if (status.Length > 200)
            {
                status = status[..200];
            }

            await WriteError(output, id, "Upstream HTTP " + status, -32000).ConfigureAwait(false);
            return;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        if (sse)
        {
            await ReadSse(stream, output, id, cancellation).ConfigureAwait(false);
            return;
        }

        using StreamReader reader = new(stream);
        string json = await reader.ReadToEndAsync(cancellation).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        if (!TryCompactJsonRpc(json, out string message))
        {
            await WriteError(output, id, "Upstream returned non-JSON", -32000).ConfigureAwait(false);
            return;
        }

        await WriteLine(output, message).ConfigureAwait(false);
    }

    private async Task ReadSse(Stream stream, TextWriter output, JsonNode? id, CancellationToken cancellation)
    {
        byte[] buffer = new byte[8192];
        char[] chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        Decoder decoder = Encoding.UTF8.GetDecoder();
        StringBuilder line = new();
        StringBuilder data = new();
        bool skipBom = true;
        bool skipLf = false;
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
            {
                if (line.Length > 0)
                {
                    if (!TryAppendSseLine(data, line.ToString(), out string? error))
                    {
                        await WriteError(output, id, error!, -32000).ConfigureAwait(false);
                        return;
                    }
                }

                if (data.Length > 0)
                {
                    await EmitSseEvent(output, data.ToString()).ConfigureAwait(false);
                }

                break;
            }

            int count = decoder.GetChars(buffer, 0, read, chars, 0);
            for (int i = 0; i < count; i++)
            {
                char character = chars[i];
                if (skipBom)
                {
                    skipBom = false;
                    if (character == '\uFEFF')
                    {
                        continue;
                    }
                }

                if (skipLf)
                {
                    skipLf = false;
                    if (character == '\n')
                    {
                        continue;
                    }
                }

                if (character == '\n' || character == '\r')
                {
                    if (character == '\r')
                    {
                        skipLf = true;
                    }

                    string text = line.ToString();
                    line.Clear();
                    if (text.Length == 0)
                    {
                        if (data.Length > 0)
                        {
                            await EmitSseEvent(output, data.ToString()).ConfigureAwait(false);
                            data.Clear();
                        }

                        continue;
                    }

                    if (!TryAppendSseLine(data, text, out string? error))
                    {
                        await WriteError(output, id, error!, -32000).ConfigureAwait(false);
                        return;
                    }

                    continue;
                }

                if (line.Length >= MaxSseLineChars)
                {
                    await WriteError(output, id, "SSE line exceeds limit", -32000).ConfigureAwait(false);
                    return;
                }

                line.Append(character);
            }
        }
    }

    private static bool TryAppendSseLine(StringBuilder data, string line, out string? error)
    {
        error = null;
        if (!line.StartsWith("data:", StringComparison.Ordinal))
        {
            return true;
        }

        string payload = line["data:".Length..].TrimStart();
        int extra = payload.Length + (data.Length > 0 ? 1 : 0);
        if (data.Length + extra > MaxSseEventChars)
        {
            error = "SSE event exceeds limit";
            return false;
        }

        if (data.Length > 0)
        {
            data.Append('\n');
        }

        data.Append(payload);
        return true;
    }

    private async Task EmitSseEvent(TextWriter output, string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return;
        }

        if (!TryCompactJsonRpc(payload, out string message))
        {
            return;
        }

        await WriteLine(output, message).ConfigureAwait(false);
    }

    private async Task WriteLine(TextWriter output, string payload)
    {
        if (rewriteOrigin is not null)
        {
            payload = UrlRewriter.RewriteJson(payload, options.Url, rewriteOrigin, strict: options.Relay is not null);
        }

        await output.WriteLineAsync(payload).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }

    private static bool TryCompactJsonRpc(string payload, out string compacted)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(payload);
            if (node is null)
            {
                compacted = payload;
                return false;
            }

            compacted = node.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            compacted = payload;
            return false;
        }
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
