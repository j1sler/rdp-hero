# Notes for coding agents

- Windows-only .NET 10 WPF app. Build: `dotnet build RdpHero.slnx -c Release`. Test: `dotnet test RdpHero.slnx -c Release`
  (the WPF/WebView2 tests need an interactive desktop session).
- Read `docs/PROGRESS.md` first. Its "Hard security rules" are non-negotiable: no secret on disk or in logs,
  and ask before adding any crypto or credential dependency.
- This is a public repository. Never commit personal data, real hostnames, credentials, local paths or lab
  secrets. Use placeholders like `alice`, `CORP`, `srv01.corp.local` or `lab.local` in tests and docs.
- Commit with a GitHub no-reply address (`git config user.email` in this repository), never a personal one.
- Build output (`bin/`, `obj/`, `artifacts/`, `prototype/`) is ignored; do not commit it.
- The `lab/` scripts create a local test lab; they must keep reading secrets from the lab folder, never from the repo.
