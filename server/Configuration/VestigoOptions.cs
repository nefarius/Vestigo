using System.Net;
using System.Net.Sockets;

using Vestigo.Audio;
using Vestigo.DebugOutput;
using Vestigo.Desktop;
using Vestigo.Devices;
using Vestigo.Diagnostics;
using Vestigo.Input;
using Vestigo.Performance;
using Vestigo.RegistryProbe;
using Vestigo.ScheduledTasks;
using Vestigo.Services;
using Vestigo.Software;
using Vestigo.SystemInfo;
using Vestigo.Updates;

namespace Vestigo.Configuration;

/// <summary>
///     Host, authorization, path, and capture limits loaded from configuration.
/// </summary>
public sealed class VestigoOptions
{
    public const string SectionName = "Vestigo";

    public PluginOptions Plugins { get; set; } = new();

    public string ListenAddress { get; set; } = "127.0.0.1";

    public int ListenPort { get; set; } = 5098;

    public TlsOptions Tls { get; set; } = new();

    public TunnelOptions Tunnel { get; set; } = new();

    public List<string> ApiTokens { get; set; } = [];

    public List<string> AllowedInputRoots { get; set; } = [];

    public List<string> AllowedOutputRoots { get; set; } = [];

    public List<RootDefinition> Roots { get; set; } = [];

    /// <summary>
    ///     Adds lettered drive volumes as named roots (<c>drive-c</c>, <c>drive-d</c>, …). Default is
    ///     <see cref="VolumeRootMode.None" /> so hand-written configs stay unchanged. The MSI writes
    ///     <see cref="VolumeRootMode.FixedVolumes" /> on a fresh install.
    /// </summary>
    public VolumeRootMode VolumeRoots { get; set; } = VolumeRootMode.None;

    /// <summary>Access granted to every volume root produced by <see cref="VolumeRoots" />.</summary>
    public RootAccess VolumeRootAccess { get; set; } = RootAccess.Read | RootAccess.Write | RootAccess.Execute;

    public Dictionary<string, ModuleSettings> Modules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ProcessesOptions Processes { get; set; } = new();

    public RemoteDebuggerOptions RemoteDebugger { get; set; } = new();

    public FilesOptions Files { get; set; } = new();

    public Vestigo.ConfigSnapshots.ConfigSnapshotsOptions ConfigSnapshots { get; set; } = new();

    public DevicesOptions Devices { get; set; } = new();

    public ServicesOptions Services { get; set; } = new();

    public ScheduledTasksOptions ScheduledTasks { get; set; } = new();

    public SoftwareOptions Software { get; set; } = new();

    public SystemOptions System { get; set; } = new();

    public UpdatesOptions Updates { get; set; } = new();

    public Vestigo.WindowsServicing.WindowsServicingOptions WindowsServicing { get; set; } = new();

    public int MaxConcurrentJobs { get; set; } = 8;

    public long MaxJobOutputBytes { get; set; } = 64L * 1024 * 1024;

    public TimeSpan JobRetention { get; set; } = TimeSpan.FromHours(24);

    public int MaxJobReadBytes { get; set; } = 64 * 1024;

    public string? SymbolServer { get; set; }

    public string? SymbolCache { get; set; }

    public SymbolServerAuthOptions SymbolServerAuth { get; set; } = new();

    /// <summary>Upper bound for entries extracted from one uploaded trace archive.</summary>
    public int MaxArchiveEntries { get; set; } = 10_000;

    public long MaxInputBytes { get; set; } = 4L * 1024 * 1024 * 1024;

    public int MaxEvents { get; set; } = 1_000_000;

    public long MaxOutputBytes { get; set; } = 512L * 1024 * 1024;

    public TimeSpan MaxCaptureDuration { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan SpoolRetention { get; set; } = TimeSpan.FromHours(24);

    public int MaxConcurrentCaptures { get; set; } = 4;

    public int MaxReadBatch { get; set; } = 200;

    /// <summary>Longest time a read_capture call may wait for new events.</summary>
    public TimeSpan MaxReadWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Exact names or '*' globs of external ETW sessions that attach_etw_session may read. Empty disables attach.</summary>
    public string[] AttachableSessions { get; set; } = [];

    public uint BufferSizeKb { get; set; } = 64;

    public uint FlushTimerSeconds { get; set; } = 1;

    public string ClockResolution { get; set; } = "QueryPerformanceCounter";

    public EnvironmentOptions Environment { get; set; } = new();

    public LogsOptions Logs { get; set; } = new();

    public RegistryOptions Registry { get; set; } = new();

    public EventLogOptions EventLog { get; set; } = new();

    public DebugOutputOptions DebugOutput { get; set; } = new();

    public AudioOptions Audio { get; set; } = new();

    public DesktopOptions Desktop { get; set; } = new();

    public DiagnosticsOptions Diagnostics { get; set; } = new();

    public PerformanceOptions Performance { get; set; } = new();

    public InputOptions Input { get; set; } = new();

    public bool AuthenticationEnabled => ApiTokens.Count > 0;

    /// <summary>True when <see cref="AllowedInputRoots" /> is empty and the built-in <c>traces</c> folder is used.</summary>
    public bool UsesDefaultInputRoots => AllowedInputRoots.Count == 0;

    /// <summary>True when <see cref="AllowedOutputRoots" /> is empty and the built-in <c>traces</c> folder is used.</summary>
    public bool UsesDefaultOutputRoots => AllowedOutputRoots.Count == 0;

    public bool UsesDefaultTraceRoots => UsesDefaultInputRoots && UsesDefaultOutputRoots;

    public bool IsTraceEnabled =>
        !Modules.TryGetValue("Trace", out ModuleSettings? settings) || settings.Enabled;

    /// <summary>
    ///     True when the built-in <c>traces</c> named root should be registered: Trace is enabled, input roots are
    ///     empty, and no configured root already uses that name.
    /// </summary>
    public bool ShouldGenerateTracesRoot =>
        IsTraceEnabled &&
        UsesDefaultInputRoots &&
        !Roots.Any(root => string.Equals(root.Name, "traces", StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> EffectiveInputRoots =>
        AllowedInputRoots.Count == 0 ? [VestigoPaths.TraceDirectory] : AllowedInputRoots;

    public IReadOnlyList<string> EffectiveOutputRoots =>
        AllowedOutputRoots.Count == 0 ? [VestigoPaths.TraceDirectory] : AllowedOutputRoots;

    public string EffectiveSymbolCache =>
        string.IsNullOrWhiteSpace(SymbolCache) ? VestigoPaths.DefaultSymbolCache : SymbolCache;

    public bool ShouldGenerateTracesRootWarning =>
        IsTraceEnabled &&
        UsesDefaultInputRoots &&
        Roots.Any(root => string.Equals(root.Name, "traces", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     Returns a startup warning when a configured <c>traces</c> root replaces the built-in folder, otherwise null.
    /// </summary>
    public string? GetTracesRootOverrideWarning() =>
        ShouldGenerateTracesRootWarning
            ? "Vestigo:Roots already defines a 'traces' root; the built-in trace folder is not registered as a named root."
            : null;

    /// <summary>
    ///     Returns a startup warning when <see cref="SymbolServer" /> has a query string, otherwise null.
    /// </summary>
    public string? GetSymbolServerQueryWarning()
    {
        if (string.IsNullOrWhiteSpace(SymbolServer) ||
            !Uri.TryCreate(SymbolServer, UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrEmpty(uri.Query))
        {
            return null;
        }

        return "Vestigo:SymbolServer contains a query string. API keys in the URL may be logged; use Vestigo:SymbolServerAuth instead.";
    }

    /// <summary>
    ///     True when <see cref="ListenAddress" /> is an IP address other than loopback, such as 0.0.0.0 or ::.
    /// </summary>
    public bool IsBoundBeyondLoopback =>
        IPAddress.TryParse(ListenAddress, out IPAddress? address) && !IPAddress.IsLoopback(address);

    internal string FormattedListenEndpoint => FormatListenEndpoint(ListenAddress, ListenPort);

    internal static string FormatListenEndpoint(string address, int port) =>
        IPAddress.TryParse(address, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{ip}]:{port}"
            : $"{address}:{port}";

    /// <summary>Scheme and host used when an HTTP context is not available.</summary>
    public string PublicOrigin
    {
        get
        {
            string host = IPAddress.TryParse(ListenAddress, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{ip}]"
                : ListenAddress;
            string scheme = Tls.IsEnabled ? "https" : "http";
            return $"{scheme}://{host}:{ListenPort}";
        }
    }

    /// <summary>
    ///     Returns a startup warning when the server is reachable from the network without any API token, otherwise null.
    ///     The message never contains token values.
    /// </summary>
    public string? GetExposureWarning() =>
        Tunnel.IsEnabled && !AuthenticationEnabled
            ? "SECURITY WARNING: Vestigo:Tunnel requires Vestigo:ApiTokens. The tunnel will not start without host authentication."
        : Tunnel.Mode == TunnelMode.DirectHttps
            ? "SECURITY WARNING: Vestigo:Tunnel DirectHttps terminates public TLS at the relay. The relay can read and modify MCP traffic, bearer tokens, files, and logon consent submissions."
        : IsBoundBeyondLoopback && !AuthenticationEnabled
            ? $"SECURITY WARNING: Vestigo is listening on non-loopback address {FormattedListenEndpoint} and no Vestigo:ApiTokens are configured. " +
              "Anyone who can reach this port can use /mcp to capture traces and read files within the allowed roots. " +
              "Configure Vestigo:ApiTokens or bind to a loopback address."
            : null;

    /// <summary>
    ///     Returns a startup warning when volume roots grant Write or Execute on whole volumes, otherwise null.
    /// </summary>
    public string? GetVolumeRootWarning()
    {
        if (VolumeRoots == VolumeRootMode.None ||
            (VolumeRootAccess & (RootAccess.Write | RootAccess.Execute)) == 0)
        {
            return null;
        }

        return $"SECURITY WARNING: Vestigo:VolumeRoots is {VolumeRoots} with {VolumeRootAccess} access. " +
               "A client can replace files on those volumes, including drivers, services and scripts. " +
               "Grant Write or Execute only when needed, and use API tokens whenever the endpoint is reachable by more than one user.";
    }

    public void Validate()
    {
        Plugins.Validate();
        if (!IPAddress.TryParse(ListenAddress, out IPAddress? address) || address.AddressFamily == AddressFamily.Unspecified)
        {
            throw new InvalidOperationException($"Vestigo:ListenAddress '{ListenAddress}' is not an IP address.");
        }


        if (ListenPort is < 1 or > 65535)
        {
            throw new InvalidOperationException("Vestigo:ListenPort must be between 1 and 65535.");
        }

        Tls.Validate();

        if (ApiTokens.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("Vestigo:ApiTokens cannot contain blank tokens.");
        }

        Tunnel.Validate();
        if (Tunnel.IsEnabled)
        {
            if (!AuthenticationEnabled)
                throw new InvalidOperationException("Vestigo:Tunnel requires host authentication through Vestigo:ApiTokens.");
            if (!IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
                throw new InvalidOperationException("Vestigo:Tunnel requires a loopback Vestigo:ListenAddress.");
        }

        if (MaxInputBytes < 1 || MaxEvents < 1 || MaxOutputBytes < 1 || MaxReadBatch < 1 || MaxConcurrentCaptures < 1 ||
            MaxArchiveEntries < 1)
        {
            throw new InvalidOperationException("Vestigo size and count limits must be positive.");
        }

        NormalizeSymbolServer();
        SymbolServerAuth.Validate(SymbolServer);

        if (MaxCaptureDuration <= TimeSpan.Zero || SpoolRetention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Vestigo durations must be positive.");
        }

        if (MaxConcurrentJobs < 1 || MaxJobOutputBytes < 1 || MaxJobReadBytes < 1 || JobRetention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Vestigo job limits must be positive.");
        }

        if (Files.MaxUploadBytes < 1)
        {
            throw new InvalidOperationException("Vestigo:Files:MaxUploadBytes must be positive.");
        }
        if (Files.TicketLifetime <= TimeSpan.Zero || Files.TicketLifetime > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("Vestigo:Files:TicketLifetime must be positive and at most 24 hours.");
        }

        ConfigSnapshots.Validate();
        Devices.Validate();
        Services.Validate();
        ScheduledTasks.Validate();
        Software.Validate();
        System.Validate();
        Updates.Validate();

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (RootDefinition root in Roots)
        {
            if (string.IsNullOrWhiteSpace(root.Name) || !global::System.Text.RegularExpressions.Regex.IsMatch(root.Name, "^[A-Za-z][A-Za-z0-9_-]+$"))
            {
                throw new InvalidOperationException(
                    $"Vestigo:Roots name '{root.Name}' must be at least two characters of letters, digits, '_' or '-' and start with a letter.");
            }

            if (!names.Add(root.Name))
            {
                throw new InvalidOperationException($"Vestigo:Roots contains duplicate name '{root.Name}'.");
            }

            if (string.IsNullOrWhiteSpace(root.Path) || !global::System.IO.Path.IsPathFullyQualified(root.Path))
            {
                throw new InvalidOperationException($"Vestigo:Roots '{root.Name}' needs an absolute Path.");
            }

            if (root.Access == RootAccess.None)
            {
                throw new InvalidOperationException($"Vestigo:Roots '{root.Name}' needs at least one access flag.");
            }

            if (VolumeRoots != VolumeRootMode.None && VolumeRootNames.ConflictsWithGenerated(root.Name))
            {
                throw new InvalidOperationException(
                    $"Vestigo:Roots name '{root.Name}' conflicts with a generated volume root. Choose a different name or set Vestigo:VolumeRoots to None.");
            }
        }

        if (!Enum.IsDefined(VolumeRoots))
        {
            throw new InvalidOperationException($"Vestigo:VolumeRoots '{VolumeRoots}' is not a recognised mode.");
        }

        if ((VolumeRootAccess & ~(RootAccess.Read | RootAccess.Write | RootAccess.Execute)) != 0)
        {
            throw new InvalidOperationException("Vestigo:VolumeRootAccess contains unrecognised flags.");
        }

        if (VolumeRoots != VolumeRootMode.None && VolumeRootAccess == RootAccess.None)
        {
            throw new InvalidOperationException("Vestigo:VolumeRootAccess needs at least one access flag when VolumeRoots is not None.");
        }

        Environment.Validate();
        WindowsServicing.Validate();
        Logs.Validate();
        Registry.Validate();
        EventLog.Validate();
        RemoteDebugger.Validate();
        DebugOutput.Validate();
        Audio.Validate();
        Desktop.Validate();
        Diagnostics.Validate();
        Performance.Validate();
        Input.Validate();

        if (MaxReadWait < TimeSpan.Zero || MaxReadWait > TimeSpan.FromMinutes(2))
        {
            throw new InvalidOperationException("Vestigo:MaxReadWait must be between 00:00:00 and 00:02:00.");
        }

        if (AttachableSessions.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("Vestigo:AttachableSessions cannot contain blank entries.");
        }

        if (BufferSizeKb == 0 || FlushTimerSeconds == 0)
        {
            throw new InvalidOperationException("ETW buffer size and flush timer must be positive.");
        }
    }

    /// <summary>
    ///     Converts <c>user:pass@</c> in <see cref="SymbolServer" /> to Basic authentication and strips it from the URL.
    /// </summary>
    internal void NormalizeSymbolServer()
    {
        if (string.IsNullOrWhiteSpace(SymbolServer) ||
            !Uri.TryCreate(SymbolServer, UriKind.Absolute, out Uri? uri) ||
            string.IsNullOrEmpty(uri.UserInfo))
        {
            return;
        }

        if (SymbolServerAuth.Scheme != SymbolServerAuthScheme.None ||
            !string.IsNullOrWhiteSpace(SymbolServerAuth.Secret) ||
            !string.IsNullOrWhiteSpace(SymbolServerAuth.SecretFile))
        {
            throw new InvalidOperationException(
                "Vestigo:SymbolServer contains userinfo and Vestigo:SymbolServerAuth is also set. Use only one.");
        }

        string[] parts = uri.UserInfo.Split(':', 2);
        SymbolServerAuth.Scheme = SymbolServerAuthScheme.Basic;
        SymbolServerAuth.Username = Uri.UnescapeDataString(parts[0]);
        SymbolServerAuth.Secret = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "";

        UriBuilder builder = new(uri) { UserName = "", Password = "" };
        SymbolServer = builder.Uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
    }
}
