using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vestigo.Diagnostics;

/// <summary>Text returned by <see cref="EvidenceRedactor.Redact"/> and how many replacements it made.</summary>
public readonly record struct EvidenceRedaction(string RedactedText, int RedactionCount);

/// <summary>
///     Deterministic, bounded redaction of common secret shapes.
///     Valid JSON objects and arrays are redacted as a tree and written back as JSON.
///     Other text, including JSONC and malformed JSON, uses linear expressions with a match timeout.
///     Caller patterns are literals, not expressions.
///     Binary payloads, including PNG screenshots, are returned unchanged.
/// </summary>
public static class EvidenceRedactor
{
    public const int MaxPatterns = 32;
    public const int MaxPatternLength = 256;
    public const string Marker = "[REDACTED]";

    private const int MaxJsonDepth = 64;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string KeyName =
        "password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|connection[_-]?string|private[_-]?key";

    /// <summary>Identifier characters that may sit before or after <see cref="KeyName"/>. The hyphen stays at the end so it is literal.</summary>
    private const string KeyAffix = "[A-Za-z0-9_.-]*";

    private const string UnquotedSecret = @"[^\s""',;}\]]+";

    /// <summary>Whole property name whose prefix or suffix contains a secret keyword.</summary>
    private static readonly Regex SensitiveKey = Compile($@"(?i)^{KeyAffix}(?:{KeyName}){KeyAffix}$");

    /// <summary>HTTP authorization header property name in a JSON object.</summary>
    private static readonly Regex AuthorizationKey = Compile(@"(?i)^(?:proxy[_-]?)?authorization$");

    /// <summary>Scheme prefix for a Bearer or Basic credential carried by an Authorization JSON property.</summary>
    private static readonly Regex AuthorizationValue = Compile(@"(?i)^(?<prefix>[ \t]*(?:Bearer|Basic)[ \t]+)");

    /// <summary>Escaped JSON header <c>\"Authorization\": \"Bearer …\"</c> or <c>Authorization: \"Bearer …\"</c>.</summary>
    private static readonly Regex BearerEscaped = Compile(
        $@"(?i)(?<prefix>\\?""?\b(?:Proxy-)?Authorization\\?""?[ \t]{{0,16}}:[ \t]{{0,16}}\\""Bearer[ \t]+)(?<secret>(?:[^""\\]|\\.)+?)(?<suffix>\\"")");

    /// <summary>Quoted JSON header <c>"Authorization": "Bearer …"</c> in plain-text fallback.</summary>
    private static readonly Regex BearerQuoted = Compile(
        $@"(?i)(?<prefix>""?\b(?:Proxy-)?Authorization""?[ \t]{{0,16}}:[ \t\r\n]{{0,16}}""Bearer[ \t]+)(?<secret>(?:[^""\\]|\\.)+?)(?<suffix>"")");

    private static readonly Regex Bearer = Compile(
        $@"(?i)(?<prefix>\\?""?\b(?:Proxy-)?Authorization\\?""?[ \t]{{0,16}}:[ \t]{{0,16}}Bearer[ \t]+)(?<secret>\\""(?:[^""\\]|\\.)*\\""|""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|{UnquotedSecret})");

    /// <summary>Escaped JSON header <c>\"Authorization\": \"Basic …\"</c> or <c>Authorization: \"Basic …\"</c>.</summary>
    private static readonly Regex BasicEscaped = Compile(
        $@"(?i)(?<prefix>\\?""?\b(?:Proxy-)?Authorization\\?""?[ \t]{{0,16}}:[ \t]{{0,16}}\\""Basic[ \t]+)(?<secret>(?:[^""\\]|\\.)+?)(?<suffix>\\"")");

    /// <summary>Quoted JSON header <c>"Authorization": "Basic …"</c> in plain-text fallback.</summary>
    private static readonly Regex BasicQuoted = Compile(
        $@"(?i)(?<prefix>""?\b(?:Proxy-)?Authorization""?[ \t]{{0,16}}:[ \t\r\n]{{0,16}}""Basic[ \t]+)(?<secret>(?:[^""\\]|\\.)+?)(?<suffix>"")");

    private static readonly Regex Basic = Compile(
        $@"(?i)(?<prefix>\\?""?\b(?:Proxy-)?Authorization\\?""?[ \t]{{0,16}}:[ \t]{{0,16}}Basic[ \t]+)(?<secret>\\""(?:[^""\\]|\\.)*\\""|""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|{UnquotedSecret})");

    private static readonly Regex ApiKeyHeader = Compile(
        $@"(?i)(?<prefix>\\?""?\b(?:X-API-Key|Api-Key|ApiKey)\\?""?[ \t]{{0,16}}[:=][ \t]{{0,16}})(?<secret>\\""(?:[^""\\]|\\.)*\\""|""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|{UnquotedSecret})");

    private static readonly Regex JsonSecret = Compile(
        $@"(?i)(?<prefix>""{KeyAffix}(?:{KeyName}){KeyAffix}""\s*:\s*)(?<secret>""(?:[^""\\]|\\.)*""|[^,\r\n}}]+)");

    private static readonly Regex ConnectionSecret = Compile(
        $@"(?i)(?<prefix>\b(?:Password|Pwd)[ \t]{{0,16}}=[ \t]{{0,16}})(?<secret>""[^""]*""|'[^']*'|[^;\r\n""']+)");

    private static readonly Regex AssignmentSecret = Compile(
        $@"(?im)(?<prefix>^[ \t]{{0,32}}(?:export[ \t]+){{0,1}}[""']?{KeyAffix}(?:{KeyName}){KeyAffix}[""']?[ \t]{{0,16}}[=:][ \t]{{0,16}})(?<secret>""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|\S+)");

    /// <summary>True for a PNG signature or a buffer that contains a NUL in the first 8 KiB.</summary>
    public static bool IsBinary(ReadOnlySpan<byte> data) => HasPngSignature(data) || ContainsNul(data);

    /// <summary>
    ///     Redacts <paramref name="text"/>. Valid JSON objects and arrays are redacted structurally.
    ///     Custom <paramref name="patterns"/> are case-sensitive literals.
    /// </summary>
    public static EvidenceRedaction Redact(string? text, IReadOnlyList<string>? patterns = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new EvidenceRedaction(text ?? string.Empty, 0);
        }

        if (TryRedactJson(text, patterns, out string json, out int jsonCount))
        {
            return new EvidenceRedaction(jsonCount == 0 ? text : json, jsonCount);
        }

        string plain = RedactPlainText(text, patterns, out int count);
        return new EvidenceRedaction(count == 0 ? text : plain, count);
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
            string suffix = match.Groups["suffix"].Success ? match.Groups["suffix"].Value : string.Empty;
            return match.Groups["prefix"].Value + Mask(secret) + suffix;
        });
        count = local;
        return replaced;
    }

    /// <summary>Line-oriented redaction for logs, env files, JSONC, duplicate-key JSON, and malformed JSON.</summary>
    private static string RedactPlainText(string text, IReadOnlyList<string>? patterns, out int count)
    {
        count = 0;
        string current = Replace(BearerEscaped, text, ref count);
        current = Replace(BearerQuoted, current, ref count);
        current = Replace(Bearer, current, ref count);
        current = Replace(BasicEscaped, current, ref count);
        current = Replace(BasicQuoted, current, ref count);
        current = Replace(Basic, current, ref count);
        current = Replace(ApiKeyHeader, current, ref count);
        current = Replace(JsonSecret, current, ref count);
        current = Replace(ConnectionSecret, current, ref count);
        current = Replace(AssignmentSecret, current, ref count);
        current = ReplaceLiterals(current, patterns, ref count);
        return current;
    }

    /// <summary>
    ///     Redacts a JSON object or array in place. False for non-JSON, JSONC, malformed JSON,
    ///     duplicate-name JSON objects, or a tree deeper than <see cref="MaxJsonDepth"/> so the
    ///     caller can fall back to text. When nothing changes, <paramref name="redacted"/> is
    ///     <paramref name="text"/>.
    /// </summary>
    private static bool TryRedactJson(string text, IReadOnlyList<string>? patterns, out string redacted, out int count)
    {
        redacted = text;
        count = 0;
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(
                text,
                new JsonNodeOptions { PropertyNameCaseInsensitive = false },
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false
                });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }

        if (node is not JsonObject and not JsonArray)
        {
            return false;
        }

        try
        {
            if (!TryRedactContainer(node, patterns, depth: 0, ref count))
            {
                count = 0;
                return false;
            }
        }
        catch (ArgumentException)
        {
            // JsonObject throws ArgumentException lazily when materializing an object with duplicate property names.
            count = 0;
            return false;
        }

        if (count == 0)
        {
            return true;
        }

        redacted = node.ToJsonString(JsonWriteOptions);
        return true;
    }

    private static bool TryRedactContainer(JsonNode node, IReadOnlyList<string>? patterns, int depth, ref int count)
    {
        if (depth > MaxJsonDepth)
        {
            return false;
        }

        if (node is JsonObject obj)
        {
            string[] names = new string[obj.Count];
            int nameCount = 0;
            foreach (KeyValuePair<string, JsonNode?> property in obj)
            {
                names[nameCount++] = property.Key;
            }

            for (int index = 0; index < nameCount; index++)
            {
                string name = names[index];
                if (SensitiveKey.IsMatch(name))
                {
                    if (MaskSensitiveProperty(obj, name))
                    {
                        count++;
                    }

                    continue;
                }

                bool isAuthorization = AuthorizationKey.IsMatch(name);
                if (!TryRedactProperty(obj, name, patterns, depth, isAuthorization, ref count))
                {
                    return false;
                }
            }

            if (patterns is { Count: > 0 })
            {
                RedactObjectKeys(obj, names, nameCount, patterns, ref count);
            }

            return true;
        }

        if (node is JsonArray array)
        {
            for (int index = 0; index < array.Count; index++)
            {
                if (!TryRedactElement(array, index, patterns, depth, isAuthorization: false, ref count))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MaskSensitiveProperty(JsonObject obj, string name)
    {
        JsonNode? current = obj[name];
        if (current is null)
        {
            return false;
        }

        if (current is JsonValue value && value.TryGetValue<string>(out string? text) && text == Marker)
        {
            return false;
        }

        obj[name] = JsonValue.Create(Marker);
        return true;
    }

    private static bool TryRedactProperty(
        JsonObject obj,
        string name,
        IReadOnlyList<string>? patterns,
        int depth,
        bool isAuthorization,
        ref int count)
    {
        JsonNode? child = obj[name];
        if (child is null)
        {
            return true;
        }

        if (child is JsonValue value)
        {
            if (TryRedactScalar(value, patterns, isAuthorization, out JsonNode? replacement, out int local))
            {
                obj[name] = replacement;
                count += local;
            }

            return true;
        }

        if (isAuthorization && child is JsonArray headerValues)
        {
            if (depth + 1 > MaxJsonDepth)
            {
                return false;
            }

            for (int index = 0; index < headerValues.Count; index++)
            {
                if (!TryRedactElement(headerValues, index, patterns, depth + 1, isAuthorization: true, ref count))
                {
                    return false;
                }
            }

            return true;
        }

        return TryRedactContainer(child, patterns, depth + 1, ref count);
    }

    private static bool TryRedactElement(
        JsonArray array,
        int index,
        IReadOnlyList<string>? patterns,
        int depth,
        bool isAuthorization,
        ref int count)
    {
        JsonNode? child = array[index];
        if (child is null)
        {
            return true;
        }

        if (child is JsonValue value)
        {
            if (TryRedactScalar(value, patterns, isAuthorization, out JsonNode? replacement, out int local))
            {
                array[index] = replacement;
                count += local;
            }

            return true;
        }

        return TryRedactContainer(child, patterns, depth + 1, ref count);
    }

    private static bool TryRedactScalar(
        JsonValue value,
        IReadOnlyList<string>? patterns,
        bool isAuthorization,
        out JsonNode? replacement,
        out int local)
    {
        if (value.TryGetValue<string>(out string? text) && text is not null)
        {
            string redacted = isAuthorization
                ? RedactAuthorizationText(text, patterns, out local)
                : RedactPlainText(text, patterns, out local);
            if (local > 0)
            {
                replacement = JsonValue.Create(redacted);
                return true;
            }

            replacement = null;
            return false;
        }

        if (patterns is null || patterns.Count == 0)
        {
            local = 0;
            replacement = null;
            return false;
        }

        string raw = value.ToJsonString(JsonWriteOptions);
        local = 0;
        string replaced = ReplaceLiterals(raw, patterns, ref local);
        if (local > 0)
        {
            replacement = JsonValue.Create(replaced);
            return true;
        }

        replacement = null;
        return false;
    }

    private static string RedactAuthorizationText(string text, IReadOnlyList<string>? patterns, out int count)
    {
        Match match = AuthorizationValue.Match(text);
        if (match.Success)
        {
            string prefix = match.Groups["prefix"].Value;
            string remainder = text[match.Length..];
            string trimmed = remainder.TrimEnd(' ', '\t');
            if (trimmed.Length > 0)
            {
                string suffix = remainder[trimmed.Length..];
                int local = 0;
                string redactedPrefix = ReplaceLiterals(prefix, patterns, ref local);
                if (!IsAlreadyRedacted(trimmed))
                {
                    local++;
                    count = local;
                    return redactedPrefix + Mask(trimmed) + suffix;
                }

                count = local;
                return local > 0 ? redactedPrefix + trimmed + suffix : text;
            }
        }

        return RedactPlainText(text, patterns, out count);
    }

    private static void RedactObjectKeys(
        JsonObject obj,
        string[] names,
        int nameCount,
        IReadOnlyList<string> patterns,
        ref int count)
    {
        string[]? renamed = null;
        int added = 0;
        for (int index = 0; index < nameCount; index++)
        {
            int local = 0;
            string candidate = ReplaceLiterals(names[index], patterns, ref local);
            if (local == 0)
            {
                continue;
            }

            if (renamed is null)
            {
                renamed = new string[nameCount];
                Array.Copy(names, renamed, nameCount);
            }

            renamed[index] = candidate;
            added += local;
        }

        if (renamed is null)
        {
            return;
        }

        count += added;
        HashSet<string> used = new(nameCount, StringComparer.Ordinal);
        for (int index = 0; index < nameCount; index++)
        {
            if (string.Equals(renamed[index], names[index], StringComparison.Ordinal))
            {
                used.Add(names[index]);
            }
        }

        KeyValuePair<string, JsonNode?>[] entries = new KeyValuePair<string, JsonNode?>[nameCount];
        for (int index = 0; index < nameCount; index++)
        {
            string original = names[index];
            JsonNode? value = obj[original];
            obj.Remove(original);

            string finalKey = renamed[index];
            if (!string.Equals(finalKey, original, StringComparison.Ordinal))
            {
                finalKey = ReserveUniqueKey(used, finalKey);
            }

            entries[index] = new KeyValuePair<string, JsonNode?>(finalKey, value);
        }

        for (int index = 0; index < nameCount; index++)
        {
            obj.Add(entries[index].Key, entries[index].Value);
        }
    }

    private static string ReserveUniqueKey(HashSet<string> used, string candidate)
    {
        if (used.Add(candidate))
        {
            return candidate;
        }

        for (int suffix = 2; ; suffix++)
        {
            string disambiguated = $"{candidate}#{suffix}";
            if (used.Add(disambiguated))
            {
                return disambiguated;
            }
        }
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

    private static bool IsAlreadyRedacted(string secret) => Unwrap(secret) == Marker;

    private static string Unwrap(string secret)
    {
        if (HasEscapedQuotes(secret))
        {
            return secret[2..^2];
        }

        if (secret.Length >= 2 && ((secret[0] == '"' && secret[^1] == '"') || (secret[0] == '\'' && secret[^1] == '\'')))
        {
            return secret[1..^1];
        }

        return secret;
    }

    private static string Mask(string secret)
    {
        if (HasEscapedQuotes(secret))
        {
            return "\\\"" + Marker + "\\\"";
        }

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

    private static bool HasEscapedQuotes(string secret) =>
        secret.Length >= 4
        && secret[0] == '\\'
        && secret[1] == '"'
        && secret[^2] == '\\'
        && secret[^1] == '"';
}
