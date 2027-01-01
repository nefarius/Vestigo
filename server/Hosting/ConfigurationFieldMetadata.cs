using System.Reflection;
using System.Text;

using Vestigo.Configuration;

namespace Vestigo.Hosting;

internal static class ConfigurationFieldMetadata
{
    public static Type? TypeFor(string path)
    {
        Type? type = typeof(VestigoOptions);
        foreach (string part in path.Split(':'))
        {
            PropertyInfo? property = type?.GetProperty(part, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            type = property?.PropertyType;
        }
        return type;
    }

    public static bool IsStringList(string path) =>
        TypeFor(path) is Type type && type != typeof(string) && typeof(IEnumerable<string>).IsAssignableFrom(type);

    public static bool IsDuration(string path) => TypeFor(path) is Type type && Unwrap(type) == typeof(TimeSpan);

    public static bool IsNamedRoots(string path) => ElementType(TypeFor(path)) == typeof(RootDefinition);

    public static bool IsStringDictionary(string path)
    {
        Type? type = TypeFor(path);
        return type is not null && (IsStringMap(type) || type.GetInterfaces().Any(IsStringMap));
    }

    public static bool IsByteCount(string path, out Type integerType)
    {
        integerType = typeof(long);
        if (Leaf(path) is not PropertyInfo property) return false;
        Type type = Unwrap(property.PropertyType);
        if (!property.Name.EndsWith("Bytes", StringComparison.OrdinalIgnoreCase) || !IsIntegral(type)) return false;
        integerType = type;
        return true;
    }

    public static bool TryGetEnum(string path, out Type enumType, out bool flags)
    {
        Type? type = TypeFor(path) is Type resolved ? Unwrap(resolved) : null;
        if (type is not { IsEnum: true })
        {
            enumType = typeof(object);
            flags = false;
            return false;
        }

        enumType = type;
        flags = type.IsDefined(typeof(FlagsAttribute), inherit: false);
        return true;
    }

    /// <summary>Explains an empty optional path that falls back to a tool installed next to Vestigo.exe, or special field semantics.</summary>
    public static string? BundledExecutableHint(string path) => path switch
    {
        "ListenAddress" => "IP address to bind: :: listens on IPv4 and IPv6 (falls back to 0.0.0.0 when IPv6 is disabled), 0.0.0.0 is IPv4 only, 127.0.0.1 or ::1 is loopback only.",
        "Tls:Mode" => "Off keeps plain HTTP. AutoSelfSigned generates a persisted certificate under the settings tls folder. Certificate loads a PFX, PEM, or Windows store certificate. Changing TLS requires a restart.",
        "Tls:CertificatePath" => "Absolute path of a .pfx/.p12 or PEM certificate. Used only when Mode is Certificate. Leave empty for AutoSelfSigned.",
        "Tls:PrivateKeyPath" => "Absolute path of a PEM private key when CertificatePath is a PEM certificate without an embedded key.",
        "Tls:CertificatePassword" => "PFX password. Mutually exclusive with CertificatePasswordFile. Never logged. Changing TLS requires a restart.",
        "Tls:CertificatePasswordFile" => "Absolute path of a file whose contents are the PFX password. Mutually exclusive with CertificatePassword.",
        "Tls:StoreLocation" => "Windows store location used with StoreThumbprint. LocalMachine is the default. CurrentUser is the account running Vestigo (the service account when installed as a service).",
        "Tls:StoreThumbprint" => "Windows certificate-store SHA-1 thumbprint (My store). Mutually exclusive with CertificatePath. Windows only.",
        "Tls:AdditionalSubjectAlternativeNames" => "Extra DNS names or IP addresses included on an AutoSelfSigned certificate. One entry per line. Wildcards are rejected.",
        "Tunnel:Mode" => "Off disables the outbound tunnel. EndToEndTls keeps traffic encrypted through the relay. DirectHttps lets a trusted self-hosted relay terminate TLS and see plaintext traffic. An enabled tunnel requires a loopback listener and bearer API tokens. Save and restart to apply.",
        "Tunnel:RelayUrl" => "Absolute HTTPS relay URL without credentials, query, or fragment. Requires a restart.",
        "Tunnel:NodeId" => "Lowercase relay node ID, 3 to 64 characters, beginning with a letter. Requires a restart.",
        "Tunnel:AgentSecret" => "Agent credential from pairing, not the client relay token or the host API token. Use this or AgentSecretFile, not both. Requires a restart.",
        "Tunnel:AgentSecretFile" => "Absolute path to a protected file containing the agent credential. Keep AgentSecret blank when using this. Requires a restart.",
        "Tunnel:RelaySpkiPin" => "Optional relay public-key pin (sha256: followed by a base64 digest). This is not the Vestigo host pin. Requires a restart.",
        "Tunnel:RelayCaCertPath" => "Optional absolute path to the CA certificate for your relay's private PKI. Requires a restart.",
        "Tunnel:PublicOrigin" => "Optional HTTPS origin without a path. Only used in DirectHttps; overrides the relay's public origin for generated links. Requires a restart.",
        "Tunnel:ReconnectMinDelay" => "Minimum retry delay after disconnect. Default: 2 seconds. Requires a restart.",
        "Tunnel:ReconnectMaxDelay" => "Maximum retry delay, at least the minimum and at most one hour. Default: 60 seconds. Requires a restart.",
        "Tunnel:HeartbeatInterval" => "Interval between heartbeat pings, from 1 second to 5 minutes. Default: 20 seconds. Requires a restart.",
        "Tunnel:MaxConcurrentStreams" => "Allowed simultaneous tunnel streams (1–1024). Default: 32. Requires a restart.",
        "Tunnel:ConnectTimeout" => "Time allowed to connect to the relay, up to 10 minutes. Default: 15 seconds. Requires a restart.",
        "Devices:NefconPath" => @"Leave empty to use tools\nefconc.exe next to Vestigo.exe.",
        "DebugOutput:ExecutablePath" => @"Leave empty to use tools\DebugViewConsole.exe next to Vestigo.exe.",
        "Logs:RipgrepPath" => @"Leave empty to use tools\rg.exe next to Vestigo.exe.",
        "System:AllowAutoLogonChanges" => "Allows request_autologon_enable and disable_autologon. The Windows password is collected through a one-time consent link and stored as an LSA secret.",
        "System:AllowInteractiveLogon" => "Allows request_interactive_logon, lock_workstation, and request_unlock_workstation. request_interactive_logon and request_unlock_workstation also require the MSI Interactive logon feature so the Credential Provider DLL is registered.",
        "System:LogonConsentLifetime" => "How long a one-time consent URL stays valid. The user opens it to enter a Windows password; MCP tools never receive the password.",
        "Performance:AllowPacketDropCapture" => "Allows capture_packet_drops to run a bounded drop-only pktmon session. Packet payloads are never returned. Machine-global: only one pktmon capture can run at a time.",
        "Processes:AllowSessionTargeting" => "Allows run_process with context interactive to target an explicit Windows session id, including a disconnected or RDP session that still has a user token. Session 0 is refused. Vestigo does not reconnect, unlock, or elevate the session. Requires a service restart.",
        "Registry:AllowSnapshotRestore" => "Allows create_config_snapshot and restore_config_snapshot to capture and roll back registry values. Default false. Also requires a non-empty Registry:WriteAllowedPrefixes list. SAM, SECURITY, Lsa, Winlogon, and the ControlSetNNN alias of a denied CurrentControlSet path always win. The MSI feature RegistrySnapshotRestore owns this flag. Changing it requires a service restart.",
        "Registry:WriteAllowedPrefixes" => "Key prefixes snapshot restore may write, one HKLM, HKU, or HKCU path per line. Empty means no registry writes. Matching stops at a backslash boundary. Denied prefixes always win. The installer does not own this list, so a hand-written value survives repair. Changing it requires a service restart.",
        "ConfigSnapshots:MaxSnapshotBytes" => "Largest total file and registry bytes stored in one configuration snapshot. The default is 32 MiB (33554432). Minimum 1024, maximum 1 GiB. The page edits this as an exact byte quantity.",
        "ConfigSnapshots:DefaultTtl" => "How long a snapshot is kept when create_config_snapshot omits ttlMinutes. The default is 24 hours. Minimum 1 minute, maximum 7 days, and it cannot exceed ConfigSnapshots:MaxTtl.",
        "Diagnostics:AllowEvidenceBundles" => "Allows collect_diagnostic_bundle to write a zip of only the collectors you select into a Write root. Off by default. The MSI exposes it as an unchecked child of Diagnostics. Requires a service restart.",
        "Diagnostics:MaxBundleBytes" => "Maximum uncompressed bytes in one evidence bundle, including the manifest. Minimum 1 MiB (1048576), maximum 1 GiB (1073741824). Requires a service restart.",
        "Diagnostics:MinBundleFreeBytes" => "Free bytes that must already be available on the output volume before an evidence bundle is written. Zero allows a bundle whenever free space can be read. Requires a service restart.",
        _ => null
    };

    /// <summary>Turns a PascalCase enum name into display text without changing the saved name.</summary>
    public static string EnumDisplayLabel(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        StringBuilder builder = new(name.Length + 4);
        for (int index = 0; index < name.Length; index++)
        {
            char current = name[index];
            if (index > 0 && NeedsSpace(name, index)) builder.Append(' ');
            builder.Append(current);
        }
        return builder.ToString();
    }

    private static bool NeedsSpace(string name, int index)
    {
        char current = name[index];
        char previous = name[index - 1];
        if (char.IsDigit(current)) return char.IsLetter(previous);
        if (!char.IsUpper(current)) return false;
        if (char.IsLower(previous)) return true;
        return index + 1 < name.Length && char.IsLower(name[index + 1]) && char.IsUpper(previous);
    }

    private static PropertyInfo? Leaf(string path)
    {
        Type? type = typeof(VestigoOptions);
        PropertyInfo? property = null;
        foreach (string part in path.Split(':'))
        {
            property = type?.GetProperty(part, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            type = property?.PropertyType;
            if (type is null) return null;
        }
        return property;
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsIntegral(Type type) =>
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);

    private static bool IsStringMap(Type type)
    {
        if (!type.IsGenericType) return false;
        Type definition = type.GetGenericTypeDefinition();
        if (definition != typeof(Dictionary<,>) && definition != typeof(IDictionary<,>)) return false;
        Type[] arguments = type.GetGenericArguments();
        return arguments[0] == typeof(string) && arguments[1] == typeof(string);
    }

    private static Type? ElementType(Type? type)
    {
        if (type is null || type == typeof(string)) return null;
        if (type.IsArray) return type.GetElementType();
        return type.GetInterfaces().FirstOrDefault(item => item.IsGenericType && item.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];
    }
}
