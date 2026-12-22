# Security policy

RDP Hero handles remote-access credentials, so security reports are welcome and taken seriously.

## Supported versions

RDP Hero is an early prototype. Only the latest release and the `main` branch get fixes.

## Reporting a vulnerability

Please **do not open a public issue** for a security problem.

Use GitHub's private reporting instead: open the repository's **Security** tab and choose
**Report a vulnerability**. Include:

- the version or commit you tested,
- what an attacker can do and what they need (network position, local access, a malicious server),
- steps to reproduce, and any proof of concept.

You should get a first reply within 14 days. This is a free, volunteer project, so there is no bug bounty.

## Security design in short

- RDP Hero never intentionally writes secrets to disk, logs or the Windows Credential Manager. They are
  fetched from Passbolt per connection, and RDP Hero's own buffers are cleared after use.
- The Passbolt private key is stored DPAPI-protected (CurrentUser); the passphrase is kept in memory only
  and wiped on lock, idle timeout or exit.
- A stored credential does not silently follow a connection to another server: changing the host or port asks
  before keeping it, and the default account is used only after you allow it once per server.
- Locking also stops a sign-in that is still under way, including an SSH one waiting at the host-key prompt.
  Sessions that are already connected stay open.
- SSH uses strict host-key checking (unknown keys are confirmed, changed keys are blocked), also across several
  running instances.
- Before an RDP sign-in, RDP Hero verifies the server's certificate. If Windows cannot verify it, you decide, with No as
  the default; the answer counts for that exact certificate only. Certificates that Windows reports as
  revoked are always refused. If a revocation list cannot be reached, that alone does not count against the certificate.
- Passwords in files of other programs are skipped, never imported. Unless you say a list is your own, each of its
  connections asks for a username and password, names the server it goes to, and shares no drives, printers or
  clipboard. It never uses saved accounts, Passbolt or your Windows sign-in.
- RDP requires NLA/CredSSP and strict server authentication. A test drives the real Windows control against a
  server without NLA and checks that it refuses and sends no sign-in data.
- Terminal output, terminal messages, Passbolt responses and decompressed OpenPGP data have size limits.
- Logs identify a connection by a short id and contain no hostnames, usernames, Passbolt ids or source paths.
- The Passbolt server key fingerprint is pinned on first use.

See [docs/PROGRESS.md](docs/PROGRESS.md#hard-security-rules-non-negotiable) for the full list and the known limits.

## Known limits of the prototype

- Live use against real Passbolt and serial hardware has had little testing; RDP was tested against Windows Server 2025. Remote Credential Guard and
  Restricted Admin have not been verified against live servers.
- **The certificate check and the sign-in are two connections.** With NLA, the Windows Remote Desktop control answers the
  server's NTLM challenge before it validates the certificate. RDP Hero therefore checks the certificate first, on a
  connection of its own. That stops fake servers, but not an attacker who controls the network path, lets the check
  reach the real server and then takes over the next connection. They could collect an NTLM response and try to guess
  the password offline. Use strong passwords, trusted networks, or Kerberos / Remote Credential Guard.
- Managed strings, third-party libraries and native controls can keep copies of secrets in memory longer
  than RDP Hero's own buffers. Crash-dump exclusion has not been verified.
- `config.json` and exported connection lists contain hostnames, usernames and Passbolt ids in plain text (never
  passwords). Redact them before sharing.
- Release builds are not code-signed yet.

Do not use the prototype with production credentials until these points are resolved for your environment.
