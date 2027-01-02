# Vestigo Relay

The relay accepts outbound Vestigo connections and routes requests to registered nodes. In `e2ee` mode it splices opaque bytes; `vestigo-connect` authenticates the Vestigo host independently using its host TLS pin or CA and its Vestigo bearer token. In `direct` mode the relay sees plaintext HTTP and must be trusted with all proxied traffic. Direct HTTPS and enrollment are both off by default.

## Run and pair

For Docker with automatic HTTPS, point a DNS record at the relay machine and make TCP 80/443 reachable. From this directory:

```sh
export RELAY_DOMAIN=relay.example.com
docker compose --profile https up -d --build
docker compose exec -T relay /app/vestigo-relay node add office-pc
```

The Compose ingress network reserves `.2` for Caddy and `.3` for the relay, outside its dynamic address pool. To apply the IPAM change to an existing deployment, use `docker compose --profile https down` followed by the `up` command above; do not remove the data volumes. The .NET and Caddy images are pinned by multi-platform digest; update the tag and digest together when applying upstream fixes.

Add `--profile-out` to get a [tunnel profile](#tunnel-profiles) for Vestigo setup, or paste the returned `pairingCode` into Vestigo's `/config` page. Save the separate `clientSecret` in a protected file and complete `connectSnippet` with the Vestigo host's URL, SPKI pin, host token file, and relay client token file. Pairing codes contain agent credentials. Admin commands print credentials only on issuance; protect stdout and keep those values out of logs, shared terminals, and shell history.

For a standalone executable, set `Relay__RegistryPath` to a protected local path and `Relay__PublicOrigin=https://relay.example.com`. Configure Kestrel HTTPS (`ASPNETCORE_URLS=https://+:443` and `ASPNETCORE_Kestrel__Certificates__Default__Path` / `__Password` for a PFX), or terminate TLS at an isolated reverse proxy. With a reverse proxy set `Relay__TrustedProxyAddress` to its exact backend IP; that proxy must overwrite `X-Forwarded-Proto` and keep the relay backend inaccessible to public clients. Do not enable route/URL logging at the ingress: file and consent requests may carry one-time tickets. Run CLI commands with the same registry path as the service. Supports one relay server process per registry; the registry is not a distributed rendezvous.

`node list` shows node IDs and their configured mode only. `node rotate <id>` invalidates both credentials and issues replacements; `node revoke <id>` withdraws a registered node or outstanding invitation. Online relay sessions are stopped on the next registry check (normally within one second). Adding a node does not enable inbound Windows connectivity.

## Tunnel profiles

A [tunnel profile](../../docs/remote-tunnel.md#tunnel-profiles) is the `.json` file that Vestigo setup and `/config` import.

```sh
vestigo-relay node add office-pc --profile-out office-pc.vestigo-tunnel.json --generate-api-token
vestigo-relay node rotate office-pc --profile-out office-pc.vestigo-tunnel.json
vestigo-relay profile from-pairing pairing.txt --out office-pc.vestigo-tunnel.json
vestigo-relay profile create --relay-url https://relay.example.com --node office-pc --secret-file agent-secret.txt --out office-pc.vestigo-tunnel.json
```

`node add` and `node rotate` with `--profile-out <path>` still print the usual JSON, including `clientSecret`, which is never written to the profile. Invalid profile options stop the command before any credential is issued. Inside the container, write the profile to `/data` and copy it out with `docker compose cp`:

```sh
docker compose exec -T relay /app/vestigo-relay node add office-pc --profile-out /data/office-pc.vestigo-tunnel.json
docker compose cp relay:/data/office-pc.vestigo-tunnel.json .
```

The `profile` commands need no registry or network access. `profile from-pairing` takes a pairing code, a file, or `-` for stdin. The file or stdin may hold the code or the JSON from `node add`, `node rotate` or enrollment. `profile create` requires `--relay-url`, `--node`, and `--secret-file` or `--secret`, and accepts `--mode e2ee|direct` (default `e2ee`) and `--relay-pin <pin>`. Both print the profile unless `--out <path>` is given. `--secret`, `--api-token` and an inline pairing code are visible in process lists and can end up in shell history. Prefer `--profile-out`, `--secret-file`, `--api-token-file` and a pairing-code file. A credential file holds one value in UTF-8, optionally followed by a line break.

| Option | Profile field |
| --- | --- |
| `--ca-cert <path>` | `relayCaCertPem`, from one PEM or DER public certificate |
| `--api-token-file <path>`, `--api-token <token>` | `apiToken` |
| `--generate-api-token` | `apiToken` with 32 random bytes |
| `--port <1-65535>` | `listenPort` |
| `--public-origin <https-origin>` | `publicOrigin`, for direct mode only |

Output files are UTF-8 without BOM, written atomically, and created with mode `0600` on Unix. On Windows each file gets its own access list for the current user, SYSTEM and Administrators. Silent MSI setup accepts only SYSTEM and Administrators, so restrict the staged copy as described in the [deployment guide](../../docs/deployment.md#remote-tunnel-properties). An existing tunnel profile at that path is replaced; any other existing file is refused. The CLI does not set `transport` values. Add them in the [web generator](https://nefarius.github.io/Vestigo/tunnel-profile/) or by hand.

## Invitation enrollment

Set `Relay__AllowEnrollment=true` and `Relay__PublicOrigin` (or `RELAY_ALLOW_ENROLLMENT=true` with the supplied Compose file). Issue an admin invitation:

```sh
vestigo-relay invite create office-pc --expires-in-minutes 15
```

Send a bodyless `POST` to the returned `enrollmentUrl` with `Authorization: Bearer <inviteToken>`. An unexpired token enrolls only the preassigned node, once, and returns the same JSON fields as `node add`. No anonymous enrollment is available. The process-wide cap is 60 enrollment attempts with a well-formed bearer per minute; it bounds registry work regardless of source. For per-client fairness, rate-limit at your ingress where client IP is known. The relay does not use forwarded client-IP headers for admission. If an enrollment response is lost after successful issuance, use `node rotate` to recover rather than reusing the invitation.

## Direct HTTPS

Set `Relay__AllowDirectHttp=true` (or `RELAY_ALLOW_DIRECT_HTTP=true` for Compose), provision with `node add <id> --direct-http` or `invite create <id> --direct-http`, and apply the `direct` profile or pairing code to Vestigo. A stock client can then use `https://relay.example.com/n/<id>/mcp` with **Vestigo's** bearer, not a relay credential. Vestigo enforces its own authentication, including endpoint-specific tickets.

For wildcard routing, configure `Relay__WildcardDomain=relay.example.com`, wildcard DNS, and a TLS frontend that serves `*.relay.example.com`. The provided Caddy profile only obtains a certificate for the single `RELAY_DOMAIN`; wildcard TLS needs a separately configured ingress. Wildcard routes use `https://<id>.relay.example.com/mcp` on port 443. To disable path routes, set `Relay__EnablePathRouting=false`.

The relay derives its advertised public origin and path prefix from deployment configuration, never from forwarded origin or path headers. Only MCP, file, screenshot share, consent, and allowlisted CSS/font requests enter Direct HTTPS tunnels.

Direct uploads default to 4 GiB, matching the default Vestigo host file limit. Set `Relay__DirectMaxRequestBodyBytes` (`RELAY_DIRECT_MAX_REQUEST_BODY_BYTES` in Compose) to align with a different host limit. Oversized requests return 413; for chunked uploads the limit is applied while streaming, so earlier bytes can have reached the host. `Relay__DirectResponseHeadersTimeoutSeconds` (Compose `RELAY_DIRECT_RESPONSE_HEADERS_TIMEOUT_SECONDS`, default 600) starts after an upload finishes, or immediately for a bodyless request. `Relay__DirectBodyIdleTimeoutSeconds` (Compose `RELAY_DIRECT_BODY_IDLE_TIMEOUT_SECONDS`, default 120) bounds stalled reads and writes without capping the total time of an active stream. Before response headers are sent, an upstream timeout returns 504; after headers it ends the stream. These relay-only settings are read on startup. Align any reverse proxy limits separately.

## Limits and verification

`Relay__MaxNodes` defaults to 100 and `Relay__MaxConcurrentStreams` to 32. The registry stores hashes of generated node and invitation credentials, not the credentials themselves. Keep its directory writable only by the relay account and its administrators. The container runs unprivileged as UID/GID 1654; bind mounts must be writable by that account.

Use a local filesystem and provision the registry directory before deploying. Registry writes flush the replacement file and atomically rename it; on Linux they also flush the containing directory. If issuance fails after replacement (for example during the directory flush), check the registry and rotate the node to obtain a fresh credential if the change took effect. An invalid or unreadable registry prevents startup; if it becomes invalid while serving, the relay revokes active sessions and rechecks until it recovers.

```sh
# From the repository root
dotnet publish relay/Vestigo.Relay/Vestigo.Relay.csproj -c Release -r linux-x64 -o /tmp/vestigo-relay
dotnet run --project relay/tests/RelaySmoke.csproj -c Release -- /tmp/vestigo-relay/vestigo-relay
```

The smoke test uses HTTPS/WSS on loopback with an ephemeral relay certificate and simulated agents. It exercises the real relay and shared stream protocol, but does not substitute for testing the Vestigo host and `vestigo-connect` with end-to-end TLS.
