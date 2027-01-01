# Vestigo Relay

The relay accepts outbound Vestigo connections and routes requests to registered nodes. In `e2ee` mode it splices opaque bytes; `vestigo-connect` authenticates the Vestigo host independently using its host TLS pin or CA and its Vestigo bearer token. In `direct` mode the relay sees plaintext HTTP and must be trusted with all proxied traffic. Direct HTTPS and enrollment are both off by default.

## Run and pair

For Docker with automatic HTTPS, point a DNS record at the relay machine and make TCP 80/443 reachable. From this directory:

```sh
export RELAY_DOMAIN=relay.example.com
docker compose --profile https up -d --build
docker compose exec -T relay /app/vestigo-relay node add office-pc
```

Paste the returned `pairingCode` into Vestigo. Save the separate `clientSecret` in a protected file and complete `connectSnippet` with the Vestigo host's URL, SPKI pin, host token file, and relay client token file. Pairing codes contain agent credentials. Admin commands print credentials only on issuance; protect stdout and keep those values out of logs, shared terminals, and shell history.

For a standalone executable, set `Relay__RegistryPath` to a protected local path and `Relay__PublicOrigin=https://relay.example.com`. Configure Kestrel HTTPS (`ASPNETCORE_URLS=https://+:443` and `ASPNETCORE_Kestrel__Certificates__Default__Path` / `__Password` for a PFX), or terminate TLS at an isolated reverse proxy. With a reverse proxy set `Relay__TrustedProxyAddress` to its exact backend IP; that proxy must overwrite `X-Forwarded-Proto` and keep the relay backend inaccessible to public clients. Do not enable route/URL logging at the ingress: file and consent requests may carry one-time tickets. Run CLI commands with the same registry path as the service. Supports one relay server process per registry; the registry is not a distributed rendezvous.

`node list` shows node IDs and their configured mode only. `node rotate <id>` invalidates both credentials and issues replacements; `node revoke <id>` withdraws a registered node or outstanding invitation. Online relay sessions are stopped on the next registry check (normally within one second). Adding a node does not enable inbound Windows connectivity.

## Invitation enrollment

Set `Relay__AllowEnrollment=true` and `Relay__PublicOrigin` (or `RELAY_ALLOW_ENROLLMENT=true` with the supplied Compose file). Issue an admin invitation:

```sh
vestigo-relay invite create office-pc --expires-in-minutes 15
```

Send a bodyless `POST` to the returned `enrollmentUrl` with `Authorization: Bearer <inviteToken>`. An unexpired token enrolls only the preassigned node, once, and returns the same JSON fields as `node add`. No anonymous enrollment is available. If an enrollment response is lost after successful issuance, use `node rotate` to recover rather than reusing the invitation.

## Direct HTTPS

Set `Relay__AllowDirectHttp=true` (or `RELAY_ALLOW_DIRECT_HTTP=true` for Compose), provision with `node add <id> --direct-http` or `invite create <id> --direct-http`, and apply the `direct` pairing code to Vestigo. A stock client can then use `https://relay.example.com/n/<id>/mcp` with **Vestigo's** bearer, not a relay credential. Vestigo enforces its own authentication, including endpoint-specific tickets.

For wildcard routing, configure `Relay__WildcardDomain=relay.example.com`, wildcard DNS, and a TLS frontend that serves `*.relay.example.com`. The provided Caddy profile only obtains a certificate for the single `RELAY_DOMAIN`; wildcard TLS needs a separately configured ingress. Wildcard routes use `https://<id>.relay.example.com/mcp` on port 443. To disable path routes, set `Relay__EnablePathRouting=false`.

The relay derives its advertised public origin and path prefix from deployment configuration, never from forwarded origin or path headers. Only MCP, file, screenshot share, consent, and allowlisted CSS/font requests enter Direct HTTPS tunnels.

## Limits and verification

`Relay__MaxNodes` defaults to 100 and `Relay__MaxConcurrentStreams` to 32. The registry stores hashes of generated node and invitation credentials, not the credentials themselves. Keep its directory writable only by the relay account and its administrators. The container runs unprivileged as UID/GID 1654; bind mounts must be writable by that account.

```sh
# From the repository root
dotnet publish relay/Vestigo.Relay/Vestigo.Relay.csproj -c Release -r linux-x64 -o /tmp/vestigo-relay
dotnet run --project relay/tests/RelaySmoke.csproj -c Release -- /tmp/vestigo-relay/vestigo-relay
```

The smoke test uses HTTPS/WSS on loopback with an ephemeral relay certificate and simulated agents. It exercises the real relay and shared stream protocol, but does not substitute for testing the Vestigo host and `vestigo-connect` with end-to-end TLS.
