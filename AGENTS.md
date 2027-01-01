# Agent Instructions

These instructions govern maintenance of the public **T3-Monitor** repository (`https://github.com/eddiez529/T3Monitor`).

## Non-Negotiable Safety & Privacy Boundaries

- **Strictly read-only against T3 Code**: `T3Monitor.Core`, `T3Monitor.Hub`, and the desktop HUD may only open T3 Code's `statev2.sqlite` in short-lived read-only WAL transactions (`Mode=ReadOnly`, `PRAGMA query_only = ON`). Never write to T3 Code's SQLite database or runtime files.
- **Source-side whitelist projection**: Sync protocol payloads and Hub caches may carry only explicit whitelisted metadata (project/thread IDs or opaque aliases, sanitized titles, structured role/state/attention enums, timers, subagent summaries, opaque 32-hex message fingerprints, and disposition state). Never transmit or persist raw message text, tool output, commands, workspace paths, raw `messageId` values, hidden reviewer prose, or credentials. Title regex sanitization acts strictly as an egress circuit-breaker, never as a substitute for source-side projection.
- **Token & endpoint protection**: Never log, print, commit, or transmit `sync.token` outside the `Authorization: Bearer` header over approved destinations. Keep redirects disabled, proxy forwarding disabled for token-bearing sync calls, and URL userinfo rejected. Default Hub listeners refuse wildcard binds unless explicitly enabled; default clients permit `https://` and loopback/private/CGNAT `http://` only unless explicitly overridden.
- **Public repository cleanliness**: Never commit personal project names, private network addresses, machine-specific user paths, runtime caches, `sync.token`, live SQLite files, or unapproved external/private workflows. Keep runtime state and personal deployment directories outside this Git repository.
- **Commit vs publication boundary**: A local commit never authorizes pushing to a remote, creating tags/releases, or modifying live host services/scheduled tasks.

## Project Positioning & Confirmed Usage Envelope

- **Standalone desktop monitor + optional multi-machine Sync Hub** for T3 Code:
  - Desktop HUD: Windows 10/11 native WPF (`net10.0-windows`, `win-x64`).
  - Core & Sync Hub: cross-platform `.NET 10` (`net10.0`); Windows is live-tested in CI/development, while Linux Hub deployment is documented as standard `.NET 10` guidance unless explicitly verified on Linux.
- **Single-user multi-device trust model**: Multi-machine sync targets one user across trusted personal devices over LAN, private VPN (WireGuard / Tailscale / ZeroTier), or a self-hosted HTTPS reverse proxy using a shared 64-hex Bearer token. Multi-tenant accounts/OAuth are explicitly deferred (not a v1 blocker). Concurrent edits follow single-writer Hub serialization + `If-Match` optimistic concurrency (`409` refresh without blind replay).
- **Default generic mode + optional Work Charter mode**: New installs default to generic T3 Code monitoring (no forced `Direct / Team / Team+A` chips or title-based role guessing). Enabling Work Charter mode unlocks closed title-role detection (`A / O / D / R / R-N`), idle `R` auto-hiding, and seamless pairing with [eddiez-multi-harness-kit](https://github.com/eddiez529/eddiez-multi-harness-kit).
- **Closed structured triggers only**: Automatic attention classification uses strict closed whole-line trailing tags outside top-level code fences (built-in EN/ZH tags plus optional closed literal user tags). Never reintroduce open-ended free-text regex intent guessing.

## Read Before Relevant Changes

- [PROJECT-PLAN.md](PROJECT-PLAN.md): evolution end-state (`#north-star`), 3-tier chassis (`#chassis`), shared cross-entry contracts, and explicit deferred scope.
- [docs/SYNC-PROTOCOL.md](docs/SYNC-PROTOCOL.md) (and [docs/SYNC-PROTOCOL.zh-CN.md](docs/SYNC-PROTOCOL.zh-CN.md)): Sync Protocol v2 contract, security boundaries, and compatibility guarantees.
- [README.md](README.md) & [README.zh-CN.md](README.zh-CN.md): user-facing bilingual onboarding, prompt snippets, and Multi-Harness pairing documentation.

## Verification

Run affected builds and suites in Release mode before freezing a candidate:

```powershell
dotnet build T3Monitor.sln -c Release --nologo
dotnet run --project src/T3Monitor.Tests/T3Monitor.Tests.csproj -c Release --no-build
dotnet run --project src/T3Monitor.SyncTests/T3Monitor.SyncTests.csproj -c Release --no-build
```

Note: Both test suites run inside `IsolatedHudHost` (a blank WPF `Application` with synthetic-directory read/watch guards) without starting `T3Monitor.App` or contending on the live desktop single-instance mutex. Pass `--live-db` only when explicitly running a read-only smoke check against the current user's local T3 database.
