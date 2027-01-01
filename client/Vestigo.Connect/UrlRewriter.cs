using System.Text.Json.Nodes;

using Vestigo.Tunnel;

namespace Vestigo.Connect;

internal static class UrlRewriter
{
    internal static readonly string[] AllowedPrefixes =
    [
        "/files/",
        "/desktop/shares/",
        "/system/logon/consent/"
    ];

    public static string RewriteJson(string json, Uri remoteOrigin, Uri localOrigin, bool strict = false)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return RewriteText(json, remoteOrigin, localOrigin, strict);
        }

        if (node is null)
        {
            return json;
        }

        if (node is JsonValue value && value.TryGetValue(out string? text))
        {
            return JsonValue.Create(RewriteText(text, remoteOrigin, localOrigin, strict))!.ToJsonString();
        }

        RewriteNode(node, remoteOrigin, localOrigin, strict);
        return node.ToJsonString();
    }

    public static string RewriteText(string text, Uri remoteOrigin, Uri localOrigin, bool strict = false)
    {
        string remote = Origin(remoteOrigin);
        string local = Origin(localOrigin).TrimEnd('/');
        if (text.Length < remote.Length || text.IndexOf(remote, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return text;
        }

        System.Text.StringBuilder builder = new(text.Length);
        int index = 0;
        while (index < text.Length)
        {
            int found = text.IndexOf(remote, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                builder.Append(text, index, text.Length - index);
                break;
            }

            builder.Append(text, index, found - index);
            int pathStart = found + remote.Length;
            int pathEnd = pathStart;
            while (pathEnd < text.Length && !IsUrlTerminator(text[pathEnd]))
            {
                pathEnd++;
            }

            string pathAndQuery = text[pathStart..pathEnd];
            if (pathAndQuery.StartsWith('/') && IsAllowed(pathAndQuery) &&
                (!strict || (Uri.TryCreate(text[found..pathEnd], UriKind.Absolute, out Uri? target) &&
                             TunnelPathGuard.IsAllowed(target.AbsolutePath) &&
                             !target.AbsolutePath.Equals("/mcp", StringComparison.OrdinalIgnoreCase))))
            {
                builder.Append(local).Append(pathAndQuery);
            }
            else
            {
                builder.Append(text, found, pathEnd - found);
            }

            index = pathEnd;
        }

        return builder.ToString();
    }

    internal static bool IsAllowed(string pathAndQuery)
    {
        string path = pathAndQuery;
        int query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            path = path[..query];
        }

        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        foreach (string prefix in AllowedPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return path.StartsWith("/_content/MudBlazor/", StringComparison.OrdinalIgnoreCase) &&
               !path.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsForbiddenProxyPath(string path)
    {
        if (path.StartsWith("/config", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_framework", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            path == "/" ||
            path.Length == 0)
        {
            return true;
        }

        if (path.StartsWith("/_content", StringComparison.OrdinalIgnoreCase) &&
            !IsAllowed(path))
        {
            return true;
        }

        return !IsAllowed(path);
    }

    internal static string Origin(Uri uri)
    {
        UriBuilder builder = new(uri) { Path = "/", Query = "", Fragment = "" };
        return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static void RewriteNode(JsonNode node, Uri remoteOrigin, Uri localOrigin, bool strict)
    {
        if (node is JsonObject obj)
        {
            List<string> keys = [.. obj.Select(pair => pair.Key)];
            foreach (string key in keys)
            {
                JsonNode? child = obj[key];
                if (child is JsonValue value && value.TryGetValue(out string? text))
                {
                    obj[key] = RewriteText(text, remoteOrigin, localOrigin, strict);
                }
                else if (child is not null)
                {
                    RewriteNode(child, remoteOrigin, localOrigin, strict);
                }
            }

            return;
        }

        if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                JsonNode? child = array[i];
                if (child is JsonValue value && value.TryGetValue(out string? text))
                {
                    array[i] = RewriteText(text, remoteOrigin, localOrigin, strict);
                }
                else if (child is not null)
                {
                    RewriteNode(child, remoteOrigin, localOrigin, strict);
                }
            }
        }
    }

    private static bool IsUrlTerminator(char character) =>
        char.IsWhiteSpace(character) || character is '"' or '\'' or '<' or '>' or ')' or ']';
}
