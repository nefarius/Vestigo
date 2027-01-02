---
title: Features
description: Vestigo feature booklet for developers and QA personnel.
---

# Feature booklet

## Off-site access

The opt-in outbound tunnel reaches a relay over secure WebSockets without opening an inbound Vestigo port. With `vestigo-connect` and an independently trusted Vestigo endpoint pin or CA, the relay cannot read the application payload. For a trusted self-hosted relay, opt into Direct HTTPS to use a standard HTTP MCP client with path or wildcard DNS routing. Only selected Vestigo routes are tunneled. [Set up a remote tunnel](https://github.com/nefarius/Vestigo/blob/master/docs/remote-tunnel.md). Prepare the connection once with the [tunnel profile generator](tunnel-profile.md) or `vestigo-relay`, then import that single file in setup or on `/config`.

## Local settings

Open `/config` directly through localhost on the service machine to edit all `Vestigo` settings with switches, selectors, lists and structured fields, with a search box, byte and duration editors, and root and package-hash row editors. When HTTPS is on, that page also shows the SPKI pin and a `vestigo-connect` snippet. Reload saved settings discards edits, and a changed settings file is detected before saving. A dark mode switch on that page is remembered in the browser. Save after validation, then confirm a service restart to apply changes. Console hosts require a manual restart. This page grants local users access to credentials and privileged configuration without an API token; never proxy it or its Blazor transport. See [Security](security.md).

Each card is one area of the MCP surface. **On by default** is available after a stock install. **Opt-in** stays off until that module is enabled. **Gated** needs a second setting even after the module is on.

See [Developers](developers.md) and [QA](qa.md) for the workflows that combine these tools. Read [Security](security.md) before enabling opt-in modules on a shared machine.

<div class="cards">
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="wpp-and-etw-tracing">WPP and ETW tracing</h2>
    <p>Inspect a WPP PDB, validate PDB or TMF sources, scan ETL metadata, and convert an ETL file to JSON or NDJSON. <code>start_capture</code> creates a <code>Vestigo-</code> realtime session from provider GUIDs or PDB paths. Follow it with long-polling <code>read_capture</code>. <code>attach_etw_session</code> can read an existing session once you list it in <code>AttachableSessions</code>. <code>observe_presentation</code> reports composed, independent-flip, or exclusive only when a DXGI, DWM, or DxgKrnl event says so, decodes that trace in a child process, and returns unknown otherwise.</p>
    <p>Trace tools decode events and do not write a raw ETL file. The NT Kernel Logger is not used by Trace. The opt-in Performance module can capture a bounded kernel-latency summary, a raw WPR <code>.etl</code>, and a drop-only pktmon session.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="files-and-text-search">Files and text search</h2>
    <p>Named roots with <code>Read</code>, <code>Write</code>, and <code>Execute</code> confine every path. List, copy, move, delete, and mkdir stay inside those roots. <code>fetch_file</code> pulls HTTP(S) or UNC into a root as a job. Upload and download URLs can carry a one-time ticket so the API token never goes into a curl command.</p>
    <p><code>tail_text_file</code> and <code>read_text_file_since</code> follow a growing log. <code>search_text</code> runs bundled ripgrep across a root and returns only the matching lines. <code>read_json_path</code> and <code>get_json_summary</code> read one UTF-8 JSON document without downloading it.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill">Needs Files</span></p>
    <h2 id="config-snapshots">Config snapshots</h2>
    <p><code>create_config_snapshot</code> copies files in a root with <code>Read</code> and <code>Write</code> into a named snapshot, byte for byte, so encoding and line endings stay intact, and records attributes and the NTFS security descriptor (SDDL). A missing file is stored as absent so a later restore can delete it. <code>list_config_snapshots</code> returns snapshots that have not expired. <code>delete_config_snapshot</code> removes one. Lifetime defaults to 24 hours and cannot exceed <code>ConfigSnapshots:MaxTtl</code>. Copies are kept in the protected spool, not in the Write root.</p>
    <p><code>diff_config_snapshot</code> compares live existence, bytes, attributes, and SDDL. <code>restore_config_snapshot</code> writes those paths back. A non-empty <code>expectedCurrentHashes</code> map leaves a file or registry value untouched when the live SHA-256 is unexpected, unless <code>force</code> is true. Omitting the map performs a normal rollback. <code>restorePermissions</code> reapplies the captured SDDL, and <code>verify</code> re-reads the result. It can also capture registry values when Registry snapshot restore and <code>Registry:WriteAllowedPrefixes</code> allow the key. A registry symbolic link is refused. Symlinks, junctions, directories, and alternate data streams are refused.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Registry opt-in</span></p>
    <h2 id="registry">Registry</h2>
    <p><code>read_registry_value</code>, <code>list_registry_values</code>, and <code>get_registry_metadata</code> read one allow-listed key. An empty allow list uses built-in Windows locations. A denied prefix, including Winlogon, wins. A symbolic link is followed only when its target also passes those checks. <code>HKCU</code> is the console user. Choose <code>registry64</code> or <code>registry32</code> explicitly.</p>
    <p>There is no general write tool. Snapshot restore can write an allow-listed value when that gate is on. A binary larger than <code>Registry:MaxBinaryBytes</code> is not returned. Values are not written to the log.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span> <span class="pill optin">Processes opt-in</span></p>
    <h2 id="processes-and-services">Processes and services</h2>
    <p>List, start, stop, restart, and reconfigure Win32 services and kernel drivers. Create or delete a <code>KERNEL_DRIVER</code> service through bundled nefcon. Protected service names cannot be mutated.</p>
    <p>The Processes module is off until enabled. Then <code>run_process</code> starts a job as the service account or the console user, and <code>run_powershell</code> runs inline PowerShell or a script under an Execute root on that same job path. The script and its parameters go to stdin, not the command line. Vestigo's own logs omit that text, while Windows PowerShell logging policies such as Script Block Logging can still record executed script blocks, so do not embed secrets in inline scripts. <code>close_app</code> posts <code>WM_CLOSE</code> and reports each process as <code>exited</code>, <code>stillRunning</code> or <code>unknown</code>, with <code>windowsPosted</code>, <code>postError</code>, <code>verificationError</code> and <code>pidReused</code>. <code>unknown</code> is not success, and <code>close_app</code> never kills. <code>kill_process</code> terminates by pid or name.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span> <span class="pill gated">Changes gated</span></p>
    <h2 id="scheduled-tasks">Scheduled tasks</h2>
    <p>List and inspect local Task Scheduler tasks, including principal, actions, triggers, and definition XML. History comes from the Task Scheduler Operational channel when that log is enabled. Recursive listings can omit folders the TaskScheduler wrapper cannot enumerate.</p>
    <p>Run, stop, enable, disable, and delete stay off until <code>ScheduledTasks:AllowChanges</code> is true. Vestigo does not create or edit task definitions. Paths under <code>\Microsoft\Windows\</code> cannot be deleted or disabled.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span> <span class="pill gated">Uninstall gated</span></p>
    <h2 id="software">Software</h2>
    <p>Inventory installed programs from the Uninstall registry keys, including publisher, version, installer type, and whether a silent uninstall exists.</p>
    <p><code>uninstall_software</code> stays off until <code>Software:AllowUninstall</code> is true. It covers MSI, Burn, Inno Setup, NSIS, and entries that publish a quiet uninstall string. Per-user entries and AppX/MSIX packages are refused.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span></p>
    <h2 id="devices-and-drivers">Devices and drivers</h2>
    <p>Install and uninstall driver packages, create and remove ROOT device nodes, edit class filters, run <code>[DefaultInstall]</code> INFs, list the driver store, and enable, disable, or restart a device. <code>inspect_hid_device</code> reads HID usages, report lengths, and identity strings. It does not return a raw report descriptor or keystrokes. Queries run in-process; mutating calls go through bundled nefcon.</p>
    <p>Installing a driver is kernel-mode code execution. Enable this module only on machines you intend to debug drivers on.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill gated">Screenshots gated</span> <span class="pill gated">Placement gated</span> <span class="pill gated">Display layout gated</span> <span class="pill gated">Desktop sessions gated</span></p>
    <h2 id="desktop-and-screenshots">Desktop and screenshots</h2>
    <p>List and inspect windows, capture window creation, show, hide, foreground and location changes, and list displays on the console user's desktop. Screenshots stay off until <code>Desktop:AllowScreenshots</code> is true. Moving a window by its client rectangle stays off until <code>Desktop:AllowWindowPlacement</code> is true. <code>snapshot_display_layout</code> includes inactive connectors and names clone or extend from source identity. Temporary display-layout changes stay off until <code>Desktop:AllowDisplayLayoutChanges</code> is true. Named test desktops stay off until <code>Desktop:AllowDesktopSessions</code> is true. Window listing can target an inactive test desktop. Input and a full-desktop capture wait until that desktop is activated. Vestigo assigns the desktop name, refuses the lock screen and UAC, and restores the recorded input desktop on close. Vestigo does not create virtual displays. <code>get_virtual_display_backend</code> reports that no released Vestigo backend component is selected and names the missing prerequisite. Window placement can target a managed desktop without activating it. Capture the virtual screen, one display, one window, or a rectangle, and optionally save a PNG into a write root. <code>share: true</code> adds a 10-minute, single-use link to the downscaled preview so a person can open or copy it when the chat does not show the MCP image.</p>
    <p>The lock screen and UAC secure desktop return <code>desktop_unavailable</code>. Some GPU or DRM windows capture black.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Desktop opt-in</span> <span class="pill gated">Screenshots gated</span></p>
    <h2 id="screen-inspection-ui-automation-ocr-opencv">Screen inspection (UI Automation, OCR, OpenCV)</h2>
    <p><code>inspect_screen</code> describes the console user's screen for an agent that cannot see the image. It returns an annotated capture, a text element list, and a <code>captureId</code>. Numbered boxes are green for UI Automation, blue for Windows OCR, and red for OpenCV regions. UI Automation supplies names and roles and never reads edit-control values. OCR uses the console user's installed languages. OpenCV adds contour regions only where the other two found nothing. A window target can crop to physical pixels relative to that window, and the image, OCR boxes, and <code>captureId</code> follow the clipped crop.</p>
    <p><code>diffAgainst</code> compares an earlier capture of the same target and size (or the same window-relative crop of the same window after it moves; any other mismatch is <code>capture_mismatch</code>) and reports the share of changed pixels and the regions that changed. <code>find_on_screen</code> locates text in element names and OCR, or matches a PNG or JPEG template from a Read root, or a crop of an earlier capture, at more than one scale.</p>
    <p>Both tools share the screenshot gate. OCR needs an installed OCR language for the console user. Owner-drawn and game surfaces fall back to unnamed OpenCV regions. A <code>captureId</code> lasts about two minutes, and the server keeps at most eight.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill gated">Input gated</span></p>
    <h2 id="mouse-and-keyboard-input">Mouse and keyboard input</h2>
    <p>Inject mouse movement, clicks, scrolling, drags, typing and key chords as the console user. A <code>type</code> action can opt into virtual keys from the receiving window's keyboard layout with <code>inputMode</code> <code>keys</code>; the default remains Unicode. Unsupported characters, an already-held modifier, and a layout or Caps Lock change stop that action (<code>unsupported_character</code>, <code>modifier_held</code>, <code>layout_changed</code>, <code>caps_lock_changed</code>); dead keys and IME composition are not typed. <code>focusWindow</code> attempts to bring a chosen window to the foreground; if Windows refuses and <code>requireFocus</code> is omitted, input goes to whatever window has focus. <code>requireFocus: true</code> refuses to submit unless that window is foreground before each submission. <code>injection.status</code> is <code>submitted</code>, <code>rejected</code> or <code>partial</code>; after a partial batch Vestigo tries to release keys and buttons it still holds, and <code>stopReason</code> reports any release Windows did not accept. The result also has <code>injection.timing</code> gives host-side UTC and QueryPerformanceCounter times. Pass the <code>captureId</code> from <code>inspect_screen</code> with an <code>elementId</code>, or <code>x</code> and <code>y</code> in that image. <code>observe: true</code> waits, then returns a fresh <code>inspect_screen</code> result in the same call. The Input module needs Desktop, and input stays off until <code>Input:AllowInput</code> is true.</p>
    <p>Input cannot reach the secure desktop (UAC prompts, the lock screen, Ctrl+Alt+Del). Elevated windows need <code>elevated: true</code>. That is administrator-equivalent while an elevated window is open, and Windows can still drop the input silently.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill gated">Default switch gated</span></p>
    <h2 id="audio">Audio</h2>
    <p>List Core Audio playback and recording endpoints, volume, mute, a short peak sample, and the sessions using each device. Switching the default device stays off until <code>Audio:AllowSetDefault</code> is true.</p>
    <p>The service context does not see user audio sessions. Per-app overrides are not shown or changed.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="environment-variables">Environment variables</h2>
    <p>Read and set machine, console-user, and process variables. Machine and user values come from the registry and are returned unexpanded. User scope needs someone logged on at the console.</p>
    <p>Names in <code>Environment:ProtectedNames</code> cannot be set or unset. Values are not written to the Vestigo log.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span> <span class="pill gated">BCD writes gated</span> <span class="pill gated">UAC writes gated</span> <span class="pill gated">Reboot gated</span> <span class="pill gated">AutoLogon gated</span> <span class="pill gated">Interactive logon gated</span></p>
    <h2 id="system-and-boot-security">System and boot security</h2>
    <p><code>get_system_info</code> reports Windows edition, display version, bitness, and UAC state. <code>get_boot_state</code> reports uptime, an approximate boot time, whether Fast Startup is configured, safe mode, and a pending file-rename count. That configuration does not prove the previous boot was hybrid, and the count does not include paths. <code>get_boot_security</code> reports UEFI, Secure Boot, test-signing, and WHQL developer test mode. <code>get_uac</code> reports the slider level and EnableLUA. <code>list_logon_sessions</code> shows who is logged on and which session interactive tools would use. Client names and addresses stay off unless requested, and they are not written to the log. When an interactive tool finds no console user, the error includes <code>reason</code>: <code>nobody_logged_on</code>, <code>only_disconnected_sessions</code>, <code>session_0_only</code>, or <code>console_session_has_no_token</code>.</p>
    <p><code>set_test_signing</code> and <code>set_whql_developer_test_mode</code> stay off until <code>System:AllowBootConfigurationChanges</code> is true. <code>set_uac</code> stays off until <code>System:AllowUacChanges</code> is true. Test-signing is refused while Secure Boot is on. Those tools do not reboot. <code>reboot_machine</code> and <code>cancel_reboot</code> stay off until <code>System:AllowReboot</code> is true. Immediate, scheduled, and forced restarts use <code>InitiateShutdown</code> on this machine only.</p>
    <p><code>request_autologon_enable</code> and <code>disable_autologon</code> stay off until <code>System:AllowAutoLogonChanges</code> is true. The Windows password is collected through a one-time browser consent URL and stored as an LSA secret. <code>request_interactive_logon</code>, <code>lock_workstation</code>, and <code>request_unlock_workstation</code> stay off until <code>System:AllowInteractiveLogon</code> is true. <code>request_interactive_logon</code> and <code>request_unlock_workstation</code> also need the MSI Interactive logon feature to have registered the Credential Provider (the DLL is staged by the server feature); <code>lock_workstation</code> does not. <code>get_autologon_state</code>, <code>get_interactive_logon_status</code>, <code>get_logon_request</code> and <code>cancel_logon_request</code> report state and cancel requests. Consent URLs must be opened in a user-facing desktop browser. Lock runs in the console session. Unlock auto-fills the locked console user. Sign-in and unlock send the password only to LogonUI over a SYSTEM-only named pipe. MCP tools never receive the password.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="power">Power</h2>
    <p><code>get_power_state</code> reports AC status, battery presence, percent, and charging separately, the active scheme, approximate last sleep and wake times, and platform capabilities. <code>get_sleep_configuration</code> reports AC and DC lid, timeout, wake-timer, and hybrid-sleep settings.</p>
    <p><code>get_last_wake_source</code> reports the newest Power-Troubleshooter resume event. The wake-source type stays a number. A missing policy value is null, not <code>doNothing</code>. A machine with no battery leaves the battery fields null. There is no scheme write and no list of power-request owners.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span></p>
    <h2 id="debug-output">Debug output</h2>
    <p>Capture Win32 <code>OutputDebugString</code> through bundled DebugViewConsole. Start a filtered capture, then follow it with long-polling <code>read_debug_output</code>.</p>
    <p>Windows allows only one <code>DBWIN_BUFFER</code> reader. A debugger-attached process sends output to the debugger instead. Kernel <code>DbgPrint</code> is not captured.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill gated">Online revocation gated</span></p>
    <h2 id="diagnostics">Diagnostics</h2>
    <p><code>inspect_binary</code> reads architecture, characteristics, version, and the CodeView PDB file name. <code>verify_file_signature</code> checks an embedded or catalog Authenticode signature. <code>list_process_modules</code> lists modules loaded in a process and returns root aliases only. <code>get_device_install_history</code> reads the fixed SetupAPI dev logs. <code>explain_device_problem</code> states the documented CM_PROB meaning and cites observed evidence. <code>explain_driver_load_failure</code> adds the service image signature, matching Code Integrity events, the HVCI scenario value, and Windows lockdown mode. Hypotheses cite that evidence and do not assert a cause.</p>
    <p>A valid signature is not permission to load a kernel driver. <code>get_driver_verifier_state</code> reads the current query and the saved settings. It does not enable verifier. Online revocation stays off until <code>Diagnostics:AllowOnlineRevocation</code> is true. Absolute module paths are never returned. Install history does not rank drivers. Graphics, network, media, crash, and firewall and verifier tools below are part of this same module.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Diagnostics opt-in</span> <span class="pill gated">Capture probes gated</span></p>
    <h2 id="graphics">Graphics</h2>
    <p><code>list_graphics_adapters</code> lists DXGI adapters and the outputs attached to them, including software and remote adapters. <code>probe_capture_support</code> observes whether frames arrive for the primary display or a GDI device name.</p>
    <p>Capture probes stay off until <code>Diagnostics:AllowCaptureProbes</code> is true and never return pixels. Windows Graphics Capture is unsupported. A console user must be logged on.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Diagnostics opt-in</span> <span class="pill gated">Network probes gated</span></p>
    <h2 id="network-checks">Network checks</h2>
    <p><code>list_process_connections</code> lists the TCP endpoints and UDP bindings owned by one process. <code>list_network_connections</code> does the same for the whole machine and always returns a TCP state histogram. Remote addresses stay omitted unless you ask for them. <code>inspect_tcp_connection_stats</code> reads TCP EStats for a selected connection or a process. <code>get_network_configuration</code> reads routes, neighbors, DNS, and proxy URLs. <code>test_endpoint</code> resolves a host, opens TCP, completes a TLS handshake, or sends one UDP datagram from Vestigo's own network context. <code>probe_network_latency</code> and <code>probe_network_path</code> send ICMP or TCP samples, including an optional Path MTU search.</p>
    <p>Active probes stay off until <code>Diagnostics:AllowNetworkProbes</code> is true and the host, or host and port, is listed in <code>Diagnostics:AllowedProbeDestinations</code>. A sent datagram does not prove the peer is reachable. <code>stun: true</code> waits for one STUN binding response and does not treat silence as a firewall block. QUIC is not supported. They do not capture packets. Online TLS revocation uses the same revocation gate as signature checks.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Diagnostics opt-in</span> <span class="pill gated">Playback gated</span></p>
    <h2 id="media-checks">Media checks</h2>
    <p><code>list_video_encoders</code> enumerates Media Foundation video encoders and does not activate them. <code>list_camera_formats</code> lists cameras and, for one device, the formats it advertises. <code>probe_audio_format</code> checks a shared-mode PCM format on an endpoint.</p>
    <p>A format check does not emit sound. A synthetic tone plays only when <code>Diagnostics:AllowAudioPlayback</code> is true. Camera listing does not read samples. Encoder enumeration is not proof that a frame can be encoded.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Diagnostics opt-in</span> <span class="pill gated">Process dumps gated</span> <span class="pill gated">Kernel dump staging gated</span> <span class="pill gated">Evidence bundles gated</span></p>
    <h2 id="crash-reports-and-dumps">Crash reports and dumps</h2>
    <p><code>list_crash_reports</code> reads Windows Error Reporting metadata from the machine and user stores: application, event type, and signature values. A dump beside a report is a file name and length only.</p>
    <p><code>list_kernel_dumps</code> lists <code>MEMORY.DMP</code>, the dedicated dump file, and minidumps. It returns file names, lengths, and a small header prefix. Bugcheck fields and dump bytes are not returned.</p>
    <p><code>capture_process_dump</code> stays off until <code>Diagnostics:AllowProcessDumps</code> is true. It writes a minidump into a write root, refuses protected processes and processes on the fixed refusal list, and does not upload the file or create a download ticket. A full dump can contain process memory.</p>
    <p><code>stage_kernel_dump</code> stays off until <code>Diagnostics:AllowKernelDumpStaging</code> is true. It copies the dump selected by <code>list_kernel_dumps</code> into a write root. The result contains the length, SHA-256, and a one-time download ticket when the root also has Read access. Dump bytes are not in the tool result.</p>
    <p><code>collect_diagnostic_bundle</code> stays off until <code>Diagnostics:AllowEvidenceBundles</code> is true. It writes a zip of only the collectors you select. Text is redacted. Screenshots stay PNG bytes and also need <code>Desktop:AllowScreenshots</code>. When the bundle finishes during <code>wait</code> and the root also has Read access, the result contains the length, SHA-256, item counts, and a download URL. <code>wait</code> of 0 or a timed-out wait omits that URL. With no API token, the URL has no ticket query parameter.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Diagnostics opt-in</span> <span class="pill gated">Firewall inventory gated</span> <span class="pill gated">Driver Verifier gated</span></p>
    <h2 id="firewall-and-driver-verifier">Firewall and Driver Verifier</h2>
    <p><code>get_firewall_profiles</code> and <code>list_firewall_rules</code> stay off until <code>Diagnostics:AllowFirewallInventory</code> is true. They return stored profile flags and raw rule expressions, including application paths. Optional rule filters are applied before the cap. A stored action is not a verdict that traffic was blocked, and a probe timeout is not reported as a firewall block. The tools do not change policy.</p>
    <p><code>set_driver_verifier</code> stays off until <code>Diagnostics:AllowDriverVerifier</code> is true. It saves standard flags for named drivers and does not reboot itself. <code>reset_driver_verifier</code> stays available. Use <code>reboot_machine</code> when <code>System:AllowReboot</code> is true.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="event-logs">Event logs</h2>
    <p>List channels and query a live log or an <code>.evtx</code> file under a read root. Filter by provider, level, event id, time range, or a raw XPath. Results are newest first and capped.</p>
    <p>The Security channel follows Windows ACLs for the service account. Rendered messages are null when the publisher is not installed.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span> <span class="pill">Read-only</span> <span class="pill">Needs Jobs</span></p>
    <h2 id="windows-update-and-servicing">Windows Update and servicing</h2>
    <p><code>get_reboot_pending</code> combines registry and WUA signals as pending, not pending, or unknown. <code>list_pending_file_operations</code> reads both Session Manager rename/delete queues, preserving raw paths and malformed-pair warnings without opening or changing queued files.</p>
    <p><code>list_windows_updates</code> starts an offline WUA inventory job. <code>get_update_history</code> returns bounded history with HRESULTs, and <code>get_windows_update_status</code> snapshots WUA and relevant service states. A stopped trigger-start service is not automatically a blocker.</p>
    <p><code>get_servicing_status</code> reports CBS and pending-file metadata without an integrity scan. <code>list_servicing_packages</code> starts a DISM package inventory job, normally requiring elevation.</p>
    <p><code>get_update_failure_details</code> collects bounded history, events and log evidence. <code>get_servicing_logs</code> tails fixed CBS/DISM logs through Read roots. <code>get_update_storage_status</code> reports Windows-volume space and fixed-file metadata. <code>get_file_lockers</code> uses Restart Manager for one file in a Read root without stopping processes.</p>
    <p>This is separate from Vestigo self-updates. No Windows update install, repair, online scan, cache reset, queue edit or reboot is exposed. Evidence is bounded and does not establish causation. Native timeout or cancellation stops waiting; the concurrency slot remains held until Windows returns.</p>
    <p><a href="https://github.com/nefarius/Vestigo/blob/master/docs/windows-servicing.md">Full tool contracts and limitations</a></p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span></p>
    <h2 id="jobs">Jobs</h2>
    <p>Long work (process launch, silent uninstall, file fetch, remote-debugger install, process dumps, Windows update inventory and servicing-package inventory) returns a job id. <code>wait_job</code>, <code>read_job_output</code>, and <code>cancel_job</code> wait for, page the output of, or cancel a job. Process jobs can stop their process tree; native servicing calls are not forcibly terminated. <code>wait_for_condition</code> polls until a process, service, root-confined path, window, loopback port, or job reaches the state you name. A non-loopback port uses the Diagnostics network-probe gate.</p>
    <p>Finished jobs are kept for a bounded retention period, then discarded.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill on">On by default</span> <span class="pill gated">Install gated</span></p>
    <h2 id="vestigo-self-updates">Vestigo self-updates</h2>
    <p><code>check_for_updates</code> fetches the signed Buildbot feed, verifies the minisign sidecar, and compares it to the installed version. The check is available whenever the Updates module is on. The release summary links to the GitHub release notes for the tag; that link is informational, and MSI downloads stay on Buildbot.</p>
    <p><code>start_self_update</code> stays off until <code>Updates:AllowSelfUpdate</code> is true and the Automatic updates feature is installed. It launches the packaged Vicius updater silently; the MSI restarts the service.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Opt-in</span></p>
    <h2 id="remote-debugger">Remote debugger</h2>
    <p>Install Visual Studio Remote Debugging Tools for 2022 or 2026, prepare the firewall, start <code>msvsmon.exe</code>, and stop it. Status reports every discovered monitor and whether Vestigo started it.</p>
    <p>The module needs Processes and Jobs. A running monitor lets a remote debugger execute code on the machine; treat the token as administrator-equivalent.</p>
  </article>
  <article class="card">
    <p class="pills"><span class="pill optin">Performance opt-in</span> <span class="pill gated">Kernel ETW gated</span> <span class="pill gated">WPR ETL gated</span> <span class="pill gated">Storage probes gated</span> <span class="pill gated">Packet-drop gated</span></p>
    <h2 id="performance">Performance</h2>
    <p>Sample English PDH counters, storage topology, filesystem minifilters, network adapters and NDIS/WFP filters, VM environment, scheduler jitter, process I/O and EcoQoS, wait chains, and memory pressure. Needs Jobs. Use this when CPU, RAM, and disk utilization look normal while I/O or UI still stalls.</p>
    <p><code>capture_kernel_latency_summary</code> stays off until <code>Performance:AllowKernelTrace</code> is true. It runs in an isolated worker and returns structured DiskIO, FileIO, DPC/ISR, scheduler, hard-fault, and per-process network summaries, not raw events. <code>record_wpr_trace</code> stays off until <code>Performance:AllowRawEtlCapture</code> is true and writes an allow-listed <code>wpr.exe</code> <code>.etl</code> into a Write root. <code>probe_storage_latency</code> stays off until <code>Performance:AllowStorageProbes</code> is true and writes a temporary file in a Write root. <code>capture_packet_drops</code> stays off until <code>Performance:AllowPacketDropCapture</code> is true and runs allow-listed drop-only <code>pktmon.exe</code>. Packet payloads are never returned.</p>
  </article>
</div>

## External .NET plugins

Optional independently published plugins extend the existing MCP endpoint and add authenticated HTTP routes. Each plugin can supply multiple modules, services and private managed/native dependencies. External modules default off; the public MSI includes no proprietary extensions. See the [plugin guide](https://github.com/nefarius/Vestigo/blob/master/docs/plugins.md).

API 1.1 providers can contribute dynamic tool catalogs to the same MCP endpoint, preserving schemas and rich results. Namespaces are validated against built-in and other provider tools. Explicit authenticated application session identities support provider-owned isolation without changing the stateless transport. No browser automation backend is bundled.
