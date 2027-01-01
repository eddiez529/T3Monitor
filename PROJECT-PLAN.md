# T3-Monitor Project Plan

<a id="north-star"></a>
## Evolution End-State & Usage Scenarios

### Outcome & Shared Capabilities
**T3-Monitor** is an independent, MIT-licensed desktop HUD and optional multi-machine Sync Hub for T3 Code (read-only against `statev2.sqlite`).

- **Standalone mode**: Any Windows 10/11 T3 Code user launches a lightweight edge-docked HUD to see active, waiting, blocked, and running threads across all local projects, with hover peek, detailed inspection, one-click focus/jump, and zero writes to T3 Code.
- **Multi-machine mode**: A user working across multiple devices (e.g., office desktop, home PC, laptop) runs `T3Monitor.Hub` on one always-on host (or NAS/VPS) and connects clients over LAN, private VPN (WireGuard / Tailscale / ZeroTier), or an HTTPS reverse proxy to monitor all environments and synchronize `Done` / `Pin` dispositions (`✓` / `📌`).
- **Progressive adoption & Multi-Harness pairing**:
  1. **Zero-config**: Out-of-the-box monitoring for runs, subagents, background tasks, native T3 approvals/questions, and manual pins.
  2. **Closed trailing tags**: Copy a 5-line prompt snippet (English or Chinese) into agent instructions to enable sticky read-preserved classification (`Choice` / `Confirm` / `Action`).
  3. **Optional Work Charter mode**: Opt in to pair with [eddiez-multi-harness-kit](https://github.com/eddiez529/eddiez-multi-harness-kit) for structured `A / O / D / R` role badges, idle `R` auto-hiding, and project collaboration mode indicators.

### Real Usage, Concurrency & Trust Boundaries
- **User & trust envelope**: Single user across personal devices on a trusted private network or HTTPS reverse proxy. Shared 64-hex Bearer token grants read access to all synced summaries and write access to non-Hub-reserved environments and online dispositions; this boundary is explicitly documented.
- **Concurrency**: Single-writer serialized Hub cache (`hub-cache.json`) with atomic replace and `If-Match` revision checks (`409` refreshes without replaying stale actions). Covers real single-user multi-device clicks plus periodic heartbeats.
- **Platform**: Windows 10/11 `win-x64` for WPF HUD; cross-platform `.NET 10` for `T3Monitor.Core` and `T3Monitor.Hub` (Windows live-verified; Linux Hub documented via standard `.NET 10` guidance and explicitly marked unverified on Linux in v1).
- **PowerShell compatibility**: Public launch and portable-packaging scripts target both Windows PowerShell 5.1 and PowerShell 7 without injecting external arguments into dynamic script source.

<a id="chassis"></a>
## Three-Tier Chassis & Shared Contracts

### Chassis Classification

| Tier | Scope | Handling |
|---|---|---|
| **Must-Keep Chassis** | 1. **Read-only SQLite + Source Whitelist Projection**: Short WAL read-only transactions; Sync v2 enum-only wire contract (no prose/raw IDs/paths) + neutral `[redacted]` egress fallback.<br>2. **Versioned Config & Lossless Migration (`v4`)**: Single schema in `T3Monitor.Core` covering endpoint policy, `WorkCharterModeEnabled`, `UiLanguage` (`auto`/`zh-CN`/`en-US`), closed `IntentTags`, `ModelAliases`, and `CustomT3UserDataDir`. Existing `v1–v3` configs migrate losslessly with `WorkCharterModeEnabled = true` and `UiLanguage = "zh-CN"`; brand-new installs default to `WorkCharterModeEnabled = false` and `UiLanguage = "auto"`.<br>3. **Centralized Bilingual i18n Layer**: Resource/localization layer for all WPF UI, menus, settings, toasts, and offline banners—zero scattered language branches in rendering code.<br>4. **Pure `net10.0` Core & Hub + Unified Endpoint Policy**: Zero WPF dependencies in Core/Hub; single endpoint-validation authority shared by Hub listener validation, `SyncClient`, and Settings validation.<br>5. **Public Hygiene & Clean Governance**: MIT `LICENSE`, `.gitignore`, sanitized test fixtures, automated public-cleanliness gate, and private-free `AGENTS.md` / `PROJECT-PLAN.md`. | Required in v1; no stubs, silent downgrades, or hidden removals. |
| **Phased Mutable Modules** | Bilingual `README.md` / `README.zh-CN.md` and `docs/SYNC-PROTOCOL*.md`, parameterized portable packaging script, GitHub Actions Windows CI workflow, Settings UI layout refinement, and built-in public model alias presets. | Implementation details may vary cleanly within chassis invariants. |
| **Explicit Deferred Items** | 1. Multi-tenant accounts / per-device scoped tokens / OAuth.<br>2. Linux Hub live CI regression and turnkey Docker / systemd release packages.<br>3. Non-Windows (macOS / Linux) desktop HUD clients.<br>4. Additional UI languages beyond English and Simplified Chinese. | Explicitly deferred by user decision (2027-01-01); preserve clean extension seams without prematurely building them. |

### Cross-Entry Shared Contracts (`EG-09` & `EG-10`)
1. **Endpoint Security Policy (`T3Monitor.Core`)**:
   - **Hub `listen`**: Accepts explicit `IP:Port` (`1..65535`); rejects wildcard binds (`0.0.0.0`, `[::]`, `*`, `+`) unless `allowWildcardListen: true` is explicitly set in `hub.config.json` (test mode retains `127.0.0.1:0`).
   - **Client `HubUrl`**: Accepts `https://<host>[:port]` (arbitrary valid host, no userinfo/query/fragment/path beyond `/`) and `http://<ip-or-localhost>[:port]` strictly for loopback (`127.0.0.0/8`, `::1`, `localhost`), RFC 1918 private ranges (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), RFC 6598 CGNAT (`100.64.0.0/10`), and IPv6 ULA (`fc00::/7`). Plaintext `http://` to public IPs/domains is rejected unless `AllowInsecureHttp = true` is explicitly configured. Redirects and HTTP proxies remain disabled on token-bearing requests.
   - `SettingsWindow`, `SyncClient`, and `HubOptions` must all delegate to this single authority.
2. **Closed Structured Intent & Role Rules (`EG-10`)**:
   - Built-in trailing tags simultaneously recognize Chinese (`[待选方案]`/`【待选方案】`, `[待确认]`/`【待确认】`, `[待你处理]`/`【待你处理】`) and English (`[NEEDS-CHOICE]`, `[NEEDS-CONFIRM]`, `[NEEDS-ACTION]`) plus optional user-configured **closed literal** tags (`IntentTags`). No user regex or free-text heuristics.
   - When `WorkCharterModeEnabled = false`, thread roles derive solely from authoritative T3 DB structure (subagent / scheduled) and explicit user `thread_id` overrides; no title role parsing, no auto-hiding `R`, and no forced `Direct/Team/Team+A` chips.
   - Wire protocol remains Sync v2 compatible across mixed-language clients and upgraded/existing v2 Hubs.
3. **Configuration Compatibility (`v3 -> v4`)**:
   - `T3Monitor`, `LocalCollector`, and portable template generation share the same `v4` schema rules. `LocalDisplayName` defaults to `Environment.MachineName` (truncated safely) when omitted.
