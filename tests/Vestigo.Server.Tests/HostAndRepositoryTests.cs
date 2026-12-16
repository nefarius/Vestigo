using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Xml.Linq;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

using Vestigo.Configuration;
using Vestigo.Modules;
using Vestigo.Security;
using Vestigo.Tools;

namespace Vestigo.Server.Tests;

[Collection("VestigoHost")]
public class HostTests : IDisposable
{
    private readonly string _settings = Directory.CreateTempSubdirectory("vestigo-host").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("VESTIGO_SETTINGS_DIR");

    public HostTests()
    {
        Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _settings);
    }

    [Fact]
    public async Task Health_IsAnonymousWhenTokensAreConfigured()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"]);
        using HttpClient client = application.CreateClient();

        HttpResponseMessage health = await client.GetAsync("/health");
        HttpResponseMessage mcp = await client.PostAsync("/mcp", new StringContent("{}"));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-token");
        HttpResponseMessage authorized = await client.PostAsync("/mcp", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, mcp.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, authorized.StatusCode);
    }

    [Fact]
    public async Task Root_ServesAnonymousLandingPageWhenTokensAreConfigured()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"]);
        using HttpClient client = application.CreateClient();

        HttpResponseMessage root = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("text/html", root.Content.Headers.ContentType?.MediaType);
        string body = await root.Content.ReadAsStringAsync();
        Assert.Contains("/mcp", body, StringComparison.Ordinal);
        Assert.Contains("location.pathname", body, StringComparison.Ordinal);
        Assert.Contains("TLS-terminating proxy", body, StringComparison.Ordinal);
        Assert.Contains("https://github.com/nefarius/Vestigo", body, StringComparison.Ordinal);
        Assert.Contains(
            "It covers tracing, devices and drivers, processes and services, files and logs, opt-in file configuration snapshots and rollback, desktop interaction, system diagnostics, network inventory and gated probes, opt-in machine and VM performance analysis including NDIS/WFP filters and drop-only pktmon, opt-in machine reboot, AutoLogon, and interactive logon from the Windows logon or lock screen.",
            body,
            StringComparison.Ordinal);
        Assert.Contains("Explicit configuration gates many sensitive features.", body, StringComparison.Ordinal);
        Assert.Contains(
            "The Services and Environment modules, including their mutating tools, are enabled by default and need no separate opt-in.",
            body,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Plugin API", body, StringComparison.Ordinal);
        Assert.DoesNotContain("protocol-defined tool providers", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Favicon_IsServedAnonymouslyAndLinkedFromLandingPage()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"]);
        using HttpClient client = application.CreateClient();

        byte[] expected = File.ReadAllBytes(Path.Combine(RepositoryBoundaryTests.FindRepositoryRoot(), "installer", "Assets", "vestigo.ico"));
        using HttpResponseMessage get = await client.GetAsync("/favicon.ico");
        using HttpResponseMessage head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/favicon.ico"));

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal("image/x-icon", get.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expected, await get.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        string landing = await client.GetStringAsync("/");
        Assert.Contains("href=\"/favicon.ico\"", landing, StringComparison.Ordinal);
        string root = RepositoryBoundaryTests.FindRepositoryRoot();
        foreach (string razor in new[] { "ConfigApp.razor", "LogonConsentPage.razor" })
        {
            string source = File.ReadAllText(Path.Combine(root, "server", "Hosting", "Components", razor));
            Assert.Contains("href=\"/favicon.ico\"", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ServerAndInstaller_WireTheVestigoIconEverywhere()
    {
        string root = RepositoryBoundaryTests.FindRepositoryRoot();
        string csproj = File.ReadAllText(Path.Combine(root, "server", "Vestigo.Server.csproj"));
        Assert.Contains(@"<ApplicationIcon>..\installer\Assets\vestigo.ico</ApplicationIcon>", csproj, StringComparison.Ordinal);
        Assert.Contains("LogicalName=\"Vestigo.Hosting.favicon.ico\"", csproj, StringComparison.Ordinal);

        string program = File.ReadAllText(Path.Combine(root, "installer", "Program.cs"));
        Assert.Contains("ControlPanelInfo.ProductIcon = productIconPath", program, StringComparison.Ordinal);
        Assert.Contains(@"Uninstall\[ProductCode]", program, StringComparison.Ordinal);
        Assert.Contains("\"DisplayIcon\", \"[INSTALLDIR]Vestigo.exe,0\"", program, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_AllowsAnonymousPostWhenNoTokensAreConfigured()
    {
        await using VestigoApplication application = CreateApplication([]);
        using HttpClient client = application.CreateClient();

        HttpResponseMessage mcp = await client.PostAsync("/mcp", new StringContent("{}"));

        Assert.NotEqual(HttpStatusCode.Unauthorized, mcp.StatusCode);
    }

    [Fact]
    public async Task ConfigurationFailsClosedWithoutARealLoopbackPeer()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"]);
        using HttpClient client = application.CreateClient();
        foreach (string path in new[] { "/config", "/_blazor/negotiate", "/_framework/blazor.web.js", "/_content/MudBlazor/MudBlazor.min.js" })
        {
            using HttpResponseMessage response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        using HttpResponseMessage css = await client.GetAsync("/_content/MudBlazor/MudBlazor.min.css");
        Assert.NotEqual(HttpStatusCode.Forbidden, css.StatusCode);
    }

    [Fact]
    public async Task ConfigurationRendersForLoopbackWithoutAnApiToken()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"]);
        await using var local = application.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new LocalPeerStartupFilter())));
        using HttpClient client = local.CreateClient();
        using HttpResponseMessage response = await client.GetAsync("/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Save settings", body);
        Assert.Contains("ListenPort", body);
        Assert.DoesNotContain("SPKI SHA-256 pin", body, StringComparison.Ordinal);
        Assert.Contains("_framework/blazor", body);
        Assert.Contains("class=\"vestigo-theme-pending\"", body, StringComparison.Ordinal);
        Assert.Contains("html.vestigo-theme-pending body { display: none; }", body, StringComparison.Ordinal);
        Assert.Contains("html.vestigo-theme-pending body { display: block; }", body, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(function () { window.vestigoTheme.reveal(); }, 2000);", body, StringComparison.Ordinal);
    }

    private sealed class LocalPeerStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, continuation) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                context.Connection.LocalPort = context.Request.Host.Port ?? 80;
                await continuation();
            });
            next(app);
        };
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _previous);
    }

    [Fact]
    public async Task ConfigurationShowsTlsPinWhenHttpsIsEnabled()
    {
        await using VestigoApplication application = CreateApplication(["secret-token"], tlsAuto: true);
        await using var local = application.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new LocalPeerStartupFilter())));
        ITlsRuntimeInfo tls = local.Services.GetRequiredService<ITlsRuntimeInfo>();
        Assert.True(tls.Enabled);
        Assert.StartsWith("sha256:", tls.SpkiPin);
        using HttpClient client = local.CreateClient();
        using HttpResponseMessage response = await client.GetAsync("/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync())
            .Replace("\\u002B", "+", StringComparison.Ordinal);
        Assert.Contains("SPKI SHA-256 pin", body, StringComparison.Ordinal);
        Assert.Contains(tls.SpkiPin!, body, StringComparison.Ordinal);
        Assert.Contains("vestigo-connect", body, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TOKEN", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<set in the environment>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("--token", body, StringComparison.Ordinal);
    }

    private VestigoApplication CreateApplication(string[] tokens, bool tlsAuto = false)
    {
        int port = ReservePort();
        string tls = tlsAuto
            ? """
            ,
            "Tls": { "Mode": "AutoSelfSigned" }
            """
            : "";
        string json = $$"""
        {
          "Vestigo": {
            "ListenAddress": "127.0.0.1",
            "ListenPort": {{port}},
            "ApiTokens": [{{string.Join(",", tokens.Select(token => "\"" + token + "\""))}}],
            "AllowedInputRoots": [],
            "AllowedOutputRoots": []{{tls}}
          }
        }
        """;
        File.WriteAllText(Path.Combine(_settings, "appsettings.json"), json);
        return new VestigoApplication();
    }

    private static int ReservePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class VestigoApplication : WebApplicationFactory<Program>;
}

[CollectionDefinition("VestigoHost", DisableParallelization = true)]
public sealed class VestigoHostCollection;

public class RepositoryBoundaryTests
{
    [Fact]
    public void ServerRuntimeConfig_AllowsMinorRollForwardOnAspNetCore10()
    {
        string path = ServerRuntimeConfigPath();
        Assert.True(File.Exists(path), path);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement runtimeOptions = document.RootElement.GetProperty("runtimeOptions");
        Assert.Equal("Minor", runtimeOptions.GetProperty("rollForward").GetString());

        JsonElement? aspNet = null;
        foreach (JsonElement framework in runtimeOptions.GetProperty("frameworks").EnumerateArray())
        {
            if (framework.GetProperty("name").GetString() == "Microsoft.AspNetCore.App")
            {
                aspNet = framework;
                break;
            }
        }

        Assert.True(aspNet.HasValue);
        Assert.Equal("10.0.0", aspNet.Value.GetProperty("version").GetString());
    }

    [Fact]
    public void Projects_ConsumeReleasedPackagesInsteadOfSiblingSource()
    {
        string root = FindRepositoryRoot();
        string[] projects = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(projects, path => File.ReadAllText(path).Contains("Nefarius.Utilities.ETW", StringComparison.Ordinal));
        foreach (string project in projects)
        {
            string text = File.ReadAllText(project);
            Assert.DoesNotContain("HintPath", text, StringComparison.Ordinal);
            Assert.DoesNotContain("WinDbgSymbolsCachingProxy", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Nefarius.Utilities.ETW.csproj", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Nefarius.Shared.PdbUtils.csproj", text, StringComparison.Ordinal);
        }
    }

    /// <summary>Set VESTIGO_REGENERATE_DOCS=1 when running tests to rewrite docs/generated.</summary>
    private static void RegenerateIfRequested(string path, string content)
    {
        if (Environment.GetEnvironmentVariable("VESTIGO_REGENERATE_DOCS") == "1")
        {
            File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
        }
    }

    [Fact]
    public void GeneratedToolCatalog_MatchesAttributes()
    {
        string root = FindRepositoryRoot();
        RegenerateIfRequested(Path.Combine(root, "docs", "generated", "mcp-tools.md"), McpToolCatalog.Markdown());
        string catalog = File.ReadAllText(Path.Combine(root, "docs", "generated", "mcp-tools.md"));

        Assert.Equal(McpToolCatalog.Markdown(), catalog.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void GeneratedConfiguration_MatchesOptionDefaults()
    {
        string root = FindRepositoryRoot();
        RegenerateIfRequested(Path.Combine(root, "docs", "generated", "configuration.md"), ConfigurationCatalog.Markdown());
        string catalog = File.ReadAllText(Path.Combine(root, "docs", "generated", "configuration.md"));
        string reference = File.ReadAllText(Path.Combine(root, "docs", "configuration.md"));
        string generated = ConfigurationCatalog.Markdown();

        Assert.Equal(generated, catalog.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.DoesNotContain("SoftwareOptions", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("defaults (see ", generated, StringComparison.Ordinal);
        foreach (string name in new[]
                 {
                     "ListenAddress", "ListenPort",
                     "Tls:Mode", "Tls:CertificatePath", "Tls:PrivateKeyPath",
                     "Tls:CertificatePassword", "Tls:CertificatePasswordFile",
                     "Tls:StoreThumbprint", "Tls:StoreLocation",
                     "Tls:AdditionalSubjectAlternativeNames",
                     "ApiTokens", "AllowedInputRoots", "AllowedOutputRoots",
                     "Roots", "VolumeRoots", "VolumeRootAccess", "Modules", "SymbolServer", "SymbolCache",
                     "SymbolServerAuth:Scheme", "SymbolServerAuth:HeaderName", "SymbolServerAuth:Username",
                     "SymbolServerAuth:Secret", "SymbolServerAuth:SecretFile", "MaxArchiveEntries",
                     "MaxInputBytes", "MaxEvents",
                     "MaxOutputBytes", "MaxCaptureDuration", "SpoolRetention", "MaxConcurrentCaptures",
                     "MaxReadBatch", "MaxReadWait", "AttachableSessions", "BufferSizeKb", "FlushTimerSeconds",
                     "ClockResolution", "Software:AllowUninstall", "Software:ProtectedNames",
                     "System:AllowBootConfigurationChanges",
                     "System:AllowUacChanges",
                     "System:AllowReboot",
                     "System:AllowAutoLogonChanges",
                     "System:AllowInteractiveLogon",
                     "System:LogonConsentLifetime",
                     "Updates:AllowSelfUpdate",
                     "Software:MaxUninstallDuration", "Devices:NefconPath", "Devices:NefconTimeout",
                     "Services:ProtectedNames", "ScheduledTasks:AllowChanges", "ScheduledTasks:ProtectedPaths", "Processes:AllowPathLookup", "Files:MaxUploadBytes",
                     "Logs:MaxJsonBytes", "Logs:MaxJsonValueBytes", "Logs:MaxJsonMatches",
                     "Registry:AllowedPrefixes", "Registry:DeniedPrefixes", "Registry:AllowSnapshotRestore", "Registry:WriteAllowedPrefixes", "Registry:MaxEntries",
                     "Registry:MaxRecursionDepth", "Registry:MaxBinaryBytes", "Registry:MaxValueStringLength",
                     "DebugOutput:ExecutablePath", "DebugOutput:ExpectedSha256",
                     "DebugOutput:MaxDuration", "DebugOutput:MaxMessages", "DebugOutput:MaxOutputBytes",
                     "DebugOutput:MaxFilterPatterns", "DebugOutput:MaxPatternLength",
                     "Diagnostics:AllowOnlineRevocation", "Diagnostics:AllowCaptureProbes",
                     "Diagnostics:AllowNetworkProbes", "Diagnostics:AllowedProbeDestinations",
                     "Diagnostics:MaxProcessModules", "Diagnostics:MaxInstallHistoryBytes",
                     "Diagnostics:MaxProbeDuration", "Diagnostics:MaxInspectBytes",
                     "Diagnostics:MaxProcessConnections", "Diagnostics:MaxNetworkConnections",
                     "Diagnostics:MaxNetworkProbeSamples", "Diagnostics:MaxLatencyProbeDuration",
                     "Diagnostics:MaxPathProbeHops", "Diagnostics:MaxEndpointProbeDuration",
                     "Diagnostics:MaxUdpPayloadBytes", "Diagnostics:MaxUdpProbeDuration",
                     "Diagnostics:AllowAudioPlayback", "Diagnostics:MaxVideoEncoders",
                     "Diagnostics:MaxCameraFormats", "Diagnostics:MaxAudioProbeDuration",
                     "Diagnostics:AllowProcessDumps", "Diagnostics:AllowDriverVerifier", "Diagnostics:AllowFirewallInventory",
                     "Diagnostics:AllowKernelDumpStaging", "Diagnostics:AllowEvidenceBundles",
                     "Diagnostics:MaxBundleBytes", "Diagnostics:MinBundleFreeBytes",
                     "Diagnostics:MaxFirewallRules", "Diagnostics:MaxCrashReports",
                     "Diagnostics:MaxCrashReportFileBytes", "Diagnostics:MaxDumpBytes",
                     "Diagnostics:MinDumpFreeBytes",
                     "Performance:AllowKernelTrace", "Performance:AllowRawEtlCapture",
                     "Performance:AllowStorageProbes", "Performance:AllowPacketDropCapture",
                     "Performance:MaxSampleDuration",
                     "Performance:MinSampleIntervalMilliseconds", "Performance:MaxCounterPaths",
                     "Performance:MaxKernelTraceDuration", "Performance:MaxKernelTraceEvents",
                     "Performance:MaxRawEtlDuration", "Performance:MaxRawEtlBytes",
                     "Performance:MinFreeDiskBytes",                      "Performance:MaxStorageProbeBytes",
                     "Performance:MaxStorageProbeDuration",
                     "Performance:MaxPacketDropDuration",
                     "Audio:AllowSetDefault", "Audio:MeterSampleMilliseconds",
                     "Desktop:AllowScreenshots", "Desktop:MaxScreenshotBytes",
                     "Desktop:AllowWindowPlacement", "Desktop:AllowDisplayLayoutChanges",
                     "Desktop:AllowDesktopSessions", "Desktop:MaxDesktopSessions", "Desktop:DesktopSessionLease",
                     "Desktop:MaxWindowEventCaptures", "Desktop:MaxWindowEvents", "Desktop:MaxWindowEventBytes",
                     "Desktop:MaxWindowEventDuration", "Desktop:WindowEventRetention",
                     "Desktop:DisplayTransactionLease", "Desktop:DisplayObservationIntervalMilliseconds"
                 })
        {
            Assert.Contains(name, generated, StringComparison.Ordinal);
            Assert.Contains(name, reference, StringComparison.Ordinal);
        }

        foreach (VestigoModule module in ModuleRegistry.All)
        {
            Assert.Contains(module.Name, reference, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GeneratedToolCatalog_FormatsTypesAndDefaults()
    {
        string generated = McpToolCatalog.Markdown();

        Assert.Contains("| Parameter | Type | Required | Default | Description |", generated, StringComparison.Ordinal);
        Assert.Contains("| `env` | `Dictionary<string, string>` |", generated, StringComparison.Ordinal);
        Assert.Contains("| `waitSeconds` | `double` |", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("Dictionary`2", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("| `Double` |", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownLinks_ResolveInsideTheRepository()
    {
        string root = FindRepositoryRoot();
        string[] documents = Directory.GetFiles(root, "*.md", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(documents, path => path.EndsWith($"{Path.DirectorySeparatorChar}server{Path.DirectorySeparatorChar}README.md", StringComparison.OrdinalIgnoreCase));

        foreach (string document in documents)
        {
            string text = File.ReadAllText(document);
            HashSet<string> localSlugs = HeadingSlugs(text);
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, @"\[[^\]]+\]\(([^)]+)\)"))
            {
                string target = match.Groups[1].Value;
                if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] parts = target.Split('#', 2);
                string path = parts[0];
                string? fragment = parts.Length > 1 ? parts[1] : null;
                if (path.Length == 0)
                {
                    Assert.True(fragment is not null && localSlugs.Contains(fragment),
                        $"{document} links to missing fragment #{fragment}");
                    continue;
                }

                string resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(document)!, path));
                Assert.True(File.Exists(resolved) || Directory.Exists(resolved), $"{document} links to missing {target}");
                if (fragment is not null && File.Exists(resolved))
                {
                    Assert.True(HeadingSlugs(File.ReadAllText(resolved)).Contains(fragment),
                        $"{document} links to missing fragment {target}");
                }
            }
        }
    }

    private static HashSet<string> HeadingSlugs(string markdown)
    {
        HashSet<string> slugs = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     markdown,
                     @"<h[1-6]\b[^>]*\bid\s*=\s*[""']([^""']+)[""']",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            string id = match.Groups[1].Value.Trim();
            if (id.Length > 0)
            {
                slugs.Add(id);
            }
        }

        foreach (string line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (!line.StartsWith('#'))
            {
                continue;
            }

            string heading = line.TrimStart('#').Trim().Replace("`", "", StringComparison.Ordinal).Replace("*", "", StringComparison.Ordinal);
            string slug = System.Text.RegularExpressions.Regex.Replace(heading.ToLowerInvariant(), @"[^\p{L}\p{N}\s_-]", "");
            slug = System.Text.RegularExpressions.Regex.Replace(slug, @"\s", "-");
            if (slug.Length == 0)
            {
                continue;
            }

            int suffix = seen.GetValueOrDefault(slug);
            string candidate = suffix == 0 ? slug : $"{slug}-{suffix}";
            while (!slugs.Add(candidate))
            {
                suffix++;
                candidate = $"{slug}-{suffix}";
            }

            seen[slug] = suffix == 0 ? 1 : suffix + 1;
        }

        return slugs;
    }

    [Fact]
    public void HeadingSlugs_SuffixesRepeatedHeadings()
    {
        HashSet<string> slugs = HeadingSlugs("## Example\n\n## Example\n\n## Example 1\n\n## Other\n");

        Assert.Contains("example", slugs);
        Assert.Contains("example-1", slugs);
        Assert.Contains("example-1-1", slugs);
        Assert.Contains("other", slugs);
        Assert.DoesNotContain("example-2", slugs);
    }

    [Fact]
    public void HeadingSlugs_IncludesHtmlHeadingIds()
    {
        HashSet<string> slugs = HeadingSlugs(
            "## Local settings\n\n<h2 id=\"devices-and-drivers\">Devices and drivers</h2>\n");

        Assert.Contains("local-settings", slugs);
        Assert.Contains("devices-and-drivers", slugs);
    }

    [Fact]
    public void HeadingSlugs_PreservesUnderscoresAndEachWhitespaceAsHyphen()
    {
        HashSet<string> slugs = HeadingSlugs("## Feature selection (`ADDLOCAL` / `REMOVE` vs `VESTIGO_MOD_*`)\n");

        Assert.Contains("feature-selection-addlocal--remove-vs-vestigo_mod_", slugs);
    }

    [Fact]
    public void InstallerLicense_MatchesRepositoryLicense()
    {
        string root = FindRepositoryRoot();
        string license = File.ReadAllText(Path.Combine(root, "LICENSE"));
        string rtf = File.ReadAllText(Path.Combine(root, "installer", "License.rtf"));

        Assert.Contains("MIT License", rtf, StringComparison.Ordinal);
        Assert.Contains("Benjamin H\\u246?glinger-Stelzer", rtf, StringComparison.Ordinal);
        Assert.Contains("THE SOFTWARE IS PROVIDED \"AS IS\"", license, StringComparison.Ordinal);
        Assert.Contains("THE SOFTWARE IS PROVIDED \"AS IS\"", rtf, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerBrandingAssets_HaveExpectedWiXFormatsAndWiring()
    {
        string root = FindRepositoryRoot();
        string assetsDir = Path.Combine(root, "installer", "Assets");

        AssertUncompressed24BitBmp(Path.Combine(assetsDir, "banner.bmp"), expectedWidth: 493, expectedHeight: 58);
        AssertUncompressed24BitBmp(Path.Combine(assetsDir, "dialog.bmp"), expectedWidth: 493, expectedHeight: 312);
        AssertValidMultiSizeIco(Path.Combine(assetsDir, "vestigo.ico"), [16, 32, 48, 256]);

        string program = File.ReadAllText(Path.Combine(root, "installer", "Program.cs"));
        Assert.Contains("BannerImage = bannerPath", program, StringComparison.Ordinal);
        Assert.Contains("BackgroundImage = dialogPath", program, StringComparison.Ordinal);
        Assert.Contains("ControlPanelInfo.ProductIcon = productIconPath", program, StringComparison.Ordinal);
        Assert.Contains("banner.bmp", program, StringComparison.Ordinal);
        Assert.Contains("dialog.bmp", program, StringComparison.Ordinal);
        Assert.Contains("vestigo.ico", program, StringComparison.Ordinal);

        XDocument csproj = XDocument.Load(Path.Combine(root, "installer", "Vestigo.Installer.csproj"));
        foreach (string asset in new[] { @"Assets\banner.bmp", @"Assets\dialog.bmp", @"Assets\vestigo.ico" })
        {
            XElement? item = csproj.Descendants("None")
                .FirstOrDefault(element => string.Equals((string?)element.Attribute("Update"), asset, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(item);
            Assert.Equal("PreserveNewest", item.Element("CopyToOutputDirectory")?.Value);
        }
    }

    private static void AssertUncompressed24BitBmp(string path, int expectedWidth, int expectedHeight)
    {
        Assert.True(File.Exists(path), $"Expected BMP asset at '{path}'.");
        byte[] bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 54, $"BMP '{path}' is truncated ({bytes.Length} bytes).");
        Assert.Equal((byte)'B', bytes[0]);
        Assert.Equal((byte)'M', bytes[1]);

        uint pixelDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(10, 4));
        int dibHeaderSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(14, 4));
        int width = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18, 4));
        int height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4)));
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(26, 2));
        ushort bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28, 2));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(30, 4));

        Assert.True(dibHeaderSize >= 40, $"Unexpected DIB header size {dibHeaderSize} in '{path}'.");
        Assert.True((ulong)pixelDataOffset >= 14UL + (ulong)(uint)dibHeaderSize, $"BMP '{path}' pixel offset {pixelDataOffset} overlaps header.");
        Assert.Equal(expectedWidth, width);
        Assert.Equal(expectedHeight, height);
        Assert.Equal((ushort)1, planes);
        Assert.Equal((ushort)24, bitsPerPixel);
        Assert.Equal(0u, compression);

        ulong rowStride = (((ulong)(uint)width * 3UL) + 3UL) & ~3UL;
        ulong requiredBytes = (ulong)pixelDataOffset + rowStride * (ulong)(uint)height;
        Assert.True((ulong)bytes.Length >= requiredBytes, $"BMP '{path}' pixel data is truncated ({bytes.Length} < {requiredBytes} bytes).");
    }

    private static void AssertValidMultiSizeIco(string path, int[] requiredSizes)
    {
        Assert.True(File.Exists(path), $"Expected ICO asset at '{path}'.");
        byte[] bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 6, $"ICO '{path}' is truncated ({bytes.Length} bytes).");

        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2));
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2, 2));
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));

        Assert.Equal((ushort)0, reserved);
        Assert.Equal((ushort)1, type);
        Assert.True(count >= requiredSizes.Length, $"ICO '{path}' has only {count} image entries.");
        Assert.True(bytes.Length >= 6 + count * 16, $"ICO '{path}' directory is truncated.");

        HashSet<int> foundSizes = [];
        for (int i = 0; i < count; i++)
        {
            int entryOffset = 6 + i * 16;
            int width = bytes[entryOffset] == 0 ? 256 : bytes[entryOffset];
            int height = bytes[entryOffset + 1] == 0 ? 256 : bytes[entryOffset + 1];
            uint imageBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entryOffset + 8, 4));
            uint imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entryOffset + 12, 4));

            Assert.Equal(width, height);
            Assert.True(imageBytes > 0, $"ICO entry {i} has zero payload length.");
            Assert.True((ulong)imageOffset + imageBytes <= (ulong)bytes.Length, $"ICO entry {i} payload exceeds file bounds.");
            Assert.True(foundSizes.Add(width), $"ICO '{path}' contains duplicate {width}x{width} entry.");
        }

        foreach (int size in requiredSizes)
        {
            Assert.Contains(size, foundSizes);
        }
    }

    private static string ServerRuntimeConfigPath()
    {
        string[] segments = AppContext.BaseDirectory.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        int bin = Array.FindLastIndex(segments, segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase));
        Assert.True(bin >= 0 && bin < segments.Length - 1, AppContext.BaseDirectory);
        return Path.Combine([FindRepositoryRoot(), "server", "bin", .. segments[(bin + 1)..], "Vestigo.runtimeconfig.json"]);
    }

    internal static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vestigo.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
