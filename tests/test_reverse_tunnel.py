#!/usr/bin/env python3
"""Published reverse tunnel integration test; no install, admin rights, DNS, or trust-store changes.

Requires Python 3.11+ (3.13+ on Windows), OpenSSL on PATH, and
`python -m pip install websockets==15.0.1`.
Use --relay, --host, and --connect with the paths to the published executables
(or their DLLs when the matching dotnet runtime is installed). Run on Windows
for supported host coverage; --long-poll also exercises a short-lived Python job.
"""

import argparse
import asyncio
import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, ExitStack
import hashlib
import http.client
import itertools
import json
import os
from pathlib import Path
import re
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit


IP = "127.0.0.1"
DOMAIN = "relay.test"
E2EE = "encrypted-node"
DIRECT = "direct-node"
BLOCKED = ("/config", "/_blazor", "/_framework/blazor.web.js", "/_content/test/test.js")
SPOOF = {"X-Forwarded-For": IP, "X-Forwarded-Host": IP, "X-Forwarded-Proto": "http"}
TIMEOUT = 15
IDS = itertools.count(1)


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def status_is(actual, expected, label):
    check(actual == expected, f"{label}: expected HTTP {expected}, got {actual}")


def bearer(token):
    return {"Authorization": f"Bearer {token}"}


def free_port():
    with socket.socket() as sock:
        sock.bind((IP, 0))
        return sock.getsockname()[1]


def clean_environment():
    excluded = ("VESTIGO", "RELAY__", "ASPNETCORE_", "DOTNET_", "KESTREL__", "SERILOG__")
    proxies = {"ALL_PROXY", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY"}
    return {
        k: v for k, v in os.environ.items()
        if (not k.upper().startswith(excluded) or k.upper().startswith("DOTNET_ROOT"))
        and k.upper() not in proxies
    } | {"NO_PROXY": "*", "DOTNET_NOLOGO": "1"}


def command(path):
    path = path.resolve(strict=True)
    return ["dotnet", str(path)] if path.suffix.lower() == ".dll" else [str(path)]


def run_private(cmd, env, cwd, label, input_data=None):
    result = subprocess.run(cmd, env=env, cwd=cwd, input=input_data, capture_output=True, timeout=TIMEOUT)
    check(result.returncode == 0, f"{label} exited with code {result.returncode} (output kept private)")
    return result.stdout


@contextmanager
def process(cmd, env, cwd, log):
    with log.open("wb") as stream:
        child = subprocess.Popen(
            cmd, env=env, cwd=cwd, stdin=subprocess.DEVNULL, stdout=stream, stderr=subprocess.STDOUT
        )
        try:
            yield child
        finally:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)


def ready(probe, children, label):
    deadline = time.monotonic() + 35
    last_status = None
    while time.monotonic() < deadline:
        for child in children:
            code = child.poll()
            check(code is None, f"{label}: a fixture process exited ({code}); output kept private")
        try:
            last_status = probe()
            if last_status == 200:
                return
        except (OSError, http.client.RemoteDisconnected):
            pass
        time.sleep(0.15)
    raise RuntimeError(f"{label} did not become ready (last HTTP status: {last_status})")


class FixtureHttps(http.client.HTTPSConnection):
    """Keep the original SNI and Host, but resolve every fixture hostname to loopback."""

    def __init__(self, url, physical_port, context):
        super().__init__(url.hostname, url.port or 443, timeout=TIMEOUT, context=context)
        self._create_connection = lambda _, timeout, source: socket.create_connection(
            (IP, physical_port), timeout, source
        )


@contextmanager
def request(url, method="GET", headers=None, body=None, tls=None, relay_port=None):
    parts = urlsplit(url)
    if parts.scheme == "https":
        check(tls is not None and relay_port is not None, "Missing TLS trust or relay fixture port")
        check(parts.hostname == IP or parts.hostname == f"{DIRECT}.{DOMAIN}", "Unexpected test HTTPS origin")
        conn = FixtureHttps(parts, relay_port, tls)
    else:
        check(parts.scheme == "http" and parts.hostname == IP, "Test HTTP origins must use IPv4 loopback")
        conn = http.client.HTTPConnection(IP, parts.port, timeout=TIMEOUT)
    try:
        path = parts.path or "/"
        if parts.query:
            path += "?" + parts.query
        conn.request(method, path, body=body, headers=headers or {})
        with conn.getresponse() as response:
            yield response
    finally:
        conn.close()


def http_status(url, **kwargs):
    with request(url, **kwargs) as response:
        return response.status


class Mcp:
    def __init__(self, base, token, **transport):
        self.url = base + "/mcp"
        self.headers = bearer(token) | {
            "Accept": "application/json, text/event-stream", "Content-Type": "application/json"
        }
        self.transport = transport
        self.observed_sse = False

    def rpc(self, method, params):
        request_id = next(IDS)
        message = {"jsonrpc": "2.0", "id": request_id, "method": method, "params": params}
        with request(
            self.url, "POST", self.headers, json.dumps(message).encode(), **self.transport
        ) as response:
            status_is(response.status, 200, method)
            content_type = response.headers.get_content_type()
            if content_type == "application/json":
                envelope = json.load(response)
            elif content_type == "text/event-stream":
                self.observed_sse = True
                # Read only up to the reply; an SSE connection need not close after it.
                data = []
                envelope = None
                while line := response.readline():
                    if line.startswith(b"data:"):
                        data.append(line[5:].lstrip(b" ").rstrip(b"\r\n"))
                    elif line in (b"\n", b"\r\n") and data:
                        event = json.loads(b"\n".join(data))
                        if event.get("id") == request_id:
                            envelope = event
                            break
                        data.clear()
            else:
                raise RuntimeError(f"{method}: unexpected MCP response media type")
            check(
                isinstance(envelope, dict) and envelope.get("id") == request_id and "result" in envelope,
                f"{method}: did not receive the matching successful JSON-RPC response"
            )
            if session := response.headers.get("Mcp-Session-Id"):
                self.headers["Mcp-Session-Id"] = session
            return envelope["result"]

    def start(self):
        initial = self.rpc("initialize", {
            "protocolVersion": "2025-11-25", "capabilities": {},
            "clientInfo": {"name": "Vestigo tunnel integration", "version": "1"}
        })
        self.headers["MCP-Protocol-Version"] = initial["protocolVersion"]
        notification = b'{"jsonrpc":"2.0","method":"notifications/initialized"}'
        status_is(http_status(self.url, method="POST", headers=self.headers,
                              body=notification, **self.transport), 202, "MCP initialized notification")
        tools = {item["name"] for item in self.rpc("tools/list", {})["tools"]}
        check({"list_jobs", "get_upload_url", "get_download_url"} <= tools, "MCP fixture tools are missing")
        self.call("list_jobs")

    def call(self, name, **arguments):
        result = self.rpc("tools/call", {"name": name, "arguments": arguments})
        check(not result.get("isError"), f"MCP tool {name} failed")
        return result

    def operation(self, name, **arguments):
        result = self.call(name, **arguments)
        value = result.get("structuredContent")
        if value is None:
            value = json.loads(next(item["text"] for item in result["content"] if item["type"] == "text"))
        value = {k.lower(): v for k, v in value.items()}
        code = value.get("errorcode")
        check(value.get("success") is True, f"MCP operation {name} failed (error code: {code})")
        return {k.lower(): v for k, v in value["value"].items()}


def files(mcp, base, label, directory, mib):
    data = directory / "payload.bin"
    if not data.exists():
        with data.open("wb") as output:
            for _ in range(mib):
                output.write(os.urandom(1024 * 1024))
    with data.open("rb") as source:
        expected = hashlib.file_digest(source, "sha256").hexdigest()

    def link(operation):
        result = mcp.operation(operation, path=f"scratch:{label}.bin")
        info = {k.lower(): v for k, v in result["link"].items()}
        url = info["url"]
        actual = urlsplit(url)
        expected_url = urlsplit(f"{base}/files/scratch/{label}.bin")
        check((actual.scheme, actual.hostname, actual.port, actual.path) ==
              (expected_url.scheme, expected_url.hostname, expected_url.port, expected_url.path),
              f"{label}: wrong file URL (scheme: {actual.scheme!r} vs {expected_url.scheme!r}, "
              f"host matches: {actual.hostname == expected_url.hostname}, "
              f"port: {actual.port} vs {expected_url.port}, path matches: {actual.path == expected_url.path})")
        check(info["singleuse"] and "ticket=" in actual.query, f"{label}: expected a single-use ticket")
        return url

    upload = link("get_upload_url")
    headers = {"Content-Length": str(data.stat().st_size), "X-Content-SHA256": expected,
               "Content-Type": "application/octet-stream"}
    with data.open("rb") as source:
        status_is(http_status(upload, method="PUT", headers=headers, body=source, **mcp.transport),
                  200, f"{label} ticket-only upload")
    status_is(http_status(upload, method="PUT", body=b"", **mcp.transport), 401, f"{label} upload replay")
    download = link("get_download_url")
    with request(download, **mcp.transport) as response:
        status_is(response.status, 200, f"{label} ticket-only download")
        digest = hashlib.sha256()
        while chunk := response.read(64 * 1024):
            digest.update(chunk)
        check(digest.hexdigest() == expected, f"{label}: download digest mismatch")
    status_is(http_status(download, **mcp.transport), 401, f"{label} download replay")


def make_ca(state, env):
    password = secrets.token_hex(18)
    config = state / "relay.ext"
    config.write_text(
        f"basicConstraints=critical,CA:FALSE\n"
        f"keyUsage=critical,digitalSignature,keyEncipherment\n"
        f"extendedKeyUsage=serverAuth\nsubjectKeyIdentifier=hash\nauthorityKeyIdentifier=keyid\n"
        f"subjectAltName=IP:{IP},DNS:*.{DOMAIN}\n",
        encoding="utf-8"
    )
    commands = [
        ["req", "-new", "-x509", "-nodes", "-newkey", "rsa:2048", "-days", "2",
         "-subj", "/CN=Vestigo integration CA", "-keyout", "ca.key", "-out", "ca.pem",
         "-addext", "basicConstraints=critical,CA:TRUE", "-addext", "keyUsage=critical,keyCertSign,cRLSign",
         "-addext", "subjectKeyIdentifier=hash"],
        ["req", "-new", "-nodes", "-newkey", "rsa:2048", "-subj", "/CN=Vestigo integration relay",
         "-keyout", "relay.key", "-out", "relay.csr"],
        ["x509", "-req", "-in", "relay.csr", "-CA", "ca.pem", "-CAkey", "ca.key",
         "-CAcreateserial", "-days", "2", "-extfile", config.name, "-out", "relay.pem"],
        ["pkcs12", "-export", "-inkey", "relay.key", "-in", "relay.pem", "-certfile", "ca.pem",
         "-out", "relay.pfx", "-passout", "env:FIXTURE_PFX_PASSWORD"]
    ]
    for args in commands:
        run_private(["openssl", *args], env | {"FIXTURE_PFX_PASSWORD": password}, state, "OpenSSL")
    return state / "ca.pem", password


def decode_node(issued, node, known_secrets):
    prefix, data = issued["pairingCode"].split("#", 1)
    check(prefix == "vestigo-tunnel://v1", "Unexpected pairing-code prefix")
    pairing = json.loads(base64.urlsafe_b64decode(data + "=" * (-len(data) % 4)))
    check(issued["nodeId"] == pairing["nodeId"] == node, "Unexpected issued node")
    known_secrets.extend([issued["pairingCode"], pairing["agentSecret"]])
    if issued["clientSecret"]:
        known_secrets.append(issued["clientSecret"])
    return pairing["agentSecret"], issued["clientSecret"]


class WssProbe:
    """Run the WebSocket client on the same event loop for its entire short lifetime."""

    def __init__(self, runner, peer):
        self.runner, self.peer = runner, peer

    def send(self, data):
        self.runner.run(asyncio.wait_for(self.peer.send(data), TIMEOUT))

    def recv(self, timeout):
        return self.runner.run(asyncio.wait_for(self.peer.recv(), timeout))


def raw_tls_probe(ws, context, inner_certificate, request_bytes):
    """Perform actual inner TLS on the relay's WSS byte splice, without Connect's path guard."""
    incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
    session = context.wrap_bio(incoming, outgoing, server_hostname=IP)
    first_sent, first_received, application_sent = None, None, False

    def flush():
        nonlocal first_sent, application_sent
        if blob := outgoing.read():
            first_sent = first_sent or blob[0]
            if established:
                check(blob[0] == 23 and request_bytes not in blob, "Expected TLS application data on WSS")
                application_sent = True
            ws.send(blob)

    def advance(operation):
        nonlocal first_received
        while True:
            try:
                result = operation()
            except ssl.SSLWantReadError:
                flush()
                blob = ws.recv(timeout=TIMEOUT)
                check(isinstance(blob, bytes) and blob, "Relay WSS returned non-binary or empty data")
                first_received = first_received or blob[0]
                incoming.write(blob)
            else:
                flush()
                return result

    established = False
    advance(session.do_handshake)
    check(first_sent == first_received == 22, "Expected an inner TLS handshake on the relay WSS")
    check(session.getpeercert(binary_form=True) == inner_certificate,
          "The inner TLS peer was not Vestigo's persisted leaf")
    established = True
    check(advance(lambda: session.write(request_bytes)) == len(request_bytes), "Short inner TLS request")
    response = bytearray()
    while b"\r\n\r\n" not in response:
        chunk = advance(lambda: session.read(4096))
        check(chunk, "Inner TLS closed before the HTTP response headers were complete")
        response.extend(chunk)
        check(len(response) < 8192, "Unexpectedly long inner HTTP response headers")
    check(application_sent and response.startswith(b"HTTP/1.1 "), "Missing inner HTTPS response")
    return int(response.split(b" ", 2)[1])


def long_poll(mcp):
    # This optional probe runs only an inert, time-bounded child of the fixture host.
    job = mcp.operation("run_process", path=str(Path(sys.executable).resolve()),
                        args=["-I", "-c", "import time; time.sleep(8)"], timeoutSeconds=12)
    job_id = next(v for k, v in job["job"].items() if k.lower() == "id")
    try:
        def wait_for_output():
            start = time.monotonic()
            page = mcp.operation("read_job_output", jobId=job_id, waitSeconds=2, stream="stdout")
            return page, time.monotonic() - start

        with ThreadPoolExecutor(max_workers=1) as tasks:
            pending = tasks.submit(wait_for_output)
            mcp.call("list_jobs")
            check(not pending.done(), "Concurrent MCP call did not complete before the long-poll")
            page, elapsed = pending.result(timeout=TIMEOUT)
        check(elapsed >= 1.5 and page["returnedbytes"] == 0 and not page["completed"],
              "Long-poll did not wait for the requested interval on the live, quiet job")
    finally:
        mcp.operation("cancel_job", jobId=job_id)


def run(args, state, known_secrets):
    try:
        from websockets.exceptions import ConnectionClosedOK, InvalidStatusCode
        from websockets.legacy.client import connect as websocket
    except ImportError as error:
        raise RuntimeError("Install the WebSocket dependency: python -m pip install websockets==15.0.1") from error

    env = clean_environment()
    file_failures = []
    relay, host, connect = (command(item) for item in (args.relay, args.host, args.connect))
    relay_port, e2ee_port, direct_port, listener_port = [free_port() for _ in range(4)]
    check(len({relay_port, e2ee_port, direct_port, listener_port}) == 4, "Fixture port collision; rerun")
    relay_origin = f"https://{IP}:{relay_port}"
    listener_origin = f"http://{IP}:{listener_port}"
    local_origin = f"http://{IP}:{e2ee_port}"
    path_origin = f"{relay_origin}/n/{DIRECT}"
    wildcard_origin = f"https://{DIRECT}.{DOMAIN}"
    ca, pfx_password = make_ca(state, env)
    tls = ssl.create_default_context(cafile=str(ca))
    secure = {"tls": tls, "relay_port": relay_port}
    known_secrets.append(pfx_password)
    registry = state / "nodes.json"
    relay_env = env | {
        "Relay__RegistryPath": str(registry), "Relay__PublicOrigin": relay_origin,
        "Relay__WildcardDomain": DOMAIN, "Relay__AllowDirectHttp": "true",
        "ASPNETCORE_URLS": relay_origin,
        "Kestrel__Certificates__Default__Path": str(state / "relay.pfx"),
        "Kestrel__Certificates__Default__Password": pfx_password,
    }

    def issue(node, direct=False):
        flags = ["--direct-http"] if direct else []
        issuance = run_private(relay + ["node", "add", node, *flags], relay_env, state, "Relay node add")
        return decode_node(json.loads(issuance), node, known_secrets)

    agent_e2ee, client_e2ee = issue(E2EE)
    agent_direct, _ = issue(DIRECT, direct=True)
    check(client_e2ee, "Encrypted node did not receive a relay client credential")
    persisted = registry.read_text(encoding="utf-8")
    check(not any(secret in persisted for secret in known_secrets), "Relay registry stored a plaintext credential")
    token, wrong = secrets.token_hex(32), secrets.token_hex(32)
    known_secrets.extend([token, wrong])

    def write_secret(name, secret):
        path = state / name
        path.write_text(secret + "\n", encoding="utf-8")
        return str(path)

    host_token_file = write_secret("vestigo.token", token)
    relay_token_file = write_secret("relay.token", client_e2ee)
    wrong_file = write_secret("wrong.token", wrong)

    def file_probe(mcp, base, label):
        try:
            files(mcp, base, label, state, args.mib)
            print(f"PASS: {label} file origin, streaming SHA-256, and single-use tickets", flush=True)
        except RuntimeError as error:
            file_failures.append(str(error))

    def host_process(stack, name, port, node, mode, agent):
        settings = state / name
        settings.mkdir()
        scratch = settings / "scratch"
        scratch.mkdir()
        roots = [{"Name": "scratch", "Path": str(scratch), "Access": "Read, Write"}]
        if args.long_poll:
            roots.append({"Name": "test-exec", "Path": str(Path(sys.executable).resolve().parent),
                          "Access": "Read, Execute"})
        (settings / "appsettings.json").write_text(json.dumps({"Vestigo": {
            "ListenAddress": IP, "ListenPort": port, "ApiTokens": [token],
            "Tls": {"Mode": "Off"}, "Roots": roots, "Files": {"MaxUploadBytes": args.mib * 1024 * 1024},
            "Plugins": {"Enabled": False},
            "Modules": {"Trace": {"Enabled": False}, "Processes": {"Enabled": args.long_poll},
                        "Desktop": {"Enabled": True}},
            "Tunnel": {"Mode": mode, "NodeId": node, "RelayUrl": relay_origin,
                       "AgentSecretFile": write_secret(f"{name}.token", agent), "RelayCaCertPath": str(ca)}
        }}), encoding="utf-8")
        child = stack.enter_context(process(host, env | {"VESTIGO_SETTINGS_DIR": str(settings)},
                                            state, state / f"{name}.log"))
        ready(lambda: http_status(f"http://{IP}:{port}/health"), [child], name)
        return child, settings

    def relay_process(stack, direct=True):
        config = relay_env | {"Relay__AllowDirectHttp": str(direct).lower()}
        return stack.enter_context(process(relay + ["serve"], config, state,
                                           state / f"relay-{direct}.log"))

    @contextmanager
    def ws_open(secret, endpoint=f"/tunnel/client/{E2EE}", headers=None):
        async def open_socket():
            return await websocket("wss://" + relay_origin.removeprefix("https://") + endpoint,
                                   ssl=tls, extra_headers=bearer(secret) | (headers or {}),
                                   open_timeout=TIMEOUT, close_timeout=1, ping_interval=None)

        with asyncio.Runner() as runner:
            peer = runner.run(open_socket())
            try:
                yield WssProbe(runner, peer)
            finally:
                runner.run(peer.close())

    def ws_denied(secret, label, endpoint=f"/tunnel/client/{E2EE}", headers=None, status=401):
        try:
            with ws_open(secret, endpoint, headers):
                raise RuntimeError(f"{label}: relay accepted the WebSocket")
        except InvalidStatusCode as error:
            status_is(error.status_code, status, label)

    with ExitStack() as hosts:
        e2ee, e2ee_settings = host_process(hosts, "encrypted-host", e2ee_port, E2EE, "EndToEndTls", agent_e2ee)
        direct, _ = host_process(hosts, "direct-host", direct_port, DIRECT, "DirectHttps", agent_direct)
        status_is(http_status(local_origin + "/config"), 200, "Untunneled localhost config")
        fingerprint = dict(line.split("=", 1) for line in
                           (e2ee_settings / "tls" / "fingerprint.txt").read_text(encoding="utf-8").splitlines())
        pin = fingerprint["spki-sha256"]
        wrong_pin = "sha256:" + base64.b64encode(secrets.token_bytes(32)).decode()
        leaf = state / "vestigo-leaf.pem"
        exported = run_private(
            ["openssl", "pkcs12", "-in", str(e2ee_settings / "tls" / "server.pfx"),
             "-nokeys", "-passin", "pass:"], env, state, "Read Vestigo public certificate"
        )
        pem = re.search(rb"-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----", exported, re.DOTALL)
        check(pem is not None, "Published host did not produce an inner TLS certificate")
        leaf.write_bytes(pem.group(0) + b"\n")
        inner = ssl.create_default_context(cafile=str(leaf))
        inner.minimum_version = ssl.TLSVersion.TLSv1_2
        inner.set_alpn_protocols(["http/1.1"])
        inner_certificate = ssl.PEM_cert_to_DER_cert(pem.group(0).decode("ascii"))
        with ExitStack() as children:
            relayed = relay_process(children)

            def direct_probe(base):
                mcp = Mcp(base, token, **secure)
                return http_status(mcp.url, method="POST", headers=mcp.headers, body=INIT, **secure)

            ready(lambda: direct_probe(path_origin), [relayed, direct], "Direct HTTPS agent")

            def connect_command(host_pin, relay_file):
                return connect + ["--url", f"https://{IP}:{e2ee_port}/mcp", "--pin", host_pin,
                                  "--token-file", host_token_file, "--relay", relay_origin, "--node", E2EE,
                                  "--relay-token-file", relay_file, "--relay-ca-cert", str(ca)]

            def connect_process(stack, port, host_pin, relay_file):
                cli = connect_command(host_pin, relay_file) + ["--listen", f"{IP}:{port}"]
                return stack.enter_context(process(cli, env, state, state / f"connect-{port}.log"))

            connector = connect_process(children, listener_port, pin, relay_token_file)
            connect_mcp = Mcp(listener_origin, token)
            ready(lambda: http_status(connect_mcp.url, method="POST", headers=connect_mcp.headers,
                                      body=INIT, **connect_mcp.transport),
                  [relayed, e2ee, connector], "Connect end-to-end TLS")
            connect_mcp.start()
            stdio = run_private(connect_command(pin, relay_token_file), env, state, "Connect stdio",
                                input_data=INIT + b"\n")
            stdio_reply = json.loads(stdio)
            check(stdio_reply.get("id") == 0 and stdio_reply.get("result", {}).get("protocolVersion"),
                  "Connect stdio did not return the MCP initialize reply")
            invalid_bind = subprocess.run(
                connect_command(pin, relay_token_file) + ["--listen", "0.0.0.0:0"],
                env=env, cwd=state, capture_output=True, timeout=TIMEOUT
            )
            check(invalid_bind.returncode == 2, "Connect accepted a non-loopback listen address")
            for route in BLOCKED:
                status_is(http_status(listener_origin + route, headers=bearer(token) | SPOOF),
                          403, f"Connect guard on {route}")
                with ws_open(client_e2ee) as tunnel:
                    raw = f"GET {route} HTTP/1.1\r\nHost: {IP}:{e2ee_port}\r\n\r\n"
                    status_is(raw_tls_probe(tunnel, inner, inner_certificate, raw.encode()),
                              403, f"Vestigo tunneled guard on {route}")
            with ws_open(client_e2ee) as tunnel:
                raw = (f"POST /mcp HTTP/1.1\r\nHost: {IP}:{e2ee_port}\r\n"
                       f"Authorization: Bearer {wrong}\r\nContent-Length: 0\r\n\r\n")
                status_is(raw_tls_probe(tunnel, inner, inner_certificate, raw.encode()), 401, "Inner Vestigo auth")
            for _ in range(12):
                with ws_open(client_e2ee) as tunnel:
                    raw = (f"GET /config HTTP/1.1\r\nHost: {IP}:{e2ee_port}\r\n"
                           "Connection: close\r\n\r\n")
                    status_is(raw_tls_probe(tunnel, inner, inner_certificate, raw.encode()),
                              403, "Tunneled short response with Connection: close")
                    try:
                        for _ in range(8):
                            tunnel.recv(timeout=TIMEOUT)
                        raise RuntimeError("Relay did not finish closing the WebSocket")
                    except ConnectionClosedOK:
                        check(tunnel.peer.close_code == 1000, "Relay did not close the WebSocket normally")
            print("PASS: E2EE short responses survived normal WebSocket shutdown")
            ws_denied(wrong, "Wrong relay client bearer")
            ws_denied(agent_e2ee, "Agent bearer used as relay client")
            ws_denied(wrong, "Wrong relay agent bearer", "/tunnel/agent",
                      {"X-Vestigo-Node-Id": E2EE, "X-Vestigo-Tunnel-Mode": "e2ee"})
            status_is(http_status(connect_mcp.url, method="POST", body=INIT), 401, "Anonymous local MCP")
            status_is(http_status(listener_origin + "/desktop/shares/nonexistent?ticket=invalid",
                                  headers=bearer(token)), 401, "Screenshot share rejects an invalid ticket")
            with request(listener_origin + "/system/logon/consent/nonexistent?ticket=invalid") as response:
                status_is(response.status, 200, "Consent route renders without an API token")
                check(b"Consent unavailable" in response.read(), "Consent route accepted an invalid ticket")
            file_probe(connect_mcp, listener_origin, "e2ee")

            for label, bad_pin, bad_relay_file in (
                ("Wrong Vestigo SPKI pin", wrong_pin, relay_token_file),
                ("Wrong Connect relay bearer", pin, wrong_file)
            ):
                port = free_port()
                with ExitStack() as negative:
                    rejected = connect_process(negative, port, bad_pin, bad_relay_file)
                    base = f"http://{IP}:{port}"
                    ready(lambda: 200 if http_status(base + "/config") == 403 else 0,
                          [rejected], label)
                    status_is(http_status(base + "/mcp", method="POST", body=INIT, headers=connect_mcp.headers),
                              502, label)
            print("PASS: E2EE MCP, WSS inner TLS, independent auth and config guards, and pin rejection"
                  + (" (MCP SSE observed)" if connect_mcp.observed_sse else " (MCP returned JSON, no SSE observed)"))

            for label, base in (("path", path_origin), ("subdomain", wildcard_origin)):
                mcp = Mcp(base, token, **secure)
                mcp.start()
                status_is(http_status(mcp.url, method="POST", body=INIT, **secure), 401, f"{label} anonymous MCP")
                for route in BLOCKED:
                    spoof = SPOOF | bearer(token)
                    if label == "path":
                        spoof["Host"] = f"{IP}:{direct_port}"
                    status_is(http_status(base + route, headers=spoof, **secure), 403, f"{label} config guard")
                mcp.headers.update({"X-Vestigo-Public-Origin": "https://spoof.invalid",
                                    "X-Vestigo-Tunnel-Base-Path": "/fake"})
                file_probe(mcp, base, label)
                if args.long_poll:
                    long_poll(mcp)
                print(f"PASS: Direct HTTPS {label}, auth and config guards"
                      + (", plus concurrent MCP long-poll" if args.long_poll else ""))
            status_is(direct_probe(f"{relay_origin}/n/{E2EE}"), 403, "Direct disabled per node")
            ws_denied(agent_e2ee, "Direct agent mode disabled per node", "/tunnel/agent",
                      {"X-Vestigo-Node-Id": E2EE, "X-Vestigo-Tunnel-Mode": "direct"}, status=403)

        with ExitStack() as disabled:
            proxy_off = relay_process(disabled, direct=False)
            ready(lambda: 200 if direct_probe(path_origin) == 404 else 0,
                  [proxy_off], "Restart relay with Direct HTTPS disabled")
            status_is(direct_probe(wildcard_origin), 404, "Direct subdomain disabled globally")
            ws_denied(agent_direct, "Direct agent mode disabled globally", "/tunnel/agent",
                      {"X-Vestigo-Node-Id": DIRECT, "X-Vestigo-Tunnel-Mode": "direct"}, status=403)
        print("PASS: Direct HTTPS opt-in enforced")
    check(not file_failures, "File checks failed: " + "; ".join(file_failures))


INIT = json.dumps({
    "jsonrpc": "2.0", "id": 0, "method": "initialize",
    "params": {"protocolVersion": "2025-11-25", "capabilities": {},
               "clientInfo": {"name": "Vestigo tunnel readiness", "version": "1"}},
}).encode()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ("relay", "host", "connect"):
        parser.add_argument("--" + name, type=Path, required=True, help=f"Published {name} executable or DLL")
    parser.add_argument("--mib", type=int, default=4, help="Size per upload/download, in MiB (default 4)")
    parser.add_argument("--long-poll", action="store_true", help="Run the optional unprivileged process-job probe")
    args = parser.parse_args()
    if not 1 <= args.mib <= 256:
        parser.error("--mib must be between 1 and 256")
    if os.name == "posix":
        os.umask(0o077)
    elif sys.version_info < (3, 13):
        # Windows Python added private 0700 directory ACLs in 3.13.
        parser.error("Use Python 3.13 or newer on Windows for private fixture state")
    with tempfile.TemporaryDirectory(prefix="vestigo-tunnel-") as directory:
        state = Path(directory).resolve()
        known_secrets = []
        try:
            run(args, state, known_secrets)
        finally:
            for path in state.rglob("*.log"):
                log = path.read_bytes()
                check(not any(secret.encode() in log for secret in known_secrets),
                      "Runtime log contained an unredacted fixture credential")
    if not args.long_poll:
        print("SKIP: pass --long-poll to exercise a bounded process-job read")


if __name__ == "__main__":
    try:
        main()
    except RuntimeError as error:
        sys.exit(f"FAIL: {error}")
    except Exception as error:
        # No raw response, credentials, or signed ticket URLs in failure output.
        sys.exit(f"FAIL: {type(error).__name__}; fixture details omitted")
