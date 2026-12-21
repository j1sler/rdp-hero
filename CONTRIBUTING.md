# Contributing to RDP Hero

Thanks for helping. Bug reports, ideas and pull requests are all welcome.

## Reporting bugs

Open an issue with the RDP Hero version, Windows version, what you did, what you expected and what happened.
For connection problems, include the exact error message or RDP disconnect code.

**Never paste passwords, private keys, Passbolt exports, real hostnames or your `config.json` into an issue.**
Logs from `%APPDATA%\RdpHero\logs` leave out hostnames and usernames; still read them before you attach one. Security problems go through private reporting, see [SECURITY.md](SECURITY.md).

## Pull requests

1. Fork the repository and create a branch from `main`.
2. Keep changes focused; one topic per pull request.
3. Build and test before you push:
   ```powershell
   dotnet build RdpHero.slnx -c Release
   dotnet test RdpHero.slnx -c Release
   ```
4. Add or update tests for behaviour you change.
5. Describe what changed and how you tested it.

## Security rules

Code that touches credentials must follow the
[hard security rules](docs/PROGRESS.md#hard-security-rules-non-negotiable). In short: no secret is ever
written to disk or logs, and new crypto or credential dependencies need discussion in an issue first.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
