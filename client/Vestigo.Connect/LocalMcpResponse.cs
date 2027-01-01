using System.Text;

using Microsoft.AspNetCore.Http;

namespace Vestigo.Connect;

internal static class LocalMcpResponse
{
    public static async Task CopyAsync(HttpContent content, HttpResponse response,
        Uri upstream, Uri local, bool sse, CancellationToken cancellation)
    {
        using StreamReader reader = new(await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false));
        char[] buffer = new char[8192];
        StringBuilder pending = new();
        bool skipLf = false;
        int lineLength = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) != 0)
        {
            if (!sse)
            {
                if (pending.Length + count > McpStdioBridge.MaxSseEventChars)
                {
                    throw new IOException("Upstream MCP JSON exceeds the rewrite limit.");
                }

                pending.Append(buffer, 0, count);
                continue;
            }

            for (int i = 0; i < count; i++)
            {
                char character = buffer[i];
                if (skipLf)
                {
                    skipLf = false;
                    if (character == '\n')
                    {
                        continue;
                    }
                }

                if (character is '\r' or '\n')
                {
                    skipLf = character == '\r';
                    pending.Append('\n');
                    if (lineLength == 0)
                    {
                        string output = RewriteEvent(pending.ToString(), upstream, local);
                        await response.WriteAsync(output, cancellation).ConfigureAwait(false);
                        await response.Body.FlushAsync(cancellation).ConfigureAwait(false);
                        pending.Clear();
                    }

                    lineLength = 0;
                }
                else
                {
                    pending.Append(character);
                    lineLength++;
                }

                if (pending.Length > McpStdioBridge.MaxSseEventChars || lineLength > McpStdioBridge.MaxSseLineChars)
                {
                    throw new IOException("Upstream MCP event exceeds the rewrite limit.");
                }
            }
        }

        if (pending.Length > 0)
        {
            string text = pending.ToString();
            await response.WriteAsync(sse ? RewriteEvent(text, upstream, local) :
                UrlRewriter.RewriteJson(text, upstream, local, strict: true), cancellation).ConfigureAwait(false);
        }
    }

    private static string RewriteEvent(string record, Uri upstream, Uri local)
    {
        string[] lines = record.Split('\n');
        List<string> data = [];
        foreach (string line in lines)
        {
            if (IsData(line))
            {
                string value = line.Length > 4 ? line[5..] : "";
                data.Add(value.StartsWith(' ') ? value[1..] : value);
            }
        }

        if (data.Count == 0)
        {
            return record;
        }

        string payload = string.Join('\n', data);
        string rewritten = UrlRewriter.RewriteJson(payload, upstream, local, strict: true);
        if (rewritten == payload)
        {
            return record;
        }

        StringBuilder result = new();
        bool written = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!IsData(lines[i]))
            {
                result.Append(lines[i]);
            }
            else if (!written)
            {
                result.Append("data: ").Append(rewritten.Replace("\n", "\ndata: ", StringComparison.Ordinal));
                written = true;
            }
            else
            {
                continue;
            }

            if (i < lines.Length - 1)
            {
                result.Append('\n');
            }
        }

        return result.ToString();
    }

    private static bool IsData(string line) => line == "data" || line.StartsWith("data:", StringComparison.Ordinal);
}
