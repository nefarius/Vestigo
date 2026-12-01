namespace Vestigo.Configuration;

/// <summary>
///     Machine-wide locations for mutable Vestigo state. These stay outside the install directory.
/// </summary>
public static class VestigoPaths
{
    public const string CompanyFolderName = "Nefarius Software Solutions";
    public const string ProductFolderName = "Vestigo";

    /// <summary>True when <c>VESTIGO_SETTINGS_DIR</c> relocates the state tree (tests and development).</summary>
    public static bool IsSettingsDirectoryOverridden =>
        Environment.GetEnvironmentVariable("VESTIGO_SETTINGS_DIR") is string overrideDirectory &&
        !string.IsNullOrWhiteSpace(overrideDirectory);

    public static string SettingsDirectory =>
        IsSettingsDirectoryOverridden
            ? Path.GetFullPath(Environment.GetEnvironmentVariable("VESTIGO_SETTINGS_DIR")!)
            : Path.Combine(SettingsRoot, CompanyFolderName, ProductFolderName);

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "appsettings.json");

    public static string PluginDirectory => Path.Combine(SettingsDirectory, "plugins");

    public static string SpoolDirectory => Path.Combine(SettingsDirectory, "spool");

    public static string LogDirectory => Path.Combine(SettingsDirectory, "logs");

    public static string OwnedSessionsPath => Path.Combine(SettingsDirectory, "owned-sessions.json");

    public static string OwnedPresentationPath => Path.Combine(SettingsDirectory, "owned-presentation.json");

    public static string OwnedDebugViewPath => Path.Combine(SettingsDirectory, "owned-debugview.json");

    public static string OwnedWindowEventsPath => Path.Combine(SettingsDirectory, "owned-window-events.json");

    public static string OwnedDisplayLayoutPath => Path.Combine(SettingsDirectory, "owned-display-layout.json");

    public static string OwnedVirtualDisplaysPath => Path.Combine(SettingsDirectory, "owned-virtual-displays.json");

    public static string OwnedDesktopsPath => Path.Combine(SettingsDirectory, "owned-desktops.json");

    public static string OwnedPerformanceEtwPath => Path.Combine(SettingsDirectory, "owned-performance-etw.json");

    public static string OwnedWprPath => Path.Combine(SettingsDirectory, "owned-wpr.json");

    public static string OwnedPktmonPath => Path.Combine(SettingsDirectory, "owned-pktmon.json");

    public static string PacketDropDirectory => Path.Combine(SettingsDirectory, "pktmon-drop");

    public static string DefaultSymbolCache => Path.Combine(SettingsDirectory, "symcache");

    /// <summary>Default folder for ETL, PDB, TMF, and conversion-output paths when no trace roots are configured.</summary>
    public static string TraceDirectory => Path.Combine(SettingsDirectory, "traces");

    /// <summary>Persisted auto-generated TLS certificate and fingerprint files.</summary>
    public static string TlsDirectory => Path.Combine(SettingsDirectory, "tls");

    private static string SettingsRoot =>
        OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
}
