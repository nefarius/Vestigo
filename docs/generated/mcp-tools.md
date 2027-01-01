# MCP tools

Generated from `McpServerTool` attributes. Do not edit by hand.

## `activate_desktop_session`

Makes a managed test desktop the input desktop. This is explicit: no other tool switches desktops. The previous input desktop was recorded at creation and can be restored. Refuses while the lock screen or UAC secure desktop is active. Requires Vestigo:Desktop:AllowDesktopSessions.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Managed desktop session id. |

## `add_class_filter`

Adds an existing driver service to a device class's upper or lower filter list.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `classGuid` | `string` | yes |  | Device class GUID. |
| `serviceName` | `string` | yes |  | Filter driver service name. |
| `position` | `string` | yes |  | upper or lower. |

## `analyze_etl_performance`

Analyzes an existing .etl file inside a root with Read access using TraceEvent and returns the same structured kernel latency summary as capture_kernel_latency_summary. The file must be no larger than MaxRawEtlBytes.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Path of a .etl file in a root with Read access. |
| `groups` | `string[]` | no | `null` | Focus groups: disk_io, file_io, dpc_isr, scheduler, hard_faults, network. Empty selects all. |

## `attach_etw_session`

Attaches read-only to an existing realtime ETW session (not Vestigo-owned) allowed by Vestigo:AttachableSessions and decodes its events live. Read with read_capture; stop_capture only detaches and never stops the session. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `sessionName` | `string` | yes |  | Exact name of a running ETW session, as listed by list_etw_sessions. |
| `symbolPaths` | `string[]` | no | `null` | Optional PDB and TMF paths inside an allowed input root used to decode WPP messages. |
| `binaryPaths` | `string[]` | no | `null` | Installed .sys, .dll, or .exe paths; their matching PDBs are resolved and treated as symbolPaths. |
| `duration` | `string` | no | `null` | Maximum attach duration, for example 00:05:00. Capped by server configuration. |

## `cancel_job`

Requests cancellation of a running job. Process jobs kill their process tree.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `jobId` | `string` | yes |  | Job identifier. |

## `cancel_logon_request`

Cancels a pending AutoLogon, interactive-logon, or unlock consent request so the URL stops working.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `requestId` | `string` | yes |  | Request id from request_autologon_enable, request_interactive_logon, or request_unlock_workstation. |

## `cancel_reboot`

Aborts a pending reboot countdown started by reboot_machine or another InitiateShutdown caller. Requires Vestigo:System:AllowReboot. Fails with no_reboot_in_progress when nothing is pending. An immediate reboot that has already started cannot be cancelled. Local machine only.

No parameters.

## `cancel_wpr_trace`

Cancels an active Vestigo-owned WPR recording without keeping a usable .etl file.

No parameters.

## `capture_kernel_latency_summary`

Runs a bounded kernel ETW capture in an isolated Vestigo-Perf-* worker and returns structured DiskIO, FileIO, DPC/ISR, scheduler, hard-fault, and per-process network summaries. Requires Vestigo:Performance:AllowKernelTrace. Does not return raw events.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `groups` | `string[]` | no | `null` | Focus groups: disk_io, file_io, dpc_isr, scheduler, hard_faults, network. Empty selects all. |
| `durationSeconds` | `int` | no | `10` | Capture window in seconds. |

## `capture_packet_drops`

Runs a bounded drop-only pktmon capture (metadata flags, no raw packets) and returns per-component and per-drop-reason counts. TotalDropped is the ETL drop-reason count when format succeeds, including zero when that capture has no drop-reason rows; component counters are a live snapshot immediately before stop. When format fails or the ETL is missing, TotalDropped falls back to that snapshot, Partial is true, and Error identifies the fallback. Requires Vestigo:Performance:AllowPacketDropCapture. durationSeconds is clamped to 1..MaxPacketDropDuration. A machine-global pktmon session is started; Vestigo stops orphan sessions it owns on startup. ETL metadata is parsed and deleted. Packet payloads are never returned or persisted.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `durationSeconds` | `int` | no | `5` | Capture window in seconds. |

## `capture_process_dump`

Writes a minidump of one process as a job. Requires Vestigo:Diagnostics:AllowProcessDumps. output is a new .dmp file in a root with Write access. expectedStartTime, from list_processes, is required and is checked again immediately before the write. dumpType mini writes a small snapshot. dumpType full writes process memory and can contain credentials that were in the process. The dump runs as the Vestigo service. Protected processes and a fixed refusal list are rejected. The output volume must keep Vestigo:Diagnostics:MinDumpFreeBytes free after reserving Vestigo:Diagnostics:MaxDumpBytes. A dump over that cap is deleted. Vestigo does not upload the file and does not create a download ticket. wait > 0 waits that many seconds. The job output is a status line, never dump bytes.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int` | yes |  | Process id. |
| `output` | `string` | yes |  | New .dmp path in a root with Write access. |
| `expectedStartTime` | `DateTimeOffset` | yes |  | Start time from list_processes. A different process fails with process_identity_mismatch. |
| `dumpType` | `string` | no | `mini` | mini or full. full includes process memory. |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns the job immediately. |

## `check_for_updates`

Fetches the signed Buildbot updates.json, verifies updates.json.minisig with the Nefarius minisign public key, and compares the newest release to the installed Vestigo version (HKLM Version when the updater feature is installed, otherwise the entry assembly). Also reports whether the packaged updater is present, whether self-update is allowed, and the last start_self_update attempt.

No parameters.

## `close_app`

Politely closes applications by posting WM_CLOSE to their top-level windows. Select by pid, processName and/or titleRegex (filters combine: pid or name, narrowed by title). Waits gracefulTimeoutSeconds, then returns per-process outcomes exited, stillRunning, and unknown, with windowsPosted, postError, verificationError, and pidReused. stillRunning lists only processes confirmed still alive. It never kills them. context 'interactive' (default) acts on the console user's desktop.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int?` | no | `null` | Process id. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. |
| `titleRegex` | `string` | no | `null` | .NET regular expression matched against window titles (case-insensitive). |
| `gracefulTimeoutSeconds` | `int` | no | `10` | Seconds to wait for exit after WM_CLOSE, 0 to 600. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token so elevated windows can be closed. |

## `close_desktop_session`

Restores the recorded input desktop when this session switched it, applies the cleanup policy, and releases the desktop handle this service holds. terminate-owned cancels owned jobs and then kills any of those processes still running. fail-if-running returns processes_still_running and changes nothing while one is alive. Closing the handle does not stop an unowned process and does not destroy a desktop Windows still considers in use; desktopRetained reports that. Requires Vestigo:Desktop:AllowDesktopSessions.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Managed desktop session id. |
| `cleanupPolicy` | `string` | no | `null` | Omit to use the policy from create_desktop_session. terminate-owned or fail-if-running. |

## `collect_diagnostic_bundle`

Writes a zip of selected diagnostic evidence into a root with Write access. Requires Vestigo:Diagnostics:AllowEvidenceBundles. Nothing is collected unless that collector is requested, and at least one collector is required. outputPath must be a .zip file. An existing file is kept unless overwrite is true. The output volume must have Vestigo:Diagnostics:MinBundleFreeBytes free. Uncompressed bytes, including the manifest, stop at Vestigo:Diagnostics:MaxBundleBytes. Text is redacted by default. PNG screenshots and other binary entries are stored unchanged. Files, Software, Services, Processes, EventLog, Desktop, and System collectors are skipped when that module or gate is off. download is returned only when the bundle finishes within wait. It is omitted when wait is 0 or the wait times out, and a later finish does not add a link to that result. When the output root also has Read access, that download URL is included. When no API tokens are configured, the URL has no ticket query parameter. wait is seconds from 0 to 300.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `outputPath` | `string` | yes |  | New or replaced .zip path in a root with Write access. |
| `includeSystemInfo` | `bool` | no | `false` | Include host identity and capabilities when the System module is enabled. Tokens and secrets are not copied. Default false. |
| `includeSoftware` | `bool` | no | `false` | Include installed software when the Software module is enabled. Default false. |
| `includeServices` | `bool` | no | `false` | Include services when the Services module is enabled. Default false. |
| `includeProcesses` | `bool` | no | `false` | Include processes when the Processes module is enabled. Default false. |
| `jobIds` | `string[]` | no | `null` | Job ids to export, at most 20. Each contributes jobs/<id>/info.json and output.txt. |
| `files` | `string[]` | no | `null` | Files inside a root with Read access, at most 50, when the Files module is enabled. Each file is capped by maxFileBytes. |
| `eventLogs` | `DiagnosticEventLogSpec[]` | no | `null` | Event channels, at most 10. Each needs the EventLog module. |
| `includeScreenshot` | `bool` | no | `false` | Include a PNG screenshot. Requires the Desktop module and Vestigo:Desktop:AllowScreenshots. Default false. |
| `display` | `string` | no | `null` | GDI display name or primary, used only when includeScreenshot is true. |
| `windowHandle` | `string` | no | `null` | Window handle from list_windows, used only when includeScreenshot is true. |
| `redact` | `bool` | no | `true` | Redact text entries. Default true. Binary entries are never redacted. |
| `redactPatterns` | `string[]` | no | `null` | Extra case-sensitive literals to redact, at most 32, each at most 256 characters. |
| `includeHashes` | `bool` | no | `true` | Record SHA-256 for each archived entry. Default true. The zip hash is always returned. |
| `maxFileBytes` | `int` | no | `4194304` | Maximum bytes read from one requested file. Default 4194304. |
| `overwrite` | `bool` | no | `false` | Replace an existing zip. Default false. |
| `wait` | `int` | no | `60` | Seconds to wait (0 to 300) before returning. 0 returns the job immediately. Default 60. |

## `convert_etl`

Decodes ETL files to a JSON or NDJSON file inside an allowed output root and returns a summary, plus a download link when the output also lies in a Files root with Read access. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `etlPaths` | `string[]` | yes |  | ETL paths inside an allowed input root. |
| `outputPath` | `string` | yes |  | Output .json or .ndjson path inside an allowed output root. |
| `format` | `string` | no | `ndjson` | json or ndjson. |
| `symbolPaths` | `string[]` | no | `null` | Optional explicit PDB and TMF paths. |
| `resolveSymbols` | `bool` | no | `false` | Resolve PDB references through the configured symbol cache and server. |
| `overwrite` | `bool` | no | `false` | Replace an existing output file. |

## `copy_path`

Copies a file or directory tree. Source needs Read access, destination needs Write access. Links inside directory trees are skipped.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `source` | `string` | yes |  | Source path. |
| `destination` | `string` | yes |  | Destination path (the new name, not the parent directory). |
| `overwrite` | `bool` | no | `false` | Replace existing destination files. |

## `create_config_snapshot`

Copies files inside a root with Read and Write access, and optionally registry values, into a named snapshot. File bytes are copied exactly, including BOM and line endings. A missing file or registry value is stored as absent so a later restore can delete it. Registry capture requires the Registry module, Vestigo:Registry:AllowSnapshotRestore, and a WriteAllowedPrefixes entry; denied prefixes and registry symbolic links are refused. ttlMinutes overrides the 24-hour default and cannot exceed ConfigSnapshots:MaxTtl. overwrite replaces a snapshot of the same name. File symlinks, junctions, directories, and alternate data streams are refused. At least one file or registry value is required.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Snapshot name: 1-64 characters, starting with a letter or digit, then letters, digits, '.', '_' or '-'. |
| `files` | `string[]` | no | `null` | Files to capture, as root:relative\path or an absolute path inside a root with Read and Write access. Omit for a registry-only snapshot; supply both files and registryValues for a mixed snapshot. |
| `ttlMinutes` | `int?` | no | `null` | Lifetime in minutes. Omit to use ConfigSnapshots:DefaultTtl. |
| `overwrite` | `bool` | no | `false` | Replace an existing snapshot of the same name. |
| `registryValues` | `RegistrySnapshotTarget[]` | no | `null` | Registry values to capture. View is 64 or 32. ValueName is empty for the key default. Each path must pass AllowSnapshotRestore and WriteAllowedPrefixes. |

## `create_desktop_session`

Creates a named test desktop on the console user's window station and returns its session id. The desktop name is assigned by Vestigo and always starts with Vestigo-. The call records the current input desktop and does not switch to the new one. Secure desktops, including the lock screen and UAC, are refused. cleanupPolicy terminate-owned (default) is used for lease expiry, cancellation, service stop, and startup recovery. fail-if-running makes an explicit close leave the session open while a process it launched is still running. Requires Vestigo:Desktop:AllowDesktopSessions.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `cleanupPolicy` | `string` | no | `terminate-owned` | terminate-owned (default) or fail-if-running. Automatic cleanup always uses terminate-owned. |

## `create_device_node`

Creates a ROOT-enumerated device node with a hardware ID and device class. Install a driver on it afterwards with install_driver.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `className` | `string` | yes |  | Device class name, for example System. |
| `classGuid` | `string` | yes |  | Device class GUID. |
| `hardwareId` | `string` | yes |  | Hardware ID of the new node, for example Root\MyDriver. |
| `noDuplicates` | `bool` | no | `false` | Do nothing when a node with this hardware ID already exists. |

## `create_driver_service`

Creates a kernel driver service through nefcon. The .sys binary must be an existing file inside a configured root that allows Execute. The service starts on demand; use start_service afterwards.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `serviceName` | `string` | yes |  | New service name. |
| `binaryPath` | `string` | yes |  | Driver .sys path: root:relative\path or an absolute path inside a root that allows Execute. |
| `displayName` | `string` | no | `null` | Display name. Defaults to the service name. |

## `create_virtual_display`

Would create a temporary virtual display, arrange it, and restore the original topology on close. This build has no released backend, so the call returns virtual_display_backend_unavailable and does not change the topology. It does not write a vendor registry policy and does not install a driver.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `width` | `int` | no | `1920` | Width in physical pixels. |
| `height` | `int` | no | `1080` | Height in physical pixels. |
| `refreshNumerator` | `uint` | no | `60` | Refresh numerator. Default 60. |
| `refreshDenominator` | `uint` | no | `1` | Refresh denominator. Default 1. |
| `x` | `int` | no | `0` | Desktop position X. |
| `y` | `int` | no | `0` | Desktop position Y. |
| `primary` | `bool` | no | `false` | Rejected with invalid_request. The display-layout request cannot select a primary yet. |

## `delete_config_snapshot`

Deletes one named snapshot and the file bytes it stored.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Snapshot name returned by create_config_snapshot or list_config_snapshots. |

## `delete_file_on_reboot`

Schedules a file for deletion at the next reboot (MoveFileEx delay-until-reboot). Needs Write access and administrator rights.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path inside a root with Write access. |

## `delete_path`

Deletes a file or directory inside a root with Write access. Refuses to delete a root or a directory containing a root. Non-empty directories need recursive=true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Path to delete. |
| `recursive` | `bool` | no | `false` | Delete directory contents too. |

## `delete_scheduled_task`

Permanently deletes a task definition. Requires Vestigo:ScheduledTasks:AllowChanges; tasks under Vestigo:ScheduledTasks:ProtectedPaths are refused. Returns the deleted task's last known state.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |

## `delete_service`

Deletes a kernel driver service through nefcon. Win32 services are refused. Stop the driver first.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Driver service name (not a path). |

## `diff_config_snapshot`

Compares every snapshot entry with the live file or registry value. File status is unchanged, modified, created, deleted, or metadata_changed. Registry status is unchanged, modified, created, deleted, or type_changed. A short text summary is added for a UTF-8 or UTF-16 file of at most 64 KiB whose bytes changed. File contents, registry values, and security descriptors are not logged.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Snapshot name. |

## `disable_autologon`

Turns AutoAdminLogon off, deletes the LSA DefaultPassword secret, and removes any legacy plaintext Winlogon DefaultPassword value. Requires Vestigo:System:AllowAutoLogonChanges. clearDefaultUser also removes DefaultUserName and DefaultDomainName.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `clearDefaultUser` | `bool` | no | `false` | Also clear DefaultUserName and DefaultDomainName. |

## `disable_device`

Disables a device by instance ID.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID. |

## `disable_scheduled_task`

Disables a task so its triggers no longer fire. Requires Vestigo:ScheduledTasks:AllowChanges; tasks under Vestigo:ScheduledTasks:ProtectedPaths are refused.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |

## `enable_device`

Enables a device by instance ID.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID. |

## `enable_scheduled_task`

Enables a task. Requires Vestigo:ScheduledTasks:AllowChanges.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |

## `explain_device_problem`

Explains the CM_PROB code of one device from observed evidence: device node, class filters, service state, boot security for code 52, Kernel-PnP configuration events, and the latest SetupAPI install sections. observed lists facts. explanation is the documented meaning of a covered code. hypotheses are labeled and cite that evidence. An uncovered code returns insufficientEvidence instead of a guess. This does not rank drivers.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID. |

## `explain_driver_load_failure`

Explains a possible driver load failure from observed evidence: the device problem code when instanceId is set, the named service state, the service image signature (cache-only, no signer), boot security, Code Integrity operational events whose message or file name matches the image file, the DeviceGuard HypervisorEnforcedCodeIntegrity Enabled value, and WldpQueryWindowsLockdownMode. hvciEnabled is null when the value is missing or neither 0 nor 1. windowsLockdownMode is the S-mode lockdown value, not a WDAC policy inventory. hypotheses cite that evidence and do not assert a cause. insufficientEvidence is true when no load-failure signal was observed. Pass instanceId, serviceName, or both. This does not rank drivers.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | no | `null` | Device instance ID. Optional when serviceName is set. |
| `serviceName` | `string` | no | `null` | Service or driver name, without a path. Optional when instanceId names a device service. |

## `extract_trace_archive`

Extracts .pdb, .tmf, and .etl entries from a zip inside an allowed input root into a directory inside the allowed output roots (the built-in traces folder when defaults are in use). Other entries are skipped. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `archivePath` | `string` | yes |  | Zip path inside an allowed input root. |
| `destination` | `string` | yes |  | Destination directory inside the allowed output roots. |
| `overwrite` | `bool` | no | `false` | Replace existing extracted files. |

## `fetch_file`

Imports an HTTP(S) URL or UNC file onto this host, into a root with Write access, as a background job. This does not export a screenshot or other file to the MCP client; use get_download_url or a tool-issued download or share link for that. Poll with wait_job and read_job_output; the output ends with the stored file's path, size and SHA-256.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `source` | `string` | yes |  | http:// or https:// URL, or a UNC path such as \\server\share\file.sys. |
| `destination` | `string` | yes |  | Destination file as root:relative\path. |
| `expectedSha256` | `string` | no | `null` | Expected SHA-256 (hex). The file is discarded on mismatch. |
| `overwrite` | `bool` | no | `false` | Replace an existing destination file. |

## `find_devices`

Lists device nodes, filtered by name substring, hardware ID, and device class. Returns instance ID, description, class, hardware IDs, service, driver INF, and whether the device is present. All filters are optional and combined with AND.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the device description. |
| `hardwareId` | `string` | no | `null` | Case-insensitive hardware ID; exact match unless it ends with '*' (prefix match). |
| `deviceClass` | `string` | no | `null` | Device class name (for example USB) or class GUID. |
| `presentOnly` | `bool` | no | `true` | Only currently present devices. False also lists phantom devices. |
| `limit` | `int` | no | `100` | Maximum devices to return. Clamped to 1-500. |

## `find_devices_by_hardware_id`

Finds devices in a device class whose hardware IDs match, and returns their instance IDs.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `classGuid` | `string` | yes |  | Device class GUID to search in. |
| `hardwareId` | `string` | yes |  | Hardware ID to match. |
| `presentOnly` | `bool` | no | `true` | Only currently present devices. |
| `allowPartial` | `bool` | no | `false` | Match substrings instead of the exact ID. |

## `find_devices_by_interface`

Finds devices that expose a device interface GUID and returns their instance IDs and device paths.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `interfaceGuid` | `string` | yes |  | Device interface GUID. |
| `presentOnly` | `bool` | no | `true` | Only currently present devices. False also returns phantom devices. |

## `find_on_screen`

Finds things on the console user's screen. text matches UI Automation names and OCR text (case-insensitive substring) across every collected candidate, before the 150-element cap, so a full UI Automation list cannot hide an OCR match. matchesTruncated is true when the matches themselves exceed that cap. template matches an image with multi-scale OpenCV template matching, from a PNG or JPEG at root:relative\file.png (needs Read access) or from a crop of an earlier capture (templateCaptureId with templateX, templateY, templateWidth, templateHeight in that capture's image pixels). Give text, a template, or both. Returns matches with boxes in image pixels and an elementId on the new captureId, so send_input can click a match. Template matches carry a confidence from 0 to 1. Requires Vestigo:Desktop:AllowScreenshots. desktopSessionId follows the same active-desktop rules as inspect_screen and does not activate the desktop. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `text` | `string` | no | `null` | Text to find in element names or OCR text. |
| `template` | `string` | no | `null` | Template image as root:relative\file.png. |
| `templateCaptureId` | `string` | no | `null` | Earlier captureId to crop the template from. |
| `templateX` | `int?` | no | `null` | Crop left in the earlier capture's image pixels. |
| `templateY` | `int?` | no | `null` | Crop top. |
| `templateWidth` | `int?` | no | `null` | Crop width. |
| `templateHeight` | `int?` | no | `null` | Crop height. |
| `minConfidence` | `double` | no | `0.8` | Minimum template confidence 0.5 to 0.99. Default 0.8. |
| `target` | `string` | no | `desktop` | 'desktop' (default), 'display', 'window' or 'region'. |
| `display` | `string` | no | `null` | GDI device name such as \\.\DISPLAY2, or 'primary'. Required for target 'display'. |
| `windowHandle` | `string` | no | `null` | Hex window handle from list_windows (0x...). |
| `pid` | `int?` | no | `null` | Process id of the window to search. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. |
| `titleRegex` | `string` | no | `null` | .NET regular expression matched against window titles (case-insensitive). |
| `x` | `int?` | no | `null` | Region left, virtual-screen physical pixels. |
| `y` | `int?` | no | `null` | Region top, virtual-screen physical pixels. |
| `width` | `int?` | no | `null` | Region width in physical pixels. |
| `height` | `int?` | no | `null` | Region height in physical pixels. |
| `imageMode` | `string` | no | `annotated` | 'annotated' (default), 'raw' or 'none'. |
| `maxEdge` | `int` | no | `1280` | Longest edge of the returned image in pixels, 320 to 3840. Default 1280. |
| `elevated` | `bool` | no | `false` | Use the elevated token when capturing as the console user. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Desktop, display, and region searches need that session to be the input desktop. |

## `get_autologon_state`

Returns whether Windows AutoLogon is enabled, the default user and domain, AutoLogonCount, ForceAutoLogon, whether an LSA DefaultPassword secret is present, and whether a legacy plaintext Winlogon DefaultPassword value exists. The password is never returned.

No parameters.

## `get_boot_security`

Returns UEFI vs legacy BIOS, Secure Boot, BCD test-signing (configured, takes effect at next boot), the running kernel test-signing state, WHQL developer test mode, and rebootPending when the BCD value and the running state differ. Notes cover Secure Boot, a pending reboot, and that BCD changes apply only to the default boot entry.

No parameters.

## `get_boot_state`

Returns uptime in whole seconds, an approximate UTC boot time (now minus GetTickCount64; a clock change moves it), whether Fast Startup is configured (HiberbootEnabled; null when absent, and not proof the previous boot was hybrid), safe mode (normal, safe, or network), and the pending file-rename pair count. Paths are not returned. A failed probe is a null field. Does not reboot.

No parameters.

## `get_capture`

Returns status, counters, and the last error for one capture.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |

## `get_class_filters`

Returns the upper and lower filter driver service names registered for a device setup class GUID (read from the registry).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `classGuid` | `string` | yes |  | Device setup class GUID. |

## `get_debug_capture`

Returns status, counters, and the last error for one debug-output capture.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |

## `get_desktop_session`

Returns one managed desktop session by the id from create_desktop_session. A closed session is reconciled with the window station: desktopPresence is close-time-retained, cleanup-pending, confirmed-present, confirmed-absent, or enumeration-unknown. A later confirmed absence clears only the obsolete retention error.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Managed desktop session id. |

## `get_device`

Returns details of one device by instance ID: hardware and compatible IDs, class, service, present flag, problem code and devnode status (problemCode 0 means no problem), and installed driver key, description, provider, version, date and INF.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID, for example ROOT\SYSTEM\0001. |

## `get_device_install_history`

Reads %windir%\INF\setupapi.dev.log and rotated setupapi.dev.*.log files for sections whose header token equals instanceId (case-insensitive, whole token, not a substring or hardware ID). Returns title, start and end, exit status, original numeric codes, INF and driver-version lines, and the log file name. complete is false when a section is truncated. includeRaw adds the section text, capped per section; otherwise raw lines are omitted. The read stops at Vestigo:Diagnostics:MaxInstallHistoryBytes and prefers newer bytes, setting truncated when older text was skipped. This does not rank drivers.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID, matched exactly against the section-header token. |
| `since` | `string` | no | `null` | ISO 8601 timestamp. Sections that end before this time are omitted. |
| `limit` | `int` | no | `20` | Maximum sections to return, newest kept, oldest first. 1 to 200. |
| `includeRaw` | `bool` | no | `false` | Include the section text. Defaults to false. |

## `get_display_layout_transaction`

Returns the open display transaction, including restore differences and whether restoration was verified.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | no | `null` | Transaction id. Omit to return the open transaction. |

## `get_download_url`

Returns an HTTP GET URL, not the file bytes, for downloading an existing file from a root with Read access, with curl and Invoke-WebRequest examples. When API tokens are configured the URL carries a one-time ticket that expires and stops working after one successful download, so the API token never has to be shared. For a screenshot the user can open immediately, call take_screenshot with share:true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File as root:relative\path or an absolute path inside a root with Read access. |

## `get_driver_verifier_state`

Reads Driver Verifier with the fixed commands verifier /query and verifier /querysettings. running is the current query. configured is the saved settings, which can differ until a reboot. An active statistics dump stays text and is not turned into flags. Unknown settings lines are kept. This does not enable, change, or reset verifier.

No parameters.

## `get_environment_variable`

Reads one environment variable. Machine scope reads the Session Manager registry key and user scope reads the environment of the user logged on at the console; both return the unexpanded value and whether it is REG_EXPAND_SZ. Fails with user_not_available when nobody is logged on.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `scope` | `string` | yes |  | Scope: machine, user, or process. |
| `name` | `string` | yes |  | Variable name. |

## `get_file_lockers`

Best-effort Restart Manager query for one existing file in a Read root. Returns process identities/start times, application/service names and reboot-reason flags. Never shuts down/restarts processes. Not a complete kernel handle or minifilter inventory; an empty list does not prove a file can be replaced.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path in a configured Read root, absolute or root:relative. |
| `limit` | `int` | no | `100` | Maximum processes, clamped to WindowsServicing:MaxResults. |

## `get_firewall_profiles`

Reads Windows Firewall profile policy. Requires Vestigo:Diagnostics:AllowFirewallInventory. Returns the current profile bitmask, unknown bits outside domain, private, and public, the local policy modify state, and firewallEnabled, blockAllInboundTraffic, notification, unicast-response, and default inbound and outbound actions for the domain, private, and public profiles. Actions stay integers. A stored block or allow is not a verdict about a connection, and silence from a probe is not reported as a firewall block. This does not change policy.

No parameters.

## `get_host_capabilities`

Returns a compact host briefing: NetBIOS and DNS identity, OS build and architecture, Vestigo version, whether this process is a Windows service, process and session ids, whether API-token authentication is enabled, and TLS and remote tunnel modes. Also returns the service account user, SID, elevation, and integrity; console lock state and session counts; which execution contexts are available; enabled and disabled modules; loaded plugin ids, versions, and module names; opt-in action gates for enabled modules; volume-root mode; and named roots as name plus access. Does not return relay addresses, node IDs, API tokens, token counts, certificate passwords, symbol-server secrets, filesystem paths, plugin paths, or session client names and addresses.

No parameters.

## `get_installed_software`

Returns one entry by id (from list_installed_software) with the silent uninstall command Vestigo would run, or the reason none is available.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Entry id such as machine-x64:{KeyName}. |

## `get_interactive_logon_status`

Returns whether interactive logon is allowed, whether the Credential Provider DLL is installed and registered, whether LogonUI is connected, and the console lock state (locked, unlocked, logonScreen, or unknown). Passwords are never returned.

No parameters.

## `get_job`

Returns state, exit code, failure kind, and output size for one job.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `jobId` | `string` | yes |  | Job identifier. |

## `get_json_summary`

Returns the root type, SHA-256, and top-level shape of a UTF-8 JSON document under a root with Read access. Object properties include type and serialized size. Array elements are counted, not listed. Values are not written to the log.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path: root:relative\path or an absolute path inside a root. |
| `maxBytes` | `int?` | no | `null` | Optional byte cap, clamped down to Vestigo:Logs:MaxJsonBytes. The file is not read when it is larger. |

## `get_last_wake_source`

Returns the newest Microsoft-Windows-Power-Troubleshooter event 1 from the System log: WakeTime, SleepTime, the WakeSourceType number, WakeSourceText, and any wake-timer owner and context. eventFound is false when that event is absent, and the other fields are then null. WakeSourceType is not translated to a name. Text fields are capped at 512 characters. This does not list power-request owners. There is no write.

No parameters.

## `get_logon_request`

Returns the status of a request_autologon_enable, request_interactive_logon, or request_unlock_workstation consent request. waitSeconds 0 returns immediately; 1 through 30 waits for the human to finish the consent page. The password is never returned.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `requestId` | `string` | yes |  | Request id from request_autologon_enable, request_interactive_logon, or request_unlock_workstation. |
| `waitSeconds` | `int` | no | `0` | Seconds to wait for completion, 0 to 30. |

## `get_logon_session`

Returns one Windows logon session, including token elevation, local Administrators membership, and the logon id when the session token can be opened. Those token fields are null when the token cannot be read. Also returns lockState, hasUserToken, desktopAvailability, and capabilities. canElevate is false when the opened token is a default non-administrator token. includeClientAddresses adds the client name and address; otherwise those fields are null and are not written to the log.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `sessionId` | `int` | yes |  | WTS session id from list_logon_sessions. |
| `includeClientAddresses` | `bool` | no | `false` | Include client name and address. Default false. These values are not written to the log. |

## `get_memory_pressure`

Returns physical and available RAM, commit charge versus limit, pagefile usage, Memory Compression working set, VM balloon footprint when present, kernel paged/non-paged pool, and optional top kernel pool tags.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `includePoolTags` | `bool` | no | `false` | Include top kernel pool-tag consumers. |
| `poolTagLimit` | `int` | no | `16` | Maximum pool tags to return (1-64). |

## `get_network_configuration`

Returns the routing table, a bounded ARP/NDP neighbor table, DNS client servers, search suffixes, NRPT rules, and WinHTTP/IE proxy URLs, PAC, and bypass lists. Proxy credentials are never read. partial is true when a source was denied. truncated is true when a table exceeded the bound.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `maxRoutes` | `int` | no | `512` | Maximum route rows to return (1-4096). |
| `maxNeighbors` | `int` | no | `512` | Maximum neighbor rows to return (1-4096). |

## `get_network_stack_stats`

Returns 64-bit per-interface octet/packet/error/discard counters plus IPv4/IPv6 TCP, UDP, IP, and ICMP MIB statistics, a TCP state histogram, UDP binding count, and ephemeral-port pool utilization. This is a snapshot, not a capture.

No parameters.

## `get_network_topology`

Returns per-adapter interface index, link speed, duplex, media state, MTU, VLAN, MAC, IPv4/IPv6, gateways, DNS, DHCP, driver name/version, 64-bit octet/packet/discard/error counters, RSS/RSC/LSO/checksum offloads, selected advanced properties, and global TCP template tuning. TCP Timestamps is disabled, enabled, or allowed. partial is true when a StandardCimv2 query fails or advanced properties are truncated. Combines System.Net.NetworkInformation with ROOT\StandardCimv2. No packet payloads are captured.

No parameters.

## `get_power_state`

Returns AC line status (online, offline, or unknown), whether a battery is present, its percent, whether it is charging (separate from AC status), remaining seconds, the active scheme GUID and name, approximate UTC last sleep and wake times, and platform capabilities. A battery that is absent leaves the battery fields null. Charging can be true while AC status is offline. Last sleep and wake are UTC now minus the interrupt-time counters, so a clock change moves them. fastStartupSupported is a capability, not the HiberbootEnabled configuration from get_boot_state. A failed probe is a null field. There is no write.

No parameters.

## `get_reboot_pending`

Collects independent 64-bit registry and WUA reboot signals. Returns pending, notPending, or unknown; unreadable sources are never treated as clear. Installer and CBS session presence are advisory activity signals. Does not reboot or change the queue.

No parameters.

## `get_registry_metadata`

Returns the last write time, subkey count, and value count of an allow-listed registry key. It does not read values or security descriptors. A symbolic link is followed only when its target passes the allow and deny checks. path is the requested path. resolvedPath is set when a symbolic link was followed.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Key path: HKLM, HKU, or HKCU, then a subkey. |
| `view` | `string` | no | `registry64` | registry64 or registry32. Default registry64. |

## `get_remote_debugger_status`

Reports, for each Visual Studio version (2022, 2026) and architecture (x64, arm64, x86), whether msvsmon.exe is installed (path, file version, how it was found), plus running msvsmon processes with pid, session id, port (from the command line when readable) and whether that port is listening.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `version` | `string` | no | `null` | Optional filter: '2022' or '2026'. |
| `arch` | `string` | no | `null` | Optional filter: 'x64', 'arm64' or 'x86'. |

## `get_scheduled_task`

Returns one task with its principal, actions, triggers, key settings, and the full definition XML. Arguments and XML can contain secrets.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |

## `get_scheduled_task_history`

Returns recent events for one task from the Microsoft-Windows-TaskScheduler/Operational log, newest first. Fails with history_disabled when that channel is not enabled.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |
| `limit` | `int` | no | `50` | Maximum events to return, 1 to 1000. |

## `get_service`

Returns state, start type, binary path, type (including KERNEL_DRIVER), error control, dependencies, exit codes, and the process id while running.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Service name (not the display name). |

## `get_servicing_logs`

Returns bounded tails of the fixed CBS.log and DISM dism.log, using existing Read roots and text-tail decoding. Each source has its own error/truncation. Does not decompress rotated CBS archives or convert Windows Update ETLs. Raw logs may contain sensitive machine/user data. Optional literal filtering applies only within the tail window, not the whole file.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `contains` | `string` | no | `null` | Literal case-insensitive text, KB, update id or HRESULT; at most 128 characters. |

## `get_servicing_status`

Fast CBS registry snapshot plus pending.xml/reboot.xml metadata. No XML content is parsed and no DISM/SFC health scan or repair is invoked. Missing pending files do not establish component-store health.

No parameters.

## `get_sleep_configuration`

Returns the active scheme's AC and DC lid-close action (doNothing, sleep, hibernate, shutdown, or unknown), standby, hibernate, and monitor timeouts in seconds (0 means never), wake-timer enablement, and hybrid sleep. A value Windows did not return is null, not doNothing and not zero. There is no write.

No parameters.

## `get_storage_topology`

Returns physical disks, bus type, logical versus physical sector size (512e vs 4K native), partition style, health, and reliability counters from ROOT\Microsoft\Windows\Storage, plus CIMV2 adapter/driver names.

No parameters.

## `get_system_info`

Returns the host Windows name, edition, display version (for example 24H2), version string, major/minor/build/UBR, whether it is Windows 11 or Server, whether the install was in-place upgraded, OS and processor bitness, ARM64, UAC disabled, and the machine name. Also returns the physical NetBIOS name, DNS host name, DNS domain (null when no primary DNS suffix is configured or available), FQDN (falls back to the DNS host name when no suffix is available), OS architecture, process architecture, and .NET version. One failed probe becomes a null field. netBiosName and machineName fall back to the process machine name.

No parameters.

## `get_trace_settings`

Returns the effective Trace roots, the traces named root, symbol cache and server (userinfo and query string removed), authentication scheme without the secret, attachable-session patterns, and size limits. See this tool before uploading symbols or starting a capture.

No parameters.

## `get_uac`

Returns the host UAC policy: enabled (EnableLUA), the slider level (always, default, noDim, never, disabled, or custom), ConsentPromptBehaviorAdmin, ConsentPromptBehaviorUser, PromptOnSecureDesktop, and notes. Group Policy can override these values. EnableLUA changes apply after a reboot.

No parameters.

## `get_update_failure_details`

Collects evidence from a bounded newest WUA history window, four update/servicing/download event channels, and root-confined CBS/DISM log tails. since defaults to 24 hours ago; event/history timestamps are filtered, log tails are not time-parsed. contains is a literal KB/id/HRESULT/text filter. Source failures remain explicit. Empty results do not prove absence; no causal diagnosis is inferred from matching text.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `contains` | `string` | no | `null` | Literal KB, update id, HRESULT or text, at most 128 characters. |
| `since` | `DateTimeOffset?` | no | `null` | Earliest event/history time; defaults to 24 hours ago. Log lines retain raw timestamps. |
| `limit` | `int` | no | `50` | Maximum entries examined/returned per evidence source, clamped to WindowsServicing:MaxResults. |

## `get_update_history`

Queries a bounded newest-first WUA history window. Result codes 3, 4, 5 mean succeeded-with-errors, failed, aborted. failuresOnly filters within the examined window; advance offset by Examined, not returned count. HRESULTs retain unsigned hexadecimal form. History may have been reset and is not proof of installed-package state.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `offset` | `int` | no | `0` | Number of newest-first history entries to skip. |
| `limit` | `int` | no | `100` | Maximum entries examined; clamped to WindowsServicing:MaxResults. |
| `failuresOnly` | `bool` | no | `false` | Return only results with errors, failure or abortion in this window. |

## `get_update_storage_status`

Reports available space on the Windows volume and metadata for fixed update database/log/pending files. Does not recurse through caches, calculate WinSxS directory size, determine reserved storage, or perform cleanup. Free space is an observation, not a prediction of update space requirements.

No parameters.

## `get_upload_url`

Returns the HTTP PUT URL for uploading a file into a root, with curl and Invoke-WebRequest examples. Uploads need Write access to the root. When API tokens are configured the URL carries a one-time ticket bound to this path and these flags that expires and stops working after one successful upload, so the API token never has to be shared.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Destination as root:relative\path. |
| `overwrite` | `bool` | no | `false` | Replace an existing file. |
| `deferToReboot` | `bool` | no | `false` | Replace a locked file at the next reboot instead of renaming it aside. |

## `get_virtual_display_backend`

Reports whether Vestigo can create a temporary virtual display. canCreate false and errorCode virtual_display_backend_unavailable mean no released Vestigo backend component is selected. prerequisite names that missing component. An installed indirect-display driver is not an API and is not treated as success. This does not change the display topology.

No parameters.

## `get_vm_environment`

Reports hypervisor presence and vendor, vCPU/NUMA topology, paravirt versus emulated storage/NIC/balloon devices, system timer resolution, and VBS/HVCI state.

No parameters.

## `get_window_event_capture`

Returns the state, counts, dropped events, truncation, and whether new windows or child processes are included.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Capture id. |

## `get_windows_update_status`

Snapshots WUA reboot requirement, installer busy flag, registered update services and six Windows service states. Unavailable WUA data remains an explicit source error. Stopped demand/trigger-start services are not identified as blockers. Does not infer USO activity or trigger a scan.

No parameters.

## `inf_default_install`

Runs the [DefaultInstall] section of an INF inside a readable root (nefcon --inf-default-install).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infPath` | `string` | yes |  | INF path inside an allowed root. |

## `inf_default_uninstall`

Runs the [DefaultUninstall] section of an INF inside a readable root (nefcon --inf-default-uninstall).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infPath` | `string` | yes |  | INF path inside an allowed root. |

## `inspect_binary`

Reads one PE file inside a root with Read access: architecture (x86, x64, arm64, armnt, arm64ec, arm64x), PE32 or PE32+, subsystem, selected DLL characteristics, timestamp, managed flag, CodeView PDB file name, version, size, and SHA-256. Non-PE input fails with not_pe; a broken PE fails with malformed_pe. Fields come from one open of the file. This does not verify a signature.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File as root:relative\path or an absolute path inside a root with Read access. |
| `computeSha256` | `bool` | no | `true` | Compute SHA-256. Defaults to true. |

## `inspect_hid_device`

Reads HID capabilities for one device instance: vendor, product, version, manufacturer, product and serial strings, top-level usage, report lengths, bounded button and value usages, and link collections. A closed interface reports openError and leaves capabilities null. Does not return the raw report descriptor, input reports, or the process holding an exclusive handle.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID, for example USB\VID_046D&PID_C52B\1. |

## `inspect_input_state`

Reads the foreground window and the cursor position on the input desktop. desktopSessionId must already be the input desktop; this tool does not activate it and returns unsupported_on_inactive_desktop otherwise. A successful read is not evidence that an application responded to input.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Omit to read the console user's current input desktop from winsta0\default. |
| `elevated` | `bool` | no | `false` | Use the elevated token. |

## `inspect_process_threads`

Returns per-thread CPU, priority, state, kernel wait reason, and Wait Chain Traversal nodes for one pid. PID 0, PID 4, the Vestigo service, and other protected processes are refused.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int` | yes |  | Target process id. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Optional process start time used to reject pid reuse. |

## `inspect_screen`

Looks at the console user's screen and describes it for an agent. Returns an annotated image with numbered boxes plus a JSON element list (id, source uia|ocr|cv, role, name or text, box in image pixels) that works without seeing the image. Elements come from UI Automation, Windows OCR, and OpenCV contour regions where the first two find nothing. The result has a captureId: pass it to send_input to click an elementId, or to use x,y in the returned image's pixels. The id stays valid for about two minutes. diffAgainst compares with an earlier captureId of the same target and maxEdge. The same window-relative crop of the same window is accepted after the window moves; a different window, a different crop, a mix of cropped and full window, or a different preview scale is capture_mismatch. imageMode 'annotated' (default), 'raw' or 'none' controls the image. grid:true draws a labelled coordinate grid instead of boxes. The list holds at most 150 elements, shared evenly by UI Automation and OCR, with OpenCV regions filling what remains. uia and ocr report how collection went (ok, skipped, truncated, or a failure). truncated, candidates and omitted report when collected elements were left out. Takes the same targets as take_screenshot. On target window, optional cropX, cropY, cropWidth and cropHeight (all four) are unscaled physical pixels relative to the window. A partial overlap is clipped and returned as effectiveCrop, with windowBounds for the window frame. A crop that misses the window is empty_region. Omitting the crop keeps the full window. Requires Vestigo:Desktop:AllowScreenshots. desktopSessionId does not activate the desktop. A desktop, display, or region inspection needs that session to be the input desktop. A window inspection is best-effort while inactive. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `target` | `string` | no | `desktop` | 'desktop' (default), 'display', 'window' or 'region'. |
| `display` | `string` | no | `null` | GDI device name such as \\.\DISPLAY2, or 'primary'. Required for target 'display'. |
| `windowHandle` | `string` | no | `null` | Hex window handle from list_windows (0x...). |
| `pid` | `int?` | no | `null` | Process id of the window to inspect. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. |
| `titleRegex` | `string` | no | `null` | .NET regular expression matched against window titles (case-insensitive). |
| `x` | `int?` | no | `null` | Region left, virtual-screen physical pixels. |
| `y` | `int?` | no | `null` | Region top, virtual-screen physical pixels. |
| `width` | `int?` | no | `null` | Region width in physical pixels. |
| `height` | `int?` | no | `null` | Region height in physical pixels. |
| `cropX` | `int?` | no | `null` | Window-relative crop left in unscaled physical pixels. Pass cropY, cropWidth and cropHeight too. Window target only. |
| `cropY` | `int?` | no | `null` | Window-relative crop top in unscaled physical pixels. |
| `cropWidth` | `int?` | no | `null` | Window-relative crop width in physical pixels. Must be greater than zero. |
| `cropHeight` | `int?` | no | `null` | Window-relative crop height in physical pixels. Must be greater than zero. |
| `imageMode` | `string` | no | `annotated` | 'annotated' (default), 'raw' or 'none'. |
| `maxEdge` | `int` | no | `1280` | Longest edge of the returned image in pixels, 320 to 3840. Default 1280. |
| `grid` | `bool` | no | `false` | Draw a coordinate grid instead of numbered boxes. |
| `uia` | `bool` | no | `true` | Read UI Automation elements (names and roles; edit values are never read). Default true. |
| `ocr` | `bool` | no | `true` | Recognize text with Windows OCR. Default true. |
| `includeCursor` | `bool` | no | `false` | Draw the mouse cursor on the capture. |
| `diffAgainst` | `string` | no | `null` | captureId of an earlier inspection to diff against. Same target, maxEdge, and window crop. |
| `elevated` | `bool` | no | `false` | Use the elevated token when capturing as the console user. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Desktop, display, and region views need that session to be the input desktop. |

## `inspect_tcp_connection_stats`

Reads TCP EStats (smoothed RTT, variance, min/max RTT, cwnd, ssthresh, retransmits, dup-ACKs, SACKs, zero-window, bytes acked) for a selected established connection or the top established connections of a pid. durationMs, 0..5000, enables collection only when it was off and restores the prior state afterwards. limit is clamped to 1..16. No packet payloads are captured.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `localAddress` | `string` | no | `null` | Local address of the connection. |
| `localPort` | `int?` | no | `null` | Local port. |
| `remoteAddress` | `string` | no | `null` | Remote address of the connection. |
| `remotePort` | `int?` | no | `null` | Remote port. |
| `pid` | `int?` | no | `null` | Owning process id. When set without a 4-tuple, inspects that process's established connections. |
| `limit` | `int` | no | `4` | Maximum connections to inspect (1-16). |
| `durationMs` | `int` | no | `0` | Optional observation window in milliseconds (0-5000) during which EStats collection is enabled. |

## `inspect_window`

Reads one window in physical virtual-screen pixels. Returns the raw GetWindowRect, the DWM visible frame, and the client rectangle in screen coordinates, plus DPI, frame metrics, styles, visibility, owner relationships, display intersections, and process integrity, elevation, and LocalSystem state when those reads succeed. Each field has its own success or error. A failed read is not reported as a zero rectangle. Geometry is omitted when per-monitor DPI awareness v2 cannot be entered. expectedPid and expectedStartTime reject a reused handle or pid. context 'interactive' (default) reads the console user's desktop. desktopSessionId reads that managed desktop without activating it. Inspection of an inactive desktop is best-effort. This does not change the window.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `windowHandle` | `string` | yes |  | Hex window handle from list_windows (0x...). |
| `expectedPid` | `int?` | no | `null` | Process id from list_windows. A different owner fails with window_identity_mismatch. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Process start time from list_processes. A different process fails with process_identity_mismatch. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Omit to use winsta0\default. Does not activate the desktop. |

## `inspect_wpp_pdb`

Reads WPP control GUIDs, names, and flag names from a PDB inside an allowed input root. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pdbPath` | `string` | yes |  | Absolute path, traces:relative path, or rooted path to a .pdb file. |

## `install_driver`

Installs a driver from an INF inside a readable root. With hardwareId it creates the ROOT device node and installs the driver on it (devcon install); without it the package is only staged and installed. The result has exitCode, outputTail and rebootRequired.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infPath` | `string` | yes |  | INF path inside an allowed root (name:relative\path or absolute). |
| `hardwareId` | `string` | no | `null` | Optional hardware ID, for example Root\MyDriver. Enables the duplicate options. |
| `noDuplicates` | `bool` | no | `false` | Skip creating the node when a device with this hardware ID already exists. Needs hardwareId. |
| `removeDuplicates` | `bool` | no | `false` | Remove duplicate device nodes. Needs hardwareId and noDuplicates. |

## `install_filter_driver`

Installs a filter driver from an INF inside a readable root and registers it as a class filter (nefcon --install-filter-driver).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infPath` | `string` | yes |  | INF path inside an allowed root. |

## `install_remote_debugger`

Installs the Visual Studio Remote Debugging Tools as a job: downloads the official installer (aka.ms) into the spool, requires a valid Microsoft Corporation Authenticode signature, then runs it silently (/install /quiet /norestart) as the service account. Returns the job id; poll with wait_job or read_job_output. Skipped when msvsmon is already installed unless force is true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `version` | `string` | yes |  | '2022' or '2026'. |
| `arch` | `string` | no | `x64` | 'x64' (default), 'arm64' or 'x86'. |
| `force` | `bool` | no | `false` | Reinstall even when msvsmon.exe is already present. |

## `kill_process`

Terminates a process by pid or exact name. entireTree also kills its descendants. Refuses the Vestigo process, pid 0 and pid 4.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int?` | no | `null` | Process id. |
| `processName` | `string` | no | `null` | Exact process name, with or without .exe. Every match is killed. |
| `entireTree` | `bool` | no | `false` | Also kill child processes. |

## `list_audio_endpoints`

Lists Windows audio playback (render) and recording (capture) endpoints with friendly name, state, form factor, default-role flags, volume, mute, a short peak-meter sample, and the processes currently playing or recording. context 'interactive' (default) reads the console user's session through the session helper.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `flow` | `string` | no | `all` | 'all' (default), 'render' (speakers) or 'capture' (microphones). |
| `state` | `string` | no | `active` | 'active' (default) or 'all' (includes disabled, unplugged and not-present). |
| `id` | `string` | no | `null` | Return only the endpoint with this id. |
| `includeSessions` | `bool` | no | `true` | Include per-process audio sessions. Defaults to true. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |

## `list_camera_formats`

Lists video capture devices, or the advertised media types of one device. Omit device to enumerate names and symbolic links without activating a source. Pass a symbolic link or friendly name to activate that source, read its advertised types, and shut it down. No camera sample is read. Some cameras may indicate activity while the source is open. stage is enumerated or advertised. processedSamples is false.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `device` | `string` | no | `null` | Symbolic link or friendly name. Omit to list devices without formats. |
| `limit` | `int` | no | `32` | Maximum devices when device is omitted, or maximum formats when one device is selected. Clamped to 1..Vestigo:Diagnostics:MaxCameraFormats. |

## `list_captures`

Lists captures owned by this Vestigo process.

No parameters.

## `list_config_snapshots`

Lists snapshots that have not expired, newest first. Expired snapshots are removed first.

No parameters.

## `list_crash_reports`

Lists Windows Error Reporting ReportArchive and ReportQueue metadata from the fixed machine and user stores. Each row has the store, profile label, folder name, event type, event time, application name and path, report id, and signature values. Dump files beside a report are named with their length only. Dump bytes and raw Report.wer text are not returned. scope is machine, user, or all. since drops reports whose event time is missing or earlier. This is a metadata snapshot and does not explain the crash.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `scope` | `string` | no | `all` | machine, user, or all. |
| `since` | `DateTimeOffset?` | no | `null` | Drop reports earlier than this time, and reports with no event time. |
| `limit` | `int` | no | `50` | Maximum reports. Clamped to 1..Vestigo:Diagnostics:MaxCrashReports. |

## `list_debug_captures`

Lists debug-output captures owned by this Vestigo process.

No parameters.

## `list_desktop_sessions`

Lists managed desktop sessions, including closed sessions still remembered by this process. This does not switch desktops.

No parameters.

## `list_directory`

Lists the entries of a directory inside a root with Read access.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Directory as root:relative\path or an absolute path inside a root. |
| `maxEntries` | `int` | no | `500` | Maximum entries to return, 1 to 5000. |

## `list_displays`

Lists GDI displays (\\.\DISPLAYn) with bounds, work area, DPI, and the physical monitors currently driven by each source, including cloned outputs. includeModes adds refresh, active mode, rotation, scaling, the adapter LUID, and advanced-color state when Windows reports them. context 'interactive' (default) uses the console user's session.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `includeModes` | `bool` | no | `false` | Include refresh, active mode, rotation, scaling, adapter LUID, and advanced color. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Omit to use the console user's default desktop. Does not activate it. |

## `list_driver_store`

Lists driver packages staged in the driver store: published name (oemNN.inf), original INF, provider, class, version, date, architecture, and bound device instance IDs. Third-party packages only unless includeInbox is true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the published or original INF name. |
| `provider` | `string` | no | `null` | Case-insensitive substring of the provider. |
| `deviceClass` | `string` | no | `null` | Device class name (for example Net) or class GUID. |
| `includeInbox` | `bool` | no | `false` | Also list inbox packages that ship with Windows. |
| `limit` | `int` | no | `100` | Maximum packages to return. Clamped to 1-500. |

## `list_environment_variables`

Lists environment variables of a scope in name order, capped at 1000 entries.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `scope` | `string` | yes |  | Scope: machine, user, or process. |
| `nameContains` | `string` | no | `null` | Only names containing this text (case-insensitive). |
| `includeValues` | `bool` | no | `true` | Include values. Disable to list names only. |

## `list_etw_sessions`

Lists ETW session names currently running on this machine.

No parameters.

## `list_event_logs`

Lists Windows event log channels with record count and enabled state. Channels that deny access are listed without details.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `nameContains` | `string` | no | `null` | Only channels whose name contains this text (case-insensitive). |
| `includeCounts` | `bool` | no | `true` | Include record counts. Disable for a faster listing. |

## `list_filesystem_minifilters`

Lists attached filesystem minifilters with altitudes, frame IDs, and volume instances. Use this to identify AV, EDR, sync, or cloud-filter drivers such as WdFilter or cldflt.

No parameters.

## `list_firewall_rules`

Lists stored Windows Firewall rules in collection order. Requires Vestigo:Diagnostics:AllowFirewallInventory. Address, port, ICMP, interface, package, and user fields are the raw Windows expressions, capped at 512 characters. profiles is the stored profile bitmask. action is the stored action and is not a verdict about a connection. limit is clamped to 1..Vestigo:Diagnostics:MaxFirewallRules. Optional filters (enabledOnly, direction, action, profile, nameContains, programContains, port) are applied before the cap. Interface SAFEARRAYs are omitted. This does not change rules and does not report whether traffic was blocked.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `limit` | `int` | no | `50` | Maximum rules. Clamped to 1..Vestigo:Diagnostics:MaxFirewallRules. |
| `enabledOnly` | `bool` | no | `false` | Return only enabled rules. |
| `direction` | `string` | no | `null` | in or out. |
| `action` | `string` | no | `null` | allow or block. |
| `profile` | `string` | no | `null` | domain, private, or public. |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the rule name, description, or group. |
| `programContains` | `string` | no | `null` | Case-insensitive substring of the application, service, or package. |
| `port` | `string` | no | `null` | Match a local or remote port expression. |

## `list_graphics_adapters`

Lists DXGI adapters in the service process, including software and remote adapters. Each adapter includes vendor, device, subsystem, and revision when they are non-zero, the LUID, video memory, the user-mode driver version when CheckInterfaceSupport returns one, and outputs with the adapter LUID they are attached to. A Display-class device node is matched by PCI ids and reported as matchConfidence exact, subsystem, device, or ambiguous. Unknown numbers are null. This does not rank drivers.

No parameters.

## `list_hid_usages`

Lists the top-level HID usage page and usage of present HID interfaces, at most 128. Pass usagePage to keep only that page. An interface that cannot be opened has null usage fields and openError. Does not read reports.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `usagePage` | `int?` | no | `null` | Optional usage page from 0 through 65535. Omit it to return every scanned interface. |

## `list_installed_software`

Lists installed programs from the Uninstall registry keys (machine 64/32-bit and loaded user hives) with version, publisher, install location, uninstall strings, and detected installer type, sorted by name.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the display name. |
| `publisherContains` | `string` | no | `null` | Case-insensitive substring of the publisher. |
| `scope` | `string` | no | `all` | machine, user or all. |
| `includeSystemComponents` | `bool` | no | `false` | Include entries flagged SystemComponent. |
| `includeUpdates` | `bool` | no | `false` | Include updates and patches that belong to a parent product. |
| `limit` | `int` | no | `200` | Maximum entries to return, 1 to 1000. |

## `list_jobs`

Lists background jobs owned by this Vestigo process, newest first.

No parameters.

## `list_kernel_dumps`

Lists MEMORY.DMP, the dedicated CrashControl dump file, and Minidump *.dmp files in file-name order. Each row has a stable id, location, file name, length, last write time, and a header prefix when the file opens. PAGEDU64 and PAGEDUMP expose major and minor version, machine type, and processor count. Bugcheck fields are not returned. MDMP is reported as minidump without kernel fields. werMatches names Windows Error Reporting reports whose dump file name matches. limit is clamped to 1..50. Dump bytes are not returned.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `limit` | `int` | no | `20` | Maximum dumps. Clamped to 1..50. |

## `list_logon_sessions`

Lists Windows logon sessions. isCurrentInput marks the session interactive tools would use. Each row includes lockState (locked, unlocked, logonScreen, no_token, not_applicable, or unknown), hasUserToken, desktopAvailability (interactive_ready, locked_secure_desktop, disconnected_no_display, non_console_active, no_user_token, session_0, listener, or unavailable), and capabilities (canLaunchUserProcess, canElevate, canRunGuiCapture, canInjectInput, canReadUserHive). canLaunchUserProcess is true for a console session with a user token, and for another session only when Processes:AllowSessionTargeting is enabled. canElevate follows that rule, then is false when the opened token is a default non-administrator token. managedDesktopIds lists open or active managed desktops whose recorded Windows session id matches this logon session and is empty when none belong to it. includeClientAddresses adds the client name and address; otherwise those fields are null and are not written to the log. Station names are displayed, not interpreted. There is no logoff or connect tool.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `includeDisconnected` | `bool` | no | `true` | Include disconnected sessions. Default true. |
| `includeListeners` | `bool` | no | `false` | Include listener rows such as RDP-Tcp. Default false. |
| `includeClientAddresses` | `bool` | no | `false` | Include client name and address. Default false. These values are not written to the log. |

## `list_network_connections`

Lists TCP endpoints and UDP bindings for the whole machine. Filter by protocol, family, TCP state, local or remote port, or owning pid. includeRemoteAddresses adds remote address and port; otherwise those fields are null. limit is clamped to 1..Vestigo:Diagnostics:MaxNetworkConnections. The result always includes a TCP state histogram and the total UDP binding count so TIME_WAIT, CLOSE_WAIT, and ephemeral-port pressure can be diagnosed in one call. No packet payloads, headers, or credentials are read.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `limit` | `int` | no | `200` | Maximum rows. Clamped to 1..Vestigo:Diagnostics:MaxNetworkConnections. |
| `protocol` | `string` | no | `null` | tcp or udp. Empty returns both. |
| `family` | `string` | no | `null` | ipv4 or ipv6. Empty returns both. |
| `state` | `string` | no | `null` | TCP state name such as established, timeWait, or closeWait. |
| `localPort` | `int?` | no | `null` | Match this local port. |
| `remotePort` | `int?` | no | `null` | Match this remote port. |
| `pid` | `int?` | no | `null` | Owning process id. |
| `includeRemoteAddresses` | `bool` | no | `false` | Include remote address and port. |

## `list_network_filters`

Lists NDIS Lightweight Filter bindings per adapter and WFP callouts, sublayers, and providers. Use this to identify AV, EDR, or VPN drivers in the network path, parallel to list_filesystem_minifilters. partial is true when WFP returns ACCESS_DENIED. No filter configuration is changed.

No parameters.

## `list_pending_file_operations`

Reads both Session Manager REG_MULTI_SZ rename/delete queues. Preserves raw paths, pair index and replacement marker; normalizes recognized NT DOS/UNC paths without accessing them. An unpaired source is malformed, never assumed deleted. Paths may disclose software/user names even outside configured roots; the module is opt-in. No files are opened or changed.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `limit` | `int` | no | `100` | Maximum pairs across both queues; clamped to WindowsServicing:MaxResults. |

## `list_process_connections`

Lists TCP endpoints and UDP bindings owned by one process. Each row has protocol, family, TCP state when known, and the local address and port. includeRemoteAddresses adds the remote address and port; otherwise those fields are null. A UDP row is a local binding and does not prove that the peer is reachable. No packet payloads, headers, or credentials are read. expectedStartTime, from list_processes, rejects a reused pid. The list is a best-effort snapshot.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int` | yes |  | Process id. |
| `limit` | `int` | no | `200` | Maximum rows to return. Clamped to 1..Vestigo:Diagnostics:MaxProcessConnections. |
| `includeRemoteAddresses` | `bool` | no | `false` | Include remote address and port. Local bindings are always returned. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Start time from list_processes. When set, a different process start time fails with process_identity_mismatch. |

## `list_process_modules`

Lists modules loaded in a process: name, size, architecture, and version. baseAddress is omitted when process memory is not readable. includePaths returns root:relative aliases for modules inside a Read root; other modules have path null and pathOutsideRoots true. Absolute paths are never returned. Hashing and signature checks are separate calls. expectedStartTime, from list_processes, rejects a reused pid. The list is a best-effort snapshot and can be partial.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int` | yes |  | Process id. |
| `limit` | `int` | no | `200` | Maximum modules to return. Clamped to 1..Vestigo:Diagnostics:MaxProcessModules. |
| `includePaths` | `bool` | no | `false` | Return root aliases for modules inside a Read root. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Start time from list_processes. When set, a different process start time fails with process_identity_mismatch. |

## `list_processes`

Lists running processes with pid, name, session id and start time. Filters are optional.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `nameFilter` | `string` | no | `null` | Case-insensitive substring of the process name. |
| `pid` | `int?` | no | `null` | Only this process id. |
| `sessionId` | `int?` | no | `null` | Only this session id (0 is services, the console session is usually 1). |
| `limit` | `int` | no | `500` | Maximum rows, 1 to 2000. |

## `list_registry_values`

Lists values and subkey names under an allow-listed registry key. recurse walks nested keys up to MaxRecursionDepth. maxEntries can only lower MaxEntries. Denied children are omitted. A symbolic link is opened only when its target passes the allow and deny checks. path is the requested path. resolvedPath is set when a symbolic link was followed. Values are not written to the log.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Key path: HKLM, HKU, or HKCU, then a subkey. |
| `recurse` | `int` | no | `0` | Nested levels to open. Zero lists only this key. Clamped down to MaxRecursionDepth. |
| `maxEntries` | `int?` | no | `null` | Optional entry cap, clamped down to Vestigo:Registry:MaxEntries. |
| `view` | `string` | no | `registry64` | registry64 or registry32. Default registry64. |

## `list_roots`

Lists the configured named roots with their access flags and free disk space.

No parameters.

## `list_scheduled_tasks`

Lists scheduled tasks with state, enabled flag, last and next run time, last result, author, and description, sorted by path.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `folder` | `string` | no | `\` | Folder to list, such as \ or \Microsoft\Windows. |
| `recurse` | `bool` | no | `true` | Include tasks in subfolders. |
| `includeHidden` | `bool` | no | `false` | Include hidden tasks. |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the task path. |
| `state` | `string` | no | `null` | Only tasks in this state: unknown, disabled, queued, ready or running. |
| `limit` | `int` | no | `200` | Maximum entries to return, 1 to 1000. |

## `list_services`

Lists Win32 services and kernel/file-system drivers with state, start type, image path, account, and dependencies, sorted by name.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `kind` | `string` | no | `all` | win32, driver or all. |
| `nameContains` | `string` | no | `null` | Case-insensitive substring of the service name or display name. |
| `state` | `string` | no | `null` | Only services in this state: stopped, running, paused, start_pending, stop_pending, continue_pending or pause_pending. |
| `limit` | `int` | no | `200` | Maximum entries to return, 1 to 1000. |

## `list_servicing_packages`

Starts a read-only DISM API package inventory job against the running Windows image. read_job_output returns JSON with package names, documented state names/raw codes and release types. Usually requires elevation. No localized text parsing, arbitrary DISM arguments, health scan or repair. DISM may write its own log. Shares the single native-call slot with WUA.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `limit` | `int` | no | `200` | Maximum returned packages; clamped to WindowsServicing:MaxResults. Truncation is explicit. |

## `list_video_encoders`

Lists video encoders registered with Media Foundation, using MFTEnumEx. backend must be media-foundation. The result is an enumeration: transforms are not activated and no frames are submitted. It is not an inventory of vendor encoder APIs that do not register an MFT. discoverySource is MFTEnumEx, stage is enumerated, activated and processedSamples are false.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `backend` | `string` | no | `media-foundation` | Discovery backend. Only media-foundation is implemented. |
| `limit` | `int` | no | `100` | Maximum encoders. Clamped to 1..Vestigo:Diagnostics:MaxVideoEncoders. |

## `list_window_event_captures`

Lists window-event captures started by this service process.

No parameters.

## `list_window_station_desktops`

Lists desktops on the console user's window station and classifies each as owned, user, or secure. Secure desktops are not opened. This does not create, activate, or close a desktop. Interactive session only.

No parameters.

## `list_windows`

Lists Win32 windows on the chosen desktop with owning process, parent and owner, physical-pixel bounds, and the GDI display they are rendered on. Filters combine: pid or processName, narrowed by titleRegex and className. context 'interactive' (default) enumerates the console user's desktop through the session helper. desktopSessionId enumerates that managed desktop without switching to it. Enumeration works while the desktop is inactive.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int?` | no | `null` | Process id. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. |
| `titleRegex` | `string` | no | `null` | .NET regular expression matched against window titles (case-insensitive). |
| `className` | `string` | no | `null` | Window class name (case-insensitive). |
| `includeHidden` | `bool` | no | `false` | Include hidden windows. Cloaked (virtual-desktop) windows are still listed when visible. |
| `includeChildren` | `bool` | no | `false` | Also enumerate child windows of each top-level window. Child titles are omitted. |
| `limit` | `int` | no | `500` | Maximum windows to return, 1 to 5000. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token when enumerating as the console user. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Omit to use winsta0\default. Does not activate the desktop. |

## `list_windows_updates`

Starts an offline-only WUA applicability inventory job. Returns a Jobs id; read_job_output returns a JSON OperationResult with update identity/revision, title, KBs and states. WUA may perform expensive local work and write its own diagnostic/cache data. No download, install or online scan is requested. Cancellation/timeout stop waiting, not the native call. One native servicing call runs at a time.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `state` | `string` | no | `pending` | pending or installed. Installed WUA results are not a complete CBS package inventory. |
| `includeDrivers` | `bool` | no | `true` | Include driver/firmware updates. |
| `includeHidden` | `bool` | no | `false` | Include hidden updates. |
| `limit` | `int` | no | `100` | Maximum returned updates; clamped to WindowsServicing:MaxResults. |

## `lock_workstation`

Locks the active console session through LockWorkStation in that session. Requires Vestigo:System:AllowInteractiveLogon. waitSeconds 0 returns after the lock call; 1 through 15 waits for the console to report locked and, when the Credential Provider is registered, for LogonUI to connect. Idempotent when already locked. Does not lock the logon screen.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `waitSeconds` | `int` | no | `5` | Seconds to wait for the lock screen and LogonUI, 0 to 15. |

## `make_directory`

Creates a directory, including missing parents, inside a root with Write access.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Directory path. |

## `move_path`

Moves or renames a file or directory. Both paths need Write access. Refuses to move a root or a directory containing a root.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `source` | `string` | yes |  | Source path. |
| `destination` | `string` | yes |  | Destination path (the new name). |
| `overwrite` | `bool` | no | `false` | Replace an existing destination file. |

## `observe_display_layout_transaction`

Samples the active topology until a target is active, matches the requested mode and position, and has the same geometry for stableSamples consecutive samples, or until timeoutSeconds. There is no fixed pixel tolerance. A timeout returns the last differences with timedOut true and leaves the transaction open. Omit the target fields to wait until the original topology is stable again.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Transaction id. |
| `timeoutSeconds` | `int` | no | `15` | Seconds to wait, from 1 to 120. |
| `stableSamples` | `int` | no | `2` | Consecutive matching samples required. |
| `monitorDevicePath` | `string` | no | `null` | Monitor device path from the snapshot. |
| `connectorInstance` | `uint?` | no | `null` | Connector instance from the snapshot. |
| `adapterLuid` | `string` | no | `null` | Adapter LUID from the snapshot, HHHHHHHH:LLLLLLLL. |
| `targetId` | `uint?` | no | `null` | CCD target id from the snapshot. |
| `x` | `int?` | no | `null` | Requested left, used when a target is selected. |
| `y` | `int?` | no | `null` | Requested top. |
| `width` | `int?` | no | `null` | Requested width. |
| `height` | `int?` | no | `null` | Requested height. |
| `rotation` | `string` | no | `null` | Optional IDENTITY, ROTATE90, ROTATE180, or ROTATE270. |

## `observe_presentation`

Observes DXGI, DWM, and DxgKrnl events for one process for a bounded interval and reports composed, independent-flip, or exclusive only when an explicit event supports that mode. A DXGI present by itself, window styles, and monitor-sized bounds are not evidence. The result is unknown when any provider fails to enable, an event cannot be decoded, ETW reports lost events or buffers, events do not correlate, events were truncated, the evidence disagrees, or the call is cancelled. Creates a short Vestigo- session and stops that session when the call ends. Duration is at most 30 seconds and cannot exceed Vestigo:MaxCaptureDuration.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `processId` | `int` | yes |  | Process id to correlate. Must be positive. |
| `windowHandle` | `long?` | no | `null` | Optional window handle. When set, only events that carry the same handle correlate. |
| `durationMilliseconds` | `int` | no | `5000` | Observation length in milliseconds. Default 5000. Minimum 1. Maximum 30000, and also capped by Vestigo:MaxCaptureDuration. |

## `prepare_remote_debugger_computer`

Runs 'msvsmon /prepcomputer /private /quiet' as a job: configures the Windows firewall and permissions for remote debugging on private networks. It changes firewall rules; needs the service context (default). Returns the job id.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `version` | `string` | yes |  | '2022' or '2026'. |
| `arch` | `string` | no | `x64` | 'x64' (default), 'arm64' or 'x86'. |
| `context` | `string` | no | `service` | 'service' (default) or 'interactive'. |

## `probe_audio_format`

Checks whether a render or capture endpoint supports a shared-mode PCM format. format is pcm-rate-16-channels, for example pcm-48000-16-2. endpoint is an endpoint id or default-render. The format check does not start the stream and does not emit sound. playback true renders a 440 Hz tone for durationMs, only when Vestigo:Diagnostics:AllowAudioPlayback is true, and only on a render endpoint. The probe runs in the console user's session, uses shared mode, and does not change the default endpoint or record a microphone. A result names the format, duration, backend wasapi, and workload format-check or synthetic-tone. It is not an application performance measurement.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `endpoint` | `string` | yes |  | Endpoint id, or default-render. |
| `format` | `string` | yes |  | pcm-rate-16-channels. Rate is 8000..192000. Channels are 1 or 2. |
| `durationMs` | `int` | no | `1000` | Playback length in milliseconds. Ignored unless playback is true. Capped by Vestigo:Diagnostics:MaxAudioProbeDuration. |
| `playback` | `bool` | no | `false` | Render a synthetic tone. Requires Vestigo:Diagnostics:AllowAudioPlayback. |

## `probe_capture_support`

Observes whether frames arrive for one display in the console user's session. backend 'dxgi' uses Desktop Duplication through the session helper. backend 'wgc' is unsupported in this build. durationMs is capped by Vestigo:Diagnostics:MaxProbeDuration. The result reports the session, desktop name, what the API advertised, how many frames arrived, first-frame latency, and the final HRESULT. Frame arrival is an observation and proves no cause. No pixel data is returned. Requires Vestigo:Diagnostics:AllowCaptureProbes. Fails with user_not_available when nobody is logged on.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `target` | `string` | no | `primary` | 'primary' or a GDI device name such as \\.\DISPLAY1. |
| `backend` | `string` | no | `dxgi` | 'dxgi' or 'wgc'. Only dxgi is implemented. |
| `durationMs` | `int` | no | `1000` | How long to wait for frames, in milliseconds. Capped by Vestigo:Diagnostics:MaxProbeDuration. |

## `probe_network_latency`

Sends a bounded number of icmp echo or tcp connect samples to one allow-listed destination and returns RTT percentiles, RFC 3550 jitter, sent/received/loss percent, and per-sample status. samples is clamped to 1..Vestigo:Diagnostics:MaxNetworkProbeSamples. The call is capped by MaxLatencyProbeDuration. Requires Vestigo:Diagnostics:AllowNetworkProbes and AllowedProbeDestinations. No packet payloads are captured.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `host` | `string` | yes |  | Host name or IP address. Not a URL. |
| `port` | `int` | no | `443` | Port for tcp probes, 1-65535. Ignored for icmp except allow-list matching. |
| `protocol` | `string` | no | `icmp` | icmp or tcp. |
| `samples` | `int` | no | `10` | Number of samples. Clamped to 1..MaxNetworkProbeSamples. |
| `includeResolvedAddress` | `bool` | no | `false` | Include the destination in sample errors. Addresses are still omitted unless this is true. |

## `probe_network_path`

Sends ICMP TTL probes from 1 to maxHops and returns per-hop RTT percentiles and loss. Hop addresses are omitted unless includeHopAddresses is true. discoverPmtu performs a bounded don't-fragment binary search for the effective Path MTU and reports a blackhole when timed-out DF probes are seen. maxHops is clamped to 1..Vestigo:Diagnostics:MaxPathProbeHops. Requires Vestigo:Diagnostics:AllowNetworkProbes and AllowedProbeDestinations. No packet payloads are captured.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `host` | `string` | yes |  | Host name or IP address. Not a URL. |
| `maxHops` | `int` | no | `30` | Maximum hops. Clamped to 1..MaxPathProbeHops. |
| `samplesPerHop` | `int` | no | `3` | Samples per hop (1-5). |
| `includeHopAddresses` | `bool` | no | `false` | Include hop IP addresses. |
| `discoverPmtu` | `bool` | no | `false` | Also search for the effective Path MTU. |

## `probe_scheduler_jitter`

Measures timer wake-drift and tight-spin preemption gaps with QueryPerformanceCounter. Returns latency percentiles and spike counts over 2 ms, 10 ms, and 50 ms. Duration is clamped by MaxSampleDuration.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `durationSeconds` | `int` | no | `5` | Probe window in seconds. |

## `probe_storage_latency`

Creates a temporary probe file in a directory with Write access and compares buffered, unbuffered write-through, FlushFileBuffers, and create/close metadata latency. Requires Vestigo:Performance:AllowStorageProbes. The probe file is deleted afterwards.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `directory` | `string` | yes |  | Existing directory in a root with Write access. |
| `fileBytes` | `long` | no | `4194304` | Temporary file size in bytes. |
| `durationSeconds` | `int` | no | `3` | Per-mode window in seconds. |

## `query_event_log`

Queries a Windows event log channel or an .evtx file under a root with Read access. Use the structured filters or a raw XPath, not both. Results are capped by Vestigo:EventLog:MaxEvents. Messages come from the installed publisher and are null when it is missing.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `channel` | `string` | yes |  | Channel name such as Application or System, or a path ending in .evtx. |
| `providers` | `string[]` | no | `null` | Provider names to match. |
| `levels` | `string[]` | no | `null` | Levels to match: critical, error, warning, information, verbose. |
| `eventIds` | `int[]` | no | `null` | Event IDs to match. |
| `since` | `string` | no | `null` | Only events at or after this ISO 8601 timestamp. |
| `until` | `string` | no | `null` | Only events at or before this ISO 8601 timestamp. |
| `messageContains` | `string` | no | `null` | Only events whose rendered message contains this text (case-insensitive). |
| `maxEvents` | `int?` | no | `null` | Maximum events to return. Clamped to MaxEvents. |
| `newestFirst` | `bool` | no | `true` | Return the newest events first. |
| `xpath` | `string` | no | `null` | Raw Event Log XPath, for example *[System[EventID=1000]]. Cannot be combined with the structured filters. |
| `includeXml` | `bool` | no | `false` | Include the event XML. |

## `read_capture`

Reads a page of decoded NDJSON events from a capture spool. To follow a live capture, call repeatedly with afterSequence set to the previous nextSequence and waitSeconds > 0 (long-poll); stop when completed is true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |
| `afterSequence` | `long` | no | `0` | Return events after this sequence. Use 0 to start at the beginning. |
| `limit` | `int?` | no | `null` | Maximum events to return. The server clamps this to its configured batch size. |
| `waitSeconds` | `double` | no | `0` | When no events are available yet, wait up to this many seconds for new ones. Clamped to the server's MaxReadWait. |

## `read_debug_output`

Reads a page of NDJSON OutputDebugString events from a capture spool. Each line is {receivedAt, time, pid, processName, message}. To follow a live capture, call repeatedly with afterSequence set to the previous nextSequence and waitSeconds > 0 (long-poll); stop when completed is true. Read-time filters skip non-matching lines and still advance nextSequence past every scanned line.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |
| `afterSequence` | `long` | no | `0` | Return events after this sequence. Use 0 to start at the beginning. |
| `limit` | `int?` | no | `null` | Maximum matching events to return. The server clamps this to its configured batch size. |
| `waitSeconds` | `double` | no | `0` | When no unread events are available yet, wait up to this many seconds for new ones. Clamped to the server's MaxReadWait. |
| `messageRegex` | `string` | no | `null` | Optional .NET regex (NonBacktracking, ignore-case) that the message must match. |
| `excludeRegex` | `string` | no | `null` | Optional .NET regex (NonBacktracking, ignore-case) that excludes a matching message. |
| `processIds` | `int[]` | no | `null` | When set, only messages from these process IDs are returned. |
| `processNames` | `string[]` | no | `null` | When set, only messages whose process name matches one of these simple globs (* and ?) are returned. |

## `read_job_output`

Reads a page of job output. Pass the returned NextOffset to continue. stream is combined, stdout, or stderr.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `jobId` | `string` | yes |  | Job identifier. |
| `offset` | `long` | no | `0` | Byte offset to read from. Use 0 for the beginning. Ignored when fromEnd or startLine is set. |
| `limit` | `int?` | no | `null` | Maximum bytes to return. Clamped to MaxJobReadBytes. |
| `stream` | `string` | no | `combined` | combined, stdout, or stderr. |
| `fromEnd` | `bool` | no | `false` | Return the last limit bytes instead of reading from offset. |
| `startLine` | `int?` | no | `null` | 1-based line number to start from. Cannot be combined with fromEnd. |
| `lineCount` | `int?` | no | `null` | Number of lines to return from startLine. |
| `waitSeconds` | `int` | no | `0` | When a running read made no progress, wait this many seconds for new output. Clamped to MaxReadWait. |

## `read_json_path`

Reads one JSON value, or a bounded set of values, from a UTF-8 JSON document under a root with Read access. The query supports $.name, quoted keys, array indexes, and one trailing .* or [*] wildcard. It does not filter, slice, or walk descendants. Line-oriented NDJSON belongs to search_text. Matched values are not written to the log.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path: root:relative\path or an absolute path inside a root. |
| `query` | `string` | yes |  | Query such as $.status, $['dashed-key'], $.items[0].name, or $.items[*]. |
| `maxBytes` | `int?` | no | `null` | Optional byte cap, clamped down to Vestigo:Logs:MaxJsonBytes. The file is not read when it is larger. |

## `read_registry_value`

Reads one value from an allow-listed registry key. HKCU is the console user's hive. view is registry64 or registry32 and does not follow the service bitness. A symbolic link is followed only when its target passes the allow and deny checks. CurrentControlSet may resolve to ControlSetNNN when that CurrentControlSet path is allowed. path is the requested path and can be passed to another call. resolvedPath is set when a symbolic link was followed. REG_BINARY is hashed only when it fits MaxBinaryBytes. The value is not written to the log.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Key path: HKLM, HKU, or HKCU, then a subkey. HKLM and HKEY_LOCAL_MACHINE are the same hive. |
| `value` | `string` | no | `null` | Value name. Omit it to read the key's default value. |
| `expand` | `bool` | no | `false` | Expand a REG_EXPAND_SZ as the service account. Other types ignore this. |
| `includeBinary` | `bool` | no | `false` | Include REG_BINARY as hex. This cannot raise MaxBinaryBytes. |
| `view` | `string` | no | `registry64` | registry64 or registry32. Default registry64. |

## `read_text_file_since`

Returns complete lines after a cursor from tail_text_file or an earlier call. If the file shrank or was replaced, reading restarts at the beginning and rotated is true. An unterminated last line is held back until it is completed. Continue while hasMore is true.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path: root:relative\path or an absolute path inside a root. |
| `offset` | `long` | yes |  | Cursor offset returned by the previous call. Use 0 to start at the beginning. |
| `identity` | `long` | no | `0` | Cursor identity returned by the previous call. Omit or 0 to skip the replacement check. |
| `maxLines` | `int?` | no | `null` | Maximum lines to return. Clamped to MaxTailLines. |
| `maxBytes` | `int?` | no | `null` | Maximum bytes to examine. Clamped to MaxTailBytes. |

## `read_window_event_capture`

Reads window-event records after afterSequence. waitSeconds long-polls for new records. Completed is true when no further records will arrive. Dropped is the helper queue count. Native WinEvent loss is not reported because Windows does not provide that count.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Capture id from start_window_event_capture. |
| `afterSequence` | `long` | no | `0` | Return records with a sequence greater than this value. |
| `limit` | `int?` | no | `null` | Maximum records, clamped to Vestigo:MaxReadBatch. |
| `waitSeconds` | `double` | no | `0` | Seconds to wait for new records, up to Vestigo:MaxReadWait. |

## `reboot_machine`

Restarts this machine with InitiateShutdown SHUTDOWN_RESTART. Requires Vestigo:System:AllowReboot. delaySeconds 0 is immediate (MCP clients drop); 1..315360000 is a cancellable countdown and includes SHUTDOWN_FORCE_SELF because Windows requires it. force adds SHUTDOWN_FORCE_OTHERS so other sessions close without prompting and unsaved work is lost. planned marks the shutdown reason. message is shown during a countdown, at most 512 characters, no control characters. dryRun returns the plan without calling Windows. Local machine only. Never logs the message.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `delaySeconds` | `int` | no | `0` | Seconds to wait. 0 restarts immediately. Maximum 315360000 (ten years). |
| `force` | `bool` | no | `false` | Close applications without prompting. Unsaved work is lost. |
| `message` | `string` | no | `null` | Countdown text shown to logged-on users. At most 512 characters. No control characters. |
| `planned` | `bool` | no | `true` | Mark the shutdown reason as planned. Default true. |
| `dryRun` | `bool` | no | `false` | Return the planned reboot without calling Windows. |

## `record_wpr_trace`

Starts a bounded WPR recording job that writes a .etl file into a root with Write access. Requires Vestigo:Performance:AllowRawEtlCapture. Profiles are GeneralProfile, CPU, DiskIO, FileIO, Minifilter, Network, or Heap. When the job has finished, the result includes size, SHA-256, and a download link (a one-time ticket when ApiTokens is set) when the output root also has Read access. wait > 0 waits that many seconds.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `output` | `string` | yes |  | New .etl path in a root with Write access. |
| `profile` | `string` | no | `GeneralProfile` | Allow-listed WPR profile. |
| `durationSeconds` | `int` | no | `15` | Recording window in seconds. |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns the job immediately. |

## `remove_class_filter`

Removes a driver service from a device class's upper or lower filter list.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `classGuid` | `string` | yes |  | Device class GUID. |
| `serviceName` | `string` | yes |  | Filter driver service name. |
| `position` | `string` | yes |  | upper or lower. |

## `remove_device_node`

Removes a device node by hardware ID and class GUID (nefcon --remove-device-node).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `hardwareId` | `string` | yes |  | Hardware ID of the node. |
| `classGuid` | `string` | yes |  | Device class GUID. |

## `remove_driver_store_package`

Removes driver store packages by original INF file name (for example mydriver.inf). Optional class GUID and service name narrow the match. nefcon offers no all-versions switch here.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infName` | `string` | yes |  | Original INF base name, no directory, for example mydriver.inf. |
| `classGuid` | `string` | no | `null` | Optional device class GUID to narrow the match. |
| `serviceName` | `string` | no | `null` | Optional driver service name to narrow the match. |

## `request_autologon_enable`

Starts a one-time consent request to enable Windows AutoLogon for userName (optional domain, optional logonCount, optional forceAutoLogon). Returns a URL. Display that full URL as a clickable link so a human can open it in their visible desktop browser, or launch that OS browser; do not fetch or open it in a headless, embedded, IDE, or automated browser, and do not ask for the password in chat. After they submit, call get_logon_request. Requires Vestigo:System:AllowAutoLogonChanges. The password is stored as an LSA private secret, never in appsettings.json, MCP results, or logs.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `userName` | `string` | yes |  | Account name, or DOMAIN\user. |
| `domain` | `string` | no | `null` | Domain or computer name. Omit for a local account. |
| `logonCount` | `int?` | no | `null` | Optional remaining automatic logons. Omit for persistent AutoLogon. |
| `forceAutoLogon` | `bool` | no | `false` | Ignore the Shift key that would skip AutoLogon. |

## `request_interactive_logon`

Starts a one-time consent request to sign in or unlock the console as userName from the Windows logon or lock screen. Returns a URL. Display that full URL as a clickable link so a human can open it in their visible desktop browser, or launch that OS browser; do not fetch or open it in a headless, embedded, IDE, or automated browser, and do not ask for the password in chat. After they submit, call get_logon_request. Requires Vestigo:System:AllowInteractiveLogon, the MSI Interactive logon feature, and a locked or logon-screen console. The password is sent only to LogonUI over a SYSTEM-only named pipe.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `userName` | `string` | yes |  | Account name, or DOMAIN\user. |
| `domain` | `string` | no | `null` | Domain or computer name. Omit for a local account. |

## `request_unlock_workstation`

Starts a one-time consent request to unlock the locked console. Omitting userName uses the locked console user. Returns a URL. Display that full URL as a clickable link so a human can open it in their visible desktop browser, or launch that OS browser; do not fetch or open it in a headless, embedded, IDE, or automated browser, and do not ask for the password in chat. After they submit, call get_logon_request. Requires Vestigo:System:AllowInteractiveLogon, the MSI Interactive logon feature, a locked console, and a connected LogonUI. The password is sent only to LogonUI over a SYSTEM-only named pipe.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `userName` | `string` | no | `null` | Account name, or DOMAIN\user. Omit to use the locked console user. |
| `domain` | `string` | no | `null` | Domain or computer name. Omit for a local account or when userName is omitted. |

## `reset_driver_verifier`

Runs verifier /reset and reads the saved settings back. This stays available when AllowDriverVerifier is false. A reboot is required before the clear takes effect. Vestigo does not reboot.

No parameters.

## `resolve_binary_symbols`

Reads the CodeView PDB identity from each .sys, .dll, or .exe under a Files root with Read access, then resolves it through the symbol cache, trace input roots, and the configured symbol server. Returns per-binary origin, local PDB path, and diagnostics.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `binaryPaths` | `string[]` | yes |  | Absolute or root:relative paths of .sys, .dll, or .exe files. |

## `restart_device`

Restarts a device (remove and re-enumerate) by instance ID, for example after installing a filter driver.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `instanceId` | `string` | yes |  | Device instance ID, for example ROOT\SYSTEM\0001. |

## `restart_service`

Stops a service (waiting for Stopped) and starts it again (waiting for Running). Dependents stopped by stopDependents are not restarted.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Service name. |
| `stopDependents` | `bool` | no | `false` | Also stop running dependent services first. |
| `timeoutSeconds` | `int` | no | `30` | Seconds to wait for each phase, 1 to 300. |

## `restore_config_snapshot`

Writes snapshot bytes back through the file deployer and registry values back through the registry writer. An entry that was absent is deleted when the live file or value exists. A non-empty expectedCurrentHashes map (SHA-256 or absent), keyed by the requested or full file path or by registry keyPath::valueName (optional ::32 or ::64), leaves an entry untouched when the live hash does not match unless force is true. A view-qualified registry hash wins over an unqualified one. A legacy keyPath\valueName key is used only when it matches one value in one view. A legacy key ending in \32 or \64 does not also match a different value whose name ends in \32 or \64. A selected entry omitted from that map conflicts. An omitted or empty map is a normal rollback. The registry hash check is a pre-write read: RegSetValueExW and RegDeleteValueW have no compare-and-swap. Registry writes re-check AllowSnapshotRestore, WriteAllowedPrefixes, and the deny list, and refuse symbolic links. restorePermissions reapplies a captured file security descriptor. verify re-reads file bytes and permissions, or registry existence, type, and SHA-256. Inspect each item status: an earlier entry may already be restored when a later one conflicts or fails.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Snapshot name. |
| `paths` | `string[]` | no | `null` | Requested or full paths to roll back. A registry value is keyPath::valueName, with optional ::32 or ::64. An empty value name (keyPath:: or keyPath::::32) is the default value. A legacy keyPath\valueName selector is accepted only when it matches one value in one view. Omit to roll back every entry. An empty list is rejected. |
| `expectedCurrentHashes` | `Dictionary<string, string>` | no | `null` | Expected live SHA-256, or absent when the target should be missing, keyed by requested or full file path or by registry keyPath::valueName. An empty value name (keyPath:: or keyPath::::32) is the default value. A legacy key matches one value in one view. |
| `force` | `bool` | no | `false` | Restore even when the live hash does not match expectedCurrentHashes. |
| `restorePermissions` | `bool` | no | `false` | Reapply the security descriptor captured with the snapshot. |
| `verify` | `bool` | no | `true` | Re-read the live file and report whether bytes and permissions match the snapshot. |

## `restore_desktop_session`

Switches the input desktop back to the one recorded before this session was activated, when this session is still the input desktop. If the user or another session has since changed the input desktop, the call returns input_desktop_changed and does not switch. Refuses while a secure desktop is active. Requires Vestigo:Desktop:AllowDesktopSessions.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Managed desktop session id. |

## `restore_display_layout_transaction`

Applies the snapshot taken before the transaction and reads the topology again. RestorationVerified is true only when the fingerprint matches. A failed restore stays open and blocks another transaction. The restore is written to the display database so a temporary test layout cannot return at logoff. Requires Vestigo:Desktop:AllowDisplayLayoutChanges.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Transaction id. |

## `restore_window_placement`

Restores a placement saved by set_window_client_rect. The window and process identity are checked again. SetWindowPlacement can let Windows activate the window; Vestigo does not call SetForegroundWindow. Achieved is true only when the measured normal rectangle matches the saved one. The token is rejected when the desktop session, process, or window identity does not match the saved placement. Requires Vestigo:Desktop:AllowWindowPlacement.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `token` | `string` | yes |  | Token returned by set_window_client_rect. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id used when the placement was saved. Omit for the default desktop. |

## `run_powershell`

Runs PowerShell as a job in the Processes module. script is inline text (at most 512 KiB) or scriptPath is a file under a root with Execute access; the two are mutually exclusive. parameters are a JSON object passed on stdin and splatted for a script file, or exposed as $VestigoParams for inline script. Stdin keeps submitted payloads out of the PowerShell command line, disk, and Vestigo's launch log, though PowerShell logging policies can still record scripts and parameters and job spools retain anything the script emits. runtime is auto (pwsh, then Windows PowerShell 5.1), pwsh, or windowsPowerShell. outputMode text formats the success pipeline to stdout; json returns those objects as Data (parsed JSON, not a string) and leaves Write-Host on stdout. errorAction is continue or stop. context, elevated, desktopSessionId, and sessionId match run_process, including Vestigo:Processes:AllowSessionTargeting. timeoutSeconds is the execution limit (clamped to 1..600, default 60). wait is seconds to wait (clamped to 0..300, default 30); 0 returns after launch is observed.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `script` | `string` | no | `null` | Inline PowerShell script. Mutually exclusive with scriptPath. At most 512 KiB of UTF-8. |
| `scriptPath` | `string` | no | `null` | Script file under a root with Execute access (name:relative\path or absolute). Mutually exclusive with script. |
| `parameters` | `Dictionary<string, JsonElement>` | no | `null` | JSON object passed on stdin. Script files receive it as splatted parameters. Inline scripts read $VestigoParams. Never interpolated into the command line. |
| `runtime` | `string` | no | `auto` | auto (default: pwsh, then Windows PowerShell 5.1), pwsh, or windowsPowerShell. |
| `outputMode` | `string` | no | `text` | text (default) formats pipeline output to stdout. json returns it as Data and leaves Write-Host on stdout. |
| `jsonDepth` | `int` | no | `4` | ConvertTo-Json depth for outputMode json. Clamped to 1..16. |
| `errorAction` | `string` | no | `continue` | continue (default) or stop. Sets $ErrorActionPreference. |
| `context` | `string` | no | `service` | 'service' (default) or 'interactive'. |
| `sessionId` | `int?` | no | `null` | Interactive only: target an explicit WTS session id. Requires Vestigo:Processes:AllowSessionTargeting. Refused together with desktopSessionId before that gate is checked. |
| `elevated` | `bool` | no | `false` | Interactive only: run with the elevated linked token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id from create_desktop_session. Requires context interactive. Cannot be combined with sessionId. |
| `workingDirectory` | `string` | no | `null` | Working directory under a root with Read access. Defaults to the PowerShell executable's directory. |
| `env` | `Dictionary<string, string>` | no | `null` | Environment variable overrides. |
| `timeoutSeconds` | `int` | no | `60` | Execution limit in seconds. Clamped to 1..600. The process tree is killed and the job fails with execution_timed_out. |
| `wait` | `int` | no | `30` | Seconds to wait (clamped to 0..300) before returning. 0 returns after launch is observed. |

## `run_process`

Starts a process as a job. path is a file under a root with Execute access (name:relative\path or absolute), or a bare name such as cmd.exe when AllowPathLookup is enabled. .ps1 files run through pwsh.exe, else powershell.exe. context 'service' runs as the Vestigo service account; 'interactive' runs as the console user on winsta0\default unless desktopSessionId selects a managed test desktop or sessionId targets an explicit Windows session (requires Vestigo:Processes:AllowSessionTargeting). elevated: true uses the linked administrator token. The result reports the process id, Windows session, window station, desktop, and elevation actually used. stdout and stderr go to separate job spools. outputStream selects the tail returned when wait > 0. timeoutSeconds is an execution limit. wait > 0 waits that many seconds and returns the output tail; wait 0 returns after launch is observed, including an immediate launch failure.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Executable or script path, or a bare name resolved from PATH. |
| `args` | `string[]` | no | `null` | Command-line arguments, one array element per argument. |
| `workingDirectory` | `string` | no | `null` | Working directory under a root with Read access. Defaults to the executable's directory. |
| `env` | `Dictionary<string, string>` | no | `null` | Environment variable overrides. |
| `context` | `string` | no | `service` | 'service' (default) or 'interactive'. |
| `elevated` | `bool` | no | `false` | Interactive only: run with the elevated linked token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id from create_desktop_session. Requires context interactive. Omit to keep winsta0\default. |
| `sessionId` | `int?` | no | `null` | Interactive only: target an explicit WTS session id from list_logon_sessions (including active RDP or disconnected user sessions). Requires Vestigo:Processes:AllowSessionTargeting. Never reconnects, unlocks, or elevates silently. |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns after launch is observed. |
| `timeoutSeconds` | `int?` | no | `null` | Execution limit in seconds, from 1 to 3600. The process tree is killed and the job fails with execution_timed_out. |
| `outputStream` | `string` | no | `combined` | Stream returned when wait > 0: combined, stdout, or stderr. |

## `run_scheduled_task`

Starts a task now. It runs as the task's own principal (often SYSTEM), not as the Vestigo service account. Requires Vestigo:ScheduledTasks:AllowChanges. wait > 0 waits that many seconds for it to finish and returns the last result.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |
| `arguments` | `string[]` | no | `null` | Optional parameters passed to the task's actions (replace $(Arg0), $(Arg1), ...). |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns immediately. |

## `sample_performance_counters`

Samples English PDH counters over a bounded window and returns min/avg/p50/p95/p99/max per counter. preset is overview, storage, cpu, memory, network, network_rss, or hypervisor. paths may add extra English PDH paths. Duration is clamped by Vestigo:Performance:MaxSampleDuration. Interval is at least MinSampleIntervalMilliseconds.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `preset` | `string` | no | `overview` | Curated preset: overview, storage, cpu, memory, network, network_rss, or hypervisor. |
| `paths` | `string[]` | no | `null` | Optional extra English PDH paths, for example \\Processor(_Total)\\% DPC Time. |
| `durationSeconds` | `int` | no | `5` | Sampling window in seconds. |
| `intervalMs` | `int` | no | `1000` | Sampling interval in milliseconds. |

## `sample_process_metrics`

Takes a bounded delta snapshot of process CPU, disk/I/O bytes and ops, page faults, working set, private bytes, handle/thread/GDI/USER counts, priority class, and EcoQoS/Efficiency Mode. PID 0 and 4 are omitted.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `durationSeconds` | `int` | no | `2` | Sampling window in seconds. |
| `pid` | `int?` | no | `null` | Optional process id. Omit to rank the busiest processes. |
| `name` | `string` | no | `null` | Optional case-insensitive process-name substring. |
| `limit` | `int` | no | `20` | Maximum processes to return. |

## `scan_etl_metadata`

Lists distinct PDB identities referenced by one or more ETL files. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `etlPaths` | `string[]` | yes |  | ETL paths inside an allowed input root. |

## `search_text`

Searches a text file, or every file under a directory, inside a root with Read access using the bundled ripgrep, and returns only the matching lines (plus optional context). Use it to filter large or numerous log and trace files on the machine instead of downloading or tailing them. The pattern is a Rust regular expression unless fixedStrings is true. Hidden files are searched, .gitignore rules are not applied, symbolic links and junctions are not followed, and binary files are skipped. UTF-8 and UTF-16 files with a byte order mark are decoded. Results are bounded by Vestigo:Logs (lines returned, context lines, line length, run time); truncated or timedOut is true when a bound stopped the search early, so narrow the pattern, path or globs and retry.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pattern` | `string` | yes |  | Regular expression (or literal text with fixedStrings) to look for. A line matches when any part of it matches. |
| `path` | `string` | yes |  | File or directory: root:relative\path or an absolute path inside a root. A directory is searched recursively. |
| `fixedStrings` | `bool` | no | `false` | Treat the pattern as literal text instead of a regular expression. |
| `ignoreCase` | `bool` | no | `false` | Match case-insensitively. Default is case-sensitive. |
| `wholeWord` | `bool` | no | `false` | Only match whole words. |
| `contextBefore` | `int` | no | `0` | Lines of context to return before each match. Clamped to Vestigo:Logs:MaxSearchContextLines. |
| `contextAfter` | `int` | no | `0` | Lines of context to return after each match. Clamped to Vestigo:Logs:MaxSearchContextLines. |
| `maxMatchesPerFile` | `int?` | no | `null` | Stop searching each file after this many matching lines. |
| `globs` | `string[]` | no | `null` | Optional file-name globs applied below a directory, for example *.log or !*.old.log. A leading ! excludes. Matched case-insensitively against the path. |

## `send_input`

Injects mouse and keyboard input as the console user. actions run in order: move, click (button, count), down, up, scroll (deltaY notches down, deltaX right), drag (x,y to toX,toY), type (text as Unicode characters by default; inputMode "keys" types virtual keys from the keyboard layout of the window that receives them; an unsupported character returns its position and sends nothing for that action; a different receiving-window layout during the action is layout_changed, and a Caps Lock change is caps_lock_changed; either sends no further characters), key (a key or chord such as enter, ctrl+c, alt+f4, win+r) and wait (milliseconds). A point is elementId from inspect_screen or find_on_screen, or x and y: in the pixels of the returned image when captureId is set, otherwise absolute virtual-screen physical pixels. focusWindow (hex handle from list_windows) is brought to the foreground first. requireFocus defaults to false. When true, focusWindow is required and must be the foreground window in that session immediately before the first input submission and before every later submission, including after waits. A mismatch or a closed window before any event is submitted returns injection.status rejected, the requested and actual HWNDs, and submittedEvents 0. If focus is lost after events were submitted, the batch stops, injection.status is partial, and keys or buttons this batch still holds are released. focusActual is the foreground window from the check that stopped the batch. Cleanup retries a release SendInput did not fully accept. If a held input remains down, stopReason reports the accepted release count. Calls that target the same input desktop run one at a time until the helper exits, including those releases. Windows can change the foreground between that check and SendInput, and a mouse click still goes to the window under the pointer. injection.status submitted means SendInput accepted the events into the input stream. injection.timing is captured in the helper around the first and last native submission that accepted events: utc, qpcTicks and qpcFrequency for the same host. Tick values are decimal strings so they stay exact. The interval excludes helper startup, RPC, trailing waits and observe delays. Cleanup releases are inside the interval when includesCleanupReleases is true. A rejection before any submission omits timing. click and key accept holdMilliseconds. Any action accepts delayAfterMilliseconds. observe:true waits observeDelayMs, then compares a fresh inspect_screen result with one taken before the input, except when injection.status is rejected. response.status observed means the screen, window, or elements changed. A submitted injection is not an observed application response. observe needs Vestigo:Desktop:AllowScreenshots. observeMode 'full' (default) compares pixels, window bounds and title, and UI Automation and OCR elements. 'pixels' skips UI Automation and OCR in both inspections and compares pixels only: observed when they changed, no-response when they did not, inconclusive when the comparison failed. observeCropX, observeCropY, observeCropWidth and observeCropHeight (all four, unscaled physical pixels relative to the window, observeWindowHandle required) crop both inspections the same way as inspect_screen, clip a partial overlap, and the returned captureId and image coordinates match the effective crop. The crop never changes where input goes. desktopSessionId sends input to that managed desktop only when it is already the input desktop and does not activate it. Cannot reach the secure desktop (UAC prompt, lock screen, Ctrl+Alt+Del) and cannot reach elevated windows unless elevated=true. Requires Vestigo:Input:AllowInput. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `actions` | `List<InputActionSpec>` | yes |  | Actions to perform in order. |
| `captureId` | `string` | no | `null` | captureId that element ids and x,y refer to. |
| `focusWindow` | `string` | no | `null` | Hex window handle from list_windows to focus first. |
| `requireFocus` | `bool` | no | `false` | When true, focusWindow must be the foreground window immediately before every submission. Default false. |
| `observe` | `bool` | no | `false` | Return a fresh inspect_screen result after the actions. |
| `observeDelayMs` | `int` | no | `300` | Milliseconds to wait before observing, 0 to 5000. Default 300. |
| `observeWindowHandle` | `string` | no | `null` | Observe only: window handle to inspect instead of the whole desktop. |
| `imageMode` | `string` | no | `annotated` | Observe only: 'annotated' (default), 'raw' or 'none'. |
| `maxEdge` | `int` | no | `1280` | Observe only: longest edge of the returned image, 320 to 3840. |
| `observeMode` | `string` | no | `full` | Observe only: 'full' (default) keeps OCR, UI Automation and window comparison. 'pixels' compares pixels only and skips OCR and UI Automation. |
| `observeCropX` | `int?` | no | `null` | Observe only: window-relative crop left in unscaled physical pixels. Pass the other three crop fields and observeWindowHandle too. Does not affect input. |
| `observeCropY` | `int?` | no | `null` | Observe only: window-relative crop top in unscaled physical pixels. |
| `observeCropWidth` | `int?` | no | `null` | Observe only: window-relative crop width in physical pixels. Must be greater than zero. |
| `observeCropHeight` | `int?` | no | `null` | Observe only: window-relative crop height in physical pixels. Must be greater than zero. |
| `elevated` | `bool` | no | `false` | Use the elevated token, needed to reach elevated windows. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. The session must already be the input desktop. |

## `set_default_audio_endpoint`

Sets the default audio playback or recording endpoint. role 'default' is Windows' Default Device (console and multimedia). 'communications' is the Default Communication Device. 'all' sets both. The flow follows from the endpoint id. Requires Vestigo:Audio:AllowSetDefault. The result lists endpoints of the same flow so the new defaults can be confirmed.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Endpoint id from list_audio_endpoints. |
| `role` | `string` | no | `default` | 'default' (Default Device), 'communications' (Default Communication Device) or 'all'. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |

## `set_driver_verifier`

Saves standard Driver Verifier flags for 1 to 8 named .sys drivers. Requires Vestigo:Diagnostics:AllowDriverVerifier and iUnderstandVerifierCanBugcheck. Omitting flags uses /standard. There is no /all mode, and kernel images are refused. The saved settings are read back. A reboot is required and is not performed.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `drivers` | `List<string>` | yes |  | Driver image names, such as contoso.sys. 1 to 8. No paths or wildcards. |
| `flags` | `List<string>` | no | `null` | Standard flag names. Omit them to use verifier /standard. |
| `iUnderstandVerifierCanBugcheck` | `bool` | no | `false` | Must be true. Verifier can bugcheck after the next boot. |

## `set_environment_variable`

Changes a persistent environment variable and broadcasts WM_SETTINGCHANGE. Machine scope is a machine-wide configuration change. Names in Vestigo:Environment:ProtectedNames are refused. Append and prepend treat the value as ';'-separated entries and skip entries already present. The value is not echoed back.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `scope` | `string` | yes |  | Scope: machine, user, or process. Process only affects the Vestigo service and its children. |
| `name` | `string` | yes |  | Variable name. |
| `operation` | `string` | yes |  | Operation: set, unset, append, or prepend. |
| `value` | `string` | no | `null` | Value or list entries. Ignored for unset. |
| `expand` | `bool` | no | `false` | Write REG_EXPAND_SZ so %VAR% references are expanded by readers. List operations keep an existing REG_EXPAND_SZ kind. |

## `set_service_start_type`

Sets the start type: boot, system, auto, demand or disabled. boot and system are only valid for drivers.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Service name. |
| `startType` | `string` | yes |  | boot, system, auto, demand or disabled. |

## `set_test_signing`

Sets BCDE_LIBRARY_TYPE_ALLOW_PRERELEASE_SIGNATURES on the default boot entry. Requires Vestigo:System:AllowBootConfigurationChanges. Refused with secure_boot_enabled when turning test signing on unless Secure Boot is known to be disabled. Does not reboot; the running kernel changes only after a restart. Never logs secrets.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `enabled` | `bool` | yes |  | true to enable test signing, false to disable it. |

## `set_uac`

Sets the UAC slider level: always, default, noDim, never, or disabled. Requires Vestigo:System:AllowUacChanges. custom is not accepted. disabled writes only EnableLUA and needs a reboot; it also breaks UWP and Store apps until UAC is turned back on. Slider-only changes keep EnableLUA on. Does not reboot. Never logs secrets.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `level` | `string` | yes |  | UAC level: always, default, noDim, never, or disabled. |

## `set_whql_developer_test_mode`

Sets the kernel WHQL developer test mode policy that allows traditional cross-signed drivers. Requires Vestigo:System:AllowBootConfigurationChanges. Availability depends on the Windows build. Does not reboot.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `enabled` | `bool` | yes |  | true to enable WHQL developer test mode, false to disable it. |

## `set_window_client_rect`

Moves and sizes a window so its client area matches x,y,width,height in physical virtual-screen pixels. The call accounts for the window's current decorations and DPI, then measures the result. Achieved is true only when the measured client rectangle matches. Windows or the application may alter the request; that is reported instead of being treated as success. Activation and Z-order are preserved by SetWindowPos flags. savePlacement stores the previous placement for restore_window_placement. The token does not survive a service restart and is bound to the desktop session that saved it. Requires Vestigo:Desktop:AllowWindowPlacement. desktopSessionId targets a managed desktop without activating it. context service changes a window in the service session; interactive changes the console user's window and needs an elevated helper for an elevated window.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `windowHandle` | `string` | yes |  | Hex window handle from list_windows. |
| `x` | `int` | yes |  | Client left in physical screen pixels. |
| `y` | `int` | yes |  | Client top in physical screen pixels. |
| `width` | `int` | yes |  | Client width in physical screen pixels. |
| `height` | `int` | yes |  | Client height in physical screen pixels. |
| `coordinateSpace` | `string` | no | `physical-screen-pixels` | Must be physical-screen-pixels. |
| `expectedPid` | `int?` | no | `null` | Owner pid. A different owner fails before the window is moved. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Process start time. A different process fails before the window is moved. |
| `savePlacement` | `bool` | no | `false` | Save the current placement and return a restore token. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Omit for the console user's default desktop. The desktop is not activated. |

## `snapshot_display_layout`

Captures every CCD path, including inactive ones. topology is single, clone, extend, mixed, or inactive, from source identity. Each path keeps raw path flags, source and target mode indexes, desktop-image size, signal size, and EDID identity when Windows says the ids are valid. Restore applies and compares active paths only. Each path is identified by its monitor device path, connector instance, adapter LUID, and target id. GDI device names such as \\.\DISPLAY1 are included as operational names and are not stable across hotplug. Coordinates are physical screen pixels. This does not change the displays. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `elevated` | `bool` | no | `false` | Use the elevated token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id the helper runs on. Omit for winsta0\default. The desktop is not activated. |

## `stage_kernel_dump`

Copies one kernel dump selected by the id from list_kernel_dumps into a new .dmp file in a root with Write access. Requires Vestigo:Diagnostics:AllowKernelDumpStaging. The caller does not supply the source path. The source must be no larger than Vestigo:Diagnostics:MaxDumpBytes, and the output volume must keep Vestigo:Diagnostics:MinDumpFreeBytes free after the copy. The job output is the byte count and SHA-256, never dump bytes. When the job has finished, the result includes a one-time download ticket from the existing file transfer path when the output root also has Read access. wait > 0 waits that many seconds.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | memory, dedicated, or minidump/<file>.dmp from list_kernel_dumps. |
| `output` | `string` | yes |  | New .dmp path in a root with Write access. |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns the job immediately. |

## `start_capture`

Starts a managed realtime WPP capture. Events are spooled locally; use read_capture (with waitSeconds to follow live) to read them. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pdbPaths` | `string[]` | no | `null` | PDB paths whose WPP control GUIDs should be enabled. |
| `tmfPaths` | `string[]` | no | `null` | TMF paths used only for message decoding. |
| `binaryPaths` | `string[]` | no | `null` | Installed .sys, .dll, or .exe paths; their matching PDBs are resolved and treated as pdbPaths. |
| `providerIds` | `string[]` | no | `null` | Additional ETW provider GUIDs. |
| `level` | `string` | no | `Verbose` | Trace level: None, Critical, Error, Warning, Information, or Verbose. |
| `matchAnyKeyword` | `string` | no | `null` | Match-any keyword bitmask. Omit for all keywords. |
| `matchAllKeyword` | `string` | no | `null` | Match-all keyword bitmask. Omit for no match-all filter. |
| `duration` | `string` | no | `null` | Maximum capture duration, for example 00:05:00. Capped by server configuration. |

## `start_debug_capture`

Starts the single DebugViewConsole capture of OutputDebugString messages. Events are spooled locally; use read_debug_output (with waitSeconds to follow live) to read them. A successful launch returns Running or Failed and does not guarantee the capture is ready; another DebugView instance can still fail the capture with dbwin_in_use after launch. A second start fails with capture_busy until the running capture is stopped.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `includeMessages` | `string[]` | no | `null` | Substring include filters passed to DebugViewConsole -i. Case-insensitive. Omit to capture every message. |
| `excludeMessages` | `string[]` | no | `null` | Substring exclude filters passed to DebugViewConsole -e. Case-insensitive. |
| `includeProcesses` | `string[]` | no | `null` | Process-name include filters passed to DebugViewConsole --include-process. |
| `excludeProcesses` | `string[]` | no | `null` | Process-name exclude filters passed to DebugViewConsole --exclude-process. |
| `duration` | `string` | no | `null` | Maximum capture duration, for example 00:05:00. Capped by Vestigo:DebugOutput:MaxDuration. |

## `start_display_layout_transaction`

Validates and applies a layout for targets that are already active. The original topology is saved before the change. persistent defaults to false and is the only way the change is also written to the display database. Only one transaction can be open. Cancellation of this call attempts to restore the original layout. A later client disconnect does not, because MCP is stateless; the lease restores it. Service shutdown and the next service start also attempt restore. External display changes are reported and cannot be blocked. Windows lets only the input desktop change the display configuration (otherwise SetDisplayConfig fails with access denied, native error 5). While a managed desktop is active, pass its desktopSessionId so the change runs there; an inactive session is refused with unsupported_on_inactive_desktop and nothing is switched. The transaction remembers the desktop; observe and restore run on whichever desktop is the input desktop when they start (observe looks again after a failed sample), the default desktop when no managed one is. This tool does not create or remove virtual displays. Requires Vestigo:Desktop:AllowDisplayLayoutChanges.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `targets` | `List<DisplayTargetChange>` | yes |  | Active targets to reposition or change mode. Identity must match snapshot_display_layout. |
| `persistent` | `bool` | no | `false` | Write the change to the display database. Leave false for a temporary test layout. |
| `elevated` | `bool` | no | `false` | Use the elevated token. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id that is the input desktop. Omit for winsta0\default, which Windows refuses while a managed desktop is active. Nothing is switched. |

## `start_remote_debugger`

Starts msvsmon.exe with /nostatus /silent /nofirewallwarn, /port, /timeout and the chosen authentication. Default context is 'interactive' (the console user's desktop), so attach rights match that user. auth 'windows' (default) authenticates callers; allowUsers adds /allow entries. auth 'none' disables authentication completely and requires iUnderstandNoAuthIsInsecure: true. Refuses a second instance on the same port. Connect Visual Studio to <host>:<port> afterwards.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `version` | `string` | yes |  | '2022' or '2026'. |
| `arch` | `string` | no | `x64` | 'x64' (default), 'arm64' or 'x86'. |
| `port` | `int?` | no | `null` | TCP port; defaults to Vestigo:RemoteDebugger:DefaultPort (4026). |
| `timeoutSeconds` | `int` | no | `3600` | Seconds msvsmon waits without a connection before exiting, 30 to 86400. |
| `auth` | `string` | no | `windows` | 'windows' (default) or 'none'. |
| `iUnderstandNoAuthIsInsecure` | `bool` | no | `false` | Required to be true when auth is 'none'. Acknowledges that anyone reaching the port can run code. |
| `allowUsers` | `string[]` | no | `null` | Windows users allowed to connect (DOMAIN\user or user@domain), each passed as /allow. Only with auth 'windows'. |
| `context` | `string` | no | `interactive` | 'interactive' (default) or 'service'. |
| `elevated` | `bool` | no | `false` | Interactive only: run with the elevated linked token so elevated processes can be debugged. |

## `start_self_update`

Launches the packaged Vicius updater with --silent-update so it downloads and installs the signed Buildbot MSI without UI. Requires Vestigo:Updates:AllowSelfUpdate and the Automatic updates feature. The updater copies itself to TEMP and exits 207 before the MSI stops this service; the MCP session will drop. dryRun returns the planned command only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `dryRun` | `bool` | no | `false` | Return the planned updater command without running it. |

## `start_service`

Starts a service or driver and waits until it is running. Starting an unsigned driver may fail unless test-signing is enabled.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Service name. |
| `arguments` | `string[]` | no | `null` | Optional start arguments passed to the service. |
| `timeoutSeconds` | `int` | no | `30` | Seconds to wait for Running, 0 to 300. 0 returns without waiting. |

## `start_window_event_capture`

Captures window creation, destruction, show, hide, foreground, and location changes, plus exit of the selected process. A process filter includes windows that process creates later and does not include child processes. A window handle without a process filter follows only that window. Events are observed; geometry and DPI are sampled when an event arrives. DPI changes are comparisons of samples, not WM_DPICHANGED. Process exit has no inferred cause. WinEvent does not report how many events it dropped before delivery; dropped counts only the helper queue. The capture keeps running after this call returns. Read it with read_window_event_capture and stop it with stop_window_event_capture. A stateless client disconnect does not stop it. Service shutdown does. desktopSessionId follows windows on that managed desktop without activating it. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `windowHandle` | `string` | no | `null` | Hex window handle. Omit to follow a process. |
| `pid` | `int?` | no | `null` | Process id. Later windows from this process are included; child processes are not. |
| `expectedStartTime` | `DateTimeOffset?` | no | `null` | Start time from list_processes. Required to prove the pid was not reused when it can be read. |
| `durationSeconds` | `int` | no | `30` | Seconds to capture, from 1 to Vestigo:Desktop:MaxWindowEventDuration. |
| `elevated` | `bool` | no | `false` | Use the elevated token for the helper. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Events are observed on that desktop without activating it. |

## `stat_path`

Returns metadata for a file or directory: size, times, optional SHA-256, PE version info and Authenticode status for exe/dll/sys files. Signature status is Signed, Unsigned, Invalid, Untrusted, or Unavailable, with source embedded, catalog, or none. Catalog-signed files are not reported as Unsigned. Verification uses cache-only revocation and does not contact the network.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Path as root:relative\path or an absolute path inside a root with Read access. |
| `computeSha256` | `bool` | no | `false` | Compute the SHA-256 of a file. |

## `stop_capture`

Stops a capture. For managed captures this also stops the ETW session; for attached captures it only detaches.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |

## `stop_debug_capture`

Stops the DebugViewConsole capture. Sends Ctrl+C, then kills the process tree if it does not exit.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `captureId` | `string` | yes |  | Capture identifier. |

## `stop_remote_debugger`

Stops msvsmon.exe by pid, or every instance started by Vestigo (all: true). Tries a graceful close, waits gracefulTimeoutSeconds, then kills the process. Only msvsmon.exe processes are accepted.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pid` | `int?` | no | `null` | Process id of an msvsmon.exe. |
| `all` | `bool` | no | `false` | Stop all instances started by Vestigo. |
| `gracefulTimeoutSeconds` | `int` | no | `5` | Seconds to wait after the graceful close before killing, 0 to 120. |

## `stop_scheduled_task`

Stops all running instances of a task. Requires Vestigo:ScheduledTasks:AllowChanges.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | Task path such as \Vendor\Nightly. |

## `stop_service`

Stops a service or driver and waits until it is stopped.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | `string` | yes |  | Service name. |
| `stopDependents` | `bool` | no | `false` | Also stop running dependent services first. |
| `timeoutSeconds` | `int` | no | `30` | Seconds to wait for Stopped, 0 to 300. 0 returns without waiting. |

## `stop_window_event_capture`

Stops a window-event capture and unhooks its helper. Already-stopped captures return their final state.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Capture id. |

## `stop_wpr_trace`

Stops an active Vestigo-owned WPR recording and flushes the .etl file.

No parameters.

## `tail_text_file`

Returns the last lines of a text file under a root with Read access. The file is opened with shared access so active logs can be read. Encoding is detected from a UTF-8 or UTF-16 byte order mark, otherwise UTF-8. Returns a cursor for read_text_file_since.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File path: root:relative\path or an absolute path inside a root. |
| `lines` | `int` | no | `100` | Number of lines to return. Clamped to MaxTailLines. |
| `maxBytes` | `int?` | no | `null` | Maximum bytes to examine from the end of the file. Clamped to MaxTailBytes. |

## `take_screenshot`

Captures a PNG of the console user's desktop. target 'desktop' (default) is the virtual screen across all monitors; 'display' is one GDI display (display='primary' or \\.\DISPLAYn from list_displays); 'window' is one top-level window (windowHandle from list_windows, or pid/processName/titleRegex that must match exactly one visible window); 'region' is x,y,width,height in the same physical-pixel coordinates list_displays reports. Returns a downscaled preview as MCP image content for the model (maxEdge, default 1920; 0 omits it) plus JSON metadata. That image block may not be shown to the user. share:true also returns a short-lived, single-use URL and resource link for the same preview so the user can open and copy it; present that URL and do not fetch it first. saveTo stores the full-resolution PNG in a root with Write access (root:relative\file.png) and adds a download link (one-time ticket when API tokens are configured). Do not use fetch_file to export a screenshot. Requires Vestigo:Desktop:AllowScreenshots. desktopSessionId launches the capture on that managed desktop and does not activate it. A desktop, display, or region capture returns unsupported_on_inactive_desktop until activate_desktop_session. A window capture is best-effort while inactive. Interactive session only.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `target` | `string` | no | `desktop` | 'desktop' (default), 'display', 'window' or 'region'. |
| `display` | `string` | no | `null` | GDI device name such as \\.\DISPLAY2, or 'primary'. Required for target 'display'. |
| `windowHandle` | `string` | no | `null` | Hex window handle from list_windows (0x...). |
| `pid` | `int?` | no | `null` | Process id of the window to capture. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. |
| `titleRegex` | `string` | no | `null` | .NET regular expression matched against window titles (case-insensitive). |
| `x` | `int?` | no | `null` | Region left, virtual-screen physical pixels. |
| `y` | `int?` | no | `null` | Region top, virtual-screen physical pixels. |
| `width` | `int?` | no | `null` | Region width in physical pixels. |
| `height` | `int?` | no | `null` | Region height in physical pixels. |
| `includeCursor` | `bool` | no | `false` | Draw the mouse cursor on the capture. |
| `maxEdge` | `int` | no | `1920` | Longest edge of the inline preview in pixels. 0 omits the preview. Default 1920. |
| `saveTo` | `string` | no | `null` | Optional destination as root:relative\file.png. Needs Write access. |
| `overwrite` | `bool` | no | `false` | Replace an existing saveTo file. |
| `share` | `bool` | no | `false` | When true, also return a short-lived single-use URL for the downscaled preview so a person can open and copy it. The MCP image block is for the model and may not appear in chat. Present the share URL and do not fetch it. Needs maxEdge above 0. |
| `elevated` | `bool` | no | `false` | Interactive only: use the elevated token when capturing as the console user. |
| `desktopSessionId` | `string` | no | `null` | Managed desktop session id. Desktop, display, and region captures need that session to be the input desktop. |

## `test_endpoint`

Observes one destination from Vestigo's own network context, which can differ from an application's routing, proxy, or credentials. protocol 'dns' resolves the host, 'tcp' also connects, 'tls' also performs a TLS handshake with certificate name and chain validation, and 'udp' sends one datagram. udp outcome 'sent' does not prove the peer is reachable: a blocked UDP port can fail silently. stun true, only with udp, sends one STUN binding request and waits for a matching response. A missing response is not a firewall block. The mapped address is unauthenticated. quic returns protocol_unsupported. The direct probe contacts only the host and port given here, and only when that host, or that host and port, is listed in Vestigo:Diagnostics:AllowedProbeDestinations. TLS chain building may also contact Authority Information Access issuer servers. Revocation checks may contact revocation servers when Vestigo:Diagnostics:AllowOnlineRevocation is enabled. timeoutMs is capped by Vestigo:Diagnostics:MaxEndpointProbeDuration, and a udp call is also capped by Vestigo:Diagnostics:MaxUdpProbeDuration. A udp datagram is at most Vestigo:Diagnostics:MaxUdpPayloadBytes. includeResolvedAddress reports the addresses used. A TCP result is not a measure of media quality, jitter, or loss. No payloads, headers, or credentials are read. Optional timing fields report DNS, TCP connect, TLS handshake, and STUN RTT in milliseconds when those stages ran. Requires Vestigo:Diagnostics:AllowNetworkProbes.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `host` | `string` | yes |  | Host name or IP address. Not a URL. |
| `port` | `int` | yes |  | Port, 1-65535. Ignored for protocol 'dns' except for the allow-list match. |
| `protocol` | `string` | no | `tcp` | 'dns', 'tcp', 'tls', or 'udp'. 'quic' is refused. |
| `timeoutMs` | `int` | no | `5000` | Budget in milliseconds. Capped by Vestigo:Diagnostics:MaxEndpointProbeDuration. UDP is also capped by MaxUdpProbeDuration. |
| `includeResolvedAddress` | `bool` | no | `false` | Include resolved addresses in the result. |
| `stun` | `bool` | no | `false` | With protocol udp, send one STUN binding request and wait for a matching response. |

## `uninstall_driver`

Uninstalls the driver described by an INF inside a readable root (nefcon --uninstall-driver).

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `infPath` | `string` | yes |  | INF path inside an allowed root. |

## `uninstall_filter_driver`

Removes a class filter and its driver service. With infPath it also purges that driver store package; allVersions then purges every version of it.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `classGuid` | `string` | yes |  | Device class GUID the filter is registered in. |
| `serviceName` | `string` | yes |  | Filter driver service name. |
| `position` | `string` | yes |  | upper or lower. |
| `infPath` | `string` | no | `null` | Optional INF path inside an allowed root whose driver store package is also removed. |
| `allVersions` | `bool` | no | `false` | Remove all versions of the driver store package. Needs infPath. |

## `uninstall_software`

Silently uninstalls a machine-scope program as a job. MSI uses msiexec /x /qn; EXE installers use QuietUninstallString or known switches for Burn, Inno Setup and NSIS; other installers are refused. Requires Vestigo:Software:AllowUninstall. dryRun returns the planned command only. wait > 0 waits that many seconds and returns the outcome.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `id` | `string` | yes |  | Entry id from list_installed_software. |
| `dryRun` | `bool` | no | `false` | Return the planned command without running it. |
| `wait` | `int` | no | `0` | Seconds to wait (0 to 300) before returning. 0 returns the job immediately. |

## `validate_decoding_sources`

Loads PDB and TMF files and reports whether they can decode WPP messages. See get_trace_settings for allowed roots.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `symbolPaths` | `string[]` | yes |  | PDB and TMF paths inside an allowed input root. |

## `verify_file_signature`

Checks the embedded Authenticode signature and, when the file has none, the Windows catalog signature. outcome is unsigned, valid, invalid, untrusted, or unavailable. source is embedded, catalog, or none. unavailable is not the same as unsigned. revocation is none, cacheOnly (default, no network), or online. online requires Vestigo:Diagnostics:AllowOnlineRevocation and may contact revocation servers. Signer fields are omitted unless includeSigner is true. A valid signature does not mean Windows will load the file as a kernel driver.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | `string` | yes |  | File as root:relative\path or an absolute path inside a root with Read access. |
| `revocation` | `string` | no | `cacheOnly` | none, cacheOnly (default), or online. |
| `includeSigner` | `bool` | no | `false` | Include signer subject, issuer, and thumbprint. |

## `wait_for_condition`

Waits until a condition stays true, or until the timeout elapses. kind is process_started, process_exited, service_state, path_exists, path_absent, file_content_match, tcp_endpoint_ready, window_present, window_absent, or job_terminal. A disabled owning module fails with module_disabled and does not poll. timeoutSeconds is clamped to 1..300, pollIntervalMs to 100..5000 (at least 500 for window kinds), and stabilityMs to 0..30000. The condition must remain true for stabilityMs; a false check restarts that clock. Timeout returns success with Satisfied false and TimedOut true. file_content_match returns only a short snippet and does not log file contents. Loopback tcp_endpoint_ready is allowed directly. Any other destination requires Diagnostics, AllowNetworkProbes, and AllowedProbeDestinations. job_terminal waits on the job instead of polling.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `kind` | `string` | yes |  | process_started, process_exited, service_state, path_exists, path_absent, file_content_match, tcp_endpoint_ready, window_present, window_absent, or job_terminal. |
| `pid` | `int?` | no | `null` | Process id. For process_exited, a later start time means the original process exited. |
| `processName` | `string` | no | `null` | Process name, with or without .exe. Case-insensitive. |
| `sessionId` | `int?` | no | `null` | Windows session id. For windows, this filters the enumerated session and does not retarget the helper. |
| `expectedStartTimeUtc` | `DateTimeOffset?` | no | `null` | Process start time. For process_exited this requires pid. A different start time on that pid means the original process exited. An unreadable start time does not. |
| `serviceName` | `string` | no | `null` | Windows service name. |
| `expectedState` | `string` | no | `null` | stopped, start_pending, stop_pending, running, continue_pending, pause_pending, or paused. |
| `path` | `string` | no | `null` | root:relative\path or an absolute path inside a root with Read access. |
| `entryType` | `string` | no | `null` | any (default), file, or directory. |
| `pattern` | `string` | no | `null` | Literal text, or a regular expression when isRegex is true. Required for file_content_match. |
| `isRegex` | `bool` | no | `false` | When true, pattern is a regular expression with a one-second timeout. Default is an ordinal literal. |
| `fromOffset` | `long?` | no | `null` | Byte offset to start reading. Cannot be combined with tailBytes. The read is at most 1 MiB. |
| `tailBytes` | `int?` | no | `null` | Read only the last N bytes, clamped to 1 MiB. Cannot be combined with fromOffset. |
| `host` | `string` | no | `null` | Host name or IP address. Loopback and localhost skip the Diagnostics probe gate. |
| `port` | `int?` | no | `null` | TCP port, 1-65535. |
| `titleRegex` | `string` | no | `null` | Case-insensitive regular expression matched against window titles, with a one-second timeout. |
| `className` | `string` | no | `null` | Window class name, case-insensitive. |
| `context` | `string` | no | `null` | interactive (default) or service. |
| `jobId` | `string` | no | `null` | Job id for job_terminal. |
| `expectedStates` | `string[]` | no | `null` | Terminal states to accept: succeeded, failed, or cancelled. Omit to accept any finished job. |
| `timeoutSeconds` | `int` | no | `30` | Maximum seconds to wait. Clamped to 1..300. |
| `pollIntervalMs` | `int` | no | `500` | Milliseconds between checks. Clamped to 100..5000, and at least 500 for window kinds. |
| `stabilityMs` | `int` | no | `0` | Milliseconds the condition must stay true. A false check resets the clock. Clamped to 0..30000. Ignored for job_terminal. |

## `wait_job`

Waits up to the given number of seconds for a job to finish and returns its state. includeOutput attaches one output page.

| Parameter | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `jobId` | `string` | yes |  | Job identifier. |
| `timeoutSeconds` | `int` | no | `30` | Maximum seconds to wait, 0 to 300. |
| `includeOutput` | `bool` | no | `false` | When true, attach one page of output. |
| `stream` | `string` | no | `combined` | combined, stdout, or stderr. Used when includeOutput is true. |
| `outputOffset` | `long` | no | `0` | Byte offset used when tail is false. |
| `outputLimit` | `int?` | no | `null` | Maximum bytes of output to attach. Clamped to MaxJobReadBytes. |
| `tail` | `bool` | no | `true` | When true, attach the end of the stream instead of reading from outputOffset. |

