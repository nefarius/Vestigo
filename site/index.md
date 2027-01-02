---
title: Intro
description: Vestigo is a Windows MCP server for driver and application development.
---

# A Windows lab that an agent can operate

Vestigo is a Windows MCP server for driver and application development. It runs as a Windows service and hosts a stateless Streamable HTTP endpoint at `/mcp`. A remote agent uses that endpoint to convert WPP traces, capture ETW live, move files, snapshot and restore configuration files when that is opted in, inspect the machine and Windows servicing state, read and drive the desktop UI, restart the machine, enable AutoLogon, lock the workstation, or sign in from the logon or lock screen when those are opted in, and change the things a driver or QA lab actually needs changed.

This booklet is for developers and QA personnel who will point an MCP client at a lab PC. The source repository is public. [Features](features.md) is the catalogue. [Developers](developers.md) and [QA](qa.md) are the two common workflows. [Security](security.md) is the short model you should read before binding anything beyond loopback.

## Who it is for

- **Driver and application developers** who want an agent to install a build, start a WPP session, resolve PDBs, inspect a binary, inspect a window's frame and client rectangle, read `OutputDebugString`, and attach Visual Studio's remote debugger.
- **QA and test-rig operators** who want the same agent to install or uninstall a build, toggle devices, inspect a window's client rectangle, capture window events, apply a temporary display layout, create a named test desktop, take a screenshot, inspect the screen with OCR and click or type through the UI, query event logs, switch an audio endpoint, collect crash-report metadata, investigate Windows Update failures and pending reboot work, snapshot configuration files and roll them back, and pull logs and traces back as artifacts.

It is Windows only. Opening `/` shows connection instructions, `/health` is an anonymous probe, and `/config` provides local settings and a service restart action. Open it directly on the service machine using `http://localhost:5098/config` (or `https://localhost:5098/config` when `Vestigo:Tls` is enabled) with the configured port. Local users can read credentials and change privileged settings without a token; never proxy this page or its Blazor transport.

## How an agent talks to it

The preferred setup for most users is **any network interface (`::`), plain HTTP (no TLS), and an API token**. Vestigo assumes most users operate on their own internal networks or (V)LANs and know when they need a VPN or similar; full HTTPS/TLS (`Vestigo:Tls` + `vestigo-connect`) is optional and reserved for power users.

The client speaks MCP directly over Streamable HTTP at `http://<host>:5098/mcp` (or `http://127.0.0.1:5098/mcp` locally), or over HTTPS through `vestigo-connect` when optional `Vestigo:Tls` is enabled. When `ApiTokens` is set, every `/mcp` call needs `Authorization: Bearer <token>`. File-transfer tools return short-lived, single-use `/files` URLs, so a client does not need the API token to fetch a saved screenshot or a converted trace. `take_screenshot` with `share: true` returns a 10-minute, single-use preview URL for a person to open when the chat does not render the MCP image. The logon consent tools return a one-time `/system/logon/consent/{id}` URL that a person opens in a desktop browser to type a Windows password, so it never passes through the agent.

A fresh MSI install applies the preferred defaults: it binds every interface (`::`), keeps plain HTTP (no TLS), and writes a generated bearer token. An MSI upgrade or repair keeps the saved API tokens, listen address and port, and reconciles the inbound firewall rule `Vestigo MCP Server`, even when the wizard runs unelevated and cannot read the settings file. `dotnet run` from the repository uses loopback and no tokens until you add some.

For off-site PCs without inbound connectivity, the opt-in [remote tunnel](https://github.com/nefarius/Vestigo/blob/master/docs/remote-tunnel.md) uses outbound secure WebSockets to a self-hosted relay or a relay that has invited you. Keep the Windows listener on loopback and require an API token; the settings page remains local. Set it up with one file from the [tunnel profile generator](tunnel-profile.md).

## Machine state and diagnostics

The opt-in Registry module reads allow-listed registry values. `HKCU` is the console user, the 32-bit and 64-bit views are explicit, and snapshot restore is a separate opt-in write. See [the features](features.md#registry).

The opt-in ConfigSnapshots module needs Files. It stores named snapshots of files in a root with Read and Write, byte for byte, including encoding and attributes, and the discretionary ACL (DACL) as SDDL when that ACL can be read. If ACL capture fails or is unavailable on the filesystem, snapshot creation proceeds without SDDL and the manifest records that omission. `diff_config_snapshot` shows drift, and `restore_config_snapshot` rolls those files back and can verify the result. Live-hash conflict detection is opt-in and requires a non-empty `expectedCurrentHashes` map; omitting it performs a normal rollback. Snapshots expire on a TTL. Registry rollback needs the separate Registry snapshot restore gate and an allow list. See [the features](features.md#config-snapshots) and [the QA walkthrough](qa.md#snapshot-configuration-files).

The opt-in Performance module samples counters, storage, minifilters, network adapters and NDIS/WFP filters, VM environment, jitter, process I/O, wait chains, and memory pressure. Kernel ETW summaries, raw WPR `.etl` recording, storage probes, and drop-only pktmon stay off until their own gates are on. See [the features](features.md#performance).

The opt-in WindowsServicing module adds read-only reboot signals, queued file operations, Windows Update inventory and history, CBS package state, bounded failure evidence, storage metadata, and file-locker inspection. It requires Jobs and is separate from Vestigo's own Updates module. See [the features](features.md#windows-update-and-servicing) and [the QA walkthrough](qa.md#investigate-windows-update-and-servicing). It does not install or repair Windows updates, clear queues, or reboot the PC. Use `reboot_machine` when `System:AllowReboot` is true.

Power is on by default and read-only. `get_power_state` reports AC, battery, the active scheme, and approximate last sleep and wake times. `get_sleep_configuration` reports lid and timeout policy. `get_last_wake_source` reports the newest Power-Troubleshooter resume event. See [the features](features.md#power) and [the QA walkthrough](qa.md#see-whether-the-machine-slept).

`test_endpoint` can send one UDP datagram, or one STUN binding request, to an allow-listed host. `probe_network_latency` and `probe_network_path` send ICMP or TCP samples to the same allow-list. A sent datagram does not prove the peer is reachable, and a missing STUN response is not a firewall block. See [the features](features.md#network-checks) and [the QA walkthrough](qa.md#check-a-lab-endpoint).

## Quick start

1. Install the x64 .NET Runtime 10.0 and the x64 ASP.NET Core Runtime 10.0. The MSI refuses to continue without them. Either install the ASP.NET Core 10.0 Hosting Bundle from [https://dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0), which includes both, or run these from an elevated prompt:

   ```powershell
   winget install --id Microsoft.DotNet.Runtime.10 --architecture x64
   winget install --id Microsoft.DotNet.AspNetCore.10 --architecture x64
   ```

   `--architecture x64` matters on Windows 11 ARM64, because a native ARM64 runtime does not satisfy the MSI. `dotnet run` does not need this step, because the .NET 10 SDK already includes both runtimes.
2. [Install the MSI](https://buildbot.nefarius.at/builds/Vestigo/latest) (defaults: any interface, plain HTTP without TLS, and a generated API token), or run `dotnet run --project server` with the .NET 10 SDK. Many capability modules (`Devices`, `Processes`, `RemoteDebugger`, `Desktop`, `Input`, `Audio`, `DebugOutput`, `Diagnostics`, `Performance`, `Registry`, `WindowsServicing`, `ConfigSnapshots`) and mutating action gates stay off by default — when setting up Vestigo (including via an AI agent), ask what the machine will be used for first so the needed features can be enabled during installation.
3. Open `%ProgramData%\Nefarius Software Solutions\Vestigo\appsettings.json`. After a default MSI install this file contains a generated `ApiTokens` entry; copy that token. `dotnet run` stays anonymous until you add tokens.
4. Point an MCP client at `http://<host>:5098/mcp` (or `http://127.0.0.1:5098/mcp` locally). When `ApiTokens` is non-empty, send `Authorization: Bearer <token>`. Opening `http://127.0.0.1:5098/` in a browser shows the same connection instructions.

The default and preferred MSI setup is **any network interface (`[::]:5098`, dual-stack IPv4 and IPv6), plain HTTP (no TLS), and an API token**. Loopback still works on the same machine. Binding beyond loopback without tokens logs a startup warning. Most users run Vestigo inside their own internal (V)LANs and use a VPN when crossing untrusted networks; full HTTPS (`Vestigo:Tls` with `vestigo-connect` and the SPKI pin from `https://localhost:5098/config`, or a TLS-terminating proxy) is optional and reserved for power users or environments that explicitly require TLS.

Installed MSI needs Windows 10 or later (x64; Windows 11 ARM64 through x64 emulation), the x64 .NET Runtime 10.0 and the x64 ASP.NET Core Runtime 10.0 (compatible 10.0.x patches; the highest Microsoft.NETCore.App patch must be at least the highest Microsoft.AspNetCore.App patch; the ASP.NET Core 10.0 Hosting Bundle also satisfies this; on ARM64 these are the x64 runtimes under `%ProgramFiles%\dotnet\x64`), and an elevated service account for realtime ETW sessions and most mutating tools. When either runtime is missing, the installer stops and names that requirement.

Trusted external .NET plugins can extend Vestigo without private code in the public host. Loading and external module activation are opt-in; see the [plugin guide](https://github.com/nefarius/Vestigo/blob/master/docs/plugins.md). For unattended, remote, and multi-machine rollouts (WinRM, Intune, SCCM, Ansible, GPO, and golden images), see the [automated deployment guide](https://github.com/nefarius/Vestigo/blob/master/docs/deployment.md).
