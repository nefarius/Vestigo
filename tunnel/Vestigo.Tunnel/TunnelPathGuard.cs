namespace Vestigo.Tunnel;

public static class TunnelPathGuard
{
    public static bool IsAllowed(string path)
    {
        // Check the path at every HTTP boundary, after that boundary's own parsing.
        // Do not admit ambiguous separators or dot segments at an upstream proxy.
        if (path.Length == 0 || path[0] != '/' || path.Contains("//", StringComparison.Ordinal) ||
            path.Any(c => c is '\\' or '?' or '#' || char.IsControl(c)))
            return false;
        foreach (string segment in path.Split('/'))
        {
            string value = segment;
            for (int pass = 0; ; pass++)
            {
                if (value is "." or ".." || value.Any(c => c is '/' or '\\' || char.IsControl(c)))
                    return false;
                string decoded = Uri.UnescapeDataString(value);
                if (decoded == value) break;
                if (pass == 3) return false;
                value = decoded;
            }
        }

        return path.Equals("/mcp", StringComparison.OrdinalIgnoreCase) ||
               Under(path, "/files/") ||
               Under(path, "/desktop/shares/") ||
               Under(path, "/system/logon/consent/") ||
               (Under(path, "/_content/MudBlazor/") &&
                (path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith(".woff", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool Under(string path, string prefix) =>
        path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
