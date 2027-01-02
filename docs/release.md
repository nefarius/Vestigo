# Release

Version numbers come from MinVer and `v*` tags. MinVer's default CLR `AssemblyVersion` is `{major}.0.0.0`; Vestigo overrides that after MinVer to `{major}.{minor}.{patch}.0` so a `v2.1.0` build advertises `2.1.0.0` to MCP clients. `FileVersion` remains `{major}.{minor}.{patch}.0`, and `InformationalVersion`/`Version` remain the MinVer SemVer. The MSI product version is read from the published `Vestigo.exe`. The installer writes `Vestigo-v<product-version>.msi`.

A stable tag is `v<major>.<minor>.<patch>` or `v<major>.<minor>.<patch>.<revision>`, optionally with `+<build>` metadata. A pre-release tag adds a SemVer suffix, for example `v2.5.0-beta.1` or `v2.5.0-rc.1`. Both kinds of `v*` tags sign the payload. Only a stable tag writes `updates.json`, notifies Buildbot, and publishes a regular GitHub Release. A pre-release tag publishes a GitHub Pre-release and is not offered by the auto-updater.

## CI pipeline

The workflow (`.github/workflows/build.yml`) builds the app once and hands the result to the installer job:

`security`, `osv-restore`, and `build` run in parallel, then `osv`, `build-installer`, `publish-connect`, `publish-connect-macos`, and `publish-relay`, followed by `tunnel-integration`. Stable tags then run `notify-buildbot` after `build-installer`, and every `v*` tag runs `release` after `build-installer`, `publish-connect`, `publish-connect-macos`, `publish-relay`, and `tunnel-integration`.

- `security` (Ubuntu) runs Gitleaks against git history and the checked-out tree, then Semgrep (`p/csharp`). `.gitleaks.toml` allowlists the fake installer test token. Semgrep uses a digest-pinned image.
- `osv-restore` (Windows) writes NuGet lock files for the net10 projects (including `client/Vestigo.Connect` and its tests) and the net48 custom-action project. `osv` (Ubuntu) scans those lock files with a digest-pinned OSV Scanner image. A finding fails the job, and `build-installer` needs `security` and `osv`, so secrets, SAST, and dependency advisories block the MSI and release. The DTF packages stay on the frozen WiX 5.0.2 set.
- `build` (Windows) runs the tests and the net48 custom-action package check, then `.\build.ps1 PublishLocal PublishInputHelper PrepareUpdater PrepareNefcon PrepareDebugView PrepareRipgrep BuildCredentialProvider`, and uploads `publish-x64/` (`server`, `input-helper`, `updater`, `tools`, `credential-provider`) as the `vestigo-publish-x64` artifact (3-day retention). `PublishInputHelper` publishes the win-x64 Native AOT `Vestigo.InputHelper.exe` using the installed .NET 10 SDK's ILCompiler pack.
- `build-installer` (Windows, `needs: [build, security, osv]`) downloads that artifact into `publish-x64`, installs WiX, and builds the MSI with `.\build.ps1 BuildInstaller --skip PublishLocal PublishInputHelper PrepareUpdater PrepareNefcon PrepareDebugView PrepareRipgrep BuildCredentialProvider`. `BuildInstaller` only runs the installer project (`dotnet run` on `installer/`, which also builds the net48 custom actions); the skipped targets are its only `DependsOn`, so the server and the input helper are never rebuilt or republished in that job. Locally, `.\build.ps1 BuildInstaller` without `--skip` still publishes and stages everything. A `v*` tag also signs the payload and uploads `Vestigo-msi`. A tag that is not a SemVer `v*` value fails before signing.
- `notify-buildbot` (Ubuntu, stable tags only, `needs: build-installer`) waits up to 60 seconds for `Vestigo-msi` to appear in `listWorkflowRunArtifacts`, then posts the Buildbot webhook. Splitting it out also lets a failed webhook rerun without re-signing or duplicating the MSI artifact. Pre-release tags skip this job.
- `publish-connect` (Windows and Ubuntu, `needs: [build, security, osv]`) publishes Native AOT `vestigo-connect` for `win-x64` and `linux-x64`. Tag builds Authenticode-sign the Windows binary. The archives are not part of the MSI payload.
- `publish-connect-macos` (Ubuntu, `master` and tags only) starts `.github/workflows/connect-macos.yml` to publish `osx-arm64`. If no macOS runner is free within 8 minutes, or the build does not finish within 12, it cancels that run and continues with a warning. A build that fails on macOS still fails the workflow. To add a missing archive to a published release, run `gh workflow run connect-macos.yml --ref <tag> -f attach_to_release=true`.
- `publish-relay` (Windows and Ubuntu, `needs: [build, security, osv]`) publishes Native AOT `vestigo-relay` for `win-x64`, `linux-x64`, and `linux-arm64` and smoke-tests each binary. Tag builds Authenticode-sign the Windows binary.
- `tunnel-integration` (Windows, `needs: [build, publish-connect, publish-relay]`) exercises the tunnel with the published server, `vestigo-connect`, and `vestigo-relay`.
- `release` (Ubuntu, tags only, `needs: [build-installer, publish-connect, publish-connect-macos, publish-relay, tunnel-integration]`) publishes the signed MSI files and the `vestigo-connect` and `vestigo-relay` archives. The macOS archive is included when its build succeeded. A stable tag also attaches `updates.json` and `updates.json.minisig`. A pre-release tag publishes a GitHub Pre-release (`prerelease: true`, `make_latest: false`) without those feed files. It does not depend on the webhook.

Pull requests and `master` build an unsigned MSI as a smoke test and do not upload it.

To repeat the custom-action check locally, run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests/Verify-InstallerCustomAction.ps1 -Configuration Release`. It builds the net48 project, extracts the `.CA.dll` CAB with the restored WiX DTF tools, checks every packaging input's presence and hash, and tests settings reads and merges using only the extracted payload on .NET Framework. This verifies dependency packaging without installing an MSI or changing machine settings. The regular net10 tests separately cover settings preservation and malformed input.

The project site at `https://nefarius.github.io/Vestigo/` is built from `site/` by `.github/workflows/pages.yml` and redeploys when `master` receives a change under `site/` or that workflow.

A stable `v*` tag, in `build-installer`, using the unsigned payload from the artifact:

1. Checks that `Vestigo.exe`, `Vestigo.dll`, `Vestigo.CredentialProvider.dll`, and `Vestigo.InputHelper.exe` are unsigned.
2. Signs all four with SignRelay.
3. Builds `publish-x64\installer\Vestigo-v<product-version>.msi` from those signed binaries.
4. Signs and verifies the MSI.
5. Writes `updates.json` for that signed MSI and creates `updates.json.minisig` with the existing Nefarius minisign key. The summary names the product version and links to the GitHub Release for the tag.
6. Verifies the sidecar against the public key embedded in Vicius 1.20.1.
7. Uploads `Vestigo-v<product-version>.msi`, `updates.json`, and `updates.json.minisig` as one artifact.
8. `notify-buildbot` waits for `Vestigo-msi` to appear in the run's REST artifact list (it can lag behind `upload-artifact`) and posts the Buildbot webhook.
9. `release` publishes a GitHub Release for the tag, with generated notes, those three files, and the `vestigo-connect` archives attached. It does not wait for the webhook, so a receiver outage still publishes the GitHub copies. Installed clients do not download those copies.

A pre-release `v*` tag follows steps 1–4, then uploads only the signed MSI. It does not write `updates.json`, does not notify Buildbot, and `release` publishes a GitHub Pre-release with the MSI and the `vestigo-connect` archives. `PublishUpdateManifest` also rejects a pre-release `--release-url`, so a manual manifest build cannot put a beta on the live feed.

Windows Installer `ProductVersion` is numeric. The installer strips a SemVer suffix, so `v2.5.0-beta.1` and `v2.5.0` both produce `Vestigo-v2.5.0.0.msi` with `ProductVersion` `2.5.0.0`. When the Automatic updates feature is installed, `HKLM\SOFTWARE\Nefarius Software Solutions\Vestigo\Version` is that numeric value, so a machine that installed the pre-release MSI already reports `2.5.0.0`. The later stable feed is then not newer, and the auto-updater will not replace that install. Install the matching stable MSI manually if that host should move from the pre-release to GA. `check_for_updates` uses the same registry value when it is present. Without that registry value it falls back to the entry assembly informational version, which keeps the SemVer suffix, so a matching GA feed is newer than `2.5.0-beta.1`.

The updater summary is Markdown. `PublishUpdateManifest` receives `--release-url` from `VESTIGO_RELEASE_URL`, which the tag build sets to `https://github.com/nefarius/Vestigo/releases/tag/<tag>` using `github.ref_name`. That page does not exist yet: the manifest is signed before the `release` job publishes the generated changelog. The link stays the same, so the updater can show it immediately and the generated notes appear there once the release exists. The MSI download URL remains the Buildbot package. A summary may also mention a URL under `https://buildbot.nefarius.at/builds/Vestigo/latest/`. Any other summary link, and any package or resource URL outside that directory, fails the manifest step. `check_for_updates` applies the same rule.

A stable tag pipeline requires `SIGN_RELAY_SERVER`, `SIGN_RELAY_CI_TOKEN`, `WEBHOOK_URL`, `MINISIGN_PRIVATE_KEY`, and `MINISIGN_PASSWORD`. A pre-release tag requires `SIGN_RELAY_SERVER` and `SIGN_RELAY_CI_TOKEN`. `MINISIGN_PRIVATE_KEY` is the minisign private-key file contents. The workflow writes it to a temporary file, passes that path as `VESTIGO_MINISIGN_KEY`, and deletes the file. It does not print the key or passphrase.

`manifestVersion` is `github.run_id`. It must increase for every published feed. Vicius stores the last accepted value per user and rejects a lower one. Re-running the same Actions run keeps the same value.

Buildbot publishes the three files together under `https://buildbot.nefarius.at/builds/Vestigo/latest/`. The updater requests only `updates.json` and `updates.json.minisig` from that directory, then downloads `Vestigo-v<product-version>.msi` from the URL in the signed manifest. A check that races a symlink update fails the MSI checksum and retries on the next run.

WiX is pinned to CLI `5.0.2`, `WixToolset.UI.wixext/5.0.2`, `WixToolset.Netfx.wixext/5.0.2`, and `WixToolset.Util.wixext/5.0.2` (install each with `wix extension add -g <name>/5.0.2`). Dependabot ignores `WixToolset.Dtf.CustomAction` and `WixToolset.Dtf.WindowsInstaller` (both `5.0.2`) and `WixSharp_wix4` (`2.14.2`), including security updates, because that set is proven compatible and later WiX majors are not a drop-in replacement. The installer also builds `installer/Vestigo.Installer.Actions` (net48, WiX DTF 5.0.2): `dotnet run` on the installer builds it first and embeds `Vestigo.Installer.Actions.CA.dll` in the MSI, so no extra release step is needed. The WixSharp project GUID is `7c2e1a44-6b8f-4d3a-9e15-2f6a8c0d4b71`. The MSI product code is generated for each build. The upgrade code is `9a4d6e28-1c7b-4f05-8d3e-5b2c7a9f0e64`. A later MSI with that upgrade code replaces an earlier Vestigo installation. The installer stops when the x64 .NET Runtime 10.0 or the x64 ASP.NET Core Runtime 10.0 is missing; a later major does not satisfy the check. On Windows 11 ARM64, the same x64 runtimes are accepted through WiX's hostfxr check or Microsoft's x64 ASP.NET 10 and .NET Runtime 10 sharedfx registry markers (`util:QueryNativeMachine`). In a silent install the message is written to the MSI log.

Keep `installer/License.rtf` aligned with `LICENSE`.

## Generated documentation

`docs/generated/configuration.md` and `docs/generated/mcp-tools.md` are produced from `ConfigurationCatalog` and `McpToolCatalog`. After changing options or MCP tool attributes, regenerate them by running the test suite with `VESTIGO_REGENERATE_DOCS=1`, then run the suite again without that variable so the checked-in files match.

`BuildInstaller` downloads the pinned Vicius 1.20.1 x64 archive, checks its SHA-256, and requires the extracted executable to have a valid Authenticode signature for `Nefarius Software Solutions e.U.` before the MSI packages it as `Nefarius_Vestigo_Updater.exe`. The default-selected `Updater` feature installs that executable and `Nefarius_Vestigo_Updater.json`; `THIRD-PARTY-NOTICES.txt` always installs with the server. Deselecting the feature, or `REMOVE=Updater`, omits the updater payload and registration.

The manifest's release version is the MSI `ProductVersion`. When the updater feature is installed, the same version is written to `HKLM\SOFTWARE\Nefarius Software Solutions\Vestigo\Version`. Vicius compares that registry value with the signed release version.

## Update smoke test

On a Windows machine with the x64 .NET Runtime 10.0 and the x64 ASP.NET Core Runtime 10.0, or the ASP.NET Core 10.0 Hosting Bundle:

- Install an older signed Vestigo MSI with the updater selected (the default), then confirm `Nefarius_Vestigo_Updater.exe --install --silent --override-success-code 0` exits 0 and creates the current user's logon autostart entry and daily scheduled task.
- Launch the updater and confirm it offers the newer Buildbot release, shows the summary and its GitHub Release link, and requests elevation.
- Accept the update. Confirm the service stops and starts, the product version and registry value advance, and an in-flight capture has ended.
- Cancel the MSI once and confirm Vestigo remains on the previous version.
- Repeat an update that returns MSI exit code 3010 and confirm the updater treats it as success and asks for a restart.
- Install with the updater deselected (or `REMOVE=Updater`) and confirm the updater files, version registry value, autostart entry, and scheduled task are absent while the service still starts.
- Use Modify to add the updater and confirm the files appear and the current user is registered; then deselect it and confirm deregistration runs and the files are removed.
- Major-upgrade once with the updater still selected and once with it deselected. Confirm a selected upgrade re-registers the current user, and a deselected upgrade leaves no autostart entry or scheduled task.
- Uninstall Vestigo and confirm the autostart entry and scheduled task are gone.

## nefcon pin

`PrepareNefcon` (a dependency of `BuildInstaller`, run by the `build` CI job) downloads the pinned nefcon release archive, checks its SHA-256, extracts `x64\nefconc.exe` to `publish-x64\tools\`, and requires a valid Authenticode signature for `Nefarius Software Solutions e.U.`. The MSI installs it as `tools\nefconc.exe` with `tools\nefcon-LICENSE.txt`; the MIT notice is also in `installer\THIRD-PARTY-NOTICES.txt`.

To bump nefcon manually:

1. Download the new `nefcon_vX.Y.Z.zip` from the [nefcon releases](https://github.com/nefarius/nefcon/releases) (`gh release download vX.Y.Z -R nefarius/nefcon -p 'nefcon_vX.Y.Z.zip'`).
2. Compute its SHA-256 (`Get-FileHash`) and confirm `Get-AuthenticodeSignature` on `x64\nefconc.exe` reports a valid Nefarius signature.
3. Update `Version`, `ArchiveSha256`, and `ArchiveUrl` in `build/NefconPin.cs`, and the version in `installer\THIRD-PARTY-NOTICES.txt` and `installer\nefcon-LICENSE.txt` if the license changed.
4. Run `.\build.ps1 PrepareNefcon` and the test suite.

## DebugView++ pin

`PrepareDebugView` (a dependency of `BuildInstaller`, run by the `build` CI job) downloads the pinned DebugView++ `DebugViewConsole.exe` asset, checks its SHA-256, and stages it to `publish-x64\tools\`. There is no Authenticode publisher check: the binary is third-party. The MSI installs it as `tools\DebugViewConsole.exe` with `tools\DebugViewPP-LICENSE.txt`; the Boost notice is also in `installer\THIRD-PARTY-NOTICES.txt`. Vestigo re-checks the same digest before every launch.

To bump DebugViewConsole manually:

1. Download `DebugViewConsole.exe` from the [DebugView++ releases](https://github.com/CobaltFusion/DebugViewPP/releases) (`gh release download 1.30.0.0 -R CobaltFusion/DebugViewPP -p DebugViewConsole.exe`).
2. Compute its SHA-256 (`Get-FileHash`).
3. Update `Version`, `Sha256`, and `AssetUrl` in `build/DebugViewPin.cs`, `DebugOutputOptions.DefaultExpectedSha256` in `server/DebugOutput/DebugOutputOptions.cs`, and the version in `installer\THIRD-PARTY-NOTICES.txt` and `installer\DebugViewPP-LICENSE.txt` if the license changed.
4. Run `.\build.ps1 PrepareDebugView` and the test suite.

## ripgrep pin

`PrepareRipgrep` (a dependency of `BuildInstaller`, run by the `build` CI job) downloads the pinned ripgrep Windows x64 release archive, checks its SHA-256, extracts `rg.exe`, checks the executable's own SHA-256, and stages it to `publish-x64\tools\`. There is no Authenticode publisher check: the binary is third-party. The MSI installs it as `tools\rg.exe` with `tools\ripgrep-LICENSE.txt` (MIT); the notice, including the statically linked PCRE2, is also in `installer\THIRD-PARTY-NOTICES.txt`. Vestigo re-checks the executable digest before every search.

To bump ripgrep manually:

1. Download the archive from the [ripgrep releases](https://github.com/BurntSushi/ripgrep/releases) (`gh release download <version> -R BurntSushi/ripgrep -p ripgrep-<version>-x86_64-pc-windows-msvc.zip`). The release also publishes a `.sha256` file to cross-check.
2. Compute the archive's SHA-256 and the SHA-256 of the `rg.exe` inside it (`Get-FileHash`).
3. Update `Version`, `ArchiveSha256`, `ArchiveUrl`, `ArchiveEntryPath` (it contains the version) and `ExecutableSha256` in `build/RipgrepPin.cs`, `LogsOptions.DefaultRipgrepSha256` in `server/Configuration/ModuleOptions.cs`, the version in `installer\THIRD-PARTY-NOTICES.txt` and the `LogsOptions.RipgrepSha256` summary, and `installer\ripgrep-LICENSE.txt` if the license changed.
4. Run `.\build.ps1 PrepareRipgrep`, then the test suite with `VESTIGO_TEST_RIPGREP` set to the new `rg.exe`.
