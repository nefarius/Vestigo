using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Diagnostics;
using Vestigo.EventLogs;
using Vestigo.Files;
using Vestigo.Hosting;
using Vestigo.Jobs;
using Vestigo.Modules;
using Vestigo.Security;
using Vestigo.Services;
using Vestigo.Software;
using Vestigo.SystemInfo;

namespace Vestigo.Server.Tests;

public sealed class DiagnosticBundleTests : IDisposable
{
    private const string Token = "vestigo-bundle-token-7f3c9a";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vestigo-bundle-" + Guid.NewGuid().ToString("N"));

    public DiagnosticBundleTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Tool_UsesStructuredContent()
    {
        McpServerToolAttribute attribute = typeof(DiagnosticBundleTools)
            .GetMethod(nameof(DiagnosticBundleTools.CollectDiagnosticBundle))!
            .GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.Equal("collect_diagnostic_bundle", attribute.Name);
        Assert.True(attribute.UseStructuredContent);
    }

    [Fact]
    public async Task Gate_StaysOffUntilEnabled()
    {
        Harness harness = Create(allow: false);
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            wait: 0);

        Assert.Equal("evidence_bundles_disabled", result.ErrorCode);
        Assert.False(File.Exists(ZipPath()));
    }

    [Fact]
    public async Task Gate_StaysOffWhenAllowEvidenceBundlesIsUnset()
    {
        Assert.False(new VestigoOptions().Diagnostics.AllowEvidenceBundles);
        Harness harness = Create(allow: null);
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            wait: 0);

        Assert.Equal("evidence_bundles_disabled", result.ErrorCode);
        Assert.False(File.Exists(ZipPath()));
        Assert.Empty(harness.Jobs.List());
    }

    [Fact]
    public async Task EmptySelection_IsRejected()
    {
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle("out:evidence.zip", wait: 0);

        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.False(File.Exists(ZipPath()));
    }

    [Fact]
    public async Task Overwrite_RefusesThenReplaces()
    {
        string zip = ZipPath();
        await File.WriteAllTextAsync(zip, "old-zip");
        Harness harness = Create();

        OperationResult<CollectDiagnosticBundleResult> refused = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("note.txt", "hello")],
            wait: 5);
        Assert.Equal("already_exists", refused.ErrorCode);
        Assert.Equal("old-zip", await File.ReadAllTextAsync(zip));

        OperationResult<CollectDiagnosticBundleResult> replaced = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("note.txt", "hello")],
            overwrite: true,
            wait: 5);
        Assert.True(replaced.Success, replaced.Error);
        Assert.Equal(JobState.Succeeded, replaced.Value!.Job.State);
        byte[] written = await File.ReadAllBytesAsync(zip);
        Assert.Equal((byte)'P', written[0]);
        Assert.Equal((byte)'K', written[1]);
        Assert.NotEqual("old-zip", Encoding.UTF8.GetString(written));
    }

    [Fact]
    public async Task FreeSpace_RefusesWhenTheReserveIsMissing()
    {
        Harness harness = Create(free: 10);
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            wait: 5);

        Assert.Equal("insufficient_disk_space", result.ErrorCode);
        Assert.False(File.Exists(ZipPath()));

        Harness unknown = Create(free: null);
        OperationResult<CollectDiagnosticBundleResult> unread = await unknown.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            wait: 5);
        Assert.Equal("disk_space_unknown", unread.ErrorCode);
    }

    [Fact]
    public void Redactor_CoversHeadersJsonConnectionStringsAndLiterals()
    {
        EvidenceRedaction bearer = EvidenceRedactor.Redact("Authorization: Bearer abc.def.ghi");
        Assert.Equal(1, bearer.RedactionCount);
        Assert.Contains("Authorization: Bearer [REDACTED]", bearer.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("abc.def.ghi", bearer.RedactedText, StringComparison.Ordinal);

        EvidenceRedaction basic = EvidenceRedactor.Redact("Authorization: Basic dXNlcjpwYXNz");
        Assert.Equal(1, basic.RedactionCount);
        Assert.DoesNotContain("dXNlcjpwYXNz", basic.RedactedText, StringComparison.Ordinal);

        EvidenceRedaction header = EvidenceRedactor.Redact("X-API-Key: live-key");
        Assert.Equal(1, header.RedactionCount);
        Assert.Contains("X-API-Key: [REDACTED]", header.RedactedText, StringComparison.Ordinal);

        const string json = """{"password":"hunter2","apiKey":"key-1","token":"tok-1","secret":"sec-1"}""";
        EvidenceRedaction secrets = EvidenceRedactor.Redact(json);
        Assert.Equal(4, secrets.RedactionCount);
        Assert.DoesNotContain("hunter2", secrets.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("key-1", secrets.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-1", secrets.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("sec-1", secrets.RedactedText, StringComparison.Ordinal);

        EvidenceRedaction connection = EvidenceRedactor.Redact("Server=db;Password=s3cret;User=sa");
        Assert.Equal(1, connection.RedactionCount);
        Assert.Contains("Password=[REDACTED]", connection.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", connection.RedactedText, StringComparison.Ordinal);

        EvidenceRedaction custom = EvidenceRedactor.Redact("note super-secret-value end", ["super-secret-value"]);
        Assert.Equal(1, custom.RedactionCount);
        Assert.Equal("note [REDACTED] end", custom.RedactedText);

        EvidenceRedaction singleLine = EvidenceRedactor.Redact("""{"password":"hunter2"}""");
        Assert.Equal(1, singleLine.RedactionCount);
        Assert.DoesNotContain("hunter2", singleLine.RedactedText, StringComparison.Ordinal);
        EvidenceRedaction multiline = EvidenceRedactor.Redact("{\"password\":\n\"hunter2\"}");
        Assert.Equal(1, multiline.RedactionCount);
        Assert.DoesNotContain("hunter2", multiline.RedactedText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", multiline.RedactedText, StringComparison.Ordinal);
        EvidenceRedaction crlf = EvidenceRedactor.Redact("{\"password\":\r\n\"hunter2\"}");
        Assert.Equal(1, crlf.RedactionCount);
        Assert.DoesNotContain("hunter2", crlf.RedactedText, StringComparison.Ordinal);

        string[] literals = new string[64];
        for (int index = 0; index < 32; index++)
        {
            literals[index * 2] = "E";
            literals[(index * 2) + 1] = "D";
        }

        EvidenceRedaction one = EvidenceRedactor.Redact("E", literals);
        Assert.Equal(EvidenceRedactor.Marker, one.RedactedText);
        Assert.Equal(1, one.RedactionCount);
        string manyInput = new string('E', 8);
        EvidenceRedaction many = EvidenceRedactor.Redact(manyInput, literals);
        Assert.Equal(8, many.RedactionCount);
        Assert.Equal(string.Concat(Enumerable.Repeat(EvidenceRedactor.Marker, 8)), many.RedactedText);
        Assert.Equal(8 * EvidenceRedactor.Marker.Length, many.RedactedText.Length);
        EvidenceRedaction longest = EvidenceRedactor.Redact("super-secret", ["secret", "super-secret"]);
        Assert.Equal(EvidenceRedactor.Marker, longest.RedactedText);
        Assert.Equal(1, longest.RedactionCount);

        string combined = bearer.RedactedText + "\n" + json + "\nServer=db;Password=s3cret;User=sa\nsuper-secret-value";
        EvidenceRedaction all = EvidenceRedactor.Redact(
            "Authorization: Bearer abc.def.ghi\n" + json + "\nServer=db;Password=s3cret;User=sa\nsuper-secret-value",
            ["super-secret-value"]);
        Assert.Equal(1 + 4 + 1 + 1, all.RedactionCount);
        Assert.DoesNotContain("hunter2", all.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", all.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", all.RedactedText, StringComparison.Ordinal);
        _ = combined;

        const string entry = """{"message":"Authorization: Bearer abc.def","note":"Authorization: Basic dXNlcjpwYXNz","header":"X-API-Key: live-key"}""";
        EvidenceRedaction jsonEntry = EvidenceRedactor.Redact(entry);
        Assert.Equal(3, jsonEntry.RedactionCount);
        Assert.DoesNotContain("abc.def", jsonEntry.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNz", jsonEntry.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("live-key", jsonEntry.RedactedText, StringComparison.Ordinal);
        JsonNode parsed = JsonNode.Parse(jsonEntry.RedactedText)!;
        Assert.Equal("Authorization: Bearer [REDACTED]", parsed["message"]!.GetValue<string>());
        Assert.Equal("Authorization: Basic [REDACTED]", parsed["note"]!.GetValue<string>());
        Assert.Equal("X-API-Key: [REDACTED]", parsed["header"]!.GetValue<string>());
    }

    [Fact]
    public void Redactor_RedactsSecretKeysWithIdentifierAffixes()
    {
        AssertAssignment("DB_PASSWORD=dummy-val-1", "DB_PASSWORD=[REDACTED]");
        AssertAssignment("STRIPE_API_KEY=dummy-val-1", "STRIPE_API_KEY=[REDACTED]");
        AssertAssignment("PASSWORD_FILE=dummy-val-1", "PASSWORD_FILE=[REDACTED]");
        AssertAssignment("export DB_PASSWORD=dummy-val-1", "export DB_PASSWORD=[REDACTED]");

        AssertJsonProperty("""{"authToken":"dummy-val-1"}""", "authToken");
        AssertJsonProperty("""{"accessToken":"dummy-val-1"}""", "accessToken");
        AssertJsonProperty("""{"dbPassword":"dummy-val-1"}""", "dbPassword");
        AssertJsonProperty("""{"stripe_api_key":"dummy-val-1"}""", "stripe_api_key");
        AssertJsonProperty("""{"tokenValue":"dummy-val-1"}""", "tokenValue");
        AssertJsonProperty("""{"dbPasswordHash":"dummy-val-1"}""", "dbPasswordHash");

        static void AssertAssignment(string input, string expected)
        {
            EvidenceRedaction redacted = EvidenceRedactor.Redact(input);
            Assert.Equal(1, redacted.RedactionCount);
            Assert.Equal(expected, redacted.RedactedText);
            Assert.DoesNotContain("dummy-val-1", redacted.RedactedText, StringComparison.Ordinal);
        }

        static void AssertJsonProperty(string json, string property)
        {
            EvidenceRedaction redacted = EvidenceRedactor.Redact(json);
            Assert.Equal(1, redacted.RedactionCount);
            Assert.DoesNotContain("dummy-val-1", redacted.RedactedText, StringComparison.Ordinal);
            JsonNode parsed = JsonNode.Parse(redacted.RedactedText)!;
            Assert.Equal(EvidenceRedactor.Marker, parsed[property]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Redactor_RedactsJsonEscapedLiteralsInServiceSoftwareAndEventEntries()
    {
        const string literal = """amp&plus+apos'quot"end""";
        string strict = JsonEncodedText.Encode(literal).ToString();
        string relaxed = JsonEncodedText.Encode(literal, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        Assert.Contains("\\u0026", strict, StringComparison.Ordinal);
        Assert.Contains("\\u002B", strict, StringComparison.Ordinal);
        Assert.Contains("\\u0027", strict, StringComparison.Ordinal);
        Assert.Contains("\\u0022", strict, StringComparison.Ordinal);
        Assert.Equal("""amp&plus+apos'quot\"end""", relaxed);

        EvidenceRedaction plain = EvidenceRedactor.Redact("note " + literal + " end", [literal]);
        Assert.Equal("note " + EvidenceRedactor.Marker + " end", plain.RedactedText);
        Assert.Equal(1, plain.RedactionCount);

        string strictService = "{\"name\":\"Fixture\",\"displayName\":\"" + strict + "\"}";
        EvidenceRedaction strictRedacted = EvidenceRedactor.Redact(strictService, [literal]);
        Assert.DoesNotContain(strict, strictRedacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(literal, strictRedacted.RedactedText, StringComparison.Ordinal);
        JsonNode strictParsed = JsonNode.Parse(strictRedacted.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, strictParsed["displayName"]!.GetValue<string>());

        string relaxedEvent = "{\"message\":\"" + relaxed + "\"}";
        EvidenceRedaction relaxedRedacted = EvidenceRedactor.Redact(relaxedEvent, [literal]);
        Assert.DoesNotContain(relaxed, relaxedRedacted.RedactedText, StringComparison.Ordinal);
        JsonNode relaxedParsed = JsonNode.Parse(relaxedRedacted.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, relaxedParsed["message"]!.GetValue<string>());

        List<string> capped = [];
        for (int index = 0; index < EvidenceRedactor.MaxPatterns - 1; index++)
        {
            capped.Add("filler-" + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture));
        }

        capped.Add(literal);
        Assert.Equal(EvidenceRedactor.MaxPatterns, capped.Count);
        string strictSoftware = "{\"name\":\"Bundle Fixture\",\"uninstallString\":\"" + strict + "\"}";
        EvidenceRedaction cappedRedacted = EvidenceRedactor.Redact(strictSoftware, capped);
        Assert.DoesNotContain(strict, cappedRedacted.RedactedText, StringComparison.Ordinal);
        JsonNode cappedParsed = JsonNode.Parse(cappedRedacted.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, cappedParsed["uninstallString"]!.GetValue<string>());

        Harness harness = Create(
            embeddedLiteral: literal,
            softwarePublisher: "Amp & Plus + Apos'",
            configure: options =>
            {
                options.Modules["Software"] = new ModuleSettings { Enabled = true };
                options.Modules["Services"] = new ModuleSettings { Enabled = true };
                options.Modules["EventLog"] = new ModuleSettings { Enabled = true };
            });
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSoftware: true,
            includeServices: true,
            eventLogs: [new DiagnosticEventLogSpec("Application")],
            redactPatterns: [literal],
            wait: 10);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string software = ReadEntry(archive, "system/software.json");
        string services = ReadEntry(archive, "system/services.json");
        string eventJson = ReadEntry(archive, "events/00-Application.json");
        AssertRedactedEntry(software, "items", "uninstallString");
        AssertRedactedEntry(services, "items", "displayName");
        AssertRedactedEntry(eventJson, "events", "message");
        Assert.Contains("Amp & Plus + Apos'", software, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u0026", software, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u002B", software, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u0027", software, StringComparison.Ordinal);

        void AssertRedactedEntry(string json, string arrayName, string property)
        {
            Assert.DoesNotContain(literal, json, StringComparison.Ordinal);
            Assert.DoesNotContain(relaxed, json, StringComparison.Ordinal);
            Assert.DoesNotContain(strict, json, StringComparison.Ordinal);
            JsonNode parsed = JsonNode.Parse(json)!;
            Assert.Equal(EvidenceRedactor.Marker, parsed[arrayName]![0]![property]!.GetValue<string>());
        }
    }

    [Fact]
    public void Redactor_LeavesPngBytesUntouched()
    {
        byte[] png = new byte[8 + "password=hunter2"u8.Length];
        png[0] = 0x89;
        png[1] = (byte)'P';
        png[2] = (byte)'N';
        png[3] = (byte)'G';
        png[4] = 0x0D;
        png[5] = 0x0A;
        png[6] = 0x1A;
        png[7] = 0x0A;
        "password=hunter2"u8.CopyTo(png.AsSpan(8));

        Assert.True(EvidenceRedactor.IsBinary(png));
        Assert.True(EvidenceRedactor.TryRedactContent(png, redact: true, ["password=hunter2"], out byte[] stored, out int count));
        Assert.Equal(0, count);
        Assert.Same(png, stored);
    }

    [Fact]
    public void Redactor_KeepsJsonDelimitersAroundHeaderSecrets()
    {
        const string entry = """{"message": "Authorization: Bearer abc.def", "level": "Error"}""";
        EvidenceRedaction redacted = EvidenceRedactor.Redact(entry);
        Assert.Equal(1, redacted.RedactionCount);
        Assert.DoesNotContain("abc.def", redacted.RedactedText, StringComparison.Ordinal);
        JsonNode parsed = JsonNode.Parse(redacted.RedactedText)!;
        Assert.Equal("Authorization: Bearer [REDACTED]", parsed["message"]!.GetValue<string>());

        JsonNode basic = JsonNode.Parse(EvidenceRedactor.Redact("""{"message": "Authorization: Basic dXNlcjpwYXNz", "ok": true}""").RedactedText)!;
        Assert.Equal("Authorization: Basic [REDACTED]", basic["message"]!.GetValue<string>());

        JsonNode header = JsonNode.Parse(EvidenceRedactor.Redact("""{"message": "X-API-Key: live-key", "ok": true}""").RedactedText)!;
        Assert.Equal("X-API-Key: [REDACTED]", header["message"]!.GetValue<string>());
    }

    [Fact]
    public void Redactor_RedactsJsonStructuresAndPreservesValidJson()
    {
        const string literal = """p&ss+word'"1""";
        const string json = """
            {
              "apiKeys": ["key-a", "key-b"],
              "dbPassword": {"user": "u", "pass": "p"},
              "pinToken": 123456,
              "message": "normal",
              "note": "p&ss+word'\"1",
              "untouched": null,
              "already": "[REDACTED]"
            }
            """;

        EvidenceRedaction redacted = EvidenceRedactor.Redact(json, [literal]);
        Assert.True(redacted.RedactionCount >= 4);
        Assert.DoesNotContain("key-a", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("key-b", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(literal, redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("p&ss+word", redacted.RedactedText, StringComparison.Ordinal);

        JsonNode parsed = JsonNode.Parse(redacted.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, parsed["apiKeys"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["dbPassword"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["pinToken"]!.GetValue<string>());
        Assert.Equal("normal", parsed["message"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["note"]!.GetValue<string>());
        Assert.Null(parsed["untouched"]);
        Assert.Equal(EvidenceRedactor.Marker, parsed["already"]!.GetValue<string>());

        byte[] clean = """{"message":"hello","ok":true}"""u8.ToArray();
        Assert.True(EvidenceRedactor.TryRedactContent(clean, redact: true, patterns: null, out byte[] stored, out int count));
        Assert.Equal(0, count);
        Assert.Same(clean, stored);
    }

    [Fact]
    public void Redactor_RedactsEscapedHeadersInNonJsonLines()
    {
        const string namedSecret = "line-secret-1";
        const string colonSecret = "line-secret-2";
        const string bearerSecret = "bearer-dummy-2";
        const string basicSecret = "basic-dummy-2";

        string named = @"prefix \""X-API-Key\"": \""" + namedSecret + @"\"" suffix";
        string colon = @"X-API-Key: \""" + colonSecret + @"\""";
        string bearer = @"\""Authorization\"": \""Bearer " + bearerSecret + @"\""";
        string basic = @"Authorization: \""Basic " + basicSecret + @"\""";
        string truncated = "{\"message\":\"X-API-Key: \\\"" + colonSecret + "\\\"\"";

        EvidenceRedaction namedResult = EvidenceRedactor.Redact(named);
        EvidenceRedaction colonResult = EvidenceRedactor.Redact(colon);
        EvidenceRedaction bearerResult = EvidenceRedactor.Redact(bearer);
        EvidenceRedaction basicResult = EvidenceRedactor.Redact(basic);
        EvidenceRedaction truncatedResult = EvidenceRedactor.Redact(truncated);

        Assert.DoesNotContain(namedSecret, namedResult.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(colonSecret, colonResult.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(bearerSecret, bearerResult.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(basicSecret, basicResult.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain(colonSecret, truncatedResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains(EvidenceRedactor.Marker, namedResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains(EvidenceRedactor.Marker, colonResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("X-API-Key", colonResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("Bearer", bearerResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("Basic", basicResult.RedactedText, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_PreservesOriginalBytesWhenNothingIsRedacted()
    {
        byte[] original = [0x63, 0x61, 0x66, 0xE9];
        Assert.True(EvidenceRedactor.TryRedactContent(original, redact: true, patterns: null, out byte[] stored, out int count));
        Assert.Equal(0, count);
        Assert.Same(original, stored);
        Assert.Equal(0xE9, stored[^1]);
    }

    [Fact]
    public void Redactor_RedactsAuthorizationHeaderPropertiesInJson()
    {
        const string json = """
            {
              "headers": {
                "Authorization": "Bearer eyJ.secret.1",
                "Proxy-Authorization": "Basic dXNlcjpwYXNz",
                "Accept": "application/json"
              },
              "multi": {
                "Authorization": ["Bearer arr-tok-1", "Basic YXJyOnBhc3M="]
              },
              "authorization": {
                "mode": "rbac",
                "enabled": true
              },
              "authorizationMode": "windows",
              "already": {
                "Authorization": "Bearer [REDACTED]"
              }
            }
            """;

        EvidenceRedaction redacted = EvidenceRedactor.Redact(json);
        Assert.Equal(4, redacted.RedactionCount);
        Assert.DoesNotContain("eyJ.secret.1", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNz", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("arr-tok-1", redacted.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("YXJyOnBhc3M=", redacted.RedactedText, StringComparison.Ordinal);

        JsonNode parsed = JsonNode.Parse(redacted.RedactedText)!;
        Assert.Equal("Bearer [REDACTED]", parsed["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("Basic [REDACTED]", parsed["headers"]!["Proxy-Authorization"]!.GetValue<string>());
        Assert.Equal("application/json", parsed["headers"]!["Accept"]!.GetValue<string>());
        Assert.Equal("Bearer [REDACTED]", parsed["multi"]!["Authorization"]![0]!.GetValue<string>());
        Assert.Equal("Basic [REDACTED]", parsed["multi"]!["Authorization"]![1]!.GetValue<string>());
        Assert.Equal("rbac", parsed["authorization"]!["mode"]!.GetValue<string>());
        Assert.True(parsed["authorization"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("windows", parsed["authorizationMode"]!.GetValue<string>());
        Assert.Equal("Bearer [REDACTED]", parsed["already"]!["Authorization"]!.GetValue<string>());

        EvidenceRedaction idempotent = EvidenceRedactor.Redact(redacted.RedactedText);
        Assert.Equal(0, idempotent.RedactionCount);

        EvidenceRedaction noDoubleMask = EvidenceRedactor.Redact("""{"Authorization":"Bearer tok-1"}""", ["REDACTED"]);
        Assert.Equal(1, noDoubleMask.RedactionCount);
        Assert.Equal("Bearer [REDACTED]", JsonNode.Parse(noDoubleMask.RedactedText)!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public void Redactor_AppliesCallerLiteralsToJsonScalarsAndPropertyNames()
    {
        EvidenceRedaction numberObject = EvidenceRedactor.Redact("""{"pin":424242,"ok":true}""", ["424242"]);
        Assert.Equal(1, numberObject.RedactionCount);
        Assert.DoesNotContain("424242", numberObject.RedactedText, StringComparison.Ordinal);
        JsonNode parsedObject = JsonNode.Parse(numberObject.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, parsedObject["pin"]!.GetValue<string>());
        Assert.True(parsedObject["ok"]!.GetValue<bool>());

        EvidenceRedaction numberArray = EvidenceRedactor.Redact("""[424242,14242429,true]""", ["424242"]);
        Assert.Equal(2, numberArray.RedactionCount);
        Assert.DoesNotContain("424242", numberArray.RedactedText, StringComparison.Ordinal);
        JsonNode parsedArray = JsonNode.Parse(numberArray.RedactedText)!;
        Assert.Equal(EvidenceRedactor.Marker, parsedArray[0]!.GetValue<string>());
        Assert.Equal("1[REDACTED]9", parsedArray[1]!.GetValue<string>());
        Assert.True(parsedArray[2]!.GetValue<bool>());

        const string keyJson = """
            {
              "tenant-424242": "ok",
              "user-alice": 1,
              "user-bob": 2,
              "secret-424242": "hunter2"
            }
            """;
        EvidenceRedaction keyed = EvidenceRedactor.Redact(keyJson, ["424242", "alice", "bob"]);
        Assert.Equal(5, keyed.RedactionCount);
        Assert.DoesNotContain("424242", keyed.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", keyed.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("bob", keyed.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", keyed.RedactedText, StringComparison.Ordinal);

        JsonObject parsedKeys = JsonNode.Parse(keyed.RedactedText)!.AsObject();
        Assert.Equal("ok", parsedKeys["tenant-[REDACTED]"]!.GetValue<string>());
        Assert.Equal(1, parsedKeys["user-[REDACTED]"]!.GetValue<int>());
        Assert.Equal(2, parsedKeys["user-[REDACTED]#2"]!.GetValue<int>());
        Assert.Equal(EvidenceRedactor.Marker, parsedKeys["secret-[REDACTED]"]!.GetValue<string>());

        EvidenceRedaction nullObject = EvidenceRedactor.Redact("""{"value":null,"password":null,"keep":1}""", ["null"]);
        Assert.Equal(2, nullObject.RedactionCount);
        JsonObject parsedNullObj = JsonNode.Parse(nullObject.RedactedText)!.AsObject();
        Assert.Equal(EvidenceRedactor.Marker, parsedNullObj["value"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsedNullObj["password"]!.GetValue<string>());
        Assert.Equal(1, parsedNullObj["keep"]!.GetValue<int>());

        EvidenceRedaction nullArray = EvidenceRedactor.Redact("""[null,1]""", ["null"]);
        Assert.Equal(1, nullArray.RedactionCount);
        JsonArray parsedNullArray = JsonNode.Parse(nullArray.RedactedText)!.AsArray();
        Assert.Equal(EvidenceRedactor.Marker, parsedNullArray[0]!.GetValue<string>());
        Assert.Equal(1, parsedNullArray[1]!.GetValue<int>());
    }

    [Fact]
    public async Task Bundle_ArchivesDuplicateNameJsonWithoutFailingAndStillRedacts()
    {
        const string duplicateJson = """
            {
              "apiKeys": ["key-a", "key-b"],
              "meta": {
                "x": 1,
                "x": 2
              },
              "password": "first-secret",
              "password": "second-secret",
              "Authorization": "Bearer dup-bearer-token",
              "pin": 424242
            }
            """;

        EvidenceRedaction direct = EvidenceRedactor.Redact(duplicateJson, ["424242"]);
        Assert.Equal(5, direct.RedactionCount);
        Assert.DoesNotContain("key-a", direct.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("key-b", direct.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("first-secret", direct.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("second-secret", direct.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("dup-bearer-token", direct.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("424242", direct.RedactedText, StringComparison.Ordinal);
        using (JsonDocument parsed = JsonDocument.Parse(direct.RedactedText))
        {
            Assert.Equal(EvidenceRedactor.Marker, parsed.RootElement.GetProperty("apiKeys").GetString());
            Assert.Equal("Bearer [REDACTED]", parsed.RootElement.GetProperty("Authorization").GetString());
            Assert.Equal(EvidenceRedactor.Marker, parsed.RootElement.GetProperty("pin").GetString());
        }

        string file = TextFile("duplicate.json", duplicateJson);
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [file],
            redact: true,
            redactPatterns: ["424242"],
            wait: 10);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);

        using ZipArchive zip = ZipFile.OpenRead(ZipPath());
        ZipArchiveEntry entry = Assert.Single(zip.Entries, item => item.FullName.StartsWith("files/", StringComparison.Ordinal));
        string archived = ReadEntry(zip, entry.FullName);
        Assert.DoesNotContain("key-a", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("key-b", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("first-secret", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("second-secret", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("dup-bearer-token", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("424242", archived, StringComparison.Ordinal);
        Assert.Contains(EvidenceRedactor.Marker, archived, StringComparison.Ordinal);

        using JsonDocument archivedDoc = JsonDocument.Parse(archived);
        List<(string Name, int Value)> metaEntries = [];
        foreach (JsonProperty member in archivedDoc.RootElement.GetProperty("meta").EnumerateObject())
        {
            metaEntries.Add((member.Name, member.Value.GetInt32()));
        }

        Assert.Equal([("x", 1), ("x", 2)], metaEntries);
    }

    [Fact]
    public void Redactor_DisambiguatesManyCollidingRenamedKeysLinearly()
    {
        const string reservedJson = """{"user-[REDACTED]#2":-1,"user-alice":1,"user-bob":2}""";
        EvidenceRedaction reserved = EvidenceRedactor.Redact(reservedJson, ["alice", "bob"]);
        Assert.Equal(2, reserved.RedactionCount);
        JsonObject reservedObj = JsonNode.Parse(reserved.RedactedText)!.AsObject();
        Assert.Equal(-1, reservedObj["user-[REDACTED]#2"]!.GetValue<int>());
        Assert.Equal(1, reservedObj["user-[REDACTED]"]!.GetValue<int>());
        Assert.Equal(2, reservedObj["user-[REDACTED]#3"]!.GetValue<int>());

        const string repeatedKeyJson = """{"user-alice":1,"user-alice":2,"user-bob":3}""";
        EvidenceRedaction repeated = EvidenceRedactor.Redact(repeatedKeyJson, ["alice", "bob"]);
        Assert.Equal(3, repeated.RedactionCount);
        using (JsonDocument repeatedDoc = JsonDocument.Parse(repeated.RedactedText))
        {
            List<(string Name, int Value)> entries = [];
            foreach (JsonProperty prop in repeatedDoc.RootElement.EnumerateObject())
            {
                entries.Add((prop.Name, prop.Value.GetInt32()));
            }

            Assert.Equal([("user-[REDACTED]", 1), ("user-[REDACTED]", 2), ("user-[REDACTED]#2", 3)], entries);
            Assert.Equal(2, repeatedDoc.RootElement.GetProperty("user-[REDACTED]").GetInt32());
            Assert.Equal(3, repeatedDoc.RootElement.GetProperty("user-[REDACTED]#2").GetInt32());
        }

        StringBuilder builder = new();
        builder.Append('{');
        for (int index = 0; index < 2000; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append("\"user-");
            builder.Append(index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            builder.Append("\":\"ok\"");
        }

        builder.Append('}');
        string[] digits = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];

        EvidenceRedaction redacted = EvidenceRedactor.Redact(builder.ToString(), digits);
        Assert.Equal(8000, redacted.RedactionCount);
        JsonObject parsed = JsonNode.Parse(redacted.RedactedText)!.AsObject();
        Assert.Equal(2000, parsed.Count);
    }

    [Fact]
    public async Task Bundle_FailsInvalidSurrogateJsonItemWithoutAbortingBundle()
    {
        string note = TextFile("note.txt", "password=hunter2\n");
        string validSurrogate = TextFile("valid.json", """{"emoji":"\uD83D\uDE00","token":"tok-1"}""");
        string badValue = TextFile("bad-value.json", """{"secret":"\uD800"}""");
        string badKey = TextFile("bad-key.json", """{"\uD800":"val"}""");

        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [note, validSurrogate, badValue, badKey],
            redact: true,
            wait: 10);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);

        using ZipArchive zip = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(zip, "manifest.json"))!;
        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "note.txt")));
        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "valid.json")));
        Assert.Equal("failed", Status(manifest, EntryPath(manifest, "bad-value.json")));
        Assert.Equal("redaction_invalid_json", Reason(manifest, EntryPath(manifest, "bad-value.json")));
        Assert.Equal("failed", Status(manifest, EntryPath(manifest, "bad-key.json")));
        Assert.Equal("redaction_invalid_json", Reason(manifest, EntryPath(manifest, "bad-key.json")));
        Assert.Null(zip.GetEntry(EntryPath(manifest, "bad-value.json")));
        Assert.Null(zip.GetEntry(EntryPath(manifest, "bad-key.json")));

        JsonNode validParsed = JsonNode.Parse(ReadEntry(zip, EntryPath(manifest, "valid.json")))!;
        Assert.Equal("\U0001F600", validParsed["emoji"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, validParsed["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bundle_RejectsTruncatedAndOverDepthJsonWithoutLeakingCredentials()
    {
        string truncatedJson = TextFile(
            "truncated.json",
            "{\"apiKeys\":[\"key-a\",\"key-b\"],\"pad\":\"" + new string('A', 8192) + "\"}");
        string deepJson = TextFile(
            "deep.json",
            "{\"apiKeys\":[\"deep-a\",\"deep-b\"],\"nest\":" + new string('[', 70) + "1" + new string(']', 70) + "}");
        string bracketLog = TextFile("app.log", "[2026-12-16 12:00:00] INFO password=log-secret\n");
        string iniFile = TextFile("settings.ini", "[auth]\npassword=ini-secret\n");
        string braceLog = TextFile("brace.log", "{timestamp} INFO password=brace-secret\n");

        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [truncatedJson, deepJson, bracketLog, iniFile, braceLog],
            maxFileBytes: 4096,
            redact: true,
            wait: 10);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);

        using ZipArchive zip = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(zip, "manifest.json"))!;
        Assert.Equal("failed", Status(manifest, EntryPath(manifest, "truncated.json")));
        Assert.Equal("redaction_unsafe_json", Reason(manifest, EntryPath(manifest, "truncated.json")));
        Assert.Null(zip.GetEntry(EntryPath(manifest, "truncated.json")));

        Assert.Equal("failed", Status(manifest, EntryPath(manifest, "deep.json")));
        Assert.Equal("redaction_unsafe_json", Reason(manifest, EntryPath(manifest, "deep.json")));
        Assert.Null(zip.GetEntry(EntryPath(manifest, "deep.json")));

        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "app.log")));
        Assert.DoesNotContain("log-secret", ReadEntry(zip, EntryPath(manifest, "app.log")), StringComparison.Ordinal);

        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "settings.ini")));
        Assert.DoesNotContain("ini-secret", ReadEntry(zip, EntryPath(manifest, "settings.ini")), StringComparison.Ordinal);

        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "brace.log")));
        Assert.DoesNotContain("brace-secret", ReadEntry(zip, EntryPath(manifest, "brace.log")), StringComparison.Ordinal);

        string allArchived = string.Join('\n', zip.Entries.Select(item => ReadEntry(zip, item.FullName)));
        Assert.DoesNotContain("key-a", allArchived, StringComparison.Ordinal);
        Assert.DoesNotContain("key-b", allArchived, StringComparison.Ordinal);
        Assert.DoesNotContain("deep-a", allArchived, StringComparison.Ordinal);
        Assert.DoesNotContain("deep-b", allArchived, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_HandlesLeadingJsoncCommentsStripsCommentSecretsAndKeepsNumericIniOnTextPath()
    {
        string leadingJsonc = "// header comment with secret=top-secret\n/* block comment */\n{\"apiKeys\":[\"key-1\",\"key-2\"],\"mode\":\"ok\"}";
        Assert.True(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(leadingJsonc),
            redact: true,
            patterns: ["top-secret"],
            out byte[] leadingStored,
            out int leadingCount,
            out string? leadingFailure,
            out bool leadingStructured));
        Assert.Null(leadingFailure);
        Assert.True(leadingStructured);
        Assert.True(leadingCount >= 1);
        string leadingText = Encoding.UTF8.GetString(leadingStored);
        Assert.DoesNotContain("top-secret", leadingText, StringComparison.Ordinal);
        Assert.DoesNotContain("key-1", leadingText, StringComparison.Ordinal);
        Assert.DoesNotContain("key-2", leadingText, StringComparison.Ordinal);
        JsonNode leadingParsed = JsonNode.Parse(leadingText)!;
        Assert.Equal(EvidenceRedactor.Marker, leadingParsed["apiKeys"]!.GetValue<string>());
        Assert.Equal("ok", leadingParsed["mode"]!.GetValue<string>());

        string commentOnlySecret = "{\n  // caller-only-secret\n  \"mode\": \"normal\"\n}";
        Assert.True(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(commentOnlySecret),
            redact: true,
            patterns: ["caller-only-secret"],
            out byte[] commentOnlyStored,
            out int commentOnlyCount,
            out string? commentOnlyFailure,
            out bool commentOnlyStructured));
        Assert.Null(commentOnlyFailure);
        Assert.True(commentOnlyStructured);
        Assert.Equal(0, commentOnlyCount);
        string commentOnlyText = Encoding.UTF8.GetString(commentOnlyStored);
        Assert.DoesNotContain("caller-only-secret", commentOnlyText, StringComparison.Ordinal);
        Assert.Equal("normal", JsonNode.Parse(commentOnlyText)!["mode"]!.GetValue<string>());

        // Comment-free unchanged JSON remains byte-exact.
        byte[] exactJson = Encoding.UTF8.GetBytes("{\"mode\":\"normal\",  \"n\": 1}");
        Assert.True(EvidenceRedactor.TryRedactContent(
            exactJson,
            redact: true,
            patterns: ["unused-literal"],
            out byte[] exactStored,
            out int exactCount,
            out string? exactFailure,
            out bool exactStructured));
        Assert.Null(exactFailure);
        Assert.True(exactStructured);
        Assert.Equal(0, exactCount);
        Assert.Equal(exactJson, exactStored);

        // Truncated JSONC with leading comment still fails closed.
        string truncatedLeadingJsonc = "// header\n{\"apiKeys\":[\"key-1\"";
        Assert.False(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(truncatedLeadingJsonc),
            redact: true,
            patterns: null,
            out _,
            out _,
            out string? truncatedFailure,
            out _));
        Assert.Equal("redaction_unsafe_json", truncatedFailure);

        // Single-value JSONC array followed by a truncated trailing block comment also fails closed
        // instead of falling back to plain text where escaped literals could survive.
        string truncatedTrailingCommentJsonc = "[\"\\u0073ample-value\"] /* truncated comment";
        Assert.False(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(truncatedTrailingCommentJsonc),
            redact: true,
            patterns: ["sample-value"],
            out _,
            out _,
            out string? trailingCommentFailure,
            out _));
        Assert.Equal("redaction_unsafe_json", trailingCommentFailure);

        // Truncated single-scalar JSON arrays (missing ']' or cut mid-string) also fail closed.
        foreach (string truncatedArray in new[] { "[\"secret\"", "[\"\\u0073ample-value", "{\"apiKe" })
        {
            Assert.False(EvidenceRedactor.TryRedactContent(
                Encoding.UTF8.GetBytes(truncatedArray),
                redact: true,
                patterns: ["secret", "sample-value"],
                out _,
                out _,
                out string? arrayFailure,
                out _));
            Assert.Equal("redaction_unsafe_json", arrayFailure);
        }

        // Numeric and quoted INI section headers stay on the plain-text path.
        string numericIni = "[123]\nmode=normal\npassword=num-ini-secret\n";
        Assert.True(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(numericIni),
            redact: true,
            patterns: null,
            out byte[] numericStored,
            out int numericCount,
            out string? numericFailure,
            out bool numericStructured));
        Assert.Null(numericFailure);
        Assert.False(numericStructured);
        Assert.Equal(1, numericCount);
        Assert.DoesNotContain("num-ini-secret", Encoding.UTF8.GetString(numericStored), StringComparison.Ordinal);

        string quotedIni = "[\"section\"]\npassword=quoted-ini-secret\n";
        Assert.True(EvidenceRedactor.TryRedactContent(
            Encoding.UTF8.GetBytes(quotedIni),
            redact: true,
            patterns: null,
            out byte[] quotedStored,
            out int quotedCount,
            out string? quotedFailure,
            out bool quotedStructured));
        Assert.Null(quotedFailure);
        Assert.False(quotedStructured);
        Assert.Equal(1, quotedCount);
        Assert.DoesNotContain("quoted-ini-secret", Encoding.UTF8.GetString(quotedStored), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bundle_SkipsRedactedJsonThatExpandsPastBundleBudgetInsteadOfTruncatingMidJson()
    {
        // Fill almost the entire content budget (MaxBundleBytes minus the 1/8 manifest reserve) with a plain
        // text file, then add a compact JSON file that fits the remaining bytes before redaction but expands
        // past the budget once indented and literal-redacted with [REDACTED].
        int maxBundleBytes = 64 * 1024;
        int contentBudget = maxBundleBytes - (maxBundleBytes / 8);
        string filler = TextFile("filler.txt", new string('x', contentBudget - 36));
        string compactJson = TextFile("small.json", "{\"a\":\"z\",\"b\":\"z\",\"c\":\"z\"}");

        Harness harness = Create(configure: options =>
        {
            options.Diagnostics.MaxBundleBytes = maxBundleBytes;
        });

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [filler, compactJson],
            maxFileBytes: maxBundleBytes,
            redact: true,
            redactPatterns: ["z"],
            wait: 10);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);

        using ZipArchive zip = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(zip, "manifest.json"))!;
        Assert.Equal("collected", Status(manifest, EntryPath(manifest, "filler.txt")));
        Assert.Equal("skipped", Status(manifest, EntryPath(manifest, "small.json")));
        Assert.Equal("bundle_budget", Reason(manifest, EntryPath(manifest, "small.json")));
        Assert.Null(zip.GetEntry(EntryPath(manifest, "small.json")));
    }

    [Fact]
    public async Task Bundle_PlainTextBudgetTruncationPreservesCompleteUtf8CharacterAtBoundary()
    {
        int maxBundleBytes = 64 * 1024;
        int contentBudget = maxBundleBytes - (maxBundleBytes / 8);
        // Leave exactly 16 bytes for the second file; after redacting "z" -> "[REDACTED]" (10 bytes),
        // "café=" (6 bytes) + "[REDACTED]" (10 bytes) = 16 bytes, ending right after 'é' when cut at 5 bytes ("café" = 5 bytes).
        string filler = TextFile("filler.txt", new string('x', contentBudget - 5));
        string utf8Text = TextFile("note.txt", "caf\u00E9=z");

        Harness harness = Create(configure: options =>
        {
            options.Diagnostics.MaxBundleBytes = maxBundleBytes;
        });

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [filler, utf8Text],
            maxFileBytes: maxBundleBytes,
            redact: true,
            redactPatterns: ["z"],
            wait: 10);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);

        using ZipArchive zip = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(zip, "manifest.json"))!;
        string notePath = EntryPath(manifest, "note.txt");
        Assert.Equal("truncated", Status(manifest, notePath));
        Assert.Equal("bundle_budget", Reason(manifest, notePath));
        string stored = ReadEntry(zip, notePath);
        Assert.Equal("caf\u00E9", stored);
        Assert.DoesNotContain('\uFFFD', stored);
    }

    [Fact]
    public async Task Bundle_WritesManifestHashesAndRedactsText()
    {
        string note = TextFile("note.txt", "password=hunter2\nAuthorization: Bearer abc.def\n");
        byte[] png = Png("password=hunter2");
        string picture = Path.Combine(_root, "picture.png");
        await File.WriteAllBytesAsync(picture, png);
        Harness harness = Create(
            platform: new BundlePlatform(),
            configure: options =>
            {
                options.Modules["Desktop"] = new ModuleSettings { Enabled = true };
                options.Desktop.AllowScreenshots = true;
            });
        OperationResult<JobInfo> job = harness.Jobs.Start("fixture", "fixture", (context, _) =>
        {
            context.WriteLine("password=hunter2");
            return Task.FromResult(0);
        });
        await harness.Jobs.WaitAsync(job.Value!.Id, TimeSpan.FromSeconds(5), CancellationToken.None);

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            includeSoftware: true,
            includeServices: true,
            jobIds: [job.Value.Id],
            files: [note, "out:picture.png"],
            eventLogs: [new DiagnosticEventLogSpec("Application", DateTimeOffset.UnixEpoch, 10, ["Error"])],
            includeScreenshot: true,
            redactPatterns: ["super-secret-value"],
            wait: 10);

        Assert.True(result.Success, result.Error);
        CollectDiagnosticBundleResult bundle = result.Value!;
        Assert.Equal(JobState.Succeeded, bundle.Job.State);
        Assert.False(bundle.StillRunning);
        Assert.False(bundle.TimedOut);
        Assert.NotNull(bundle.Download);
        Assert.True(bundle.Download!.SingleUse);
        Assert.Contains("ticket=", bundle.Download.Url, StringComparison.Ordinal);
        Assert.True(bundle.RedactionsApplied > 0);
        Assert.Equal(HashFile(ZipPath()), bundle.BundleSha256);
        Assert.Equal(new FileInfo(ZipPath()).Length, bundle.BundleBytes);

        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal(1, manifest["schemaVersion"]!.GetValue<int>());
        Assert.Equal(Environment.MachineName, manifest["hostName"]!.GetValue<string>());
        Assert.True(manifest["redacted"]!.GetValue<bool>());
        Assert.Equal(bundle.RedactionsApplied, manifest["totalRedactions"]!.GetValue<int>());
        Assert.Equal(bundle.ItemCounts!["collected"], manifest["itemCounts"]!["collected"]!.GetValue<int>());

        int redactions = 0;
        foreach (JsonNode? item in manifest["items"]!.AsArray())
        {
            string status = item!["status"]!.GetValue<string>();
            string archivePath = item["archivePath"]!.GetValue<string>();
            redactions += item["redactionsApplied"]!.GetValue<int>();
            if (status is "collected" or "truncated")
            {
                byte[] bytes = ReadEntryBytes(archive, archivePath);
                Assert.Equal(item["bytes"]!.GetValue<long>(), bytes.LongLength);
                Assert.Equal(item["sha256"]!.GetValue<string>(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                if (!archivePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    string text = Encoding.UTF8.GetString(bytes);
                    Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("abc.def", text, StringComparison.Ordinal);
                    Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
                }
            }
        }

        Assert.Equal(bundle.RedactionsApplied, redactions);
        Assert.Equal(png, ReadEntryBytes(archive, EntryPath(manifest, "picture.png")));
        Assert.Equal(png, ReadEntryBytes(archive, "desktop/screenshot.png"));
        string archived = string.Join('\n', archive.Entries.Select(entry => ReadEntry(archive, entry.FullName)));
        Assert.DoesNotContain(Token, archived, StringComparison.Ordinal);
        Assert.Contains("BUNDLE-HOST", ReadEntry(archive, "system/host-capabilities.json"), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ReadEntry(archive, "system/software.json"), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ReadEntry(archive, "jobs/00-" + job.Value.Id + "/output.txt"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisabledCollectors_AreSkippedWithoutBypassingPolicy()
    {
        string plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        await File.WriteAllTextAsync(Path.Combine(plugins, "secret.txt"), "password=hunter2");
        Harness harness = Create(configure: options =>
        {
            options.Plugins.Root = plugins;
            options.Desktop.AllowScreenshots = true;
            options.Modules["Software"] = new ModuleSettings { Enabled = false };
            options.Modules["Services"] = new ModuleSettings { Enabled = false };
            options.Modules["Processes"] = new ModuleSettings { Enabled = false };
            options.Modules["EventLog"] = new ModuleSettings { Enabled = false };
            options.Modules["Desktop"] = new ModuleSettings { Enabled = false };
        });

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSoftware: true,
            includeServices: true,
            includeProcesses: true,
            eventLogs: [new DiagnosticEventLogSpec("System")],
            includeScreenshot: true,
            files: ["out:plugins/secret.txt", TextFile("note.txt", "plain")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("module_disabled", Reason(manifest, "system/software.json"));
        Assert.Equal("module_disabled", Reason(manifest, "system/services.json"));
        Assert.Equal("module_disabled", Reason(manifest, "system/processes.json"));
        Assert.Equal("module_disabled", Reason(manifest, "events/00-System.json"));
        Assert.Equal("module_disabled", Reason(manifest, "desktop/screenshot.png"));
        Assert.Equal("access_denied", Reason(manifest, "files/0-secret.txt"));
        Assert.Null(archive.GetEntry("files/0-secret.txt"));
        Assert.DoesNotContain("hunter2", ReadEntry(archive, "manifest.json"), StringComparison.Ordinal);
        Assert.Equal("collected", Status(manifest, "files/1-note.txt"));
    }

    [Fact]
    public async Task DisabledFilesAndSystem_AreSkipped()
    {
        Harness harness = Create(configure: options =>
        {
            options.Modules["Files"] = new ModuleSettings { Enabled = false };
            options.Modules["System"] = new ModuleSettings { Enabled = false };
        });

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            files: [TextFile("note.txt", "plain-secret-marker")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("skipped", Status(manifest, "system/host-capabilities.json"));
        Assert.Equal("module_disabled", Reason(manifest, "system/host-capabilities.json"));
        Assert.Equal("skipped", Status(manifest, "files/0-note.txt"));
        Assert.Equal("module_disabled", Reason(manifest, "files/0-note.txt"));
        Assert.Null(archive.GetEntry("system/host-capabilities.json"));
        Assert.Null(archive.GetEntry("files/0-note.txt"));
        Assert.DoesNotContain("plain-secret-marker", ReadEntry(archive, "manifest.json"), StringComparison.Ordinal);
        Assert.DoesNotContain("BUNDLE-HOST", ReadEntry(archive, "manifest.json"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScreenshotGate_SkipsWhenScreenshotsAreDisabled()
    {
        Harness harness = Create(configure: options =>
        {
            options.Modules["Desktop"] = new ModuleSettings { Enabled = true };
            options.Desktop.AllowScreenshots = false;
        });

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeScreenshot: true,
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("skipped", Status(manifest, "desktop/screenshot.png"));
        Assert.Equal("screenshots_disabled", Reason(manifest, "desktop/screenshot.png"));
        Assert.Null(archive.GetEntry("desktop/screenshot.png"));
    }

    [Fact]
    public async Task MaxBundleBytes_TruncatesRemainingContent()
    {
        string big = TextFile("big.txt", new string('A', 200 * 1024) + "password=hunter2");
        Harness harness = Create(configure: options => options.Diagnostics.MaxBundleBytes = 32 * 1024);

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [big],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        long uncompressed = archive.Entries.Sum(entry => entry.Length);
        Assert.True(uncompressed <= 32 * 1024);
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        JsonNode item = manifest["items"]!.AsArray().Single(node => node!["category"]!.GetValue<string>() == "file")!;
        Assert.Equal("truncated", item["status"]!.GetValue<string>());
        Assert.True(item["bytes"]!.GetValue<long>() < 200 * 1024);
        Assert.DoesNotContain("hunter2", Encoding.UTF8.GetString(ReadEntryBytes(archive, item["archivePath"]!.GetValue<string>())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellation_DeletesTheTemporaryFile()
    {
        Harness harness = Create();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.BeforeArchive = async cancellationToken =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        };

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("note.txt", "hello")],
            wait: 0);
        Assert.True(result.Success, result.Error);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(Directory.GetFiles(_root, "*.tmp"));
        harness.Jobs.Cancel(result.Value!.Job.Id);
        OperationResult<JobInfo> finished = await harness.Jobs.WaitAsync(result.Value.Job.Id, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(JobState.Cancelled, finished.Value!.State);
        Assert.False(File.Exists(ZipPath()));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task Cancellation_DuringWait_CancelsTheBundleJob()
    {
        Harness harness = Create();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.BeforeArchive = async cancellationToken =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        };

        using CancellationTokenSource cts = new();
        Task<OperationResult<CollectDiagnosticBundleResult>> pending = harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("note.txt", "hello")],
            wait: 30,
            cancellationToken: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending.ConfigureAwait(false));
        JobInfo job = harness.Jobs.List().Single();
        OperationResult<JobInfo> finished = await harness.Jobs.WaitAsync(job.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(JobState.Cancelled, finished.Value!.State);
        Assert.False(File.Exists(ZipPath()));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task NullOrBlankListEntries_AreRejectedBeforeAJobStarts()
    {
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> files = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [null!],
            wait: 0);
        Assert.Equal("invalid_request", files.ErrorCode);

        OperationResult<CollectDiagnosticBundleResult> events = await harness.Service.CollectAsync(new DiagnosticBundleRequest
        {
            OutputPath = "out:evidence.zip",
            EventLogs = [null!],
            WaitSeconds = 0
        });
        Assert.Equal("invalid_request", events.ErrorCode);

        OperationResult<CollectDiagnosticBundleResult> blankChannel = await harness.Service.CollectAsync(new DiagnosticBundleRequest
        {
            OutputPath = "out:evidence.zip",
            EventLogs = [new DiagnosticEventLogSpec("  ")],
            WaitSeconds = 0
        });
        Assert.Equal("invalid_request", blankChannel.ErrorCode);

        OperationResult<CollectDiagnosticBundleResult> jobs = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            jobIds: ["  "],
            wait: 0);
        Assert.Equal("invalid_request", jobs.ErrorCode);

        OperationResult<CollectDiagnosticBundleResult> patterns = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            includeSystemInfo: true,
            redactPatterns: ["   "],
            wait: 0);
        Assert.Equal("invalid_request", patterns.ErrorCode);
        Assert.False(File.Exists(ZipPath()));
        Assert.Empty(harness.Jobs.List());
    }

    [Fact]
    public async Task Utf16BomFile_IsRedactedAndReencoded()
    {
        string path = Path.Combine(_root, "secret.txt");
        File.WriteAllText(path, "password=hunter2", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: ["out:secret.txt"],
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.RedactionsApplied > 0);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        byte[] stored = ReadEntryBytes(archive, "files/0-secret.txt");
        Assert.Equal(0xFF, stored[0]);
        Assert.Equal(0xFE, stored[1]);
        string text = new UnicodeEncoding(bigEndian: false, byteOrderMark: true).GetString(stored);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtectedEvtx_IsRefusedBeforeQuery()
    {
        string plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        await File.WriteAllTextAsync(Path.Combine(plugins, "secret.EVTX"), "password=hunter2");
        int queries = 0;
        Harness harness = Create(
            configure: options =>
            {
                options.Plugins.Root = plugins;
                options.Modules["EventLog"] = new ModuleSettings { Enabled = true };
            },
            events: new CountingEvents(() => queries++));

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs: [new DiagnosticEventLogSpec("out:plugins/secret.EVTX")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.Equal(0, queries);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("access_denied", Reason(manifest, "events/00-out_plugins_secret.EVTX.json"));
        Assert.Null(archive.GetEntry("events/00-out_plugins_secret.EVTX.json"));
        Assert.DoesNotContain("hunter2", ReadEntry(archive, "manifest.json"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestedFile_IsReadWhileAWriterHoldsIt()
    {
        string path = Path.Combine(_root, "live.log");
        await using FileStream writer = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        byte[] payload = "service-line\n"u8.ToArray();
        await writer.WriteAsync(payload);
        await writer.FlushAsync();

        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: ["out:live.log"],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("collected", Status(manifest, "files/0-live.log"));
        Assert.Equal("service-line\n", ReadEntry(archive, "files/0-live.log"));
    }

    [Fact]
    public async Task ProtectedEvtx_TrailingSpaceStillHitsTheGuard()
    {
        string plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        await File.WriteAllTextAsync(Path.Combine(plugins, "protected.evtx"), "password=hunter2");
        List<string> queried = [];
        Harness harness = Create(
            configure: options =>
            {
                options.Plugins.Root = plugins;
                options.Modules["EventLog"] = new ModuleSettings { Enabled = true };
            },
            events: new RecordingEvents(queried));

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs:
            [
                new DiagnosticEventLogSpec("out:plugins/protected.evtx "),
                new DiagnosticEventLogSpec("Application ")
            ],
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Application"], queried);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("access_denied", Reason(manifest, "events/00-out_plugins_protected.evtx.json"));
        Assert.Null(archive.GetEntry("events/00-out_plugins_protected.evtx.json"));
        Assert.Equal("collected", Status(manifest, "events/01-Application.json"));
        JsonNode events = JsonNode.Parse(ReadEntry(archive, "events/01-Application.json"))!;
        Assert.DoesNotContain("abc.def", events.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ReadEntry(archive, "manifest.json"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveLog_IsReadableWhileHeldOpenForWriting()
    {
        string path = Path.Combine(_root, "live.log");
        await using FileStream writer = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        byte[] payload = "password=hunter2\n"u8.ToArray();
        await writer.WriteAsync(payload);
        await writer.FlushAsync();

        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: ["out:live.log"],
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.True(writer.CanWrite);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string text = ReadEntry(archive, "files/0-live.log");
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Latin1WithoutSecrets_IsArchivedUnchanged()
    {
        byte[] original = [0x63, 0x61, 0x66, 0xE9];
        Assert.True(EvidenceRedactor.TryRedactContent(original, redact: true, patterns: null, out byte[] redacted, out int count));
        Assert.Equal(0, count);
        Assert.Same(original, redacted);

        string path = Path.Combine(_root, "latin1.log");
        await File.WriteAllBytesAsync(path, original);
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: ["out:latin1.log"],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        Assert.Equal(original, ReadEntryBytes(archive, "files/0-latin1.log"));
    }

    [Fact]
    public async Task RedactedEventLogEntry_StaysValidJson()
    {
        Harness harness = Create(configure: options => options.Modules["EventLog"] = new ModuleSettings { Enabled = true });
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs: [new DiagnosticEventLogSpec("Application")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string entry = ReadEntry(archive, "events/00-Application.json");
        JsonNode parsed = JsonNode.Parse(entry)!;
        Assert.Equal("Authorization: Bearer [REDACTED]", parsed["events"]![0]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("abc.def", entry, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuotedEventHeader_IsRemovedAndTheArchiveStaysJson()
    {
        const string apiKey = "my-quoted-key-1";
        const string bearer = "bearer-dummy-1";
        Harness harness = Create(
            configure: options => options.Modules["EventLog"] = new ModuleSettings { Enabled = true },
            events: new FakeEvents(message: "X-API-Key: \"" + apiKey + "\" Authorization: Bearer " + bearer));

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs: [new DiagnosticEventLogSpec("Application")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string entry = ReadEntry(archive, "events/00-Application.json");
        JsonNode parsed = JsonNode.Parse(entry)!;
        string message = parsed["events"]![0]!["message"]!.GetValue<string>();
        Assert.DoesNotContain(apiKey, entry, StringComparison.Ordinal);
        Assert.DoesNotContain(bearer, entry, StringComparison.Ordinal);
        Assert.Contains("X-API-Key:", message, StringComparison.Ordinal);
        Assert.Contains("Bearer", message, StringComparison.Ordinal);
        Assert.Contains(EvidenceRedactor.Marker, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestedJsonFile_RedactsStructuredSecretsAndStaysValid()
    {
        const string literal = """p&ss+word'"1""";
        const string json = """
            {
              "apiKeys": ["key-a", "key-b"],
              "dbPassword": {"user": "u", "pass": "p"},
              "pinToken": 123456,
              "message": "normal",
              "note": "p&ss+word'\"1"
            }
            """;
        Harness harness = Create();
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("secrets.json", json)],
            redactPatterns: [literal],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string stored = ReadEntry(archive, "files/0-secrets.json");
        Assert.DoesNotContain("key-a", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("key-b", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(literal, stored, StringComparison.Ordinal);
        JsonNode parsed = JsonNode.Parse(stored)!;
        Assert.Equal(EvidenceRedactor.Marker, parsed["apiKeys"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["dbPassword"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["pinToken"]!.GetValue<string>());
        Assert.Equal("normal", parsed["message"]!.GetValue<string>());
        Assert.Equal(EvidenceRedactor.Marker, parsed["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task DuplicateEventChannels_GetUniqueArchivePaths()
    {
        Harness harness = Create(configure: options => options.Modules["EventLog"] = new ModuleSettings { Enabled = true });
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs:
            [
                new DiagnosticEventLogSpec("Application", MaxEvents: 1),
                new DiagnosticEventLogSpec("Application", MaxEvents: 2)
            ],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        Assert.NotNull(archive.GetEntry("events/00-Application.json"));
        Assert.NotNull(archive.GetEntry("events/01-Application.json"));
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal(2, manifest["items"]!.AsArray().Count(node => node!["archivePath"]!.GetValue<string>().Contains("Application", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TruncatedEventQuery_IsMarkedTruncated()
    {
        Harness harness = Create(
            configure: options => options.Modules["EventLog"] = new ModuleSettings { Enabled = true },
            events: new FakeEvents(truncated: true, scanLimitReached: true));
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            eventLogs: [new DiagnosticEventLogSpec("Application")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("truncated", Status(manifest, "events/00-Application.json"));
        Assert.Equal("result_limit_and_scan_limit", Reason(manifest, "events/00-Application.json"));
    }

    [Fact]
    public async Task JobOutput_IsCappedByUtf8Bytes()
    {
        Harness harness = Create();
        string payload = new string('€', 100_000);
        OperationResult<JobInfo> job = harness.Jobs.Start("fixture", "fixture", (context, _) =>
        {
            context.Write(payload);
            return Task.FromResult(0);
        });
        await harness.Jobs.WaitAsync(job.Value!.Id, TimeSpan.FromSeconds(5), CancellationToken.None);

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            jobIds: [job.Value.Id],
            wait: 5);

        Assert.True(result.Success, result.Error);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        string archivePath = "jobs/00-" + job.Value.Id + "/output.txt";
        byte[] stored = ReadEntryBytes(archive, archivePath);
        Assert.InRange(stored.Length, DiagnosticBundleLimits.MaxJobOutputBytes - 3, DiagnosticBundleLimits.MaxJobOutputBytes);
        Assert.DoesNotContain("\uFFFD", Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("truncated", Status(manifest, archivePath));
        Assert.Equal("max_job_output", Reason(manifest, archivePath));
    }

    [Fact]
    public async Task ExpiredJobOutput_FailsThatItemOnly()
    {
        Harness harness = Create();
        OperationResult<JobInfo> job = harness.Jobs.Start("fixture", "fixture", (_, _) => Task.FromResult(0));
        await harness.Jobs.WaitAsync(job.Value!.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        File.Delete(Path.Combine(_root, "jobs", job.Value.Id + ".log"));

        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            jobIds: [job.Value.Id],
            includeSystemInfo: true,
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.Equal(JobState.Succeeded, result.Value!.Job.State);
        using ZipArchive archive = ZipFile.OpenRead(ZipPath());
        JsonNode manifest = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!;
        Assert.Equal("failed", Status(manifest, "jobs/00-" + job.Value.Id + "/output.txt"));
        Assert.Equal("job_output_expired", Reason(manifest, "jobs/00-" + job.Value.Id + "/output.txt"));
        Assert.Equal("collected", Status(manifest, "system/host-capabilities.json"));
    }

    [Fact]
    public async Task DownloadLink_RequiresReadAccess()
    {
        Harness harness = Create(access: RootAccess.Write, link: true);
        OperationResult<CollectDiagnosticBundleResult> result = await harness.Tools.CollectDiagnosticBundle(
            "out:evidence.zip",
            files: [TextFile("note.txt", "hello")],
            wait: 5);

        Assert.True(result.Success, result.Error);
        Assert.Null(result.Value!.Download);
        Assert.True(File.Exists(ZipPath()));
    }

    [Fact]
    public void Warning_NamesEvidenceBundlesOnlyWhenTheGateIsOpen()
    {
        VestigoOptions open = new()
        {
            ListenAddress = "127.0.0.1",
            Modules = new Dictionary<string, ModuleSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Diagnostics"] = new() { Enabled = true },
                ["Jobs"] = new() { Enabled = true }
            },
            Diagnostics = { AllowEvidenceBundles = true }
        };
        string warning = ModuleRegistry.GetPrivilegedModuleWarning(open)!;
        Assert.Contains("Evidence bundles", warning, StringComparison.Ordinal);

        open.Diagnostics.AllowEvidenceBundles = false;
        string without = ModuleRegistry.GetPrivilegedModuleWarning(open)!;
        Assert.DoesNotContain("Evidence bundles", without, StringComparison.Ordinal);

        open.Diagnostics.AllowEvidenceBundles = true;
        open.ApiTokens.Add(Token);
        Assert.Null(ModuleRegistry.GetPrivilegedModuleWarning(open));
    }

    [Fact]
    public void Options_RejectOutOfRangeBundleLimits()
    {
        Assert.Throws<InvalidOperationException>(() => new VestigoOptions { Diagnostics = { MaxBundleBytes = 10 } }.Validate());
        Assert.Throws<InvalidOperationException>(() => new VestigoOptions { Diagnostics = { MaxBundleBytes = 2L * 1024 * 1024 * 1024 } }.Validate());
        Assert.Throws<InvalidOperationException>(() => new VestigoOptions { Diagnostics = { MinBundleFreeBytes = -1 } }.Validate());
        new VestigoOptions { Diagnostics = { MaxBundleBytes = 1024 * 1024, MinBundleFreeBytes = 0 } }.Validate();
    }

    private Harness Create(
        bool? allow = true,
        long? free = long.MaxValue,
        RootAccess access = RootAccess.Read | RootAccess.Write,
        bool link = true,
        Action<VestigoOptions>? configure = null,
        ISystemPlatform? platform = null,
        IDiagnosticEventSource? events = null,
        string? embeddedLiteral = null,
        string softwarePublisher = "Fixture")
    {
        VestigoOptions options = new()
        {
            Roots = [new RootDefinition { Name = "out", Path = _root, Access = access }],
            ApiTokens = [Token],
            Diagnostics =
            {
                MinBundleFreeBytes = 1024L * 1024 * 1024
            }
        };
        if (allow is bool enabled)
        {
            options.Diagnostics.AllowEvidenceBundles = enabled;
        }

        configure?.Invoke(options);
        RootPolicy policy = new(options);
        JobManager jobs = new(options, Path.Combine(_root, "jobs"));
        FileLinkIssuer? issuer = link ? new FileLinkIssuer(options, policy, new FileTicketStore(options)) : null;
        BundlePlatform identity = platform as BundlePlatform ?? new BundlePlatform();
        DiagnosticBundleService service = new(
            options,
            policy,
            new FakeSpace(free),
            jobs,
            issuer,
            capabilities: null,
            identity,
            new FakeSoftware(embeddedLiteral ?? "password=hunter2", softwarePublisher),
            new FakeServices(embeddedLiteral ?? "password=hunter2"),
            eventLogs: null,
            events ?? new FakeEvents(message: embeddedLiteral),
            desktop: null,
            new FakeShots(Png("password=hunter2")),
            NullLogger<DiagnosticBundleService>.Instance);
        return new Harness(service, new DiagnosticBundleTools(service), jobs);
    }

    private string TextFile(string name, string contents)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, contents);
        return "out:" + name;
    }

    private string ZipPath() => Path.Combine(_root, "evidence.zip");

    private static byte[] Png(string trailer)
    {
        byte[] extra = Encoding.UTF8.GetBytes(trailer);
        byte[] png = new byte[8 + extra.Length];
        png[0] = 0x89;
        png[1] = (byte)'P';
        png[2] = (byte)'N';
        png[3] = (byte)'G';
        png[4] = 0x0D;
        png[5] = 0x0A;
        png[6] = 0x1A;
        png[7] = 0x0A;
        extra.CopyTo(png, 8);
        return png;
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry? entry = archive.GetEntry(name) ?? throw new InvalidOperationException("Missing " + name);
        using Stream stream = entry.Open();
        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] ReadEntryBytes(ZipArchive archive, string name)
    {
        using Stream stream = archive.GetEntry(name)!.Open();
        using MemoryStream memory = new();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Status(JsonNode manifest, string archivePath) =>
        Item(manifest, archivePath)["status"]!.GetValue<string>();

    private static string? Reason(JsonNode manifest, string archivePath) =>
        Item(manifest, archivePath)["reason"]?.GetValue<string>();

    private static JsonNode Item(JsonNode manifest, string archivePath) =>
        manifest["items"]!.AsArray().Single(node => node!["archivePath"]!.GetValue<string>() == archivePath)!;

    private static string EntryPath(JsonNode manifest, string suffix) =>
        manifest["items"]!.AsArray().Select(node => node!["archivePath"]!.GetValue<string>()).Single(path => path.EndsWith(suffix, StringComparison.Ordinal));

    private sealed record Harness(DiagnosticBundleService Service, DiagnosticBundleTools Tools, JobManager Jobs);

    private sealed class FakeSpace(long? free) : IVolumeSpace
    {
        public long? FreeBytes(string directory) => free;
    }

    private sealed class BundlePlatform : ISystemPlatform
    {
        public string MachineName { get; set; } = "BUNDLE-HOST";
        public string? NetBiosName => "BUNDLE-HOST";
        public string? DnsHostName => "bundle-host";
        public string? DnsDomain => "lab.test";
        public string? Fqdn => "bundle-host.lab.test";
        public string Name { get; set; } = "Windows 11";
        public string Edition { get; set; } = "Pro";
        public string DisplayVersion { get; set; } = "24H2";
        public string VersionString { get; set; } = "Windows 11 Pro";
        public int MajorVersion { get; set; } = 10;
        public int MinorVersion { get; set; }
        public int? BuildVersion { get; set; } = 26100;
        public int RevisionVersion { get; set; } = 1;
        public bool IsWindows11 { get; set; } = true;
        public bool IsWindowsServer { get; set; }
        public bool IsGrandfathered { get; set; }
        public bool IsUacDisabled { get; set; }
        public string OsBits { get; set; } = "64";
        public string ProcessorBits { get; set; } = "64";
        public bool IsArm64 { get; set; }
        public bool IsRunningInUefiMode { get; set; } = true;
        public bool? IsSecureBootEnabled { get; set; }
        public bool TestSigningConfigured { get; set; }
        public bool TestSigningActive { get; set; }
        public bool WhqlDeveloperTestMode { get; set; }
        public void SetTestSigning(bool enabled) { }
        public void SetWhqlDeveloperTestMode(bool enabled) { }
        public UacSettings ReadUac() => new(null, null, null, null);
        public void WriteUac(UacSettings settings) { }
    }

    private sealed class FakeSoftware(string uninstall = "password=hunter2", string publisher = "Fixture") : ISoftwareInventory
    {
        public IReadOnlyList<InstalledSoftware> List() =>
        [
            new InstalledSoftware(
                "machine-x64:{fixture}",
                "{fixture}",
                "Bundle Fixture",
                "1.0",
                publisher,
                null,
                null,
                null,
                uninstall,
                null,
                null,
                1,
                "machine",
                "x64",
                null,
                false,
                null,
                "unknown",
                false,
                false,
                null)
        ];
    }

    private sealed class FakeServices(string displayName = "password=hunter2") : IServiceControl
    {
        public IReadOnlyList<ServiceInfo> List(ServiceKind kind) =>
        [
            new ServiceInfo("Fixture", displayName, "win32", "WIN32_OWN_PROCESS", "running", "auto", @"C:\fixture.exe", "LocalSystem", [])
        ];

        public ServiceInfo? Get(string name) => null;
        public void Start(string name, IReadOnlyList<string> arguments) { }
        public void Stop(string name) { }
        public IReadOnlyList<string> ActiveDependents(string name) => [];
        public void SetStartType(string name, ServiceStartType startType) { }
    }

    private sealed class FakeEvents(bool truncated = false, bool scanLimitReached = false, string? message = null) : IDiagnosticEventSource
    {
        public OperationResult<EventQueryResult> Query(DiagnosticEventLogSpec spec, CancellationToken cancellationToken) =>
            OperationResult<EventQueryResult>.Ok(new EventQueryResult(
                "*",
                [new EventEntry(1, "Fixture", "Error", DateTimeOffset.UnixEpoch, 10, "HOST", 4, message ?? "Authorization: Bearer abc.def", null)],
                truncated,
                scanLimitReached));
    }

    private sealed class RecordingEvents(List<string> channels) : IDiagnosticEventSource
    {
        public OperationResult<EventQueryResult> Query(DiagnosticEventLogSpec spec, CancellationToken cancellationToken)
        {
            channels.Add(spec.Channel);
            return new FakeEvents().Query(spec, cancellationToken);
        }
    }

    private sealed class CountingEvents(Action queried) : IDiagnosticEventSource
    {
        public OperationResult<EventQueryResult> Query(DiagnosticEventLogSpec spec, CancellationToken cancellationToken)
        {
            queried();
            return OperationResult<EventQueryResult>.Ok(new EventQueryResult("*", [], false, false));
        }
    }

    private sealed class FakeShots(byte[] png) : IDiagnosticScreenshotSource
    {
        public Task<OperationResult<byte[]>> CaptureAsync(string? display, string? windowHandle, DirectoryInfo stagingDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult<byte[]>.Ok(png));
    }
}
