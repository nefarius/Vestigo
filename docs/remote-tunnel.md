# Remote tunnel

Vestigo can reach a relay from a Windows lab machine behind NAT, CGNAT, or an outbound-only firewall. The Windows host opens an outbound secure WebSocket (WSS); it does not need an inbound Vestigo port or a VPN driver. The tunnel is off by default. When enabled, Vestigo requires a loopback listener and at least one API token. Local HTTP can remain on: the local setting `Vestigo:Tls:Mode = Off` does not turn off either the outbound WSS encryption or the inner TLS in `EndToEndTls`.

| Mode | MCP client | Trust boundary |
| --- | --- | --- |
| `EndToEndTls` (recommended) | `vestigo-connect`, using stdio or an authenticated loopback HTTP listener | TLS between `vestigo-connect` and Vestigo. The relay sees connection metadata and forwards encrypted payloads. Validate the Vestigo endpoint independently of the relay. |
| `DirectHttps` (self-hosted opt-in) | Standard Streamable HTTP MCP client using the relay's HTTPS URL | The relay terminates client HTTPS, can read and modify application traffic, and forwards it over its WSS connection to Vestigo. |

Neither mode exposes `/config` or is a general-purpose proxy. See the [security model](security.md#remote-tunnel) and [operational limits](limitations.md#remote-tunnel).

## Invite-only quick start

1. Get an invitation from the operator of a relay you can reach, or [run your own relay](#self-host-a-relay). The software can be used with an operator-hosted relay; this release does not deploy a public relay or provide anonymous enrollment. Redeem an operator-issued invite according to that operator's instructions, or accept credentials for a node the operator provisioned for you.
2. In Windows setup, use **Remote tunnel** immediately after the license. Paste the node's pairing code, browse to a local pairing-code file, or enter the relay URL, node ID and agent secret manually. The wizard fixes Server access to **Localhost only** and requires an **API token**; local HTTPS remains optional. On an existing installation, open `/config` directly on the host, configure a loopback listener and API token, paste the code, select **Use pairing code**, then save and restart. Keep the pairing code and any source file private: they contain the agent secret, not the Vestigo endpoint's trust information.
3. Check the running connection status on the **Remote tunnel** card in `/config`. Obtain the Vestigo endpoint SPKI pin from the same card and convey it to the MCP workstation over a trusted channel independent of the relay. If using a CA-issued endpoint certificate instead, use a CA you independently trust and an endpoint name matching the certificate.
4. Configure `vestigo-connect` with the relay URL, node ID and **relay client credential**, plus the endpoint URL, endpoint pin or CA and a **Vestigo API token**. These are separate credentials: the relay client credential is not the Vestigo API token, and the Windows host's relay agent secret is not a client credential. Test MCP tool discovery before relying on the connection for lab automation.

## Connect with stdio or local HTTP

Have the MCP client launch `vestigo-connect` as a stdio subprocess. For example, using a local Vestigo certificate pin and separate token files readable by that subprocess:

```text
vestigo-connect --url https://vestigo/mcp --pin <vestigo-spki-pin> --token-file <vestigo-token-file> --relay https://relay.example.com --node lab-pc --relay-token-file <relay-client-token-file>
```

Replace the example relay origin, node ID, trust material and file paths. `--url` is the Vestigo HTTPS endpoint identity and MCP path *inside* the tunnel, not the relay URL; the workstation does not need a direct route to that endpoint. If using a CA instead of a pin, replace `--pin` with `--ca-cert <absolute-ca-file>` and use the DNS name on the Vestigo certificate in `--url`. For the outer relay connection, use either `--relay-pin` or `--relay-ca-cert <absolute-ca-file>`, not both. Neither authenticates the Vestigo endpoint.

For an MCP client that speaks HTTP, run the same command with `--listen 127.0.0.1:5099` (or `[::1]:5099` for IPv6 loopback). Point it at `http://127.0.0.1:5099/mcp` and configure `Authorization: Bearer <Vestigo API token>` in that client. The local listener does not grant MCP access just because a caller is on loopback. `--listen` serves HTTP instead of stdio and cannot be combined with `--local-proxy`. In stdio mode, use `--local-proxy` if local browser and transfer clients need reachable file, screenshot or consent links. Short-lived ticket and consent URLs remain sensitive even when rewritten to loopback.

## Self-host a relay

Run the standalone `vestigo-relay` executable or the repository's relay container. For a standalone deployment, configure `Relay:PublicOrigin` and an absolute `Relay:RegistryPath` (or use `Relay__PublicOrigin` and `Relay__RegistryPath` in its environment), then run `vestigo-relay serve` with an HTTPS Kestrel endpoint or behind a trusted HTTPS reverse proxy. The public ingress must support WebSocket upgrades. If the proxy terminates TLS and forwards plaintext HTTP, set `Relay:TrustedProxyAddress` to the proxy's source IP as seen by the relay. Restrict backend ingress to that proxy, and configure it to overwrite `X-Forwarded-Proto` with `https`; otherwise, the relay rejects plaintext requests. Do not expose a plaintext backend to clients.

From the repository root, a deployment using the bundled Caddy HTTPS profile can run the following after setting `RELAY_DOMAIN` to its real DNS name and making ports 80 and 443 reachable at the relay:

```sh
docker compose -f relay/Vestigo.Relay/docker-compose.yml --profile https up -d --build
docker compose -f relay/Vestigo.Relay/docker-compose.yml exec relay /app/vestigo-relay node add lab-pc
```

The Compose file persists `/data` in a named volume. Its Caddy profile handles the configured relay DNS name; see below for wildcard deployments.

Use the same registry configuration for the running service and the administration commands. Run `vestigo-relay --help` for the supported syntax. With `Relay:PublicOrigin` set, `vestigo-relay node add lab-pc` provisions a blind-mode node. To issue a one-time invitation instead, explicitly enable `Relay:AllowEnrollment` (`RELAY_ALLOW_ENROLLMENT=true` with the bundled Compose file) and use `vestigo-relay invite create lab-pc`; enrollment is off by default. Redeem an invitation by sending `POST` to the enrollment URL returned by the command, with the invite token in the `Authorization: Bearer` header. On success the JSON response contains the pairing code and, for blind mode, a relay client credential. Treat issuance and enrollment output as credentials and distribute each credential only to its intended recipient. The node registry stores hashes of relay credentials; back it up and restrict writes to relay administrators. Use `vestigo-relay node rotate <id>` to replace relay credentials or `vestigo-relay node revoke <id>` to remove the node. Rotate any possibly exposed Vestigo API token separately.

If another writer holds the registry lock for more than five seconds, enrollment returns HTTP `503` with `Retry-After` and does not consume the invitation. A CLI writer reports that the registry is busy.

### Direct HTTPS: path or wildcard

Enable `Relay:AllowDirectHttp`, issue a direct-enabled node (`vestigo-relay node add <id> --direct-http` when using a configured relay origin), and configure Vestigo for `DirectHttps`. All three must agree. Keep the Vestigo bearer token required by `/mcp`; the Direct HTTPS client does not use a relay client token or `vestigo-connect`.

- **Path routing:** configure `Relay:PublicOrigin` for the certificate-backed relay origin and use `<relay-origin>/n/<node-id>/mcp`. This works with one relay DNS name and certificate. Keep the node path prefix on client requests and on generated links.
- **Wildcard routing:** configure `Relay:WildcardDomain`, arrange DNS for `*.<wildcard-domain>` to reach the HTTPS ingress, and install a certificate that covers the node names. Use `https://<node-id>.<wildcard-domain>/mcp`. Path and wildcard routing can coexist. For wildcard-only routing, set `Relay:EnablePathRouting=false` (`Relay__EnablePathRouting=false` in the environment). The bundled single-name Caddy profile does not provision wildcard DNS or TLS; configure your HTTPS ingress to serve those names and preserve the host name it forwards. If the relay's own enrollment or agent origin uses the base domain, a wildcard certificate alone does not cover that base domain; include a certificate for it as well.

Direct HTTPS is appropriate only where the relay operator (and any TLS terminator in front of it) can be trusted with the full contents of requests and responses, including Vestigo bearer tokens, downloads, screenshots and passwords submitted on the logon consent page.
