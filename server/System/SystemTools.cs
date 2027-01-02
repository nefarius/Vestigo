using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.SystemInfo;

/// <summary>MCP tools for host Windows version, boot state, UEFI, Secure Boot, test signing, UAC, and code-integrity settings.</summary>
[McpServerToolType]
public sealed class SystemTools(SystemService service, HostCapabilitiesService? capabilities = null)
{
    [McpServerTool(Name = "get_system_info", ReadOnly = true, UseStructuredContent = true)]
    [Description("Returns the host Windows name, edition, display version (for example 24H2), version string, major/minor/build/UBR, whether it is Windows 11 or Server, whether the install was in-place upgraded, OS and processor bitness, ARM64, UAC disabled, and the machine name. Also returns the physical NetBIOS name, DNS host name, DNS domain (null when no primary DNS suffix is configured or available), FQDN (falls back to the DNS host name when no suffix is available), OS architecture, process architecture, and .NET version. One failed probe becomes a null field. netBiosName and machineName fall back to the process machine name.")]
    public OperationResult<SystemInfoResult> GetSystemInfo() => service.GetSystemInfo();

    [McpServerTool(Name = "get_host_capabilities", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Returns a compact host briefing: NetBIOS and DNS identity, OS build and architecture, Vestigo version, whether this process is a Windows service, process and session ids, whether API-token authentication is enabled, and TLS and remote tunnel modes. Also returns the service account user, SID, elevation, and integrity; console lock state and session counts; which execution contexts are available; enabled and disabled modules; loaded plugin ids, versions, and module names; opt-in action gates for enabled modules; volume-root mode; and named roots as name plus access. Does not return relay addresses, node IDs, API tokens, token counts, certificate passwords, symbol-server secrets, filesystem paths, plugin paths, or session client names and addresses.")]
    public OperationResult<HostCapabilitiesResult> GetHostCapabilities() =>
        capabilities?.GetHostCapabilities()
        ?? OperationResult<HostCapabilitiesResult>.Fail(
            "capabilities_unavailable",
            "Host capabilities are not available.");

    [McpServerTool(Name = "get_boot_state", ReadOnly = true)]
    [Description("Returns uptime in whole seconds, an approximate UTC boot time (now minus GetTickCount64; a clock change moves it), whether Fast Startup is configured (HiberbootEnabled; null when absent, and not proof the previous boot was hybrid), safe mode (normal, safe, or network), and the pending file-rename pair count. Paths are not returned. A failed probe is a null field. Does not reboot.")]
    public OperationResult<BootStateResult> GetBootState() => service.GetBootState();

    [McpServerTool(Name = "get_boot_security", ReadOnly = true)]
    [Description("Returns UEFI vs legacy BIOS, Secure Boot, BCD test-signing (configured, takes effect at next boot), the running kernel test-signing state, WHQL developer test mode, and rebootPending when the BCD value and the running state differ. Notes cover Secure Boot, a pending reboot, and that BCD changes apply only to the default boot entry.")]
    public OperationResult<BootSecurityResult> GetBootSecurity() => service.GetBootSecurity();

    [McpServerTool(Name = "set_test_signing", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Sets BCDE_LIBRARY_TYPE_ALLOW_PRERELEASE_SIGNATURES on the default boot entry. Requires Vestigo:System:AllowBootConfigurationChanges. Refused with secure_boot_enabled when turning test signing on unless Secure Boot is known to be disabled. Does not reboot; the running kernel changes only after a restart. Never logs secrets.")]
    public OperationResult<BootConfigurationChange> SetTestSigning(
        [Description("true to enable test signing, false to disable it.")] bool enabled) =>
        service.SetTestSigning(enabled);

    [McpServerTool(Name = "set_whql_developer_test_mode", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Sets the kernel WHQL developer test mode policy that allows traditional cross-signed drivers. Requires Vestigo:System:AllowBootConfigurationChanges. Availability depends on the Windows build. Does not reboot.")]
    public OperationResult<BootConfigurationChange> SetWhqlDeveloperTestMode(
        [Description("true to enable WHQL developer test mode, false to disable it.")] bool enabled) =>
        service.SetWhqlDeveloperTestMode(enabled);

    [McpServerTool(Name = "get_uac", ReadOnly = true)]
    [Description("Returns the host UAC policy: enabled (EnableLUA), the slider level (always, default, noDim, never, disabled, or custom), ConsentPromptBehaviorAdmin, ConsentPromptBehaviorUser, PromptOnSecureDesktop, and notes. Group Policy can override these values. EnableLUA changes apply after a reboot.")]
    public OperationResult<UacResult> GetUac() => service.GetUac();

    [McpServerTool(Name = "set_uac", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Sets the UAC slider level: always, default, noDim, never, or disabled. Requires Vestigo:System:AllowUacChanges. custom is not accepted. disabled writes only EnableLUA and needs a reboot; it also breaks UWP and Store apps until UAC is turned back on. Slider-only changes keep EnableLUA on. Does not reboot. Never logs secrets.")]
    public OperationResult<UacChange> SetUac(
        [Description("UAC level: always, default, noDim, never, or disabled.")] string level) =>
        service.SetUac(level);

    [McpServerTool(Name = "reboot_machine", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("Restarts this machine with InitiateShutdown SHUTDOWN_RESTART. Requires Vestigo:System:AllowReboot. delaySeconds 0 is immediate (MCP clients drop); 1..315360000 is a cancellable countdown and includes SHUTDOWN_FORCE_SELF because Windows requires it. force adds SHUTDOWN_FORCE_OTHERS so other sessions close without prompting and unsaved work is lost. planned marks the shutdown reason. message is shown during a countdown, at most 512 characters, no control characters. dryRun returns the plan without calling Windows. Local machine only. Never logs the message.")]
    public OperationResult<RebootResult> RebootMachine(
        [Description("Seconds to wait. 0 restarts immediately. Maximum 315360000 (ten years).")] int delaySeconds = 0,
        [Description("Close applications without prompting. Unsaved work is lost.")] bool force = false,
        [Description("Countdown text shown to logged-on users. At most 512 characters. No control characters.")] string? message = null,
        [Description("Mark the shutdown reason as planned. Default true.")] bool planned = true,
        [Description("Return the planned reboot without calling Windows.")] bool dryRun = false) =>
        service.RebootMachine(delaySeconds, force, message, planned, dryRun);

    [McpServerTool(Name = "cancel_reboot", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("Aborts a pending reboot countdown started by reboot_machine or another InitiateShutdown caller. Requires Vestigo:System:AllowReboot. Fails with no_reboot_in_progress when nothing is pending. An immediate reboot that has already started cannot be cancelled. Local machine only.")]
    public OperationResult<CancelRebootResult> CancelReboot() => service.CancelReboot();
}
