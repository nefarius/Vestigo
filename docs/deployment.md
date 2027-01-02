# Automated and multi-machine deployment

This guide is for IT operations, lab administrators, and infrastructure engineers deploying Vestigo silently or remotely across multiple Windows machines using PowerShell Remoting (WinRM), Microsoft Intune, SCCM/MECM, Ansible, Group Policy, or golden images.

For single-machine installer details and the interactive wizard, see [Windows service](windows-service.md). For the full host schema and security boundaries, see [configuration](configuration.md) and [security](security.md).

> **Preferred setup (including for AI agents and automated rollouts):** First **ask the user what they need Vestigo for** so you can select the needed default-off modules and action gates on install (see [Feature selection](#feature-selection-addlocal--remove-vs-vestigo_mod_) and the [ready-to-use profiles](#ready-to-use-silent-install-profiles)). Bind **any network interface** (`VESTIGO_LISTEN_MODE=any`), use **plain HTTP with NO TLS** (`VESTIGO_TLS_MODE=off`, the MSI default), and require a **generated per-host API token** (`VESTIGO_AUTH_MODE=token`). Vestigo assumes most users operate inside their own internal networks or (V)LANs and already know when to layer a VPN or similar tunnel. Reserve full TLS (`VESTIGO_TLS_MODE=auto` + `vestigo-connect`, or `VESTIGO_TLS_MODE=certificate`) for power users or enterprise PKI policies that explicitly require transport encryption.

## Package identity and layout

| Item | Value |
| --- | --- |
| Installer format | Per-machine x64 MSI (`Vestigo-v<version>.msi`) |
| `UpgradeCode` | `{9A4D6E28-1C7B-4F05-8D3E-5B2C7A9F0E64}` (constant across releases; major upgrades replace older versions automatically) |
| `ProductCode` | Generated per build |
| Install directory | `%ProgramFiles%\Nefarius Software Solutions\Vestigo` |
| State and settings directory | `%ProgramData%\Nefarius Software Solutions\Vestigo` (protected ACL: `SYSTEM` and `Administrators` only) |
| Windows service | `Vestigo` (`Vestigo MCP Server`), `LocalSystem`, automatic start, starts on install |
| Inbound firewall rule | `Vestigo MCP Server` (reconciled automatically for non-loopback bindings; removed for localhost and on uninstall) |
| Authenticode signer | `Nefarius Software Solutions e.U.` |

## Prerequisites and staging

### Runtime requirement

The MSI is framework-dependent and installs a 64-bit (`win-x64`) service. Every target machine must have **both**:

- **.NET Runtime 10.0 (x64)** (`Microsoft.NETCore.App` `10.0.x`)
- **ASP.NET Core Runtime 10.0 (x64)** (`Microsoft.AspNetCore.App` `10.0.x`)

The highest installed `Microsoft.NETCore.App` 10.0 patch must be at least the highest installed `Microsoft.AspNetCore.App` 10.0 patch. A later major version (11.0+) does not satisfy the check. On **Windows 11 on ARM64**, Vestigo runs under x64 emulation and still requires the **x64** runtimes under `%ProgramFiles%\dotnet\x64` (native ARM64 runtimes do not satisfy the MSI).

For fleet deployment, the **ASP.NET Core 10.0 Hosting Bundle** (`dotnet-hosting-10.0.x-win.exe` from [https://dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0)) installs both x64 runtimes in one unattended command:

```powershell
dotnet-hosting-10.0.x-win.exe /install /quiet /norestart
```

Alternatively, install the two standalone x64 runtime installers (`dotnet-runtime-10.0.x-win-x64.exe` and `aspnetcore-runtime-10.0.x-win-x64.exe`) with `/install /quiet /norestart`, or use `winget` in an elevated machine context:

```powershell
winget install --id Microsoft.DotNet.Runtime.10 --architecture x64 --scope machine --silent --accept-package-agreements --accept-source-agreements
winget install --id Microsoft.DotNet.AspNetCore.10 --architecture x64 --scope machine --silent --accept-package-agreements --accept-source-agreements
```

#### Prerequisite detection keys (for Intune / SCCM / Ansible)

The MSI checks WiX's x64 `hostfxr` compatibility and, on ARM64, the 32-bit registry view (`WOW6432Node`) shared-framework keys written by Microsoft's official x64 runtime and Hosting Bundle installers:

- `HKLM\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App` (value name matching `10.0.<patch>`)
- `HKLM\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.AspNetCore.App` (value name matching `10.0.<patch>`)

### Obtaining and verifying the MSI

Download signed releases from either:

- Buildbot feed: `https://buildbot.nefarius.at/builds/Vestigo/latest/` (`updates.json`, `updates.json.minisig`, and the referenced `Vestigo-v<version>.msi`)
- GitHub Releases: `https://github.com/nefarius/Vestigo/releases`

Before distributing the MSI to an internal share, Intune, or an artifact repository, verify its Authenticode signature and SHA-256:

```powershell
$msi = '.\Vestigo-v1.2.3.4.msi'
$sig = Get-AuthenticodeSignature -LiteralPath $msi
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Nefarius Software Solutions e.U.') {
    throw "Unexpected MSI signature: $($sig.Status) / $($sig.SignerCertificate.Subject)"
}
(Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
```

Stage the MSI on a local path on each target (or an internal software distribution point). Avoid running `msiexec` directly against a UNC path inside a remote PowerShell session unless CredSSP or Kerberos constrained delegation is configured, because WinRM double-hop authentication rejects the share access.

## Silent MSI properties

All deployment-time settings are passed as public `msiexec` properties. Invalid values fail the install early during `VestigoLoadSettings` with a descriptive message in the MSI log.

| Property | Allowed values | Default (fresh install) | Upgrade / repair when omitted |
| --- | --- | --- | --- |
| `VESTIGO_LISTEN_MODE` | `localhost`, `any` | `any` (writes `::`) | Keeps saved `ListenAddress` (`127.0.0.1` fallback if unreadable) |
| `VESTIGO_AUTH_MODE` | `token`, `none` | `token` | Keeps existing mode (`none` fallback if unreadable) |
| `VESTIGO_PORT` | `1`–`65535` | `5098` | Keeps saved `ListenPort` (`5098` fallback if unreadable) |
| `VESTIGO_API_TOKEN` | Token text (`>= 16` chars, no whitespace or control characters) | Randomly generated 32-byte base64url token | Keeps existing `ApiTokens` (generates one if empty in `token` mode) |
| `VESTIGO_ROOTS_MODE` | `custom`, `system`, `fixed`, `all`, `live` | `fixed` (`FixedVolumes`) | Keeps existing `VolumeRoots` (`custom` if `VolumeRoots` missing and custom `Roots` exist) |
| `VESTIGO_ROOTS_ACCESS` | `r`, `rw`, `rwx` | `rwx` (`Read, Write, Execute`) | Keeps existing `VolumeRootAccess` verbatim |
| `VESTIGO_TLS_MODE` | `off`, `auto`, `certificate`, `keep` | `off` | Keeps existing `Vestigo:Tls` section |
| `VESTIGO_TLS_SANS` | Comma- or semicolon-separated DNS names or IPs (no wildcards; `auto` mode only) | empty | Kept when `VESTIGO_TLS_MODE` is omitted or `keep` |
| `VESTIGO_TLS_CERT_PATH` | Absolute PFX/P12 or PEM certificate path (`certificate` mode) | empty | Kept when TLS is kept |
| `VESTIGO_TLS_KEY_PATH` | Absolute PEM private-key path (`certificate` mode) | empty | Kept when TLS is kept |
| `VESTIGO_TLS_CERT_PASSWORD` | PFX password, or `-` to clear a saved password (`certificate` mode) | empty | Preserved if re-specifying the same `VESTIGO_TLS_CERT_PATH` without a password |
| `VESTIGO_TLS_CERT_PASSWORD_FILE` | Absolute path to a file containing the PFX password (`certificate` mode; mutually exclusive with `VESTIGO_TLS_CERT_PASSWORD`) | empty | Kept when TLS is kept |
| `VESTIGO_TLS_STORE_THUMBPRINT` | Hexadecimal SHA-1 thumbprint in Windows `My` store (`certificate` mode; mutually exclusive with file paths) | empty | Kept when TLS is kept |
| `VESTIGO_TLS_STORE_LOCATION` | `LocalMachine`, `CurrentUser` (`certificate` mode with store thumbprint) | `LocalMachine` | Kept when TLS is kept |

### Remote tunnel properties

For off-site hosts using the [outbound tunnel](remote-tunnel.md), prefer one [tunnel profile](remote-tunnel.md#tunnel-profiles) per host in `VESTIGO_TUNNEL_PROFILE`. Issue separate relay credentials and an API token for each host, and set the relay up before enrolling the fleet.

```powershell
msiexec.exe /i ".\Vestigo.msi" /qn VESTIGO_TUNNEL_PROFILE="C:\Secure\lab-pc.vestigo-tunnel.json"
```

A profile selects `127.0.0.1` and token authentication by itself and replaces all saved tunnel settings. Without `apiToken`, setup uses `VESTIGO_API_TOKEN`, the saved token, or a generated one. Without `listenPort`, it uses `VESTIGO_PORT` or the saved or default port. Local TLS is off on a fresh install and kept on repair or upgrade unless a silent install sets `VESTIGO_TLS_*` properties. Setup refuses a profile combined with any other `VESTIGO_TUNNEL_*` property, and a silent install also refuses `VESTIGO_LISTEN_MODE=any`, `VESTIGO_AUTH_MODE=none`, or a `VESTIGO_PORT` or `VESTIGO_API_TOKEN` that differs from the profile.

Silent setup reads the profile elevated. The file must be on a fixed local drive without reparse points, owned by and accessible only to `SYSTEM` and `Administrators`. Its directory and parents must also be owned by `SYSTEM`, `Administrators` or `TrustedInstaller` and must not let other users replace the path. Remove the staged file after setup.

The per-field properties below remain supported for silent installs. With them, select `VESTIGO_LISTEN_MODE=localhost` and `VESTIGO_AUTH_MODE=token`. Keep `VESTIGO_TLS_MODE=off` if the direct loopback listener should stay HTTP; this does not disable tunnel TLS.

| Property | Behavior |
| --- | --- |
| `VESTIGO_TUNNEL_PROFILE` | Absolute path to a protected tunnel profile (`.json`, at most 1.25 MiB). Supplies the tunnel settings and optionally the API token and port. |
| `VESTIGO_TUNNEL_MODE` | `off`, `e2ee`, `direct`, or `keep`; fresh setup defaults to `off` and unmodified repair/upgrade keeps the saved tunnel. |
| `VESTIGO_TUNNEL_PAIRING_CODE`, `VESTIGO_TUNNEL_PAIRING_CODE_FILE` | Use one source: the code itself or an absolute path to a protected file containing it. Do not combine with the explicit mode or individual tunnel settings. |
| `VESTIGO_TUNNEL_RELAY_URL`, `VESTIGO_TUNNEL_NODE_ID` | HTTPS relay origin and lowercase node ID for manual configuration. |
| `VESTIGO_TUNNEL_SECRET`, `VESTIGO_TUNNEL_SECRET_FILE` | Set an inline relay agent secret or an absolute path readable by the service account, not both. `-` clears the corresponding saved value. An enabled tunnel still needs a valid secret source. |
| `VESTIGO_TUNNEL_RELAY_PIN`, `VESTIGO_TUNNEL_RELAY_CA_CERT_PATH` | Optional pin or absolute custom CA path for the outer relay connection. |
| `VESTIGO_TUNNEL_PUBLIC_ORIGIN` | Optional HTTPS origin override for Direct HTTPS links. |
| `VESTIGO_TUNNEL_RECONNECT_MIN_DELAY`, `VESTIGO_TUNNEL_RECONNECT_MAX_DELAY`, `VESTIGO_TUNNEL_HEARTBEAT_INTERVAL`, `VESTIGO_TUNNEL_CONNECT_TIMEOUT`, `VESTIGO_TUNNEL_MAX_CONCURRENT_STREAMS` | Optional connection tuning: durations use `[d.]hh:mm:ss`. Reconnect delays must be positive and at most one hour, with minimum no greater than maximum. Heartbeat: 1 second to 5 minutes. Connect timeout: positive and at most 10 minutes. Stream limit: integer from 1 to 256. |

Pairing-code example (protect the staged code file and remove it after setup):

```powershell
msiexec.exe /i ".\Vestigo.msi" /qn VESTIGO_LISTEN_MODE=localhost VESTIGO_AUTH_MODE=token VESTIGO_TUNNEL_PAIRING_CODE_FILE="C:\Secure\vestigo-pairing.txt"
```

### Secret handling on command lines

`VESTIGO_API_TOKEN` and `VESTIGO_TLS_CERT_PASSWORD` are marked `Hidden` (`MsiHiddenProperties`), so Windows Installer omits them from MSI logs. However, **process-creation auditing (Security Event ID 4688 with command-line logging), PowerShell Script Block Logging (Event ID 4104), EDR telemetry, and deployment-tool job logs can still record the `msiexec` command line.**

`VESTIGO_TUNNEL_PAIRING_CODE` and `VESTIGO_TUNNEL_SECRET` are also marked `Hidden` and have the same command-line exposure. Prefer `VESTIGO_TUNNEL_PROFILE` or their protected file-based alternatives for unattended enrollment. Store the pairing code in a protected UTF-8 file; it is setup input, while an agent-secret file configured as the runtime source must remain accessible to Vestigo.

The full [setup wizard](windows-service.md#remote-tunnel) accepts only `VESTIGO_TUNNEL_PROFILE`, or `VESTIGO_TUNNEL_MODE=off` or `keep`. It reads the profile as the installing user, so an ordinary file on a fixed local drive without reparse points works, and it does not change the source ACL. Use `/qn` for the other tunnel properties. Silent setup keeps the runtime file paths given in `VESTIGO_TUNNEL_SECRET_FILE` and `VESTIGO_TUNNEL_RELAY_CA_CERT_PATH` and requires a protected source for a profile or pairing-code file.

To avoid putting secrets on command lines across a fleet:

1. **Let Vestigo generate per-host API tokens** by setting `VESTIGO_AUTH_MODE=token` and omitting `VESTIGO_API_TOKEN`. After installation, read the generated token from `%ProgramData%\Nefarius Software Solutions\Vestigo\appsettings.json` over an encrypted administrative channel (for example WinRM or your configuration manager) and store it directly in your secret vault or MCP inventory.
2. **If using optional power-user TLS (`VESTIGO_TLS_MODE=certificate`), avoid `VESTIGO_TLS_CERT_PASSWORD` on the command line.** Prefer either:
   - `VESTIGO_TLS_MODE=certificate` with `VESTIGO_TLS_STORE_THUMBPRINT=<sha1-thumbprint>` and `VESTIGO_TLS_STORE_LOCATION=LocalMachine` (ideal for AD CS auto-enrolled machine certificates), or
   - `VESTIGO_TLS_CERT_PASSWORD_FILE` pointing to a `SYSTEM` + `Administrators`-only file provisioned beforehand, or
   - `VESTIGO_TLS_MODE=auto` (generates a persisted ECDSA P-256 certificate under `%ProgramData%\Nefarius Software Solutions\Vestigo\tls` with a stable SPKI SHA-256 pin).
3. **Never reuse one static `VESTIGO_API_TOKEN` across all machines** unless every host is in the exact same trust boundary. Compromise of one machine or client config would otherwise grant access to the entire fleet.

## Feature selection (`ADDLOCAL` / `REMOVE` vs `VESTIGO_MOD_*`)

Vestigo ships all binaries in the mandatory `Server` feature. Optional features control the Vicius updater (`Updater`), each server module (`Vestigo:Modules:<Name>:Enabled`), and each high-privilege option gate (such as `Vestigo:Software:AllowUninstall` or `Vestigo:System:AllowReboot`).

### Critical rule: `Preselected` behavior in Windows Installer

There are two mutually exclusive ways to select features silently:

1. **Omit both `ADDLOCAL` and `REMOVE`, and pass `VESTIGO_MOD_<NAME>=1` or `0`** (for example `VESTIGO_MOD_DEVICES=1 VESTIGO_MOD_PROCESSES=1`).
   - Fresh installs start from the built-in defaults (including `Updater`) and apply your `VESTIGO_MOD_*` overrides.
   - Elevated silent upgrades read the existing module states from `appsettings.json` and carry them forward automatically, except `Updater` (which is not in `appsettings.json` and defaults to installed).
2. **Pass explicit `ADDLOCAL=...` (and optionally `REMOVE=...`).**
   - Passing either `ADDLOCAL` or `REMOVE` sets Windows Installer's `Preselected` property. Once `Preselected` is set, **Windows Installer ignores every `VESTIGO_MOD_*` property**, including module states loaded from an existing `appsettings.json`.
   - Always list **every** feature that must be installed in `ADDLOCAL`, including `Server` and any required parent feature (`Jobs`, `Processes`, `Desktop`, `Input`, `Diagnostics`, `Performance`, `System`, `Software`, `ScheduledTasks`, `Audio`, `Updates`, `Files` when `ConfigSnapshots` is selected).
   - Do **not** combine `REMOVE=Updater` with `VESTIGO_MOD_*` expecting default modules to remain enabled; instead, pass the full `ADDLOCAL` list together with `REMOVE=Updater`.

### Managed fleets and automatic updates (`Updater`, `Updates`, `SelfUpdate`)

Three separate features relate to updates:

- **`Updater`** (default on): installs `Nefarius_Vestigo_Updater.exe` and `Nefarius_Vestigo_Updater.json`, writes `HKLM\SOFTWARE\Nefarius Software Solutions\Vestigo\Version`, and registers a per-user logon/daily scheduled task for the installing user.
  - When the MSI runs as `SYSTEM` (`S-1-5-18`, as in Intune, SCCM, GPO, or SYSTEM scheduled tasks), Vicius user registration is skipped automatically so no broken `SYSTEM` autostart task is created.
  - When patching is controlled centrally (Intune, SCCM, Ansible, WSUS/Chocolatey/custom pipelines), exclude `Updater` via `REMOVE=Updater` with an explicit `ADDLOCAL` list so interactive users are not prompted by Vicius.
- **`Updates`** (default on): MCP module providing `check_for_updates`, which makes outbound HTTPS requests to `https://buildbot.nefarius.at/builds/Vestigo/latest/`. Omit `Updates` from `ADDLOCAL` (or set `VESTIGO_MOD_UPDATES=0`) on air-gapped hosts or machines that must not contact Buildbot.
- **`SelfUpdate`** (default off, child of `Updates`): sets `Vestigo:Updates:AllowSelfUpdate=true` so MCP clients can invoke `start_self_update`. Requires the `Updater` feature to be installed as well. Keep it off on centrally managed fleets.

### Complete MSI feature reference

All 52 MSI feature IDs, their required parent feature, and default state:

| Feature ID | Parent | Default | Effect |
| --- | --- | --- | --- |
| `Server` | *(root)* | Required | Core binaries, `Vestigo` service, bundled tools (`nefconc.exe`, `DebugViewConsole.exe`, `rg.exe`), `Vestigo.InputHelper.exe`, staged Credential Provider DLL |
| `Updater` | `Server` | On | Packaged Vicius updater, config JSON, `Version` registry value, per-user task (skipped for `SYSTEM`) |
| `Trace` | `Server` | On | `Vestigo:Modules:Trace:Enabled` |
| `Files` | `Server` | On | `Vestigo:Modules:Files:Enabled` |
| `ConfigSnapshots` | `Files` | Off | `Vestigo:Modules:ConfigSnapshots:Enabled` |
| `Environment` | `Server` | On | `Vestigo:Modules:Environment:Enabled` (includes mutating tools) |
| `System` | `Server` | On | `Vestigo:Modules:System:Enabled` (read-only system/boot/logon queries) |
| `BootConfigurationChanges` | `System` | Off | `Vestigo:System:AllowBootConfigurationChanges` |
| `UacChanges` | `System` | Off | `Vestigo:System:AllowUacChanges` |
| `SystemReboot` | `System` | Off | `Vestigo:System:AllowReboot` |
| `SystemAutoLogon` | `System` | Off | `Vestigo:System:AllowAutoLogonChanges` |
| `SystemInteractiveLogon` | `System` | Off | `Vestigo:System:AllowInteractiveLogon` + deploys and registers the Credential Provider DLL |
| `Power` | `Server` | On | `Vestigo:Modules:Power:Enabled` |
| `Logs` | `Server` | On | `Vestigo:Modules:Logs:Enabled` |
| `Registry` | `Server` | Off | `Vestigo:Modules:Registry:Enabled` |
| `RegistrySnapshotRestore` | `Registry` | Off | `Vestigo:Registry:AllowSnapshotRestore` (writes also require `Registry:WriteAllowedPrefixes`; the installer does not own that list) |
| `EventLog` | `Server` | On | `Vestigo:Modules:EventLog:Enabled` |
| `Desktop` | `Server` | Off | `Vestigo:Modules:Desktop:Enabled` |
| `DesktopScreenshots` | `Desktop` | Off | `Vestigo:Desktop:AllowScreenshots` |
| `DesktopWindowPlacement` | `Desktop` | Off | `Vestigo:Desktop:AllowWindowPlacement` |
| `DesktopDisplayLayout` | `Desktop` | Off | `Vestigo:Desktop:AllowDisplayLayoutChanges` |
| `DesktopSessions` | `Desktop` | Off | `Vestigo:Desktop:AllowDesktopSessions` |
| `Input` | `Desktop` | Off | `Vestigo:Modules:Input:Enabled` |
| `InputInjection` | `Input` | Off | `Vestigo:Input:AllowInput` |
| `Audio` | `Server` | Off | `Vestigo:Modules:Audio:Enabled` |
| `AudioSetDefault` | `Audio` | Off | `Vestigo:Audio:AllowSetDefault` |
| `DebugOutput` | `Server` | Off | `Vestigo:Modules:DebugOutput:Enabled` |
| `Services` | `Server` | On | `Vestigo:Modules:Services:Enabled` (includes mutating tools) |
| `ScheduledTasks` | `Server` | On | `Vestigo:Modules:ScheduledTasks:Enabled` |
| `ScheduledTaskChanges` | `ScheduledTasks` | Off | `Vestigo:ScheduledTasks:AllowChanges` |
| `Devices` | `Server` | Off | `Vestigo:Modules:Devices:Enabled` |
| `Jobs` | `Server` | On | `Vestigo:Modules:Jobs:Enabled` |
| `WindowsServicing` | `Jobs` | Off | `Vestigo:Modules:WindowsServicing:Enabled` |
| `Diagnostics` | `Jobs` | Off | `Vestigo:Modules:Diagnostics:Enabled` |
| `DiagnosticsCaptureProbes` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowCaptureProbes` |
| `DiagnosticsNetworkProbes` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowNetworkProbes` (also requires `AllowedProbeDestinations` in JSON) |
| `DiagnosticsAudioPlayback` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowAudioPlayback` |
| `DiagnosticsProcessDumps` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowProcessDumps` |
| `DiagnosticsKernelDumpStaging` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowKernelDumpStaging` |
| `DiagnosticsEvidenceBundles` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowEvidenceBundles` |
| `DiagnosticsFirewallInventory` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowFirewallInventory` |
| `DiagnosticsDriverVerifier` | `Diagnostics` | Off | `Vestigo:Diagnostics:AllowDriverVerifier` |
| `Performance` | `Jobs` | Off | `Vestigo:Modules:Performance:Enabled` |
| `PerformanceKernelTrace` | `Performance` | Off | `Vestigo:Performance:AllowKernelTrace` |
| `PerformanceRawEtlCapture` | `Performance` | Off | `Vestigo:Performance:AllowRawEtlCapture` |
| `PerformanceStorageProbes` | `Performance` | Off | `Vestigo:Performance:AllowStorageProbes` |
| `PerformancePacketDropCapture` | `Performance` | Off | `Vestigo:Performance:AllowPacketDropCapture` |
| `Processes` | `Jobs` | Off | `Vestigo:Modules:Processes:Enabled` |
| `ProcessesSessionTargeting` | `Processes` | Off | `Vestigo:Processes:AllowSessionTargeting` |
| `RemoteDebugger` | `Processes` | Off | `Vestigo:Modules:RemoteDebugger:Enabled` |
| `Software` | `Jobs` | On | `Vestigo:Modules:Software:Enabled` |
| `SoftwareUninstall` | `Software` | Off | `Vestigo:Software:AllowUninstall` |
| `Updates` | `Server` | On | `Vestigo:Modules:Updates:Enabled` |
| `SelfUpdate` | `Updates` | Off | `Vestigo:Updates:AllowSelfUpdate` (needs `Updater` installed) |

## Ready-to-use silent install profiles

Always include `/qn /norestart` and `/l*v <logfile>` for unattended deployments so failures can be diagnosed remotely.

Unless your environment explicitly requires transport-layer TLS, prefer **any interface (`VESTIGO_LISTEN_MODE=any`), plain HTTP / no TLS (`VESTIGO_TLS_MODE=off`), and an API token (`VESTIGO_AUTH_MODE=token`)**. Full TLS profiles (`auto` or `certificate`) are optional power-user / enterprise-PKI setups. When upgrading an existing host whose TLS configuration should be preserved, omit `VESTIGO_TLS_MODE` (see [Silent major upgrades](#silent-major-upgrades)).

### Profile A: Standard managed fleet (preferred — any interface, plain HTTP / no TLS, generated token, no updater)

Installs the default module set without Vicius, keeps plain HTTP (no TLS), binds dual-stack `::` on port `5098`, generates a unique per-host bearer token, and grants `Read, Write, Execute` on fixed volumes:

```powershell
msiexec /i Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-install.log `
  ADDLOCAL=Server,Trace,Files,Environment,System,Power,Logs,EventLog,Services,ScheduledTasks,Jobs,Software,Updates `
  REMOVE=Updater `
  VESTIGO_LISTEN_MODE=any `
  VESTIGO_PORT=5098 `
  VESTIGO_AUTH_MODE=token `
  VESTIGO_TLS_MODE=off `
  VESTIGO_ROOTS_MODE=fixed `
  VESTIGO_ROOTS_ACCESS=rwx
```

Connect MCP clients directly to `http://<host>:5098/mcp` with `Authorization: Bearer <token>`. Omit `Updates` from `ADDLOCAL` on air-gapped hosts that must not query `buildbot.nefarius.at`. Power users who explicitly require HTTPS without an internal CA can switch `VESTIGO_TLS_MODE=off` to `VESTIGO_TLS_MODE=auto` (and pass `VESTIGO_TLS_SANS=lab01.corp.example,10.20.30.11` for extra DNS names or IPs).

### Profile B: Power-user / Enterprise PKI HTTPS (`LocalMachine\My`, custom roots)

Optional TLS profile for power users or domain-joined fleets whose policy requires HTTPS: uses an auto-enrolled machine certificate from `LocalMachine\My` (no PFX password needed anywhere) and disables automatic whole-volume roots so only explicit `Vestigo:Roots` entries in `appsettings.json` are exposed:

```powershell
msiexec /i Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-install.log `
  ADDLOCAL=Server,Trace,Files,Environment,System,Power,Logs,EventLog,Services,ScheduledTasks,Jobs,Software `
  REMOVE=Updater `
  VESTIGO_LISTEN_MODE=any `
  VESTIGO_PORT=5098 `
  VESTIGO_AUTH_MODE=token `
  VESTIGO_TLS_MODE=certificate `
  VESTIGO_TLS_STORE_THUMBPRINT=<sha1-thumbprint> `
  VESTIGO_TLS_STORE_LOCATION=LocalMachine `
  VESTIGO_ROOTS_MODE=custom
```

### Profile C: Driver and QA test-rig fleet

Enables the common driver/QA modules and gates (`Devices`, `Processes`, `RemoteDebugger`, `Desktop`, `DesktopScreenshots`, `Input`, `InputInjection`, `DebugOutput`, `Diagnostics`, `Performance`, `WindowsServicing`, `SystemReboot`, `SoftwareUninstall`) on any interface with plain HTTP (no TLS) and a generated token, while omitting the interactive updater:

```powershell
msiexec /i Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-install.log `
  ADDLOCAL=Server,Trace,Files,Environment,System,SystemReboot,Power,Logs,EventLog,Services,ScheduledTasks,Jobs,Software,SoftwareUninstall,Devices,Processes,RemoteDebugger,Desktop,DesktopScreenshots,Input,InputInjection,DebugOutput,Diagnostics,Performance,WindowsServicing `
  REMOVE=Updater `
  VESTIGO_LISTEN_MODE=any `
  VESTIGO_PORT=5098 `
  VESTIGO_AUTH_MODE=token `
  VESTIGO_TLS_MODE=off `
  VESTIGO_ROOTS_MODE=fixed `
  VESTIGO_ROOTS_ACCESS=rwx
```

### Profile D: Diagnostics and log collection fleet (read-only volumes)

Exposes read-only inventory, event logs, file reads, servicing diagnostics, and diagnostics/performance telemetry over plain HTTP (no TLS) with an API token, read-only fixed-volume roots, and no `Services`, `Environment`, `Processes`, `Devices`, or `Trace`:

```powershell
msiexec /i Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-install.log `
  ADDLOCAL=Server,Files,System,Power,Logs,EventLog,ScheduledTasks,Jobs,Software,Diagnostics,Performance,WindowsServicing `
  REMOVE=Updater `
  VESTIGO_LISTEN_MODE=any `
  VESTIGO_PORT=5098 `
  VESTIGO_AUTH_MODE=token `
  VESTIGO_TLS_MODE=off `
  VESTIGO_ROOTS_MODE=fixed `
  VESTIGO_ROOTS_ACCESS=r
```

Three important caveats for strict zero-mutation environments:

- **`VESTIGO_ROOTS_ACCESS=r` restricts volume roots only:** on an upgrade of an existing installation, any administrator-defined custom `Vestigo:Roots` entries already in `appsettings.json` are preserved verbatim. Audit and remove or narrow any writable custom `Vestigo:Roots` entries on existing hosts before treating them as read-only.
- **`Trace` is omitted intentionally:** when `Trace` is enabled with an empty `AllowedInputRoots` list (the fresh-install default), Vestigo automatically registers the built-in `traces` named root with `Read, Write` access even when `VESTIGO_ROOTS_ACCESS=r`. If you need `Trace` in a read-only profile, configure a non-empty `AllowedInputRoots` list (or an explicit read-only `traces` root) in `appsettings.json` to suppress the writable built-in root.
- **`Diagnostics` includes `reset_driver_verifier`:** even with `Diagnostics:AllowDriverVerifier=false`, `reset_driver_verifier` remains available and clears saved Driver Verifier settings (taking effect after the next reboot). Omit `Diagnostics` from `ADDLOCAL` if authenticated clients must have zero mutating tools.

## Remote and multi-machine deployment methods

### PowerShell Remoting (WinRM) fan-out

This script pushes the verified MSI over WinRM sessions (avoiding UNC double-hop failures), runs a silent install with the preferred defaults (**any interface, plain HTTP / no TLS on fresh installs while preserving existing TLS on upgrades, and a generated per-host token**), probes `/health` over the host's effective scheme, and outputs only non-secret status (`Computer`, `ExitCode`, `Service`, `TlsMode`, `Healthy`, `SpkiPin`, `HasToken`, `VaultStored`, `LogFile`, `Error`). Power users who explicitly want `AutoSelfSigned` HTTPS can pass `-TlsMode auto` to enable TLS and harvest SPKI pins (or `-TlsMode off` to explicitly force plain HTTP on an existing host). To hand off generated bearer tokens directly into a vault without emitting them to console output or logs, pass `-StoreSecret` (for example backed by `Microsoft.PowerShell.SecretManagement`).

```powershell
#Requires -Version 5.1
param(
    [Parameter(Mandatory)] [string[]]$ComputerName,
    [Parameter(Mandatory)] [string]$MsiPath,
    [string]$Features = 'Server,Trace,Files,Environment,System,Power,Logs,EventLog,Services,ScheduledTasks,Jobs,Software,Updates',
    [int]$Port = 5098,
    # Leave empty (default) to use the MSI default (plain HTTP / off) on fresh installs and preserve existing TLS on upgrades.
    # Pass 'off' or 'auto' to explicitly force plain HTTP or AutoSelfSigned HTTPS.
    [ValidateSet('', 'off', 'auto')] [string]$TlsMode = '',
    [int]$ThrottleLimit = 10,
    # Optional callback invoked with ($computer, $spkiPin, $token, $tlsMode) to write secrets straight to a vault.
    # $spkiPin is $null when the host's effective TLS mode is 'Off' (the preferred fresh-install default) or 'Certificate'.
    # When omitted, tokens are never retrieved from the remote hosts.
    [scriptblock]$StoreSecret
)

$ErrorActionPreference = 'Stop'
$msiItem = Get-Item -LiteralPath $MsiPath
$sig = Get-AuthenticodeSignature -LiteralPath $msiItem.FullName
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Nefarius Software Solutions e.U.') {
    throw "Refusing to deploy unverified MSI: $($msiItem.FullName)"
}

$collectToken = ($null -ne $StoreSecret)
$connectErrors = @()
$sessions = @(New-PSSession -ComputerName $ComputerName -ThrottleLimit $ThrottleLimit -ErrorAction Continue -ErrorVariable connectErrors)
$allResults = @()
foreach ($err in $connectErrors) {
    $allResults += [pscustomobject]@{
        Computer    = [string]$err.TargetObject
        ExitCode    = $null
        Service     = $null
        TlsMode     = $null
        Healthy     = $false
        SpkiPin     = $null
        HasToken    = $false
        Token       = $null
        VaultStored = $null
        LogFile     = $null
        Error       = "WinRM connection failed: $($err.Exception.Message)"
    }
}

try {
    # Use a fresh per-run GUID directory so overlapping deployments cannot collide and local users cannot predict the path.
    $remoteStage = "C:\Windows\Temp\VestigoDeploy-$([guid]::NewGuid().ToString('N'))"
    $stagedSessions = @()
    foreach ($s in $sessions) {
        try {
            Invoke-Command -Session $s -ScriptBlock {
                param($dir)
                $ErrorActionPreference = 'Stop'
                if (Test-Path -LiteralPath $dir) {
                    throw "Refusing to reuse existing staging directory: $dir"
                }
                $systemSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
                $adminsSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
                $currentSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
                $allowedOwners = @($systemSid, $adminsSid, $currentSid)

                # Build a protected SYSTEM + Administrators-only ACL before creating the directory so it is applied atomically at creation time.
                $dirSecurity = New-Object System.Security.AccessControl.DirectorySecurity
                $dirSecurity.SetOwner($adminsSid)
                $dirSecurity.SetAccessRuleProtection($true, $false)
                $flags = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
                $prop = [System.Security.AccessControl.PropagationFlags]::None
                $allow = [System.Security.AccessControl.AccessControlType]::Allow
                $dirSecurity.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, 'FullControl', $flags, $prop, $allow)))
                $dirSecurity.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminsSid, 'FullControl', $flags, $prop, $allow)))

                if ('System.IO.FileSystemAclExtensions' -as [type]) {
                    $dirInfo = [System.IO.FileSystemAclExtensions]::CreateDirectory($dirSecurity, $dir)
                } else {
                    $dirInfo = [System.IO.Directory]::CreateDirectory($dir, $dirSecurity)
                }
                if (($dirInfo.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Refusing to use reparse-point staging directory: $dir"
                }

                # Verify owner, protected DACL, and emptiness before copying the MSI.
                $verifiedAcl = Get-Acl -LiteralPath $dir
                $verifiedOwner = $verifiedAcl.GetOwner([System.Security.Principal.SecurityIdentifier])
                if ($allowedOwners -notcontains $verifiedOwner) {
                    throw "Unexpected staging directory owner ($verifiedOwner): $dir"
                }
                if (-not $verifiedAcl.AreAccessRulesProtected) {
                    throw "Staging directory ACL inheritance is not disabled: $dir"
                }
                foreach ($rule in $verifiedAcl.Access) {
                    $sid = $rule.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier])
                    if ($sid -ne $systemSid -and $sid -ne $adminsSid) {
                        throw "Staging directory grants unexpected access to $($rule.IdentityReference): $dir"
                    }
                }
                if (@(Get-ChildItem -LiteralPath $dir -Force).Count -ne 0) {
                    throw "Staging directory is not empty before MSI copy: $dir"
                }
            } -ArgumentList $remoteStage
            Copy-Item -LiteralPath $msiItem.FullName -Destination (Join-Path $remoteStage $msiItem.Name) -ToSession $s -Force
            $stagedSessions += $s
        }
        catch {
            $allResults += [pscustomobject]@{
                Computer    = $s.ComputerName
                ExitCode    = $null
                Service     = $null
                TlsMode     = $null
                Healthy     = $false
                SpkiPin     = $null
                HasToken    = $false
                Token       = $null
                VaultStored = $null
                LogFile     = $null
                Error       = "MSI staging failed: $($_.Exception.Message)"
            }
        }
    }

    $rawResults = @()
    $invokeErrors = @()
    if ($stagedSessions.Count -gt 0) {
        $rawResults = @(Invoke-Command -Session $stagedSessions -ThrottleLimit $ThrottleLimit -ErrorAction Continue -ErrorVariable invokeErrors -ScriptBlock {
            param($stageDir, $msiName, $features, $port, $tlsMode, $collectToken)
            $ErrorActionPreference = 'Stop'
            $msiFile = Join-Path $stageDir $msiName
            $logFile = Join-Path $stageDir 'install.log'
            $exitCode = $null
            try {
                $args = @(
                    '/i', "`"$msiFile`"",
                    '/qn', '/norestart',
                    '/l*v', "`"$logFile`"",
                    "ADDLOCAL=$features",
                    'REMOVE=Updater',
                    'VESTIGO_LISTEN_MODE=any',
                    "VESTIGO_PORT=$port",
                    'VESTIGO_AUTH_MODE=token',
                    'VESTIGO_ROOTS_MODE=fixed',
                    'VESTIGO_ROOTS_ACCESS=rwx'
                )
                if (-not [string]::IsNullOrEmpty($tlsMode)) {
                    $args += "VESTIGO_TLS_MODE=$tlsMode"
                }
                $proc = Start-Process -FilePath 'msiexec.exe' -ArgumentList $args -Wait -PassThru
                $exitCode = $proc.ExitCode
                if ($exitCode -notin @(0, 3010)) {
                    return [pscustomobject]@{
                        Computer    = $env:COMPUTERNAME
                        ExitCode    = $exitCode
                        Service     = (Get-Service -Name Vestigo -ErrorAction SilentlyContinue).Status
                        TlsMode     = $null
                        Healthy     = $false
                        SpkiPin     = $null
                        HasToken    = $false
                        Token       = $null
                        VaultStored = $null
                        LogFile     = $logFile
                        Error       = "msiexec exited with $exitCode"
                    }
                }

                $svc = Get-Service -Name Vestigo
                $programData = Join-Path $env:ProgramData 'Nefarius Software Solutions\Vestigo'
                $settings = Get-Content -LiteralPath (Join-Path $programData 'appsettings.json') -Raw | ConvertFrom-Json
                $firstToken = $settings.Vestigo.ApiTokens | Select-Object -First 1
                $hasToken = -not [string]::IsNullOrEmpty($firstToken)
                $effectiveTlsMode = if ($settings.Vestigo.Tls -and $settings.Vestigo.Tls.Mode) {
                    [string]$settings.Vestigo.Tls.Mode
                } else {
                    'Off'
                }

                $spkiPin = $null
                if ($effectiveTlsMode -ieq 'AutoSelfSigned') {
                    $pinFile = Join-Path $programData 'tls\fingerprint.txt'
                    for ($i = 0; $i -lt 15 -and -not (Test-Path -LiteralPath $pinFile); $i++) {
                        Start-Sleep -Milliseconds 500
                    }
                    if (Test-Path -LiteralPath $pinFile) {
                        $line = Get-Content -LiteralPath $pinFile | Where-Object { $_ -like 'spki-sha256=*' } | Select-Object -First 1
                        if ($line) { $spkiPin = $line.Substring('spki-sha256='.Length).Trim() }
                    }
                }

                # Probe local /health using the host's effective TLS mode (plain HTTP when Off, HTTPS otherwise).
                $healthy = $false
                try {
                    if ($effectiveTlsMode -ieq 'Off') {
                        $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$port/health" -UseBasicParsing -TimeoutSec 10
                        $healthy = ($resp.StatusCode -eq 200)
                    } elseif ($PSVersionTable.PSVersion.Major -ge 7) {
                        $resp = Invoke-WebRequest -Uri "https://127.0.0.1:$port/health" -SkipCertificateCheck -UseBasicParsing -TimeoutSec 10
                        $healthy = ($resp.StatusCode -eq 200)
                    } elseif (Get-Command curl.exe -ErrorAction SilentlyContinue) {
                        $status = & curl.exe -k -s -o NUL -w '%{http_code}' --max-time 10 "https://127.0.0.1:$port/health"
                        $healthy = ($LASTEXITCODE -eq 0 -and $status -eq '200')
                    } else {
                        # Windows PowerShell 5.1 fallback when curl.exe is unavailable (avoids global ServicePointManager changes).
                        $tcp = New-Object System.Net.Sockets.TcpClient('127.0.0.1', $port)
                        try {
                            $tcp.ReceiveTimeout = 10000
                            $tcp.SendTimeout = 10000
                            $ssl = New-Object System.Net.Security.SslStream($tcp.GetStream(), $false, [System.Net.Security.RemoteCertificateValidationCallback]{ $true })
                            try {
                                $ssl.AuthenticateAsClient('127.0.0.1', $null, [System.Security.Authentication.SslProtocols]::None, $false)
                                $bytes = [System.Text.Encoding]::ASCII.GetBytes("GET /health HTTP/1.1`r`nHost: 127.0.0.1:$port`r`nConnection: close`r`n`r`n")
                                $ssl.Write($bytes, 0, $bytes.Length)
                                $ssl.Flush()
                                $reader = New-Object System.IO.StreamReader($ssl, [System.Text.Encoding]::ASCII)
                                try {
                                    $statusLine = $reader.ReadLine()
                                    $healthy = ($statusLine -match '^HTTP/1\.[01]\s+200\b')
                                } finally {
                                    $reader.Dispose()
                                }
                            } finally {
                                $ssl.Dispose()
                            }
                        } finally {
                            $tcp.Dispose()
                        }
                    }
                } catch {
                    $healthy = $false
                }

                [pscustomobject]@{
                    Computer    = $env:COMPUTERNAME
                    ExitCode    = $exitCode
                    Service     = $svc.Status.ToString()
                    TlsMode     = $effectiveTlsMode
                    Healthy     = $healthy
                    SpkiPin     = $spkiPin
                    HasToken    = $hasToken
                    Token       = if ($collectToken) { $firstToken } else { $null }
                    VaultStored = $null
                    LogFile     = $logFile
                    Error       = $null
                }
            }
            catch {
                # Return a per-host error record so one failed host does not drop peer results or vault handoffs.
                [pscustomobject]@{
                    Computer    = $env:COMPUTERNAME
                    ExitCode    = $exitCode
                    Service     = (Get-Service -Name Vestigo -ErrorAction SilentlyContinue).Status
                    TlsMode     = $null
                    Healthy     = $false
                    SpkiPin     = $null
                    HasToken    = $false
                    Token       = $null
                    VaultStored = $null
                    LogFile     = $logFile
                    Error       = $_.Exception.Message
                }
            }
            finally {
                Remove-Item -LiteralPath $msiFile -Force -ErrorAction SilentlyContinue
            }
        } -ArgumentList $remoteStage, $msiItem.Name, $Features, $Port, $TlsMode, $collectToken)

        # Reconcile staged sessions against returned results so dropped/failed WinRM dispatches appear in status output.
        $returnedHosts = @{}
        foreach ($row in $rawResults) {
            if ($row.PSComputerName) {
                $row.Computer = $row.PSComputerName
                $returnedHosts[$row.PSComputerName.ToLowerInvariant()] = $true
            }
        }
        $dispatchErrorByHost = @{}
        foreach ($err in $invokeErrors) {
            $errHost = if ($err.OriginInfo -and $err.OriginInfo.PSComputerName) {
                $err.OriginInfo.PSComputerName
            } elseif ($err.TargetObject -is [System.Management.Automation.Runspaces.PSSession]) {
                $err.TargetObject.ComputerName
            } else {
                [string]$err.TargetObject
            }
            if ($errHost -and -not $dispatchErrorByHost.ContainsKey($errHost.ToLowerInvariant())) {
                $dispatchErrorByHost[$errHost.ToLowerInvariant()] = $err.Exception.Message
            }
        }
        foreach ($s in $stagedSessions) {
            $key = $s.ComputerName.ToLowerInvariant()
            if (-not $returnedHosts.ContainsKey($key)) {
                $reason = if ($dispatchErrorByHost.ContainsKey($key)) {
                    "WinRM dispatch failed: $($dispatchErrorByHost[$key])"
                } else {
                    'WinRM session disconnected before returning status; inspect host before retrying'
                }
                $allResults += [pscustomobject]@{
                    Computer    = $s.ComputerName
                    ExitCode    = $null
                    Service     = $null
                    TlsMode     = $null
                    Healthy     = $false
                    SpkiPin     = $null
                    HasToken    = $false
                    Token       = $null
                    VaultStored = $null
                    LogFile     = Join-Path $remoteStage 'install.log'
                    Error       = $reason
                }
            }
        }
    }

    if ($null -ne $StoreSecret) {
        foreach ($row in $rawResults) {
            if ($row.ExitCode -in @(0, 3010) -and -not [string]::IsNullOrEmpty($row.Token)) {
                if ($row.Healthy -ne $true) {
                    # Do not update a replacement-style vault entry until the listener passes /health in its effective mode.
                    $row.VaultStored = $false
                    $row.Error = 'Vault handoff skipped: listener did not pass /health probe; inspect host before updating vault'
                    continue
                }
                if ($row.TlsMode -ieq 'AutoSelfSigned' -and [string]::IsNullOrEmpty($row.SpkiPin)) {
                    # Do not store an incomplete TLS vault entry without the SPKI pin; the token stays in appsettings.json so re-running once tls\fingerprint.txt appears completes the pair.
                    $row.VaultStored = $false
                    $row.Error = 'Vault handoff skipped: SPKI fingerprint unavailable; retry after tls\fingerprint.txt is written (token remains in appsettings.json)'
                    continue
                }
                try {
                    # Discard callback output so a custom callback cannot leak credentials into the output stream.
                    & $StoreSecret $row.Computer $row.SpkiPin $row.Token $row.TlsMode | Out-Null
                    $row.VaultStored = $true
                }
                catch {
                    # Do not copy callback exception text into emitted output, as custom providers may echo credentials.
                    $row.VaultStored = $false
                    $row.Error = "Vault handoff failed ($($_.Exception.GetType().Name)); inspect vault diagnostics locally"
                }
            }
        }
    }

    $allResults += $rawResults

    # Emit only non-secret status records; tokens are never written to the output pipeline or console.
    $allResults | Select-Object Computer, ExitCode, Service, TlsMode, Healthy, SpkiPin, HasToken, VaultStored, LogFile, Error
}
finally {
    if ($sessions) { Remove-PSSession -Session $sessions }
}
```

Example vault handoff using `Microsoft.PowerShell.SecretManagement` (pass FQDNs in `-ComputerName` so vault keys are fleet-unique; storing `TlsMode` alongside `Token` distinguishes `Off`, `Certificate`, and `AutoSelfSigned`, and `$spkiPin` is stored in the same atomic entry for `AutoSelfSigned` hosts):

```powershell
.\Deploy-Vestigo.ps1 -ComputerName lab01.corp.example,lab02.corp.example -MsiPath .\Vestigo-v1.2.3.4.msi -StoreSecret {
    param($computer, $spkiPin, $token, $tlsMode)
    $secret = @{
        Token   = $token
        TlsMode = $tlsMode
    }
    if ($spkiPin) { $secret.SpkiPin = $spkiPin }
    Set-Secret -Vault OpsVault -Name "vestigo/$computer" -Secret $secret
}
```

### Microsoft Intune and SCCM / MECM

Package the MSI as a **Win32 App** (`.intunewin`) in Intune or a **Windows Installer Application** in SCCM/MECM so you have full control over prerequisites, dependencies, and custom detection rules:

- **Install context:** System (`LocalSystem`). Vicius user registration is automatically skipped when running as `SYSTEM`.
- **Dependency:** Package the ASP.NET Core 10.0 Hosting Bundle (x64) as a required dependency app so both x64 .NET 10 runtimes are installed before Vestigo.
- **Install command:** Use one of the silent profiles above (omitting `VESTIGO_API_TOKEN` so the token does not appear in Intune/SCCM deployment logs).
- **Uninstall command:** Because `ProductCode` changes on every build, either pass the current MSI's `ProductCode` (`msiexec /x {PRODUCT-CODE} /qn /norestart`) or wrap uninstall in a short PowerShell script that looks up the installed `UninstallString` / `ProductCode` under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*` where `DisplayName` equals `Vestigo MCP Server`.
- **Detection rule:**
  - **Recommended (works with or without `Updater`):** File detection on `%ProgramFiles%\Nefarius Software Solutions\Vestigo\Vestigo.exe` with version `>= <target-version>`.
  - **Only when `Updater` is installed:** Registry value `HKLM\SOFTWARE\Nefarius Software Solutions\Vestigo\Version` (64-bit view). Do **not** rely on this registry value if you exclude `Updater` via `REMOVE=Updater`, because that registry value belongs to the `Updater` feature.
- **Return codes:** Treat `0` (success) and `3010` (soft reboot required, for example when replacing a Credential Provider DLL currently loaded by `LogonUI.exe`) as success.

### Ansible (Windows)

Use `ansible.windows.win_package` with explicit `product_id` (or `creates_path` / version check) and `arguments`. Keep `no_log: true` on any task that handles tokens or certificate passwords.

```yaml
- name: Deploy Vestigo MCP Server
  hosts: windows_lab
  gather_facts: false
  vars:
    vestigo_msi_src: files/Vestigo-v1.2.3.4.msi
    vestigo_msi_dest: C:\Windows\Temp\Vestigo-v1.2.3.4.msi
    vestigo_version: "1.2.3.4"
    vestigo_port: 5098
    vestigo_tls_mode: "" # leave empty to use the MSI default (plain HTTP / off) on fresh installs and preserve existing TLS on upgrades; set to "off" or "auto" to force a mode
    vestigo_features: >-
      Server,Trace,Files,Environment,System,Power,Logs,EventLog,Services,ScheduledTasks,Jobs,Software
  tasks:
    - name: Stage Vestigo MSI
      ansible.windows.win_copy:
        src: "{{ vestigo_msi_src }}"
        dest: "{{ vestigo_msi_dest }}"

    - name: Install or upgrade Vestigo silently
      ansible.windows.win_package:
        path: "{{ vestigo_msi_dest }}"
        state: present
        arguments: >-
          /qn /norestart /l*v C:\Windows\Temp\vestigo-install.log
          ADDLOCAL={{ vestigo_features }}
          REMOVE=Updater
          VESTIGO_LISTEN_MODE=any
          VESTIGO_PORT={{ vestigo_port }}
          VESTIGO_AUTH_MODE=token
          {{ ('VESTIGO_TLS_MODE=' ~ vestigo_tls_mode) if (vestigo_tls_mode | default('') | length > 0) else '' }}
          VESTIGO_ROOTS_MODE=fixed
          VESTIGO_ROOTS_ACCESS=rwx

    - name: Remove staged MSI
      ansible.windows.win_file:
        path: "{{ vestigo_msi_dest }}"
        state: absent

    - name: Verify Vestigo service is running
      ansible.windows.win_service_info:
        name: Vestigo
      register: vestigo_svc
      failed_when: vestigo_svc.services | length == 0 or vestigo_svc.services[0].state != 'started'

    - name: Read effective TLS mode from appsettings.json
      ansible.windows.win_powershell:
        script: |
          $path = Join-Path $env:ProgramData 'Nefarius Software Solutions\Vestigo\appsettings.json'
          $cfg = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
          $mode = if ($cfg.Vestigo.Tls -and $cfg.Vestigo.Tls.Mode) { [string]$cfg.Vestigo.Tls.Mode } else { 'Off' }
          $Ansible.Result = @{ tls_mode = $mode }
          $Ansible.Changed = $false
      register: vestigo_effective_tls

    - name: Probe local /health endpoint
      ansible.windows.win_uri:
        url: "{{ 'http' if (vestigo_effective_tls.result.tls_mode | lower) == 'off' else 'https' }}://127.0.0.1:{{ vestigo_port }}/health"
        validate_certs: false
        status_code: 200
```

### Active Directory Group Policy (GPO)

GPO Software Installation does not let you pass custom `msiexec` command-line properties directly. You have two supported options:

1. **Create a Windows Installer Transform (`.mst`)** with Orca or WiX that sets the desired `VESTIGO_*` properties (and feature install levels if needed), and assign the MSI + MST under **Computer Configuration -> Policies -> Software Settings -> Software installation**. Do not embed a shared static `VESTIGO_API_TOKEN` inside an `.mst` stored on `SYSVOL` (which is readable by all domain computers and users); leave `VESTIGO_API_TOKEN` unset so each host generates its own token locally.
2. **Use a Computer Startup PowerShell script** (runs as `SYSTEM`) that verifies the installed `Vestigo.exe` file version against the desired version, checks the .NET 10 runtime prerequisite, copies the MSI locally, and runs `msiexec /i ... /qn /norestart`.

### Golden images, Sysprep, and VM templates

> **Do not clone a VM or OS image containing an already-generated `appsettings.json` token (or `tls\server.pfx` when optional TLS is enabled) without re-keying.** Every clone would share the exact same bearer token (and TLS private key/SPKI pin, if TLS is used).

For VM templates and golden images, use one of these patterns:

1. **Install during first-boot specialization** (recommended): bake only the x64 .NET 10 / ASP.NET Core 10 runtimes into the template, and run the silent Vestigo MSI during `SetupComplete.cmd`, cloudbase-init, or your provisioning step.
2. **Re-key on specialization** if Vestigo is pre-installed in the image:
   - Stop `Vestigo`.
   - If optional TLS was enabled, delete `%ProgramData%\Nefarius Software Solutions\Vestigo\tls\server.pfx` and `tls\fingerprint.txt` so the clone mints its own ECDSA keypair on first start.
   - Replace `Vestigo:ApiTokens` in `%ProgramData%\Nefarius Software Solutions\Vestigo\appsettings.json` with a freshly generated 32-byte base64url token (or clear `ApiTokens` and re-run a repair/script to generate one), keeping UTF-8 without BOM and the protected ACL.
   - Start `Vestigo`.

## Post-install configuration and fleet customization

### Installer-owned vs administrator-owned settings

The MSI merges into `%ProgramData%\Nefarius Software Solutions\Vestigo\appsettings.json` using `System.Text.Json`, keeping all unrelated keys, property order, and comments (on merge).

- **Installer-owned keys** (written on fresh install, repair, modify, and upgrade according to the MSI properties and feature states):
  - `ListenAddress`, `ListenPort`, `ApiTokens`, `Tls:*` (preserved unless explicitly changed), `VolumeRoots`, `VolumeRootAccess`, `Modules:<Name>:Enabled`, and the option-toggle gates listed in the feature table above.
- **Administrator-owned keys** (never overwritten by MSI upgrades or repairs):
  - Custom `Vestigo:Roots`, `AllowedInputRoots`, `AllowedOutputRoots`, `SymbolServer`, `SymbolServerAuth`, `Diagnostics:AllowedProbeDestinations`, `Registry:AllowedPrefixes`, `AttachableSessions`, `Services:ProtectedNames`, `ScheduledTasks:ProtectedPaths`, `Environment:ProtectedNames`, `Software:ProtectedNames`, `Plugins:*`, and all size/duration/concurrency caps.

To apply fleet-wide non-MSI settings (for example `SymbolServer`, custom `Roots`, or `Diagnostics:AllowedProbeDestinations`):

1. Edit `%ProgramData%\Nefarius Software Solutions\Vestigo\appsettings.json` atomically as **UTF-8 without BOM**.
2. Keep the file's protected DACL (`SYSTEM` and `Administrators` only; inheritance disabled).
3. Restart the service (`Restart-Service Vestigo`) — Vestigo reads configuration at startup and has no hot reload.

### Binding to a specific management interface

`VESTIGO_LISTEN_MODE=any` writes `::` (dual-stack IPv4 and IPv6). If a host is multi-homed and Vestigo should listen only on a management NIC (for example `10.20.30.40`), set `"ListenAddress": "10.20.30.40"` in `appsettings.json` and restart `Vestigo`. Subsequent MSI upgrades and repairs keep that specific non-loopback IP automatically when `VESTIGO_LISTEN_MODE` is omitted (or left on `any`).

### Restricting the Windows Firewall rule

When `ListenAddress` is non-loopback, the MSI creates an inbound TCP allow rule named `Vestigo MCP Server` in the local firewall store for the configured port across all profiles and all remote addresses.

If your security policy restricts inbound connections to a jump-host or agent subnet (for example `10.20.0.0/16`):

- **Important — local rule merging and upgrade behavior:**
  - Windows Defender Firewall **merges local firewall rules with GPO/Intune rules by default** (`AllowLocalFirewallRules = True`). Adding a separate scoped GPO or Intune allow rule alone does **not** restrict access while the installer's broader local `Vestigo MCP Server` allow rule remains active.
  - On every subsequent MSI upgrade or repair, the installer inspects any local firewall rule named `Vestigo MCP Server`. If its scope differs from the default all-interfaces/all-addresses rule (including a restricted `RemoteAddress`, `Profile`, or `InterfaceType`), the installer **replaces** it with the unrestricted local rule.
- **Effective patterns for persistent firewall restriction:**
  1. **GPO / Intune managed policy with local rule merging disabled before install (recommended — no exposure window):** Deploy your scoped inbound allow rule via **Active Directory GPO Windows Defender Firewall policy** or **Intune Endpoint Security Firewall policy** and disable local firewall rule merging for the applicable profiles (`Set-NetFirewallProfile -Profile Domain,Private,Public -AllowLocalFirewallRules False`, or the equivalent GPO/Intune **Apply local firewall rules: No** setting) **before** installing or upgrading Vestigo. The installer's local `Vestigo MCP Server` rule then never takes effect, including during repairs and upgrades. Ensure all other required local firewall rules are defined in managed policy first.
  2. **Post-MSI local rule removal or scoping (brief exposure window):** Where disabling local rule merging is not feasible, either remove the local rule (`Remove-NetFirewallRule -DisplayName 'Vestigo MCP Server'`) alongside a scoped GPO/Intune allow rule, or narrow it (`Set-NetFirewallRule -DisplayName 'Vestigo MCP Server' -RemoteAddress '10.20.0.0/16'`) immediately inside the same install, repair, and upgrade workflow. Note that the MSI creates the unrestricted local rule before the post-step runs, so clients outside the intended subnet can reach the port during that window — and remain able to if the post-step is interrupted. Verify the resulting rule scope after every rollout, and use Pattern 1 when that exposure window is unacceptable.

### Deploying external plugins at scale

External `.NET 10` plugins are never part of the public MSI feature tree. To roll out a plugin across a fleet:

1. Stop the `Vestigo` service.
2. Create `%ProgramData%\Nefarius Software Solutions\Vestigo\plugins` with a protected ACL (`SYSTEM` and `Administrators` full control, inheritance disabled) and no reparse points.
3. Copy the published plugin directory (including `plugin.json`, entry DLL, `.deps.json`, and private/native assets) under `plugins\<plugin-id>\`.
4. Set `Vestigo:Plugins:Enabled`, `Vestigo:Plugins:TrustMode` (`AdministratorManaged` or `PinnedSha256` with `PackageHashes`), and `Vestigo:Modules:<ModuleName>:Enabled` in `appsettings.json`.
5. Start `Vestigo` and check the startup log for plugin loading status.

See [External plugins](plugins.md) for the exact ACL commands, SHA-256 package hashing script, and trust rules.

## Client onboarding and optional TLS (power users)

For most deployments on internal networks, lab (V)LANs, or behind a VPN, keep `VESTIGO_TLS_MODE=off` (plain HTTP, no TLS) and authenticate with an API token. Reserve full TLS (`auto`, `certificate`, or a reverse proxy) for power users and environments with explicit transport-encryption requirements.

| Transport strategy | Best for | Client configuration |
| --- | --- | --- |
| `VESTIGO_TLS_MODE=off` (**preferred default**) | Internal networks, lab (V)LANs, or behind a VPN | Connect directly to `http://<host>:5098/mcp` with `Authorization: Bearer <token>`. No `vestigo-connect` bridge or SPKI pin required. |
| `VESTIGO_TLS_MODE=auto` *(power users)* | Untrusted networks without an internal CA where HTTPS is explicitly required | Run `vestigo-connect --url https://<host>:5098/mcp --pin <spki-pin>` with `VESTIGO_TOKEN` in the environment. |
| `VESTIGO_TLS_MODE=certificate` + `VESTIGO_TLS_STORE_THUMBPRINT` *(power users / enterprise PKI)* | Domain-joined fleets with AD CS / enterprise PKI requiring HTTPS | Clients trusting the enterprise CA (or `vestigo-connect --ca-cert <ca.pem>`) need no per-host pins. |
| `VESTIGO_TLS_MODE=off` behind a TLS-terminating reverse proxy *(power users)* | Existing reverse-proxy infrastructure | Proxy `/mcp`, `/files`, `/desktop/shares`, `/system/logon/consent`, and `/_content/MudBlazor/` (CSS/fonts only). **Never proxy `/config`, `/_blazor`, `/_framework`, or `/_content` scripts** — see [Security](security.md#local-configuration). |

### Harvesting SPKI pins in `AutoSelfSigned` mode

When `Tls:Mode` is `AutoSelfSigned`, the service persists the certificate at `%ProgramData%\Nefarius Software Solutions\Vestigo\tls\server.pfx` and writes `%ProgramData%\Nefarius Software Solutions\Vestigo\tls\fingerprint.txt` on startup:

```text
spki-sha256=sha256:<base64-digest>
cert-sha256=<hex-digest>
subject=CN=Vestigo
not-after=2027-01-01T00:00:00.0000000Z
sans=localhost,127.0.0.1,::1,...
```

Automation can read `spki-sha256=` directly from `tls\fingerprint.txt` without opening `/config`. The same pin is also logged at startup (`Vestigo TLS AutoSelfSigned is enabled. SPKI pin sha256:...`).

Auto-generated certificates are valid for 397 days and renew automatically within 30 days of expiration while **reusing the existing ECDSA P-256 key**, so the `spki-sha256` pin stays stable across renewals. If `tls\server.pfx` becomes unreadable, startup fails closed rather than silently minting a new pin; delete `server.pfx` to intentionally rotate.

## Upgrades, modifications, and unattended uninstalls

### Silent major upgrades

Because every Vestigo MSI shares `UpgradeCode` `{9A4D6E28-1C7B-4F05-8D3E-5B2C7A9F0E64}`, running a newer MSI silently performs an in-place major upgrade, stops the running service, replaces binaries, reconciles ACLs and the firewall rule, and restarts the service (interrupting any in-flight captures, jobs, or MCP sessions):

```powershell
msiexec /i Vestigo-v1.3.0.0.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-upgrade.log
```

Important rules for silent fleet upgrades:

- **Preserved settings:** Omitting `VESTIGO_LISTEN_MODE`, `VESTIGO_PORT`, `VESTIGO_API_TOKEN`, `VESTIGO_TLS_MODE`, `VESTIGO_ROOTS_MODE`, and `VESTIGO_ROOTS_ACCESS` preserves the existing listen address (including specific LAN IPs or legacy `0.0.0.0`), port, API tokens, TLS settings, and volume roots.
- **Preserved modules vs `Updater`:** When running elevated without `ADDLOCAL`/`REMOVE`, `VestigoLoadSettings` reads existing module states from `appsettings.json` and preserves them across the upgrade. However, `Updater` is not stored in `appsettings.json`, so an upgrade run without `ADDLOCAL`/`REMOVE` will install `Updater` again. To keep `Updater` excluded across upgrades, continue passing your fleet's `ADDLOCAL=... REMOVE=Updater` arguments on upgrade.
- **Credential Provider upgrades:** If `SystemInteractiveLogon` is installed and `LogonUI.exe` currently has the Credential Provider DLL loaded, the MSI rotates the live copy by content hash so the upgrade completes without requiring a reboot.

### Silent repair or configuration update

To repair files, re-apply protected ProgramData ACLs, and reconcile the firewall rule without changing settings:

```powershell
msiexec /fa Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-repair.log
```

To change a specific installer-owned setting silently on an already-installed host (for example changing the port, or enabling optional TLS on a power-user host), invoke the installed MSI with `REINSTALL=ALL REINSTALLMODE=vomus` and the property to update:

```powershell
msiexec /i Vestigo-v1.2.3.4.msi /qn /norestart REINSTALL=ALL REINSTALLMODE=vomus VESTIGO_PORT=5099
```

### Silent uninstall and full decommission

Uninstall using the matching MSI file:

```powershell
msiexec /x Vestigo-v1.2.3.4.msi /qn /norestart /l*v C:\Windows\Temp\vestigo-uninstall.log
```

Or uninstall any installed version on a host by looking up its current `ProductCode`:

```powershell
$entry = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' |
    Where-Object { $_.DisplayName -eq 'Vestigo MCP Server' } |
    Select-Object -First 1
if ($entry) {
    $proc = Start-Process msiexec.exe -ArgumentList @('/x', $entry.PSChildName, '/qn', '/norestart') -Wait -PassThru
    $proc.ExitCode
}
```

Uninstall stops and removes the `Vestigo` service, removes the `Vestigo MCP Server` firewall rule, unregisters the Credential Provider (scheduling any locked live DLL for delete-on-reboot without forcing a reboot), deregisters Vicius for the uninstalling user, and deletes `%ProgramFiles%\Nefarius Software Solutions\Vestigo`.

Uninstall deliberately **preserves** `%ProgramData%\Nefarius Software Solutions\Vestigo` (settings, API tokens, TLS private keys, logs, traces, and external plugins) so reinstalls and upgrades do not lose configuration. For full machine decommission, delete `%ProgramData%\Nefarius Software Solutions\Vestigo` explicitly after uninstall completes.

## Verification, exit codes, and troubleshooting

### MSI exit codes

| Exit code | Meaning |
| --- | --- |
| `0` | Success. |
| `3010` | Success; a reboot is required to complete a file operation (for example deleting a previously loaded Credential Provider DLL). Treat as success in deployment tools. |
| `1602` | Cancelled by user or policy. |
| `1603` | Fatal installation error — inspect the `/l*v` MSI log (see common causes below). |
| `1618` | Another Windows Installer transaction is already in progress; retry after a short backoff. |

### Post-deployment verification checklist

Run these checks per host after deployment:

1. **Service state:** `(Get-Service Vestigo).Status -eq 'Running'`
2. **Health probe:** `GET http://127.0.0.1:<port>/health` (or `https://...`) returns HTTP `200` and body `Healthy`. (`/health` is always anonymous.)
3. **Authentication check:** An unauthenticated `POST /mcp` returns HTTP `401` with `WWW-Authenticate: Bearer` when `ApiTokens` is configured.
4. **Firewall rule (non-loopback bindings):** `Get-NetFirewallRule -DisplayName 'Vestigo MCP Server'` exists and is enabled for the expected port.
5. **Startup log audit:** Inspect `%ProgramData%\Nefarius Software Solutions\Vestigo\logs\vestigo-*.log` for unexpected `SECURITY WARNING` lines (for example non-loopback without tokens, or write/execute volume roots) and verify the expected TLS mode and listen endpoint.

### Common silent-install failures in `/l*v` logs

- **Missing x64 .NET 10 / ASP.NET Core 10 runtime:** Look for `Vestigo requires the .NET Runtime 10.0 (x64) and the ASP.NET Core Runtime 10.0 (x64)` or `x64 Microsoft.NETCore.App 10.0.x is older than Microsoft.AspNetCore.App 10.0.x`. On ARM64 hosts, verify x64 runtimes with `& "$env:ProgramFiles\dotnet\x64\dotnet.exe" --list-runtimes`.
- **Invalid MSI property value:** Look for `Invalid Vestigo install settings:` in the log (for example a token shorter than 16 characters, spaces in a token, a port outside `1`–`65535`, wildcard SANs in `VESTIGO_TLS_SANS`, or combining `VESTIGO_TLS_STORE_THUMBPRINT` with `VESTIGO_TLS_CERT_PATH`).
- **Protected state tree / `spool\helper` refusal:** The installer fails before starting the service if `%ProgramData%\Nefarius Software Solutions\Vestigo` (or `logs`, `spool`, `symcache`, `traces`, `tls`, `spool\helper`) is a symlink/junction, or if an untrusted `spool\helper` contains non-Vestigo files or subdirectories. The MSI log names the exact path and reason.
- **Error `1920` (Service `Vestigo` failed to start):** Check the Windows Application Event Log and `%ProgramData%\Nefarius Software Solutions\Vestigo\logs\vestigo-*.log`. Common causes are missing x64 `Microsoft.NETCore.App` on ARM64, a port conflict, an unreadable `Vestigo:Tls` certificate/thumbprint/password, or a missing module dependency in `appsettings.json`.
- **Firewall rule warning:** Firewall sync errors are logged to the MSI log (`Could not update the Windows Firewall rule` or `Could not replace the Windows Firewall rule`) and intentionally do **not** fail the MSI. Check the log and firewall rules when a freshly deployed host is unreachable over the network.

See [Troubleshooting](troubleshooting.md) for runtime and MCP tool error codes.
