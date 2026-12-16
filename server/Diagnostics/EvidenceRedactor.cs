using System.Text;
using System.Text.RegularExpressions;

namespace Vestigo.Diagnostics;

/// <summary>Text returned by <see cref="EvidenceRedactor.Redact"/> and how many replacements it made.</summary>
public readonly record struct EvidenceRedaction(string RedactedText, int RedactionCount);

/// <summary>
///     Deterministic, bounded redaction of common secret shapes.
///     Every expression is linear and has a match timeout. Caller patterns are literals, not expressions.
///     Binary payloads, including PNG screenshots, are returned unchanged.
/// </summary>
public static class EvidenceRedactor
{
    public const int MaxPatterns = 32;
    public const int MaxPatternLength = 256;
    public const string Marker = "[REDACTED]";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const string KeyName =
        "password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|connection[_-]?string|private[_-]?key";

    private static readonly Regex Bearer = Compile(
        $@"(?i)(?<prefix>\bAuthorization[ \t]{{0,16}}:[ \t]{{0,16}}Bearer[ \t]+)(?<secret>\S+)");

    private static readonly Regex Basic = Compile(
        $@"(?i)(?<prefix>\bAuthorization[ \t]{{0,16}}:[ \t]{{0,16}}Basic[ \t]+)(?<secret>\S+)");

    private static readonly Regex ApiKeyHeader = Compile(
        $@"(?i)(?<prefix>\b(?:X-API-Key|Api-Key|ApiKey)[ \t]{{0,16}}[:=][ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|\S+)");

    private static readonly Regex JsonSecret = Compile(
        $@"(?i)(?<prefix>""(?:{KeyName})""[ \t]{{0,16}}:[ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|[^,\r\n}}]+)");

    private static readonly Regex ConnectionSecret = Compile(
        $@"(?i)(?<prefix>\b(?:Password|Pwd)[ \t]{{0,16}}=[ \t]{{0,16}})(?<secret>""[^""]*""|'[^']*'|[^;\r\n""']+)");

    private static readonly Regex AssignmentSecret = Compile(
        $@"(?im)(?<prefix>^[ \t]{{0,32}}(?:export[ \t]+){{0,1}}[""']?(?:{KeyName})[""']?[ \t]{{0,16}}[=:][ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|\S+)");

    /// <summary>True for a PNG signature or a buffer that contains a NUL in the first 8 KiB.</summary>
    public static bool IsBinary(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8
            && data[0] == 0x89
            && data[1] == (byte)'P'
            && data[2] == (byte)'N'
            && data[3] == (byte)'G'
            && data[4] == 0x0D
            && data[5] == 0x0A
            && data[6] == 0x1A
            && data[7] == 0x0A)
        {
            return true;
        }

        int scanned = Math.Min(data.Length, 8192);
        for (int index = 0; index < scanned; index++)
        {
            if (data[index] == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Redacts <paramref name="text"/>. Custom <paramref name="patterns"/> are case-sensitive literals.</summary>
    public static EvidenceRedaction Redact(string? text, IReadOnlyList<string>? patterns = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new EvidenceRedaction(text ?? string.Empty, 0);
        }

        int count = 0;
        string current = Replace(Bearer, text, ref count);
        current = Replace(Basic, current, ref count);
        current = Replace(ApiKeyHeader, current, ref count);
        current = Replace(JsonSecret, current, ref count);
        current = Replace(ConnectionSecret, current, ref count);
        current = Replace(AssignmentSecret, current, ref count);
        current = ReplaceLiterals(current, patterns, ref count);
        return new EvidenceRedaction(current, count);
    }

    /// <summary>
    ///     Redacts UTF-8 text. Binary buffers are returned as the same array with a zero count.
    ///     False when a match timeout fires; the caller must not archive the original bytes.
    /// </summary>
    public static bool TryRedactContent(
        byte[] data,
        bool redact,
        IReadOnlyList<string>? patterns,
        out byte[] stored,
        out int count)
    {
        stored = data;
        count = 0;
        if (!redact || IsBinary(data))
        {
            return true;
        }

        try
        {
            EvidenceRedaction redaction = Redact(Encoding.UTF8.GetString(data), patterns);
            stored = Encoding.UTF8.GetBytes(redaction.RedactedText);
            count = redaction.RedactionCount;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            stored = [];
            return false;
        }
    }

    private static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeout);

    private static string Replace(Regex expression, string text, ref int count)
    {
        int local = count;
        string replaced = expression.Replace(text, match =>
        {
            string secret = match.Groups["secret"].Value;
            if (IsAlreadyRedacted(secret))
            {
                return match.Value;
            }

            local++;
            return match.Groups["prefix"].Value + Mask(secret);
        });
        count = local;
        return replaced;
    }

    private static string ReplaceLiterals(string text, IReadOnlyList<string>? patterns, ref int count)
    {
        if (patterns is null || patterns.Count == 0 || text.Length == 0)
        {
            return text;
        }

        int limit = Math.Min(patterns.Count, MaxPatterns);
        string current = text;
        for (int index = 0; index < limit; index++)
        {
            string pattern = patterns[index];
            if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxPatternLength || pattern == Marker)
            {
                continue;
            }

            int start = 0;
            StringBuilder? builder = null;
            while (start <= current.Length - pattern.Length)
            {
                int found = current.IndexOf(pattern, start, StringComparison.Ordinal);
                if (found < 0)
                {
                    break;
                }

                builder ??= new StringBuilder(current.Length);
                builder.Append(current, start, found - start);
                builder.Append(Marker);
                count++;
                start = found + pattern.Length;
            }

            if (builder is not null)
            {
                builder.Append(current, start, current.Length - start);
                current = builder.ToString();
            }
        }

        return current;
    }

    private static bool IsAlreadyRedacted(string secret)
    {
        string inner = secret;
        if (inner.Length >= 2 && ((inner[0] == '"' && inner[^1] == '"') || (inner[0] == '\'' && inner[^1] == '\'')))
        {
            inner = inner[1..^1];
        }

        return inner == Marker;
    }

    private static string Mask(string secret)
    {
        if (secret.Length >= 2 && secret[0] == '"' && secret[^1] == '"')
        {
            return "\"" + Marker + "\"";
        }

        if (secret.Length >= 2 && secret[0] == '\'' && secret[^1] == '\'')
        {
            return "'" + Marker + "'";
        }

        return Marker;
    }
}
