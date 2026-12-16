using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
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

    /// <summary>Identifier characters that may sit before or after <see cref="KeyName"/>. The hyphen stays at the end so it is literal.</summary>
    private const string KeyAffix = "[A-Za-z0-9_.-]*";

    private const string UnquotedSecret = @"[^\s""',;}\]]+";

    private static readonly Regex Bearer = Compile(
        $@"(?i)(?<prefix>\bAuthorization[ \t]{{0,16}}:[ \t]{{0,16}}Bearer[ \t]+)(?<secret>{UnquotedSecret})");

    private static readonly Regex Basic = Compile(
        $@"(?i)(?<prefix>\bAuthorization[ \t]{{0,16}}:[ \t]{{0,16}}Basic[ \t]+)(?<secret>{UnquotedSecret})");

    private static readonly Regex ApiKeyHeader = Compile(
        $@"(?i)(?<prefix>\b(?:X-API-Key|Api-Key|ApiKey)[ \t]{{0,16}}[:=][ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|{UnquotedSecret})");

    private static readonly Regex JsonSecret = Compile(
        $@"(?i)(?<prefix>""{KeyAffix}(?:{KeyName}){KeyAffix}""\s*:\s*)(?<secret>""(?:[^""\\]|\\.)*""|[^,\r\n}}]+)");

    private static readonly Regex ConnectionSecret = Compile(
        $@"(?i)(?<prefix>\b(?:Password|Pwd)[ \t]{{0,16}}=[ \t]{{0,16}})(?<secret>""[^""]*""|'[^']*'|[^;\r\n""']+)");

    private static readonly Regex AssignmentSecret = Compile(
        $@"(?im)(?<prefix>^[ \t]{{0,32}}(?:export[ \t]+){{0,1}}[""']?{KeyAffix}(?:{KeyName}){KeyAffix}[""']?[ \t]{{0,16}}[=:][ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|\S+)");

    /// <summary>True for a PNG signature or a buffer that contains a NUL in the first 8 KiB.</summary>
    public static bool IsBinary(ReadOnlySpan<byte> data) => HasPngSignature(data) || ContainsNul(data);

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
    ///     Redacts text. PNG bytes and other NUL-marked binaries are returned unchanged.
    ///     A UTF-8, UTF-16, or UTF-32 byte order mark is decoded and written back in that encoding
    ///     when a replacement is made. When nothing is redacted, the original buffer is returned
    ///     so a non-UTF-8 log is not rewritten through UTF-8. False when a match timeout fires;
    ///     the caller must not archive the original bytes.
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
        if (!redact || HasPngSignature(data))
        {
            return true;
        }

        if (TryDecodeMarkedText(data, out string marked, out Encoding encoding))
        {
            bool markedOk = FinishRedaction(marked, patterns, encoding, emitPreamble: true, out stored, out count);
            if (markedOk && count == 0)
            {
                stored = data;
            }

            return markedOk;
        }

        if (ContainsNul(data))
        {
            return true;
        }

        bool ok = FinishRedaction(Encoding.UTF8.GetString(data), patterns, Encoding.UTF8, emitPreamble: false, out stored, out count);
        if (ok && count == 0)
        {
            stored = data;
        }

        return ok;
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

    /// <summary>
    ///     Replaces every caller literal in one left-to-right scan of <paramref name="text"/>.
    ///     Each input character is consumed at most once. At a given offset the longest literal wins.
    ///     Text inserted for a match, including <see cref="Marker"/>, is never searched.
    ///     Each accepted caller literal also contributes its JSON-escaped forms. Those derived forms
    ///     do not count toward <see cref="MaxPatterns"/>.
    /// </summary>
    private static string ReplaceLiterals(string text, IReadOnlyList<string>? patterns, ref int count)
    {
        if (patterns is null || patterns.Count == 0 || text.Length == 0)
        {
            return text;
        }

        int limit = Math.Min(patterns.Count, MaxPatterns);
        List<string> literals = new(limit * 3);
        for (int index = 0; index < limit; index++)
        {
            string pattern = patterns[index];
            if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxPatternLength || pattern == Marker)
            {
                continue;
            }

            AddLiteral(literals, pattern);
            AddLiteral(literals, JsonEncodedText.Encode(pattern, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
            AddLiteral(literals, JsonEncodedText.Encode(pattern).ToString());
        }

        if (literals.Count == 0)
        {
            return text;
        }

        literals.Sort(static (left, right) =>
        {
            int byLength = right.Length.CompareTo(left.Length);
            return byLength != 0 ? byLength : string.CompareOrdinal(left, right);
        });

        StringBuilder? builder = null;
        int cursor = 0;
        for (int index = 0; index < text.Length;)
        {
            int matched = 0;
            for (int patternIndex = 0; patternIndex < literals.Count; patternIndex++)
            {
                string pattern = literals[patternIndex];
                if (index <= text.Length - pattern.Length
                    && text.AsSpan(index, pattern.Length).SequenceEqual(pattern))
                {
                    matched = pattern.Length;
                    break;
                }
            }

            if (matched == 0)
            {
                index++;
                continue;
            }

            builder ??= new StringBuilder(text.Length);
            builder.Append(text, cursor, index - cursor);
            builder.Append(Marker);
            count++;
            index += matched;
            cursor = index;
        }

        if (builder is null)
        {
            return text;
        }

        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    private static void AddLiteral(List<string> literals, string candidate)
    {
        if (candidate.Length == 0 || candidate == Marker)
        {
            return;
        }

        for (int seen = 0; seen < literals.Count; seen++)
        {
            if (string.Equals(literals[seen], candidate, StringComparison.Ordinal))
            {
                return;
            }
        }

        literals.Add(candidate);
    }

    private static bool FinishRedaction(
        string text,
        IReadOnlyList<string>? patterns,
        Encoding encoding,
        bool emitPreamble,
        out byte[] stored,
        out int count)
    {
        try
        {
            EvidenceRedaction redaction = Redact(text, patterns);
            byte[] body = encoding.GetBytes(redaction.RedactedText);
            if (!emitPreamble)
            {
                stored = body;
            }
            else
            {
                byte[] preamble = encoding.GetPreamble();
                stored = new byte[preamble.Length + body.Length];
                preamble.CopyTo(stored, 0);
                body.CopyTo(stored, preamble.Length);
            }

            count = redaction.RedactionCount;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            stored = [];
            count = 0;
            return false;
        }
    }

    private static bool HasPngSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 8
        && data[0] == 0x89
        && data[1] == (byte)'P'
        && data[2] == (byte)'N'
        && data[3] == (byte)'G'
        && data[4] == 0x0D
        && data[5] == 0x0A
        && data[6] == 0x1A
        && data[7] == 0x0A;

    private static bool ContainsNul(ReadOnlySpan<byte> data)
    {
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

    /// <summary>Decodes a BOM-marked UTF-8, UTF-16, or UTF-32 buffer. The preamble is not part of <paramref name="text"/>.</summary>
    private static bool TryDecodeMarkedText(ReadOnlySpan<byte> data, out string text, out Encoding encoding)
    {
        text = string.Empty;
        encoding = Encoding.UTF8;
        int preambleLength;
        if (StartsWith(data, 0x00, 0x00, 0xFE, 0xFF))
        {
            encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            preambleLength = 4;
        }
        else if (StartsWith(data, 0xFF, 0xFE, 0x00, 0x00))
        {
            encoding = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
            preambleLength = 4;
        }
        else if (StartsWith(data, 0xEF, 0xBB, 0xBF))
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            preambleLength = 3;
        }
        else if (StartsWith(data, 0xFE, 0xFF))
        {
            encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
            preambleLength = 2;
        }
        else if (StartsWith(data, 0xFF, 0xFE))
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            preambleLength = 2;
        }
        else
        {
            return false;
        }

        text = encoding.GetString(data[preambleLength..]);
        return true;
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, byte first, byte second) =>
        data.Length >= 2 && data[0] == first && data[1] == second;

    private static bool StartsWith(ReadOnlySpan<byte> data, byte first, byte second, byte third) =>
        data.Length >= 3 && data[0] == first && data[1] == second && data[2] == third;

    private static bool StartsWith(ReadOnlySpan<byte> data, byte first, byte second, byte third, byte fourth) =>
        data.Length >= 4 && data[0] == first && data[1] == second && data[2] == third && data[3] == fourth;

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
