using Vestigo.Configuration;
using Vestigo.Jobs;
using Vestigo.Tools;

namespace Vestigo.Modules;

/// <summary>
///     The explicit list of feature modules. Add new modules here.
/// </summary>
public static class ModuleRegistry
{
    public static IReadOnlyList<VestigoModule> All { get; } =
    [
        new DevicesModule(),
        new JobsModule(),
        new ServicesModule(),
        new ScheduledTasksModule(),
        new SoftwareModule(),
        new Files.FilesModule(),
        new ConfigSnapshotsModule(),
        new ProcessesModule(),
        new RemoteDebuggerModule(),
        new TraceModule(),
        new EnvironmentModule(),
        new SystemModule(),
        new PowerModule(),
        new LogsModule(),
        new RegistryModule(),
        new EventLogModule(),
        new DesktopModule(),
        new InputModule(),
        new AudioModule(),
        new DebugOutputModule(),
        new DiagnosticsModule(),
        new PerformanceModule(),
        new WindowsServicingModule(),
        new UpdatesModule()
    ];

    public static IReadOnlyList<VestigoModule> Enabled(VestigoOptions options, IReadOnlyList<VestigoModule>? modules = null)
    {
        IReadOnlyList<VestigoModule> all = modules ?? All;
        List<VestigoModule> ordered = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visiting = new(StringComparer.OrdinalIgnoreCase);
        foreach (VestigoModule module in all.Where(module => module.IsEnabled(options))) Visit(module);
        return ordered;

        void Visit(VestigoModule module)
        {
            if (visited.Contains(module.Name)) return;
            if (!visiting.Add(module.Name))
                throw new InvalidOperationException($"Module dependency cycle involving '{module.Name}'.");
            foreach (string name in module.Dependencies)
            {
                VestigoModule? dependency = all.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                if (dependency is null || !dependency.IsEnabled(options))
                    throw new InvalidOperationException($"Vestigo:Modules:{module.Name} requires the {name} module, which is missing or disabled.");
                Visit(dependency);
            }
            visiting.Remove(module.Name);
            visited.Add(module.Name);
            ordered.Add(module);
        }
    }

    /// <summary>Names of modules <see cref="Enabled" /> would activate for these options.</summary>
    public static IReadOnlySet<string> ResolveEnabled(VestigoOptions options, IReadOnlyList<VestigoModule>? modules = null)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (VestigoModule module in Enabled(options, modules))
        {
            names.Add(module.Name);
        }

        return names;
    }

    /// <summary>Rejects configuration entries that name no known module.</summary>
    public static void ValidateConfiguration(VestigoOptions options, IReadOnlyList<VestigoModule>? modules = null)
    {
        IReadOnlyList<VestigoModule> all = modules ?? All;
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (VestigoModule module in all)
            if (string.IsNullOrWhiteSpace(module.Name) || !System.Text.RegularExpressions.Regex.IsMatch(module.Name, "^[A-Za-z][A-Za-z0-9_-]*$") || !names.Add(module.Name))
                throw new InvalidOperationException($"Invalid or duplicate module name '{module.Name}' ({(module is Plugins.ExternalModuleAdapter external ? "plugin '" + external.PluginId + "'" : module.GetType().FullName)}).");
        foreach (string name in options.Modules.Keys)
        {
            if (!all.Any(module => string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Vestigo:Modules:{name} does not match a known module ({string.Join(", ", all.Select(module => module.Name))}). Check plugin startup diagnostics if this is an external module.");
            }
        }

        _ = Enabled(options, all); // Also validates required dependencies and cycles.
    }

    /// <summary>
    ///     Returns a startup warning naming administrator-equivalent capabilities, and separately a Desktop
    ///     enumerator, Audio enumerator, or machine-wide DebugOutput reader, that are enabled while no API token
    ///     is configured, otherwise null. This is a warning,
    ///     never a failure: an operator may deliberately run an open server on an isolated network. The message
    ///     never contains token values.
    /// </summary>
    public static string? GetPrivilegedModuleWarning(VestigoOptions options, IReadOnlyList<VestigoModule>? modules = null)
    {
        if (options.AuthenticationEnabled)
        {
            return null;
        }

        IReadOnlyList<VestigoModule> enabled = Enabled(options, modules);
        List<string> capabilities = [];
        capabilities.AddRange(enabled.Where(module => module.Capabilities.Count > 0)
            .Select(module => $"{module.Name} ({string.Join(", ", module.Capabilities)})"));
        // Services is on by default, so it only counts once the server is reachable from the network;
        // otherwise every default loopback install would warn.
        foreach (string name in new[] { "Processes", "RemoteDebugger", "Devices", "Services" })
        {
            if (name == "Services" && !options.IsBoundBeyondLoopback)
            {
                continue;
            }

            if (enabled.Any(module => module.Name == name))
            {
                capabilities.Add(name);
            }
        }

        if (options.Processes.AllowSessionTargeting && enabled.Any(module => module.Name == "Processes"))
        {
            capabilities.Add("Processes session targeting (run processes in explicit user sessions)");
        }

        if (options.Software.AllowUninstall && enabled.Any(module => module.Name == "Software"))
        {
            capabilities.Add("Software uninstall");
        }

        if (options.Input.AllowInput && enabled.Any(module => module.Name == "Input"))
        {
            capabilities.Add("Input injection (mouse and keyboard as the console user)");
        }

        if (options.ScheduledTasks.AllowChanges && enabled.Any(module => module.Name == "ScheduledTasks"))
        {
            capabilities.Add("Scheduled task changes");
        }

        if (options.System.AllowBootConfigurationChanges && enabled.Any(module => module.Name == "System"))
        {
            capabilities.Add("Boot configuration changes");
        }

        if (options.System.AllowUacChanges && enabled.Any(module => module.Name == "System"))
        {
            capabilities.Add("UAC changes");
        }

        if (options.System.AllowReboot && enabled.Any(module => module.Name == "System"))
        {
            capabilities.Add("Machine reboot");
        }

        if (options.System.AllowAutoLogonChanges && enabled.Any(module => module.Name == "System"))
        {
            capabilities.Add("Auto-logon changes");
        }

        if (options.System.AllowInteractiveLogon && enabled.Any(module => module.Name == "System"))
        {
            capabilities.Add("Interactive logon/unlock");
        }

        if (options.Updates.AllowSelfUpdate && enabled.Any(module => module.Name == "Updates"))
        {
            capabilities.Add("Self-update");
        }

        if (enabled.Any(module => module.Name == "ConfigSnapshots"))
        {
            capabilities.Add("ConfigSnapshots (file snapshot and rollback inside Write roots)");
        }

        if (options.Registry.AllowSnapshotRestore && enabled.Any(module => module.Name == "Registry"))
        {
            capabilities.Add("Registry snapshot restore (writes allow-listed registry values)");
        }

        bool debugOutput = enabled.Any(module => module.Name == "DebugOutput");
        bool desktop = enabled.Any(module => module.Name == "Desktop");
        bool desktopScreenshots = desktop && options.Desktop.AllowScreenshots;
        bool desktopPlacement = desktop && options.Desktop.AllowWindowPlacement;
        bool desktopLayout = desktop && options.Desktop.AllowDisplayLayoutChanges;
        bool desktopSessions = desktop && options.Desktop.AllowDesktopSessions;
        bool audio = enabled.Any(module => module.Name == "Audio");
        bool audioSetDefault = audio && options.Audio.AllowSetDefault;
        bool servicing = enabled.Any(module => module.Name == "WindowsServicing");
        bool registry = enabled.Any(module => module.Name == "Registry");

        bool performance = enabled.Any(module => module.Name == "Performance");
        bool performanceKernel = performance && options.Performance.AllowKernelTrace;
        bool performanceRawEtl = performance && options.Performance.AllowRawEtlCapture;
        bool performanceStorage = performance && options.Performance.AllowStorageProbes;
        bool performancePacketDrop = performance && options.Performance.AllowPacketDropCapture;
        bool diagnostics = enabled.Any(module => module.Name == "Diagnostics");
        bool diagnosticsOnline = diagnostics && options.Diagnostics.AllowOnlineRevocation;
        bool diagnosticsProbes = diagnostics && options.Diagnostics.AllowCaptureProbes;
        bool diagnosticsNetwork = diagnostics && options.Diagnostics.AllowNetworkProbes;
        bool diagnosticsPlayback = diagnostics && options.Diagnostics.AllowAudioPlayback;
        bool diagnosticsDumps = diagnostics && options.Diagnostics.AllowProcessDumps;
        bool diagnosticsKernelDumps = diagnostics && options.Diagnostics.AllowKernelDumpStaging;
        bool diagnosticsEvidence = diagnostics && options.Diagnostics.AllowEvidenceBundles;
        bool diagnosticsFirewall = diagnostics && options.Diagnostics.AllowFirewallInventory;
        bool diagnosticsVerifier = diagnostics && options.Diagnostics.AllowDriverVerifier;
        if (capabilities.Count == 0 && !debugOutput && !desktop && !audio && !diagnostics && !performance && !servicing && !registry)
        {
            return null;
        }

        string reach = options.IsBoundBeyondLoopback
            ? $"The server listens on {options.FormattedListenEndpoint}, so anyone who can reach this port on the network"
            : "Any local client";
        if (capabilities.Count == 0)
        {
            List<string> names = [];
            if (servicing) names.Add("WindowsServicing");
            if (registry) names.Add("Registry");
            List<string> clauses = [];
            if (servicing) clauses.Add($"{reach} can read reboot queue paths, update history, CBS package metadata and root-confined servicing logs.");
            if (registry) clauses.Add($"{reach} can read registry values under the allowed prefixes. Values are returned to the client and are not written to the log.");
            if (desktop)
            {
                names.Add("Desktop");
                string desktopClause = $"{reach} can list windows, titles, and displays on the console user's desktop, inspect those windows, and capture window events.";
                if (desktopScreenshots)
                {
                    desktopClause += " They can take screenshots of that desktop. A client can also publish a short-lived, single-use link to a downscaled preview; that link does not require an API token.";
                }

                if (desktopPlacement)
                {
                    desktopClause += " They can move windows by client rectangle.";
                }

                if (desktopLayout)
                {
                    desktopClause += " They can change the active display layout.";
                }

                if (desktopSessions)
                {
                    desktopClause += " They can create named test desktops and switch the console user's input to one.";
                }

                clauses.Add(desktopClause);
            }

            if (audio)
            {
                names.Add("Audio");
                clauses.Add(
                    audioSetDefault
                        ? $"{reach} can list audio devices and the processes using them, and can change the default audio devices."
                        : $"{reach} can list audio devices and the processes using them.");
            }

            if (debugOutput)
            {
                names.Add("DebugOutput");
                clauses.Add($"{reach} can read OutputDebugString messages from every session.");
            }

            if (diagnostics)
            {
                names.Add("Diagnostics");
                clauses.Add(DiagnosticsClause(reach, diagnosticsOnline, diagnosticsProbes, diagnosticsNetwork, diagnosticsPlayback, diagnosticsDumps, diagnosticsFirewall, diagnosticsVerifier, diagnosticsKernelDumps, diagnosticsEvidence));
            }

            if (performance)
            {
                names.Add("Performance");
                clauses.Add(PerformanceClause(reach, performanceKernel, performanceRawEtl, performanceStorage, performancePacketDrop));
            }

            string named = names.Count == 1
                ? $"the {names[0]} module is enabled"
                : $"the {string.Join(" and ", names)} modules are enabled";
            return $"SECURITY WARNING: Vestigo has no Vestigo:ApiTokens and {named}. " +
                   string.Join(" ", clauses) + " " +
                   "This is acceptable for an isolated lab network; otherwise configure Vestigo:ApiTokens.";
        }

        string extras = servicing ? "The WindowsServicing module can also disclose reboot queue paths, update history, CBS package metadata and root-confined servicing logs. " : "";
        if (registry)
        {
            extras += "The Registry module can also read registry values under the allowed prefixes. Values are returned to the client and are not written to the log. ";
        }
        if (desktop)
        {
            extras += "The Desktop module is also enabled, so the same clients can list windows and titles, inspect window geometry, DPI, styles, and process integrity, capture window events, and list displays. ";
            if (desktopScreenshots)
            {
                extras += "They can take screenshots of that desktop. A client can also publish a short-lived, single-use link to a downscaled preview; that link does not require an API token. ";
            }

            if (desktopPlacement)
            {
                extras += "They can move windows by client rectangle. ";
            }

            if (desktopLayout)
            {
                extras += "They can change the active display layout. ";
            }

            if (desktopSessions)
            {
                extras += "They can create named test desktops and switch the console user's input to one. ";
            }
        }

        if (audio)
        {
            extras += audioSetDefault
                ? "The Audio module is also enabled, so the same clients can list audio devices and the processes using them, and can change the default audio devices. "
                : "The Audio module is also enabled, so the same clients can list audio devices and the processes using them. ";
        }

        if (debugOutput)
        {
            extras += "The DebugOutput module is also enabled, so the same clients can read OutputDebugString messages from every session. ";
        }

        if (diagnostics)
        {
            extras += "The Diagnostics module is also enabled, so the same clients can " + DiagnosticsDetail(diagnosticsOnline, diagnosticsProbes, diagnosticsNetwork, diagnosticsPlayback, diagnosticsDumps, diagnosticsFirewall, diagnosticsVerifier, diagnosticsKernelDumps, diagnosticsEvidence) + " ";
        }

        if (performance)
        {
            extras += "The Performance module is also enabled, so the same clients can " + PerformanceDetail(performanceKernel, performanceRawEtl, performanceStorage, performancePacketDrop) + " ";
        }

        if (options.Updates.AllowSelfUpdate && enabled.Any(module => module.Name == "Updates"))
        {
            extras += "The Updates module can also install the latest signed Vestigo release and restart the service. ";
        }

        return $"SECURITY WARNING: Vestigo has no Vestigo:ApiTokens and these administrator-equivalent capabilities are enabled: {string.Join(", ", capabilities)}. " +
               $"{reach} can run programs, control services or drivers, or uninstall software as the service account. " +
               extras +
               "This is acceptable for an isolated lab network; otherwise configure Vestigo:ApiTokens.";
    }

    private static string DiagnosticsClause(string reach, bool online, bool probes, bool network, bool playback, bool dumps, bool firewall, bool verifier, bool kernelDumps, bool evidence) =>
        $"{reach} can {DiagnosticsDetail(online, probes, network, playback, dumps, firewall, verifier, kernelDumps, evidence)}";

    private static string DiagnosticsDetail(bool online, bool probes, bool network, bool playback, bool dumps, bool firewall, bool verifier, bool kernelDumps, bool evidence)
    {
        string text = online
            ? "inspect binaries inside configured roots, verify signatures including online revocation checks, list loaded modules of running processes, read SetupAPI device-install logs, explain a device problem code, explain a driver load failure from cited evidence, list graphics adapters, list TCP and UDP bindings owned by a process or the whole machine, inspect TCP connection statistics, read routing, DNS, and proxy configuration, list Media Foundation video encoders and camera formats, check an audio format, list Windows Error Reporting report metadata, read Driver Verifier state, and list kernel dump file names and header metadata."
            : "inspect binaries inside configured roots, verify signatures, list loaded modules of running processes, read SetupAPI device-install logs, explain a device problem code, explain a driver load failure from cited evidence, list graphics adapters, list TCP and UDP bindings owned by a process or the whole machine, inspect TCP connection statistics, read routing, DNS, and proxy configuration, list Media Foundation video encoders and camera formats, check an audio format, list Windows Error Reporting report metadata, read Driver Verifier state, and list kernel dump file names and header metadata.";
        if (probes)
        {
            text += " Capture probes may observe whether frames arrive, and they do not return pixels.";
        }

        if (network)
        {
            text += " Network probes may contact allow-listed destinations for endpoint, latency, and path tests, and they do not capture packets.";
        }

        if (playback)
        {
            text += " Audio playback probes may play a synthetic tone on a render endpoint.";
        }

        if (dumps)
        {
            text += " Process dumps may write a minidump of a running process into a Write root.";
        }

        if (kernelDumps)
        {
            text += " Kernel dump staging may copy a selected kernel dump into a Write root and issue a one-time download ticket.";
        }

        if (evidence)
        {
            text += " Evidence bundles may archive selected host, software, service, process, job, file, event-log, and screenshot data into a Write root and can issue a one-time download ticket.";
        }

        if (firewall)
        {
            text += " Firewall inventory may list Windows Firewall profiles and rule expressions, including application paths.";
        }

        if (verifier)
        {
            text += " Driver Verifier changes may bugcheck after the next boot.";
        }

        return text;
    }

    private static string PerformanceClause(string reach, bool kernel, bool rawEtl, bool storage, bool packetDrop) =>
        $"{reach} can {PerformanceDetail(kernel, rawEtl, storage, packetDrop)}";

    private static string PerformanceDetail(bool kernel, bool rawEtl, bool storage, bool packetDrop)
    {
        string text = "sample performance counters, inspect storage topology, filesystem minifilters, and network adapters, offloads, and NDIS/WFP filters, inspect VM and hypervisor environment, probe scheduler jitter, sample process I/O and EcoQoS, inspect wait chains, and read memory and kernel-pool pressure.";
        if (kernel)
        {
            text += " Kernel ETW capture may record a bounded Vestigo-Perf-* session and return latency and network summaries.";
        }

        if (rawEtl)
        {
            text += " WPR recording may write a raw .etl file into a Write root and issue a one-time download ticket.";
        }

        if (storage)
        {
            text += " Storage latency probes may write a temporary file in a Write root.";
        }

        if (packetDrop)
        {
            text += " Packet-drop capture may start a machine-global drop-only pktmon session and return drop-reason counts, not payloads.";
        }

        return text;
    }
}
