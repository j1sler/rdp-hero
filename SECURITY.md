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
- A pinned Passbolt entry or saved account does not silently follow a connection to another server: changing the host or port asks
  before keeping it, and the default account is used only after you allow it once per server. Automatic sign-in looks up the new host in
  Passbolt and uses a single sure match without asking: an entry whose URL fits the host, protocol and port.
  For anything weaker, such as only the name, it asks.
- Locking also stops a sign-in that is still under way, including an SSH one waiting at the host-key prompt.
  Sessions that are already connected stay open.
- SSH uses strict host-key checking (unknown keys are confirmed, changed keys are blocked), also across several
  running instances.
- Before an RDP sign-in, RDP Hero verifies the server's certificate. If Windows cannot verify it, you decide, with No as
  the default; the answer counts for that exact certificate only. Certificates that Windows reports as
  revoked are always refused. If a revocation list cannot be reached, that alone does not count against the certificate.
- Passwords in files of other programs are skipped, never imported, also when they are part of an address
  (`user:password@server`; 0.2.0 [saved those](docs/REVIEW-0.3.0.md#affects-020)). Unless you say a list is your own, each of its
  connections asks for a username and password, names the server it goes to, and shares no drives, printers or
  clipboard. It never uses saved accounts, Passbolt or your Windows sign-in.
- RDP requires NLA/CredSSP and strict server authentication. A test drives the real Windows control against a
  server without NLA and checks that it refuses and sends no sign-in data.
- Terminal output, terminal messages, Passbolt responses and decompressed OpenPGP data have size limits.
- Logs identify a connection by a short id and contain no hostnames, usernames, Passbolt ids or source paths.
- The Passbolt server key fingerprint is pinned on first use.
- For SSH keys RDP Hero saves the path of the key file only. It reads the file for each sign-in and keeps neither the key
  nor its passphrase. Paths like `\\server\share` are refused, because opening one makes Windows sign in to that server.
  A key on a drive you mapped yourself works; reading it can make Windows sign in to that file server. The Passbolt entry
  of a passphrase has its own field and is never picked as a password by the automatic search.
- Changing a folder or moving a connection asks first when servers would get a stored sign-in they did not get before.
- Reconnecting by itself uses only what is unlocked at that moment, and only the username and Passbolt entry of the
  last session in that tab. When it finds another one, it waits. When you connect yourself and it is another one than in the last session of that tab, RDP Hero shows both and asks,
  unless you just typed it. Two gaps remain in 0.3.3: typing only the username for a key file counts as typed, also when the key file of the
  connection was changed; and **Connect when back** in a tab that never connected has no last session to compare with. Both only
  concern the server you chose. Reconnecting never opens a prompt, never runs once RDP Hero locked
  since you connected or the connection was edited, never repeats a refused sign-in, and stops after five attempts
  without a stable session. What fails after an SSH server showed its host key counts as refused, because many servers do not say no but close
  the connection or stay silent. For RDP, everything counts as refused that ends without a session after the certificate check.
- Limits of that: **Connect when back** after a refused attempt of your own sends the same sign-in once more. One attempt can present a password
  twice, because the Windows control connects a second time, and an SSH server that refused it can ask once more with "keyboard-interactive".
  A refused RSA key is presented up to three times, once for each kind of signature.
- `NoStoredSecretsTests` sends marked secrets through every kind of sign-in and searches everything RDP Hero wrote. It also
  lists every property that may be saved, so a new one cannot slip in unnoticed.

See [docs/PROGRESS.md](docs/PROGRESS.md#hard-security-rules-non-negotiable) for the full list and the known limits.

## Malware under your own account

Windows lets programs of the same user do a lot to each other. While Passbolt is unlocked, RDP Hero's memory holds your
Passbolt private key, your organisation's metadata keys and the access token. Since 0.3.2:

**What RDP Hero does**

- It refuses direct access to its process to other programs that run as you without administrator rights: no reading or writing
  of its memory, no new threads, no copied handles, no changed permissions. The program starts itself a second time and asks Windows to create that
  second process with these limits.
- .NET's diagnostics channel, through which any program of yours could ask for a memory dump, is closed.
- **Settings > Lock Passbolt** removes the Passbolt keys sooner than the rest: after 1 or 5 minutes without use, or after each
  connection. "After each connection" means when a sign-in that may use Passbolt ends, also a failed one, and after a minute
  without use. RDP Hero never locks Passbolt early during such a sign-in, open questions included. By default the keys stay until
  everything locks.

This stops simple password stealers that read the memory of running programs. The second start is needed for that: only then does
RDP Hero get to ask Windows for a process that has the limits when it is created. The new process id that comes with it protects nothing by itself.

**When a step fails**, for example because a security product forbids it, RDP Hero still starts, but does not hide it:

- A bar at the top of the window says what is missing for as long as RDP Hero runs. The log has a warning too.
- Unlocking Passbolt asks first, with No as the default. A Yes counts until RDP Hero closes. Reconnecting by itself never opens that question.
- Passwords you type and SSH key files work without another question.

When the second start works, RDP Hero looks twice: whether the new process already has the limits, and, if Windows lets it set them once
more itself, whether they are there after that. It cannot see what happened before the first look, and it does not look again later, and no bar does not mean that your PC is free of malware.

**What it cannot stop**

- Programs with administrator rights. They can read everything.
- Keyloggers, screen recorders and fake password prompts.
- A changed or replaced `RdpHero.exe`. The normal installation and the portable zip are in folders your account can write to.
  [Installing for all users](README.md#install) makes that harder.
- More skilled attacks that get code of their own into RDP Hero, for example by taking over one of its running threads (Windows
  protects those separately, and they are not covered), through window hooks as some keyboard and accessibility tools use them, or by
  starting RDP Hero under their own control. For a stronger barrier, run RDP Hero under a separate Windows account or on a separate PC.
- Reading the terminal: SSH and serial output is shown by WebView2, whose processes are not covered. Your Passbolt keys are not
  in them.
- Reading files. Programs of yours can decrypt the stored Passbolt key file as far as Windows protects it. The passphrase of
  the key is then the last protection, so choose a good one.

**If a private key was stolen**, it stays usable until the account no longer accepts it. Locking or a new passphrase does not
change that. Have the Passbolt user removed or replaced, and change the passwords it could see.
[A separate Passbolt account](docs/passbolt-account.md) that only sees your server entries keeps that damage small.

## Known limits of the prototype

- Live use against real Passbolt and serial hardware has had little testing; RDP was tested against Windows Server 2025. Remote Credential Guard and
  Restricted Admin have not been verified against live servers.
- **The certificate check and the sign-in are two connections.** With NLA, the Windows Remote Desktop control answers the
  server's NTLM challenge before it validates the certificate. RDP Hero therefore checks the certificate first, on a
  connection of its own. That stops fake servers, but not an attacker who controls the network path, lets the check
  reach the real server and then takes over the next connection. They could collect an NTLM response and try to guess
  the password offline. Use strong passwords, trusted networks, or Kerberos / Remote Credential Guard.
- The one secret on disk is your Passbolt private key, if you set up Passbolt. It keeps its own passphrase and is
  encrypted with Windows DPAPI for your user account. The passphrase is never saved.
- Passbolt's shared metadata keys are checked against the server address and the listed fingerprint, but not for who signed
  them. As with plain metadata, a compromised Passbolt server could change names and URLs of entries, and so steer which of
  your servers gets a password. It can also swap the encrypted secrets between entries. RDP Hero does not ask when an
  entry's URL starts to match another of your servers. The certificate check and the SSH host keys still limit it to
  servers you trust.
- Choosing a server that Passbolt suggests copies the name and address of that entry into the connection, and so into
  `config.json`. Passwords and usernames are not copied.
- In production RDP sessions, text you paste through the shared clipboard goes straight to the server. The question about line
  breaks exists for terminals only. Clipboard sharing is off unless you turn it on.
- Managed strings, third-party libraries and native controls can keep copies of secrets in memory longer
  than RDP Hero's own buffers. Since 0.3.2, RDP Hero asks Windows not to make a crash report of it. Whether other dump settings of
  a PC still make one was not tested.
- `config.json` and exported connection lists contain hostnames, usernames and Passbolt ids in plain text (never
  passwords). Redact them before sharing.
- Release builds are not code-signed yet.

Do not use the prototype with production credentials until these points are resolved for your environment.
