using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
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

    private static readonly JsonWriterOptions JsonWriteOptions = new()
    {
        Indented = true,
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
    ///     Redacts <paramref name="text"/>. Valid JSON and JSONC objects and arrays are redacted structurally.
    ///     Custom <paramref name="patterns"/> are case-sensitive literals.
    /// </summary>
    public static EvidenceRedaction Redact(string? text, IReadOnlyList<string>? patterns = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new EvidenceRedaction(text ?? string.Empty, 0);
        }

        if (TryRedactJson(text, patterns, out string json, out int jsonCount, out bool rewritten) == JsonRedactionStatus.Redacted)
        {
            return new EvidenceRedaction(rewritten || jsonCount > 0 ? json : text, jsonCount);
        }

        string plain = RedactPlainText(text, patterns, out int count);
        return new EvidenceRedaction(count == 0 ? text : plain, count);
    }

    /// <summary>
    ///     Redacts text. PNG bytes and other NUL-marked binaries are returned unchanged.
    ///     A UTF-8, UTF-16, or UTF-32 byte order mark is decoded and written back in that encoding
    ///     when a replacement is made. When nothing is redacted, the original buffer is returned
    ///     so a non-UTF-8 log is not rewritten through UTF-8. False when redaction cannot complete
    ///     safely (match timeout, invalid JSON string decoding, or truncated/over-depth JSON);
    ///     the caller must not archive the original bytes.
    /// </summary>
    public static bool TryRedactContent(
        byte[] data,
        bool redact,
        IReadOnlyList<string>? patterns,
        out byte[] stored,
        out int count) =>
        TryRedactContent(data, redact, patterns, out stored, out count, out _);

    /// <summary>
    ///     Same as <see cref="TryRedactContent(byte[], bool, IReadOnlyList{string}?, out byte[], out int)"/>,
    ///     returning a stable <paramref name="failureReason"/> when the content must not be archived.
    /// </summary>
    public static bool TryRedactContent(
        byte[] data,
        bool redact,
        IReadOnlyList<string>? patterns,
        out byte[] stored,
        out int count,
        out string? failureReason) =>
        TryRedactContent(data, redact, patterns, out stored, out count, out failureReason, out _);

    /// <summary>
    ///     Same as <see cref="TryRedactContent(byte[], bool, IReadOnlyList{string}?, out byte[], out int, out string?)"/>,
    ///     also reporting whether the payload was handled as structured JSON/JSONC.
    /// </summary>
    public static bool TryRedactContent(
        byte[] data,
        bool redact,
        IReadOnlyList<string>? patterns,
        out byte[] stored,
        out int count,
        out string? failureReason,
        out bool isStructuredJson)
    {
        stored = data;
        count = 0;
        failureReason = null;
        isStructuredJson = false;
        if (!redact || HasPngSignature(data))
        {
            return true;
        }

        if (TryDecodeMarkedText(data, out string marked, out Encoding encoding))
        {
            bool markedOk = FinishRedaction(
                marked,
                patterns,
                encoding,
                emitPreamble: true,
                out stored,
                out count,
                out failureReason,
                out bool markedRewritten,
                out isStructuredJson);
            if (markedOk && count == 0 && !markedRewritten)
            {
                stored = data;
            }

            return markedOk;
        }

        if (ContainsNul(data))
        {
            return true;
        }

        bool ok = FinishRedaction(
            Encoding.UTF8.GetString(data),
            patterns,
            Encoding.UTF8,
            emitPreamble: false,
            out stored,
            out count,
            out failureReason,
            out bool rewritten,
            out isStructuredJson);
        if (ok && count == 0 && !rewritten)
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

    private enum JsonRedactionStatus
    {
        NotJson,
        Redacted,
        InvalidEncoding,
        UnsafeJson
    }

    /// <summary>
    ///     Redacts a JSON or JSONC object or array structurally, including objects with duplicate property names.
    ///     Returns <see cref="JsonRedactionStatus.NotJson"/> for ordinary non-JSON text,
    ///     <see cref="JsonRedactionStatus.InvalidEncoding"/> when string decoding fails (for example an unpaired
    ///     UTF-16 surrogate escape), and <see cref="JsonRedactionStatus.UnsafeJson"/> when JSON-shaped input cannot
    ///     be safely parsed structurally (for example truncated or deeper than <see cref="MaxJsonDepth"/>).
    ///     When nothing changes and no JSONC comments were stripped, <paramref name="redacted"/> is <paramref name="text"/>
    ///     and <paramref name="rewritten"/> is false.
    /// </summary>
    private static JsonRedactionStatus TryRedactJson(
        string text,
        IReadOnlyList<string>? patterns,
        out string redacted,
        out int count,
        out bool rewritten)
    {
        redacted = text;
        count = 0;
        rewritten = false;
        ReadOnlySpan<char> leading = SkipLeadingWhitespaceAndJsonComments(text.AsSpan());
        if (leading.Length == 0 || (leading[0] != '{' && leading[0] != '['))
        {
            return JsonRedactionStatus.NotJson;
        }

        bool hasComments = false;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                text,
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = true,
                    MaxDepth = MaxJsonDepth
                });
        }
        catch (JsonException)
        {
            try
            {
                document = JsonDocument.Parse(
                    text,
                    new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                        MaxDepth = MaxJsonDepth
                    });
                hasComments = true;
            }
            catch (JsonException)
            {
                return LooksLikeJsonDocument(leading)
                    ? JsonRedactionStatus.UnsafeJson
                    : JsonRedactionStatus.NotJson;
            }
        }

        using (document)
        {
            if (document.RootElement.ValueKind is not JsonValueKind.Object and not JsonValueKind.Array)
            {
                return JsonRedactionStatus.NotJson;
            }

            ArrayBufferWriter<byte> buffer = new();
            using Utf8JsonWriter writer = new(buffer, JsonWriteOptions);
            try
            {
                if (!WriteElement(writer, document.RootElement, patterns, depth: 0, isAuthorization: false, ref count))
                {
                    count = 0;
                    return JsonRedactionStatus.UnsafeJson;
                }
            }
            catch (InvalidOperationException)
            {
                count = 0;
                return JsonRedactionStatus.InvalidEncoding;
            }

            writer.Flush();
            if (count == 0 && !hasComments)
            {
                return JsonRedactionStatus.Redacted;
            }

            rewritten = true;
            redacted = Encoding.UTF8.GetString(buffer.WrittenSpan);
            return JsonRedactionStatus.Redacted;
        }
    }

    private static ReadOnlySpan<char> SkipLeadingWhitespaceAndJsonComments(ReadOnlySpan<char> text)
    {
        int index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            if (index + 1 < text.Length && text[index] == '/' && text[index + 1] == '/')
            {
                index += 2;
                while (index < text.Length && text[index] != '\n' && text[index] != '\r')
                {
                    index++;
                }

                continue;
            }

            if (index + 1 < text.Length && text[index] == '/' && text[index + 1] == '*')
            {
                int end = text[(index + 2)..].IndexOf("*/", StringComparison.Ordinal);
                if (end < 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                index += 2 + end + 2;
                continue;
            }

            break;
        }

        return text[index..];
    }

    private static bool LooksLikeJsonDocument(ReadOnlySpan<char> leading)
    {
        if (leading.Length == 0 || (leading[0] != '{' && leading[0] != '['))
        {
            return false;
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(leading.ToString());
        JsonReaderState state = new(new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            MaxDepth = MaxJsonDepth
        });
        Utf8JsonReader reader = new(utf8, isFinalBlock: false, state);

        try
        {
            if (!reader.Read())
            {
                return false;
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                if (!reader.Read())
                {
                    return StartsWithQuotedOrContainer(leading[1..]);
                }

                return reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.EndObject;
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                if (!reader.Read())
                {
                    return StartsWithQuotedOrContainer(leading[1..]);
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    return true;
                }

                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return !LooksLikeIniSection(leading);
                }

                // EOF before ']' or a second element indicates JSON-shaped input (e.g. '["secret"').
                // A closed single-element bracket header stays on plain text only with positive INI structure
                // (e.g. "[123]\nmode=normal"), so truncated JSONC like '["\u0073ecret"] /*...' fails closed.
                if (!reader.Read())
                {
                    return true;
                }

                return reader.TokenType != JsonTokenType.EndArray || !LooksLikeIniSection(leading);
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static bool StartsWithQuotedOrContainer(ReadOnlySpan<char> remainder)
    {
        ReadOnlySpan<char> trimmed = SkipLeadingWhitespaceAndJsonComments(remainder);
        return !trimmed.IsEmpty && trimmed[0] is '"' or '{' or '[';
    }

    private static bool LooksLikeIniSection(ReadOnlySpan<char> text)
    {
        int lineBreak = text.IndexOfAny('\r', '\n');
        if (lineBreak < 0)
        {
            return false;
        }

        ReadOnlySpan<char> firstLine = text[..lineBreak].Trim();
        if (firstLine.Length < 2 || firstLine[0] != '[' || firstLine[^1] != ']')
        {
            return false;
        }

        ReadOnlySpan<char> rest = text[(lineBreak + 1)..];
        while (!rest.IsEmpty)
        {
            int nextBreak = rest.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line = (nextBreak < 0 ? rest : rest[..nextBreak]).Trim();
            rest = nextBreak < 0 ? ReadOnlySpan<char>.Empty : rest[(nextBreak + 1)..];
            if (line.IsEmpty || line[0] == ';' || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("/*", StringComparison.Ordinal))
            {
                return false;
            }

            int equals = line.IndexOf('=');
            if (equals <= 0)
            {
                return false;
            }

            ReadOnlySpan<char> key = line[..equals].Trim();
            return !key.IsEmpty && key.IndexOfAny("{}[]\"/") < 0;
        }

        return false;
    }

    private static bool WriteElement(
        Utf8JsonWriter writer,
        JsonElement element,
        IReadOnlyList<string>? patterns,
        int depth,
        bool isAuthorization,
        ref int count)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (depth > MaxJsonDepth)
                {
                    return false;
                }

                return WriteObject(writer, element, patterns, depth, ref count);

            case JsonValueKind.Array:
                if (depth > MaxJsonDepth)
                {
                    return false;
                }

                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (!WriteElement(writer, item, patterns, depth + 1, isAuthorization: false, ref count))
                    {
                        return false;
                    }
                }

                writer.WriteEndArray();
                return true;

            case JsonValueKind.String:
            {
                string text = element.GetString() ?? string.Empty;
                int local;
                string redacted = isAuthorization
                    ? RedactAuthorizationText(text, patterns, out local)
                    : RedactPlainText(text, patterns, out local);
                count += local;
                writer.WriteStringValue(local > 0 ? redacted : text);
                return true;
            }

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                if (patterns is { Count: > 0 })
                {
                    string raw = element.GetRawText();
                    int local = 0;
                    string replaced = ReplaceLiterals(raw, patterns, ref local);
                    if (local > 0)
                    {
                        count += local;
                        writer.WriteStringValue(replaced);
                        return true;
                    }
                }

                element.WriteTo(writer);
                return true;

            case JsonValueKind.Null:
                WriteNullValue(writer, patterns, ref count);
                return true;

            default:
                element.WriteTo(writer);
                return true;
        }
    }

    private static void WriteNullValue(Utf8JsonWriter writer, IReadOnlyList<string>? patterns, ref int count)
    {
        if (patterns is { Count: > 0 })
        {
            int local = 0;
            string replaced = ReplaceLiterals("null", patterns, ref local);
            if (local > 0)
            {
                count += local;
                writer.WriteStringValue(replaced);
                return;
            }
        }

        writer.WriteNullValue();
    }

    private static bool WriteObject(
        Utf8JsonWriter writer,
        JsonElement obj,
        IReadOnlyList<string>? patterns,
        int depth,
        ref int count)
    {
        writer.WriteStartObject();
        string[]? renamedKeys = ResolveObjectKeys(obj, patterns, ref count);
        int index = 0;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            string originalName = property.Name;
            string outputName = renamedKeys is not null ? renamedKeys[index] : originalName;
            index++;

            writer.WritePropertyName(outputName);
            if (SensitiveKey.IsMatch(originalName))
            {
                WriteSensitivePropertyValue(writer, property.Value, patterns, ref count);
                continue;
            }

            bool isAuthorization = AuthorizationKey.IsMatch(originalName);
            if (!WritePropertyValue(writer, property.Value, patterns, depth, isAuthorization, ref count))
            {
                return false;
            }
        }

        writer.WriteEndObject();
        return true;
    }

    private static void WriteSensitivePropertyValue(
        Utf8JsonWriter writer,
        JsonElement value,
        IReadOnlyList<string>? patterns,
        ref int count)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            WriteNullValue(writer, patterns, ref count);
            return;
        }

        if (value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), Marker, StringComparison.Ordinal))
        {
            writer.WriteStringValue(Marker);
            return;
        }

        writer.WriteStringValue(Marker);
        count++;
    }

    private static bool WritePropertyValue(
        Utf8JsonWriter writer,
        JsonElement value,
        IReadOnlyList<string>? patterns,
        int depth,
        bool isAuthorization,
        ref int count)
    {
        if (isAuthorization && value.ValueKind == JsonValueKind.Array)
        {
            if (depth + 1 > MaxJsonDepth)
            {
                return false;
            }

            writer.WriteStartArray();
            foreach (JsonElement item in value.EnumerateArray())
            {
                bool itemAuthorization = item.ValueKind == JsonValueKind.String;
                if (!WriteElement(writer, item, patterns, depth + 2, itemAuthorization, ref count))
                {
                    return false;
                }
            }

            writer.WriteEndArray();
            return true;
        }

        return WriteElement(writer, value, patterns, depth + 1, isAuthorization, ref count);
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

    private static string[]? ResolveObjectKeys(JsonElement obj, IReadOnlyList<string>? patterns, ref int count)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return null;
        }

        List<(string Original, string Renamed, bool Changed)>? entries = null;
        int index = 0;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            int local = 0;
            string candidate = ReplaceLiterals(property.Name, patterns, ref local);
            if (local > 0)
            {
                if (entries is null)
                {
                    entries = [];
                    int prefix = 0;
                    foreach (JsonProperty prior in obj.EnumerateObject())
                    {
                        if (prefix++ == index)
                        {
                            break;
                        }

                        entries.Add((prior.Name, prior.Name, false));
                    }
                }

                entries.Add((property.Name, candidate, true));
                count += local;
            }
            else if (entries is not null)
            {
                entries.Add((property.Name, property.Name, false));
            }

            index++;
        }

        if (entries is null)
        {
            return null;
        }

        HashSet<string> used = new(entries.Count, StringComparer.Ordinal);
        for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            if (!entries[entryIndex].Changed)
            {
                used.Add(entries[entryIndex].Original);
            }
        }

        Dictionary<string, string> resolvedByOriginal = new(StringComparer.Ordinal);
        Dictionary<string, int> nextSuffix = new(StringComparer.Ordinal);
        string[] resolved = new string[entries.Count];
        for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            (string original, string renamed, bool changed) = entries[entryIndex];
            if (!changed)
            {
                resolved[entryIndex] = original;
                continue;
            }

            if (!resolvedByOriginal.TryGetValue(original, out string? mapped))
            {
                mapped = ReserveUniqueKey(used, nextSuffix, renamed);
                resolvedByOriginal[original] = mapped;
            }

            resolved[entryIndex] = mapped;
        }

        return resolved;
    }

    private static string ReserveUniqueKey(HashSet<string> used, Dictionary<string, int> nextSuffix, string candidate)
    {
        if (used.Add(candidate))
        {
            return candidate;
        }

        int suffix = nextSuffix.TryGetValue(candidate, out int cursor) ? cursor : 2;
        for (; ; suffix++)
        {
            string disambiguated = $"{candidate}#{suffix}";
            if (used.Add(disambiguated))
            {
                nextSuffix[candidate] = suffix + 1;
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
        out int count,
        out string? failureReason,
        out bool rewritten,
        out bool isStructuredJson)
    {
        rewritten = false;
        isStructuredJson = false;
        try
        {
            EvidenceRedaction redaction;
            if (string.IsNullOrEmpty(text))
            {
                redaction = new EvidenceRedaction(text ?? string.Empty, 0);
            }
            else
            {
                JsonRedactionStatus status = TryRedactJson(text, patterns, out string json, out int jsonCount, out bool jsonRewritten);
                switch (status)
                {
                    case JsonRedactionStatus.Redacted:
                        isStructuredJson = true;
                        rewritten = jsonRewritten;
                        redaction = new EvidenceRedaction(jsonRewritten || jsonCount > 0 ? json : text, jsonCount);
                        break;

                    case JsonRedactionStatus.InvalidEncoding:
                        stored = [];
                        count = 0;
                        failureReason = "redaction_invalid_json";
                        return false;

                    case JsonRedactionStatus.UnsafeJson:
                        stored = [];
                        count = 0;
                        failureReason = "redaction_unsafe_json";
                        return false;

                    default:
                    {
                        string plain = RedactPlainText(text, patterns, out int plainCount);
                        redaction = new EvidenceRedaction(plainCount == 0 ? text : plain, plainCount);
                        break;
                    }
                }
            }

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
            failureReason = null;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            stored = [];
            count = 0;
            failureReason = "redaction_timeout";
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
