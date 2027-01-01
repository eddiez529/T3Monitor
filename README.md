# T3 Monitor

[简体中文](README.zh-CN.md) · [Sync protocol](docs/SYNC-PROTOCOL.md) · [Project](https://github.com/eddiez529/T3Monitor)

**A Windows screen-edge status HUD for multi-project parallel AI development (built for T3 Code).**

When you are busy with other work and not staring at your IDE, T3 Monitor lets you glance at the edge of your screen and immediately know what every active project is doing—stay focused when agents are running smoothly, and never miss the moments that actually need you.

## Why T3 Monitor?

T3 Monitor is designed for users running **multiple projects in parallel with mature, mostly autonomous agent workflows**. If you work on a single project at a time, T3 Code's native UI is usually enough.

In mature multi-project workflows, agents keep making progress on their own most of the time, so you do not need to babysit running threads. Meanwhile, T3 Code's native sidebar constantly reorders as newly completed threads jump to the top—burying the threads that are actually blocked on an approval or waiting for your decision.

T3 Monitor automatically classifies every active thread into three clear human-attention states:

- **🔴 Blocked**: Stuck on a command, file, or MCP approval, or hit a failure / rate limit—**handle immediately**.
- **🟡 Needs Action**: An agent presented options to choose from, requested confirmation, or needs your input—**needs your attention**.
- **🔵 Running**: Agents, subagents, or background tasks are progressing autonomously—**safe to ignore while you work on other things**.

## Fully Automatic State Tracking — Zero Manual Bookkeeping

Both **Blocked** and **Needs Action** are detected automatically and **clear automatically** as soon as you approve or reply in T3 Code. Merely clicking to read a thread without replying does not clear a **Needs Action** reminder, so unfinished decisions never get buried.

In day-to-day use, you rarely need to click any status button manually. The **📌 Pin** and **✓ Done** buttons exist strictly as optional overrides for edge cases:

- **📌 Pin**: Keep a thread pinned near the top even after you have already handled it, when you want to keep watching it.
- **✓ Done**: Temporarily tuck away an item that needs attention when you cannot deal with it right now (it re-evaluates automatically as soon as a new message arrives).

## 3-Tier Edge Interaction & Multi-Machine Control

- **Collapsed by default (Slim)**: Stays tucked against a screen edge as a slim bar showing live **Blocked / Needs Action / Running** counts without stealing focus or workspace.
- **Hover Peek**: Move your cursor over the bar to auto-expand a prioritized view of active projects and top-level waiting/running threads—one glance tells you whether you need to step in.
- **Expanded Detail**: Click open when you need to intervene to inspect per-thread, subagent, and background timers, or click to focus T3 and copy the title for instant search.
- **One panel across all dev machines**: Includes a lightweight self-hosted **Sync Hub** (over LAN, WireGuard / Tailscale, or an HTTPS reverse proxy). Each machine's local `statev2.sqlite` only stores its own environment; participating dev machines read locally and publish sanitized summaries to the Hub. Paired with T3 Code's native T3 Connect and direct environment links, **a single HUD lets you monitor all of your dev machines from whichever computer you are sitting at**.

> T3 Monitor reads T3 Code's `statev2.sqlite` strictly through short **read-only** transactions and never writes to or modifies T3's database.

## Quick Start

### 1. Start locally

- **Portable build (no .NET install required)**: On Windows 10/11 x64, unpack the entire portable ZIP into a private writable folder and run **T3Monitor.exe**.
- **From source (requires .NET 10 SDK)**: Run `.\Launch-T3Monitor.ps1` or double-click **Start-T3Monitor.cmd** from the repository root (supports both Windows PowerShell 5.1 and PowerShell 7; default deployment is `%LOCALAPPDATA%\T3-Monitor\app`).

Open **Settings → Display** to choose language (English / Simplified Chinese), monitor, dock edge, font scale (`50%–180%` single-slider scaling), and T3 data directory containing `statev2.sqlite` (default `%USERPROFILE%\.t3\userdata`). Quit from the system tray menu. Native approvals, questions, and automatic clearing work out of the box.

### 2. Optional: Add 5 lines to enable precise automatic "Needs Action" detection

Add these five lines to your agent instructions so T3 Monitor accurately separates options, approvals, and action requests from ordinary progress updates:

~~~text
Only when ending a turn that needs my response, put one tag alone on the last line.
Use [NEEDS-CHOICE] when I must choose between options.
Use [NEEDS-CONFIRM] when I must approve or confirm something.
Use [NEEDS-ACTION] when I must provide details or take action.
Otherwise omit the tag. Never put it inside a code block.
~~~

English and Chinese tags work simultaneously (`[待选方案]` / `[待确认]` / `[待你处理]`). Replying in T3 Code automatically clears the reminder without clicking anything. **Roles and rules → Advanced rules** also accepts custom closed literal tags and model display aliases:

~~~json
{"PendingChoice":["[PICK]"],"PendingConfirm":[],"PendingAction":["[FOLLOW-UP]"]}
~~~
~~~json
{"example-model":"Demo"}
~~~

### 3. Optional: Pair with Multi-Harness Kit for Work Charter mode

T3 Monitor works great standalone. If you also use [Multi-Harness Kit](https://github.com/eddiez529/eddiez-multi-harness-kit), enable **Work Charter mode** in Settings:

- Recognizes structured titles (such as `Atlas O 0228` and `Atlas R-2 0228`) to show `A / O / D / R` role badges and collaboration mode chips;
- Automatically hides idle reviewer threads and surfaces them only when a reviewer is actively progressing solo, cutting multi-project noise even further.

Fresh installations follow the system language with sync and Work Charter disabled (generic mode). Existing `v1–v3` configurations migrate losslessly to `v4` with Simplified Chinese and Work Charter preserved, keeping a `.pre-v4.bak` backup on first save. Close the HUD before editing config files manually.

## Multi-Machine Sync Setup

**Recommended placement**: Host **Sync Hub** on your **primary always-on dev machine** (the computer where you do the most development, run as a background scheduled task so it keeps collecting locally and aggregating other devices even when the desktop HUD is closed). If you already have a 24/7 NAS or server, you can also run Sync Hub there as an aggregator-only node (with local collection disabled, and configure every dev machine using the second row below).

In **Settings → Sync** on each computer, choose the checkboxes matching its role and click **Save**:

| Machine role | Enable sync | Read local T3 | Publish local summary | Notes |
| --- | :---: | :---: | :---: | --- |
| **Primary dev machine hosting Sync Hub with local collection** | ✅ | ✅ | ❌ | The Hub already collects local SQLite directly; enabling desktop publishing triggers HTTP 403 by design to prevent write conflicts |
| **Other dev machines running local T3 Code** | ✅ | ✅ | ✅ | Reads local T3 data, publishes sanitized summaries to the Hub, and pulls all other machines |
| **Viewer-only machine (no local T3 Code)** | ✅ | ❌ | ❌ | Pulls aggregated status from the Hub without reading or publishing locally |

See [Sync protocol, deployment guide, and trust boundary](docs/SYNC-PROTOCOL.md) for full setup details. Use only across trusted personal devices. Shared summaries include sanitized project and thread titles—never put passwords or secrets in titles, and never distribute a used deployment directory.

## Build and Verify

Run from the repository root (choose a fresh directory outside the checkout for portable builds):

~~~powershell
dotnet build T3Monitor.sln -c Release
dotnet run --project src/T3Monitor.Tests -c Release --no-build
dotnet run --project src/T3Monitor.SyncTests -c Release --no-build
.\scripts\Test-PublicHygiene.ps1
.\Publish-PortableClient.ps1 -OutputDirectory "$env:TEMP\T3-Portable"
~~~

The default suites run in an isolated blank WPF host against synthetic data without touching your live database. Pass `--live-db` only when explicitly requesting a read-only smoke check against your local T3 database. Licensed under [MIT](LICENSE).
