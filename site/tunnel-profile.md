---
title: Tunnel profile
description: Create a Vestigo remote tunnel profile in your browser.
tunnel_profile_tool: true
---

# Tunnel profile generator

A tunnel profile is one `.json` file that connects a Windows PC to your relay. Prepare it here, then select it during Vestigo setup or import it on the local `/config` page.

{% include tunnel-profile-tool.html %}

Prefer to work disconnected? [Download the offline copy](https://nefarius.github.io/Vestigo/tunnel-profile/offline.html) of this generator.

## Use the profile

1. Get a pairing code or relay credentials from your relay operator. The [remote tunnel guide](https://github.com/nefarius/Vestigo/blob/master/docs/remote-tunnel.md) explains how to run your own relay.
2. Create the profile with the generator or with `vestigo-relay`.
3. In Vestigo setup, choose **Set up using a tunnel profile (.json)** on the **Remote tunnel (Beta)** page and select the file. On an installed PC, open `/config` locally, choose **Import tunnel profile (.json)**, then save and restart.
4. Delete the file when setup is done.

Importing a profile limits Vestigo to localhost, requires an API token, and replaces all earlier tunnel settings. Local HTTPS is left as it is.

## Create a profile from the command line

```sh
vestigo-relay node add lab-pc --profile-out lab-pc.vestigo-tunnel.json --generate-api-token
vestigo-relay profile from-pairing pairing.txt --generate-api-token --out lab-pc.vestigo-tunnel.json
vestigo-relay profile create --relay-url https://relay.example.com --node lab-pc --secret-file agent-secret.txt --out lab-pc.vestigo-tunnel.json
```

`--secret`, `--api-token` and an inline pairing code are visible in process lists and can end up in shell history. Prefer `--profile-out`, `--secret-file`, `--api-token-file` and a pairing-code file.

## Profile format

```json
{
  "schema": "vestigo-tunnel-profile",
  "version": 1,
  "mode": "EndToEndTls",
  "relayUrl": "https://relay.example.com",
  "nodeId": "lab-pc",
  "agentSecret": "<agent-secret>",
  "apiToken": "<vestigo-api-token>"
}
```

`mode` is `EndToEndTls` or `DirectHttps`. The optional fields are `relaySpkiPin`, `relayCaCertPem`, `publicOrigin` (Direct HTTPS only), `apiToken`, `listenPort` and `transport`. See the [full schema](https://github.com/nefarius/Vestigo/blob/master/docs/remote-tunnel.md#tunnel-profiles).

For an unattended install, pass `VESTIGO_TUNNEL_PROFILE` with the absolute path to a file that only SYSTEM and Administrators can access.
