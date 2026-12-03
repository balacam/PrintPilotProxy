# Security Model

PrintPilotProxy is designed to act as a secure, restrictive gateway for internal PrintPilot clients. It operates on a **deny-by-default** and **least-privilege** architecture.

## Reporting a Vulnerability
Please do not report security vulnerabilities through public GitHub issues. Instead, please send an email to security@printpilot.com. We will acknowledge receipt of your vulnerability report and strive to send you regular updates about our progress.

## Threat Model
**CRITICAL WARNING: DO NOT expose PrintPilotProxy directly to the public Internet.** It is intended for internal network use only, to proxy traffic from internal clients out to the internet.
Its primary purpose is to allow restricted internal clients to reach external servers (like Office365 or SendGrid) securely.

## 1. Network ACL (Access Control List)
A new installation starts in `AllowAll` mode with `Security.DestinationPortRestrictionsEnabled = false` so isolated LAN PrintPilot clients can connect immediately; switch to `AllowList` and enable port restrictions when tightening production deployments. A configuration file that already exists keeps the mode it states. A file that does not state a mode (its `clientAccess` section or `mode` was lost by hand-editing or damage) fails closed: it is loaded as `AllowList` with the clients it still lists, and a warning names the file and the reason (PX-03). The same applies to a backup being restored or a file being imported, and a configuration sent over the management channel without a mode is refused. A `config.json` that cannot be parsed at all keeps the proxy stopped until a valid configuration is applied; see [CONFIGURATION.md](CONFIGURATION.md#when-the-file-cannot-be-read). The service logs a warning at start when the proxy listens on a publicly routable address, or accepts everyone without authentication on a non-loopback address.
- **IP / CIDR Validation**: The proxy verifies the incoming socket's IP address against the configured `AllowedClients` list.
- **Action**: Any connection from an IP not on the allow list is immediately dropped (HTTP 403 Forbidden).

### Protecting the configuration and the management channel
- **Secret handling**: `config.json` and its backups are readable only by SYSTEM and Administrators (inheritance is removed) on Windows, and are mode 0600 (backup folder 0700) owned by the service account on Linux/macOS. The management API never returns the stored upstream password; it shows `(unchanged)`, and sending that value back keeps the stored password.
- **Upstream password at rest**: Windows encrypts it with DPAPI (machine scope). Linux and macOS have no machine-scoped secret store a headless daemon can use, so the service encrypts it with AES-256-GCM under a random key it creates on first use in `/var/lib/printpilotproxy/secret.key` (macOS: `.../PrintPilotProxy/data/secret.key`), mode 0600, owned by the service account; stored values start with `ppx-aesgcm-v1:`. This protects against disclosure of `config.json`, a backup or an export. It does **not** protect against root or anyone who can read the key file, exactly like any file-based service secret: keep the state folder private and its backups as sensitive as the configuration. Copying `config.json` without the key leaves the password unreadable (the service then uses an empty password and logs a warning); a DPAPI value from Windows is recognised and not decrypted. The command-line tool sends a new password to the service over the local channel and never stores or prints it; it is never accepted as a command-line argument (prompt without echo, or `--password-stdin`).
- **Who may change settings**: Windows: by default the logged-in console user and administrators may start, stop and reconfigure the proxy through the service pipe. Linux/macOS: root, the service account and members of the `printpilotproxy` group (the socket is 0660 in a 0750 folder; the caller's uid and groups come from SO_PEERCRED / LOCAL_PEERCRED and are checked on every connection; anyone else gets read-only access if they can connect at all). Set `Ipc:RequireAdministrator` to `true` (service `appsettings.json`, or `Ipc__RequireAdministrator=true` in the environment / systemd unit) to require an administrator (Windows) or root / the service account (Linux, macOS); the service logs a warning at start while it is `false`.
- **Concurrency**: commands that change state are executed one at a time, and a repeated command (same correlation id) returns the earlier answer instead of running twice.
- **Linux group detection**: If a runtime does not return supplementary socket groups, the service uses the peer's kernel-reported primary group to decide group-based writes. Root and the service account retain their respective privileges.
- **Logs**: `Logging.RetentionDays`, `Logging.MaxSizeMb`, `Logging.MinimumLevel` and `Logging.RequestLoggingEnabled` are honoured by the service.

## 2. Destination Port Restrictions
Forward proxies can be abused to connect to internal services or send spam if unrestricted.
- **Enabled via Config**: `Security.DestinationPortRestrictionsEnabled = true`
- **Behavior**: The proxy inspects the requested URI in the HTTP `CONNECT` request. If the destination port is not explicitly in `AllowedDestinationPorts` (default 80, 443, 587, 465), the connection is dropped (HTTP 403 Forbidden).
- **Limit**: ports alone do not stop an allowed client from reaching an internal host on an allowed port (PX-05). The optional host allow list below narrows that.

## 2a. Destination Host Allow List (optional)
- **Enabled via Config**: `Security.DestinationHostRestrictionsEnabled = true` with entries in `Security.AllowedDestinationHosts`. Off by default; when off, behaviour is unchanged.
- **Behavior**: after the client ACL, authentication and port checks, a CONNECT or plain HTTP request is forwarded only if the host it names matches an entry: an exact host name, `*.example.com` (subdomains only), a single IP or a CIDR range. Anything else gets HTTP 403 and one `Proxy request denied: ... Destination host <host> is not allowed` warning line. Changes take effect on apply, without a proxy restart.
- **What it is and is not**: the check is **name-based and not DNS-pinned**. It compares the host string the client sent (case-insensitive, punycode for internationalised names); the proxy then resolves that name itself to connect. Consequences:
  - A name entry allows whatever that name resolves to at the time. If an attacker controls DNS for an allowed name, or an allowed name resolves to an internal address, the tunnel goes there. Allow names whose DNS you trust.
  - An IP or CIDR entry only matches a request that names a literal IP. It does not cover a host name that resolves into that range, and a name entry does not cover its IP: list both forms if clients use both.
  - It does not inspect the tunnelled traffic (no TLS interception), so it cannot see the TLS SNI or HTTP `Host` inside the tunnel.
  - An upstream proxy (`UpstreamProxy.Mode = Manual`) receives the same host name; the check happens before it.
- Keep the IP allow list and the network firewall; the host list is an additional narrowing, not a replacement.

## 3. Cryptographic HMAC Authentication (Zero-Touch)
PrintPilotProxy supports an optional protocol HMAC (`PrintPilot-HMAC`) and replay cache. The shared secret is derived from distributed code, so software that reproduces the derivation can generate valid headers. This is not per-device enrollment or proof that an allowed-IP request came from the genuine PrintPilot executable.
- **Enabled via Config**: `Security.RequireAuthentication = true`
- **Protocol**: Clients must include a `Proxy-Authorization` or `X-PrintPilot-Auth` header.
- **Mechanism**: The header contains a protocol version, a Unix timestamp, a random nonce, and a SHA-256 HMAC signature.
- **Key Generation**: Both the Client and Proxy derive a shared secret using obfuscated byte fragments combined with a salt. No manual key exchange is required.
- **Boundary**: Obfuscation is not secret provisioning. Retain the IP allow list and network firewall; use separately provisioned credentials if unique client authentication is required. Destination policy checks ports and, optionally, the requested host name (see 2a); it is not DNS-pinned.
- **Replay Protection**: The proxy enforces a strict clock skew validation (maximum 5 minutes) based on the timestamp. Requests with expired timestamps are rejected.

### Authentication Header Example
```text
Proxy-Authorization: PrintPilot-HMAC v=1,ts=1690000000,nonce=abc123def456,sig=a1b2c3d4...
```

## 4. End-to-End Encryption (No MITM)
PrintPilotProxy utilizes the HTTP `CONNECT` method to establish blind TCP tunnels.
- **No Decryption**: The proxy does **NOT** decrypt TLS/SSL traffic. HTTPS interception (Man-in-the-Middle) is explicitly disabled in the underlying Unobtanium engine.
- **Certificate**: While the engine generates a local root certificate (`C:\ProgramData\PrintPilotProxy\rootCert.pfx`), it is not used to decrypt client traffic. It exists solely to satisfy the Unobtanium library's initialization requirements.

## 5. Security Audits
The `PrintPilotProxy.Core` library includes an automated `SecurityAuditor`. This runs continuous checks against the current configuration and issues warnings in the UI if it detects:
- `AllowAll` mode is enabled.
- The proxy is bound to `0.0.0.0` (All Interfaces) instead of a specific adapter.
- Destination port restrictions are disabled.
- Excessively broad CIDR ranges (e.g., `/8`) are allowed.
- The configuration is invalid, or `config.json` cannot be read (SEC007, Critical).
- Destination host restrictions are off (SEC008, an Info-level hint: the restriction is optional, so it does not raise the overall level).

## 6. Firewall
On Linux and macOS the service does not manage the firewall: the firewall manager reports "not managed on this platform", `firewall apply`/`remove` are refused with that explanation, and the administrator opens TCP on the listener port and UDP 37421 for the client networks (commands in [LINUX.md](LINUX.md#3-open-the-firewall)).

### Windows Firewall rules
With `Firewall.RuleEnabled` the service keeps two inbound allow rules for its own executable: `PrintPilotProxy` for TCP on `Listener.Port` and `PrintPilotProxy Discovery (UDP-In)` for UDP 37421. In `AllowList` mode their remote addresses are the enabled allowed clients. They apply to every firewall profile on purpose (customer LANs are often classified Public). Up to 1.0.2 a single rule allowed every protocol and port for the executable (and the install script added one for the management app, which never accepts connections); the first time the new service applies its firewall configuration the rules are replaced by name.
