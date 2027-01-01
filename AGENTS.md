# Instructions for Codex and other coding agents

These instructions apply to the entire repository. Read them before editing.

## Branch preflight — required before the first change

1. Run `git status --short` and `git branch --show-current`.
2. Never implement or commit work on `master`.
3. Continue on an existing branch only when it belongs to the requested work.
   Otherwise create a new `feat/...` or `fix/...` branch from current `master`
   before editing any files, including documentation and these instructions.
4. If the worktree is dirty, stop and ask the user what to do before switching
   or creating a branch. Do not stash, discard, or carry changes without the
   user's explicit authorization. An instruction already given for those exact
   changes counts as authorization; do not ask again.
5. Before committing, verify the branch again and review the staged diff.
   Never merge or push to `master` unless explicitly requested.

## Setting up or deploying Vestigo

When asked to install, configure, or set up Vestigo on a machine or fleet:

- **Ask the user what they need Vestigo for before installing** so you know which default-off modules and action gates to enable on install instead of leaving them disabled for a later reconfigure/restart. Common mappings:
  - **Driver / hardware development:** `Devices`, `DebugOutput`, `Processes`, `RemoteDebugger`, plus optional `System` gates (`BootConfigurationChanges`, `SystemReboot`).
  - **QA / app & UI automation:** `Processes`, `Desktop` (+ `DesktopScreenshots`, `DesktopWindowPlacement`, `DesktopDisplayLayout`, `DesktopSessions`), `Input` (+ `InputInjection`), `Audio` (+ `AudioSetDefault`), `SoftwareUninstall`, and optional `System` gates (`SystemReboot`, `UacChanges`, `SystemAutoLogon`, `SystemInteractiveLogon`).
  - **Diagnostics, performance, servicing, or registry:** `Diagnostics` (+ needed probe/dump/firewall/verifier gates), `Performance` (+ needed kernel/WPR/storage/pktmon gates), `WindowsServicing`, `Registry`.
  - **Mutating tasks or self-update:** `ScheduledTaskChanges`, `SelfUpdate`.
  - See [Complete MSI feature reference](docs/deployment.md#complete-msi-feature-reference) and [Windows service modules](docs/windows-service.md#modules) for the exact feature IDs, dependencies, and `ADDLOCAL` vs `VESTIGO_MOD_*` rules.
- **Preferred configuration:** bind **any network interface** (`VESTIGO_LISTEN_MODE=any` / `ListenAddress: "::"`), use **plain HTTP with NO TLS** (`VESTIGO_TLS_MODE=off` / `Tls:Mode: "Off"`), and require an **API token** (`VESTIGO_AUTH_MODE=token`, letting the MSI generate a per-host token when none is supplied).
- **Do not configure TLS unless explicitly requested.** Vestigo assumes most users operate on their own internal networks or (V)LANs and already know when to layer a VPN or similar tunnel. Full HTTPS/TLS (`AutoSelfSigned` + `vestigo-connect`, `Certificate`, or a TLS-terminating reverse proxy) is reserved for power users or environments with explicit TLS requirements.
- Point MCP clients directly at `http://<host>:5098/mcp` with `Authorization: Bearer <token>`.

## Existing repository rules

Read these files at the start of every task; their `alwaysApply` rules also
apply to Codex, even if the client does not automatically load `.mdc` files:

- `.cursor/rules/feature-branch-required.mdc`
- `.cursor/rules/vestigo-development.mdc`
- `.cursor/rules/configuration-parity.mdc`
- `.cursor/rules/mcp-docs.mdc`
- `.cursor/rules/windows-interop.mdc`

Consume released NuGet packages, preserve package boundaries, confine client
paths to configured roots, never log tokens, and save UTF-8 without BOM.

## Configuration changes

Whenever a runtime setting is added, changed, renamed or removed, keep its
availability and behavior aligned across the host options/JSON binding, MSI
setup (interactive and silent), and the localhost `/config` UI. Update all
three surfaces in the same change, including defaults, validation, module
dependencies, persistence and restart requirements. Verify that users can
actually edit and save the setting through both the MSI and `/config`; generic
JSON support or automatic field generation alone is not proof of availability.
Preserve unrelated settings during MSI repair/upgrade and UI saves. Document
and test intentional differences in defaults or installer ownership. Follow
`.cursor/rules/configuration-parity.mdc` for the verification and docs checklist.

## Developing external plugins

When authoring plugins, their examples, or public plugin contracts, also read
[`examples/AGENTS.md`](examples/AGENTS.md) and the scoped
[plugin development rule](.cursor/rules/vestigo-plugin-development.mdc).
The example instructions are portable to independent plugin repositories;
[`docs/plugins.md`](docs/plugins.md) is the host API and deployment reference.

## Windows native interop

Prefer CsWin32-generated APIs, COM interfaces, structs, enums and constants from
`server/NativeMethods.txt`. Before adding handwritten interop, test the pinned
generator's support. Document any actual metadata/generation gap beside the
fallback; preserve native ownership, bounds, errors and DLL search restrictions.

## New MCP tools and modules

Update tests and every applicable documentation surface, not only catalogs:
`docs/tools.md`, `docs/limitations.md`, `docs/security.md`, `docs/troubleshooting.md`,
`docs/configuration.md`, `docs/architecture.md`, `docs/windows-service.md`,
the `site/` GitHub Pages booklet, and `server/Hosting/LandingPage.html`.
Keep `README.md` a short overview: add a feature bullet or credit when the
change is a new capability area or dependency, and put caveats in
`docs/limitations.md`. Keep installer module
metadata and dependencies aligned. Read `mcp-docs.mdc` for the full checklist.
Regenerate catalogs with `VESTIGO_REGENERATE_DOCS=1`, then verify tests again
without that variable. Report failures and environment-dependent skips honestly.
