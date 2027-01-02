# Vestigo.Server

ASP.NET Core 10 host for the Vestigo MCP server: Streamable HTTP at `/mcp`, an anonymous landing page at `/`, anonymous `/health`, an anonymous `/favicon.ico` (the Vestigo logo), and optional `/files` transfer when the Files module is enabled (API token or a one-time `?ticket=` minted by the file tools). The product overview, installer, and security model are in the [repository README](../README.md).

Settings and spools are outside the content root; see [configuration](../docs/configuration.md). The preferred setup for internal (V)LANs is any interface (`::`), plain HTTP (no TLS), and an API token; optional Kestrel HTTPS (`Vestigo:Tls`) and the `vestigo-connect` pinned stdio client are reserved for power users and documented there.

The [outbound tunnel](../docs/remote-tunnel.md) requires a loopback TCP listener and enabled API-token authentication. The separate Kestrel tunnel transport supports only the [allowed application routes](../docs/security.md#remote-tunnel), including authenticated `/mcp` and authorized file, screenshot and consent links. `/`, `/health`, `/config` and plugin HTTP routes are not tunneled. Local `/config` can edit and show tunnel settings; remote tunnel traffic cannot reach the settings UI, its scripts or its Blazor circuit.

`/config` is the MudBlazor settings page for direct loopback connections. It edits every `Vestigo` setting and can restart the installed Windows service. It bypasses API-token authentication for local users, so never proxy it or its `/_blazor`, `/_framework` and `/_content` routes. MudBlazor CSS and fonts under `/_content/MudBlazor/` (not `.js`) are also used by the one-time `/system/logon/consent/{id}` page and are reachable off loopback; scripts stay loopback-only. See the [local administration security boundary](../docs/security.md#local-configuration).

`GET /desktop/shares/{id}` (Desktop module) serves a single-use screenshot preview. It is anonymous at the ASP.NET layer and accepts only its one-time `?ticket=`; an API token does not fetch it. `/plugins/{pluginId}/...` carries HTTP routes mapped by external plugins. It inherits the host's API-token authorization, and startup fails if a plugin endpoint is anonymous.

API 1.1 plugin tool providers share `/mcp` with built-in tools. An authenticated client
can select an application session using `X-Vestigo-Session-Id` or request metadata
`vestigo/sessionId`; the HTTP transport remains stateless. See the
[provider and identity contract](../docs/plugins.md#api-11-tool-providers).
