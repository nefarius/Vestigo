// Builds a vestigo-tunnel-profile v1 document entirely in the browser.
// Validation mirrors tunnel/Vestigo.Tunnel/TunnelProfileReader.cs. Keep both in sync.
// This file makes no network requests and uses no browser storage.
(function () {
  "use strict";

  var SCHEMA = "vestigo-tunnel-profile";
  var MAX_BYTES = 1280 * 1024;
  var MAX_CA_CHARS = 1024 * 1024;
  var PAIRING_PREFIX = "vestigo-tunnel://v1#";
  var PEM_BEGIN = "-----BEGIN CERTIFICATE-----";
  var PEM_END = "-----END CERTIFICATE-----";
  var SECOND = 10000000; // Durations are compared in 100 ns ticks, like .NET TimeSpan.
  var ROOT_KEYS = ["schema", "version", "mode", "relayUrl", "nodeId", "agentSecret", "relaySpkiPin",
    "relayCaCertPem", "publicOrigin", "apiToken", "listenPort", "transport"];
  var TRANSPORT = {
    reconnectMinDelay: { initial: "00:00:02" },
    reconnectMaxDelay: { initial: "00:01:00" },
    heartbeatInterval: { initial: "00:00:20" },
    maxConcurrentStreams: { initial: "32", integer: true },
    connectTimeout: { initial: "00:00:15" }
  };
  var TRANSPORT_KEYS = Object.keys(TRANSPORT);

  function fail(message) { throw new Error(message); }
  function invalid(message) { fail("Invalid tunnel profile: " + message); }
  function has(object, key) { return Object.prototype.hasOwnProperty.call(object, key); }

  // ---- Validation -------------------------------------------------------

  function isRelayUrl(value) {
    if (typeof value !== "string" || value.length > 2048 || !/^https:\/\//i.test(value) ||
        /[^\x21-\x7e]|[\\@?#"<>`{}|^]/.test(value)) return false;
    var authority = value.slice(8).split("/")[0];
    var match = /^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)(?::([0-9]{1,5}))?$/.exec(authority);
    if (!match) return false;
    if (match[2] !== undefined) {
      var port = Number(match[2]);
      if (port < 1 || port > 65535) return false;
    }
    try { return new URL(value).hostname.length > 0; } catch (e) { return false; }
  }

  function isPublicOrigin(value) {
    return isRelayUrl(value) && !/[,%]/.test(value) &&
      value.slice(8).replace(/\/+$/, "").indexOf("/") < 0 && !/\/\/$/.test(value);
  }

  function isNodeId(value) { return typeof value === "string" && /^[a-z][a-z0-9-]{1,62}[a-z0-9]$/.test(value); }
  function isSecret(value) { return typeof value === "string" && /^[A-Za-z0-9_-]{32,256}$/.test(value); }
  function isPin(value) { return typeof value === "string" && /^sha256:[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$/.test(value); }
  function isApiToken(value) {
    return typeof value === "string" && value.length >= 16 && value.length <= 200 &&
      !/[\s\u0000-\u001f\u007f-\u009f\ud800-\udfff\ufeff]/.test(value);
  }

  function parseInteger(text) {
    if (!/^[0-9]+$/.test(text)) return null;
    var number = Number(text);
    return number <= 2147483647 ? number : null;
  }

  function parseDuration(text) {
    var match = typeof text === "string" && /^([01][0-9]|2[0-3]):([0-5][0-9]):([0-5][0-9])(?:\.([0-9]{1,7}))?$/.exec(text);
    if (!match) return null;
    var fraction = Number(((match[4] || "") + "0000000").slice(0, 7));
    return ((Number(match[1]) * 60 + Number(match[2])) * 60 + Number(match[3])) * SECOND + fraction;
  }

  // Returns a map of field name to message. Optional fields are undefined when absent.
  function validate(p) {
    var errors = {};
    if (p.mode !== "EndToEndTls" && p.mode !== "DirectHttps") errors.mode = "mode must be EndToEndTls or DirectHttps.";
    if (!isRelayUrl(p.relayUrl)) errors.relayUrl = "relayUrl must be an HTTPS URL without credentials, query or fragment.";
    if (!isNodeId(p.nodeId)) errors.nodeId = "nodeId must be 3-64 lowercase letters, digits or hyphens, starting with a letter.";
    if (!isSecret(p.agentSecret)) errors.agentSecret = "agentSecret must be 32-256 base64url characters.";
    if (p.relaySpkiPin !== undefined && !isPin(p.relaySpkiPin)) errors.relaySpkiPin = "relaySpkiPin must be sha256: followed by a base64 SHA-256 digest.";
    if (p.publicOrigin !== undefined && (p.mode !== "DirectHttps" || !isPublicOrigin(p.publicOrigin)))
      errors.publicOrigin = "publicOrigin needs DirectHttps and an HTTPS origin without a path.";
    if (p.apiToken !== undefined && !isApiToken(p.apiToken)) errors.apiToken = "apiToken must be 16-200 characters without spaces.";
    if (p.listenPort !== undefined && !(p.listenPort >= 1 && p.listenPort <= 65535)) errors.listenPort = "listenPort must be between 1 and 65535.";

    var t = p.transport || {};
    var ticks = {};
    TRANSPORT_KEYS.forEach(function (key) {
      if (TRANSPORT[key].integer) return;
      var value = parseDuration(t[key] === undefined ? TRANSPORT[key].initial : t[key]);
      if (value === null) errors[key] = key + " must use the hh:mm:ss format.";
      ticks[key] = value;
    });
    var min = ticks.reconnectMinDelay, max = ticks.reconnectMaxDelay;
    if (min !== null && min <= 0) errors.reconnectMinDelay = "reconnectMinDelay must be positive.";
    if (max !== null && (max <= 0 || max > 3600 * SECOND)) errors.reconnectMaxDelay = "reconnectMaxDelay must be positive and at most one hour.";
    else if (min !== null && max !== null && min > max) errors.reconnectMinDelay = "reconnectMinDelay cannot exceed reconnectMaxDelay.";
    var beat = ticks.heartbeatInterval;
    if (beat !== null && (beat < SECOND || beat > 300 * SECOND)) errors.heartbeatInterval = "heartbeatInterval must be between 1 second and 5 minutes.";
    if (t.maxConcurrentStreams !== undefined && !(t.maxConcurrentStreams >= 1 && t.maxConcurrentStreams <= 256))
      errors.maxConcurrentStreams = "maxConcurrentStreams must be between 1 and 256.";
    var timeout = ticks.connectTimeout;
    if (timeout !== null && (timeout <= 0 || timeout > 600 * SECOND)) errors.connectTimeout = "connectTimeout must be positive and at most 10 minutes.";

    if (p.relayCaCertPem !== undefined) {
      try { decodePem(p.relayCaCertPem); } catch (e) { errors.relayCaCertPem = e.message; }
    }
    return errors;
  }

  // ---- Certificates -----------------------------------------------------

  function badCa() { fail("relayCaCertPem must contain exactly one PEM X.509 certificate."); }

  function toBase64(bytes) {
    var text = "";
    for (var i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
    return btoa(text);
  }

  function fromBase64(text) {
    var raw = atob(text);
    var bytes = new Uint8Array(raw.length);
    for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  }

  function encodePem(der) {
    return PEM_BEGIN + "\n" + toBase64(der).match(/.{1,64}/g).join("\n") + "\n" + PEM_END + "\n";
  }

  function decodePem(pem) {
    if (typeof pem !== "string" || pem.length > MAX_CA_CHARS) badCa();
    var text = pem.replace(/^[ \t\r\n]+|[ \t\r\n]+$/g, "");
    if (text.length <= PEM_BEGIN.length + PEM_END.length || text.indexOf(PEM_BEGIN) !== 0 ||
        text.slice(-PEM_END.length) !== PEM_END) badCa();
    var body = text.slice(PEM_BEGIN.length, -PEM_END.length).replace(/[ \t\r\n]/g, "");
    if (!body || body.length % 4 !== 0 || !/^[A-Za-z0-9+/]+={0,2}$/.test(body)) badCa();
    var der = fromBase64(body);
    checkCertificate(der);
    return der;
  }

  function readDer(bytes, offset, limit) {
    if (offset + 2 > limit) badCa();
    var tag = bytes[offset], length = bytes[offset + 1], start = offset + 2;
    if (length >= 0x80) {
      var count = length & 0x7f;
      if (count < 1 || count > 3 || start + count > limit) badCa();
      length = 0;
      for (var i = 0; i < count; i++) length = length * 256 + bytes[start + i];
      start += count;
    }
    if (start + length > limit) badCa();
    return { tag: tag, start: start, end: start + length };
  }

  function children(bytes, node) {
    var list = [];
    for (var offset = node.start; offset < node.end;) {
      var child = readDer(bytes, offset, node.end);
      list.push(child);
      offset = child.end;
    }
    return list;
  }

  // Structural X.509 check. Setup and /config parse the certificate fully on import.
  function checkCertificate(der) {
    var root = readDer(der, 0, der.length);
    if (root.tag !== 0x30 || root.end !== der.length) badCa();
    var parts = children(der, root);
    if (parts.length !== 3 || parts[0].tag !== 0x30 || parts[1].tag !== 0x30 || parts[2].tag !== 0x03) badCa();
    var body = children(der, parts[0]);
    if (body.length && body[0].tag === 0xa0) body.shift();
    var expected = [0x02, 0x30, 0x30, 0x30, 0x30, 0x30];
    if (body.length < expected.length || expected.some(function (tag, i) { return body[i].tag !== tag; })) badCa();
    if (encodePem(der).length > MAX_CA_CHARS) badCa();
  }

  function certificateToPem(bytes) {
    if (bytes.length === 0 || bytes.length > MAX_CA_CHARS) badCa();
    var der;
    if (bytes[0] === 0x30) {
      checkCertificate(bytes);
      der = bytes;
    } else {
      var text;
      try { text = decodeText(bytes); } catch (e) { badCa(); }
      if (/[^\x00-\x7f]/.test(text)) badCa();
      der = decodePem(text);
    }
    return encodePem(der);
  }

  // ---- Strict JSON ------------------------------------------------------

  function decodeText(bytes) {
    return new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  }

  // JSON.parse accepts duplicate keys and hides number spelling, so walk the text as well.
  function strictJson(text) {
    var value;
    try { value = JSON.parse(text); } catch (e) { invalid("the file is not valid JSON."); }
    var tokens = text.match(/"(?:[^"\\]|\\.)*"|-?[0-9][0-9.eE+-]*|[{}\[\]:,]/g) || [];
    var stack = [];
    tokens.forEach(function (token, i) {
      if (token === "{") stack.push(Object.create(null));
      else if (token === "[") stack.push(null);
      else if (token === "}" || token === "]") stack.pop();
      else if (token[0] === '"') {
        var decoded = JSON.parse(token);
        if (/[\ud800-\udbff](?![\udc00-\udfff])|(^|[^\ud800-\udbff])[\udc00-\udfff]/.test(decoded)) invalid("the file is not valid JSON.");
        if (tokens[i + 1] === ":") {
          var scope = stack[stack.length - 1];
          if (scope[decoded]) invalid("a field appears more than once.");
          scope[decoded] = true;
        }
      } else if (/^[-0-9]/.test(token) && parseInteger(token) === null) {
        invalid("numbers must be whole numbers.");
      }
    });
    return value;
  }

  function members(value, allowed, owner) {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(owner + " must be a JSON object.");
    Object.keys(value).forEach(function (key) {
      if (allowed.indexOf(key) < 0) invalid(owner + " contains an unknown field.");
    });
    return value;
  }

  function typed(object, key, type, required) {
    if (!has(object, key)) {
      if (required) invalid(key + " is required.");
      return;
    }
    if (typeof object[key] !== type) invalid(key + (type === "number" ? " must be a whole number." : " must be a string."));
  }

  function parseProfile(text) {
    if (!text) invalid("the file is empty.");
    if (new TextEncoder().encode(text).length > MAX_BYTES) invalid("the file is larger than 1.25 MiB.");
    var root = members(strictJson(text.replace(/^\ufeff/, "")), ROOT_KEYS, "the profile");
    typed(root, "schema", "string", true);
    if (root.schema !== SCHEMA) invalid("this is not a vestigo-tunnel-profile file.");
    typed(root, "version", "number", true);
    if (root.version !== 1) invalid("this profile version is not supported.");
    ["mode", "relayUrl", "nodeId", "agentSecret"].forEach(function (key) { typed(root, key, "string", true); });
    ["relaySpkiPin", "relayCaCertPem", "publicOrigin", "apiToken"].forEach(function (key) { typed(root, key, "string", false); });
    typed(root, "listenPort", "number", false);
    if (has(root, "transport")) {
      members(root.transport, TRANSPORT_KEYS, "transport");
      TRANSPORT_KEYS.forEach(function (key) { typed(root.transport, key, TRANSPORT[key].integer ? "number" : "string", false); });
    }
    var errors = validate(root);
    var first = Object.keys(errors)[0];
    if (first) invalid(errors[first]);
    return root;
  }

  function parsePairing(code) {
    var message = "This is not a valid Vestigo pairing code.";
    if (code.length > 8192 || code.indexOf(PAIRING_PREFIX) !== 0) fail(message);
    var payload = code.slice(PAIRING_PREFIX.length);
    if (!/^[A-Za-z0-9_-]+$/.test(payload)) fail(message);
    var data;
    try {
      var padded = payload.replace(/-/g, "+").replace(/_/g, "/") + "===".slice((payload.length + 3) % 4);
      data = JSON.parse(decodeText(fromBase64(padded)));
    } catch (e) { fail(message); }
    var allowed = ["relayUrl", "nodeId", "agentSecret", "mode", "relaySpkiPin"];
    if (!data || typeof data !== "object" || Array.isArray(data) ||
        Object.keys(data).some(function (key) { return allowed.indexOf(key) < 0; }) ||
        (data.mode !== "e2ee" && data.mode !== "direct")) fail(message);
    var profile = {
      mode: data.mode === "direct" ? "DirectHttps" : "EndToEndTls",
      relayUrl: data.relayUrl, nodeId: data.nodeId, agentSecret: data.agentSecret
    };
    if (data.relaySpkiPin !== undefined && data.relaySpkiPin !== null) profile.relaySpkiPin = data.relaySpkiPin;
    var errors = validate(profile);
    var first = Object.keys(errors)[0];
    if (first) fail(message + " " + errors[first]);
    return profile;
  }

  function parseSource(text) {
    text = text.replace(/^\ufeff/, "").trim();
    if (text[0] !== "{") return { profile: parsePairing(text), complete: false };
    var data;
    try { data = JSON.parse(text); } catch (e) { invalid("the file is not valid JSON."); }
    if (!has(data, "schema") && typeof data.pairingCode === "string")
      return { profile: parsePairing(data.pairingCode), complete: false };
    return { profile: parseProfile(text), complete: true };
  }

  function generateToken() {
    var bytes = crypto.getRandomValues(new Uint8Array(32));
    return toBase64(bytes).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  }

  function fileName(profile) { return profile.nodeId + ".vestigo-tunnel.json"; }
  function serialize(profile) { return JSON.stringify(profile, null, 2) + "\n"; }
  function msiCommand(profile) {
    return 'msiexec.exe /i ".\\Vestigo.msi" /qn VESTIGO_TUNNEL_PROFILE="C:\\Secure\\' + fileName(profile) + '"';
  }

  if (typeof module === "object" && module.exports) {
    module.exports = { parseProfile: parseProfile, parseSource: parseSource, certificateToPem: certificateToPem,
      generateToken: generateToken, msiCommand: msiCommand };
  }
  if (typeof document === "undefined") return;

  // ---- Page -------------------------------------------------------------

  var tool = document.getElementById("tp-tool");
  if (!tool) return;
  function el(id) { return document.getElementById("tp-" + id); }

  var TEXT_FIELDS = ["relayUrl", "nodeId", "agentSecret", "apiToken", "relaySpkiPin", "listenPort", "publicOrigin"];
  var REQUIRED = ["relayUrl", "nodeId", "agentSecret"];
  var CA_HINT = el("ca-hint").textContent;
  var touched = {};
  var caPem;
  var caError = "";
  var current = null;
  var filled = false;
  // Each new selection supersedes a file read that is still in progress.
  var loadSequence = 0;
  var caSequence = 0;
  var caPending = false;

  function mode() { return tool.querySelector('input[name="tp-mode"]:checked').value; }
  function setMode(value) { tool.querySelector('input[name="tp-mode"][value="' + value + '"]').checked = true; }
  function text(key) { return el(key).value.trim(); }
  function integerOrNaN(value) { var n = parseInteger(value); return n === null ? NaN : n; }

  function collect() {
    var p = { schema: SCHEMA, version: 1, mode: mode(), relayUrl: text("relayUrl"), nodeId: text("nodeId"), agentSecret: text("agentSecret") };
    if (text("relaySpkiPin")) p.relaySpkiPin = text("relaySpkiPin");
    if (caPem) p.relayCaCertPem = caPem;
    if (p.mode === "DirectHttps" && text("publicOrigin")) p.publicOrigin = text("publicOrigin");
    if (text("apiToken")) p.apiToken = text("apiToken");
    if (text("listenPort")) p.listenPort = integerOrNaN(text("listenPort"));
    var transport = {};
    TRANSPORT_KEYS.forEach(function (key) {
      var spec = TRANSPORT[key], value = text(key);
      if (!value) return;
      if (spec.integer) {
        if (integerOrNaN(value) !== Number(spec.initial)) transport[key] = integerOrNaN(value);
      } else if (parseDuration(value) !== parseDuration(spec.initial)) {
        transport[key] = value;
      }
    });
    if (Object.keys(transport).length) p.transport = transport;
    return p;
  }

  function render() {
    var p = collect();
    var errors = validate(p);
    if (caError) errors.relayCaCertPem = caError;
    var direct = p.mode === "DirectHttps";
    el("direct-warning").hidden = !direct;
    el("origin-field").hidden = !direct;

    TEXT_FIELDS.concat(TRANSPORT_KEYS, ["relayCaCertPem"]).forEach(function (key) {
      var input = el(key === "relayCaCertPem" ? "ca" : key);
      var message = errors[key] || "";
      if (REQUIRED.indexOf(key) >= 0 && !p[key] && !touched[key]) message = "";
      el(key + "-error").textContent = message;
      input.setAttribute("aria-invalid", message ? "true" : "false");
    });

    var reveal = el("reveal").checked;
    el("quick").type = el("agentSecret").type = el("apiToken").type = reveal ? "text" : "password";

    var count = Object.keys(errors).length;
    current = count || caPending ? null : p;
    var preview = Object.assign({}, p);
    ["agentSecret", "apiToken"].forEach(function (key) { if (preview[key] && !reveal) preview[key] = "********"; });
    el("preview").textContent = serialize(preview);
    el("summary").textContent = current ? "Ready to download." : "Complete the required fields and fix any errors to continue.";
    el("download").textContent = current ? "Download " + fileName(current) : "Download profile";
    ["download", "copy", "copy-msi"].forEach(function (id) { el(id).disabled = !current; });
    el("copy-token").disabled = !isApiToken(p.apiToken);
  }

  function status(id, message, isError) {
    el(id).textContent = message;
    el(id).classList.toggle("tp-status-error", !!isError);
  }

  function setCa(pem, label) {
    caSequence += 1;
    caPending = false;
    caPem = pem;
    caError = "";
    el("ca").value = "";
    el("ca-hint").textContent = pem ? "Embedded certificate: " + label + "." : CA_HINT;
    el("ca-clear").hidden = !pem;
  }

  function fill(source) {
    var p = source.profile;
    // Values prepared before the first pairing code stay. Values that belonged to an earlier node do not carry over.
    var replace = source.complete || filled || !!text("nodeId") || !!text("agentSecret");
    filled = true;
    setMode(p.mode);
    ["relayUrl", "nodeId", "agentSecret", "relaySpkiPin"].forEach(function (key) { el(key).value = p[key] || ""; });
    if (replace) {
      ["apiToken", "listenPort", "publicOrigin"].forEach(function (key) { el(key).value = p[key] === undefined ? "" : String(p[key]); });
      var t = p.transport || {};
      TRANSPORT_KEYS.forEach(function (key) { el(key).value = t[key] === undefined ? TRANSPORT[key].initial : String(t[key]); });
      setCa(p.relayCaCertPem === undefined ? undefined : encodePem(decodePem(p.relayCaCertPem)), "from the opened profile");
      el("advanced").open = !!(p.relaySpkiPin || p.relayCaCertPem || p.listenPort || p.publicOrigin || Object.keys(t).length);
    } else if (p.relaySpkiPin) {
      el("advanced").open = true;
    }
    el("quick").value = "";
    status("quick-status", "Filled in the details for " + p.nodeId + ".");
    status("status", "");
    render();
  }

  function load(source) {
    try { fill(parseSource(source)); } catch (e) { status("quick-status", e.message, true); }
  }

  function readFile(file, limit, tooLarge) {
    if (file.size > limit) return Promise.reject(new Error(tooLarge));
    return file.arrayBuffer().then(function (buffer) { return new Uint8Array(buffer); },
      function () { fail("The file could not be read."); });
  }

  function copy(value, message) {
    function fallback() {
      var area = document.createElement("textarea");
      area.value = value;
      area.className = "sr-only";
      document.body.appendChild(area);
      area.select();
      var ok = false;
      try { ok = document.execCommand("copy"); } catch (e) { ok = false; }
      area.remove();
      status("status", ok ? message : "Could not copy. Show the secrets and copy the text manually.", !ok);
    }
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(value).then(function () { status("status", message); }, fallback);
    } else fallback();
  }

  el("quick-apply").addEventListener("click", function () {
    loadSequence += 1;
    if (!text("quick")) status("quick-status", "Paste a pairing code or relay output first.", true);
    else load(el("quick").value);
  });
  el("quick").addEventListener("paste", function (event) {
    loadSequence += 1;
    var pasted = event.clipboardData ? event.clipboardData.getData("text") : "";
    if (!pasted) { setTimeout(function () { load(el("quick").value); }, 0); return; }
    // Read the clipboard directly, because a single-line field drops line breaks.
    event.preventDefault();
    el("quick").value = pasted;
    load(pasted);
  });
  el("upload").addEventListener("change", function () {
    var file = this.files[0];
    this.value = "";
    if (!file) return;
    var sequence = ++loadSequence;
    readFile(file, MAX_BYTES, "Invalid tunnel profile: the file is larger than 1.25 MiB.").then(function (bytes) {
      if (sequence !== loadSequence) return;
      var content;
      try { content = decodeText(bytes); } catch (e) { invalid("the file must be UTF-8 text."); }
      load(content);
    }).catch(function (e) { if (sequence === loadSequence) status("quick-status", e.message, true); });
  });
  el("ca").addEventListener("change", function () {
    var file = this.files[0];
    if (!file) return;
    setCa(undefined);
    var sequence = caSequence;
    caPending = true;
    render();
    readFile(file, MAX_CA_CHARS, "The certificate file is larger than 1 MiB.").then(function (bytes) {
      if (sequence === caSequence) setCa(certificateToPem(bytes), file.name);
    }).catch(function () {
      if (sequence !== caSequence) return;
      setCa(undefined);
      caError = "Choose one public X.509 certificate in PEM or DER format, without a private key.";
      el("ca-clear").hidden = false;
    }).then(render);
  });
  el("ca-clear").addEventListener("click", function () { setCa(undefined); render(); });
  el("generate").addEventListener("click", function () {
    el("apiToken").value = generateToken();
    status("status", "Generated a new API token. Keep a copy for your MCP client.");
    render();
  });
  el("copy-token").addEventListener("click", function () { copy(text("apiToken"), "Copied the API token."); });
  el("copy").addEventListener("click", function () { if (current) copy(serialize(current), "Copied the profile JSON."); });
  el("copy-msi").addEventListener("click", function () { if (current) copy(msiCommand(current), "Copied: " + msiCommand(current)); });
  el("download").addEventListener("click", function () {
    if (!current) return;
    var url = URL.createObjectURL(new Blob([serialize(current)], { type: "application/json" }));
    var link = document.createElement("a");
    link.href = url;
    link.download = fileName(current);
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(function () { URL.revokeObjectURL(url); }, 10000);
    status("status", "Downloaded " + link.download + ".");
  });

  tool.addEventListener("input", function (event) {
    if (event.target.type === "file" || event.target.id === "tp-quick") return;
    if (event.target.id !== "tp-reveal") status("status", "");
    render();
  });
  tool.addEventListener("focusout", function (event) {
    var key = (event.target.id || "").slice(3);
    if (REQUIRED.indexOf(key) >= 0 && !touched[key]) { touched[key] = true; render(); }
  });
  var offline = document.querySelector('a[href$="/tunnel-profile/offline.html"]');
  if (offline) {
    offline.href = "offline.html";
    offline.download = "vestigo-tunnel-profile-generator.html";
  }
  render();
})();
