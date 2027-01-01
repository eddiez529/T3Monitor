# T3 Monitor · Sync v2

[简体中文](SYNC-PROTOCOL.zh-CN.md) · [Quick start](../README.md)

## Deploy a private hub

One user controls all devices. A shared Bearer token grants read access to all summaries, write access to all non-reserved environments and permission to change dispositions on **any online environment**, including the hub. Use a private network or an HTTPS reverse proxy. Plain HTTP exposes the token and summaries to network observers. No per-device isolation or OAuth is provided.

1. On Windows install the .NET 10 SDK and run **Launch-T3MonitorHub.ps1 -PublishOnly**. The default destination is **%LOCALAPPDATA%\T3-Monitor\hub**. Both launch scripts support **-OutputDirectory**, **-PublishOnly** and **-Rebuild**. Use dedicated external directories. Stop the corresponding program before updating. Back up binaries, configuration, secrets and cache together. Keep the old folder for rollback.
2. Create **sync.token** privately alongside the executable. Use a password manager to generate 32 random bytes encoded as 64 hexadecimal characters. Restrict folder access and transfer the value over a separate secure channel. Never pass it on the command line. Write **hub.config.json** as UTF-8. This example listens on loopback for a local client or reverse proxy.

~~~json
{
  "listen": ["127.0.0.1:8765"],
  "allowWildcardListen": false,
  "staleAfterSeconds": 30
}
~~~

3. Run **Launch-T3MonitorHub.ps1** with the same output directory. Verify authenticated health and the displayed environments. A process starting alone does not establish service health. Replace the listener with an explicit LAN or VPN IP for direct access. A token change requires a hub restart and client reconnection.
4. Open **Settings → Sync**, enter the URL and token and enable sync. Clients can read and publish locally or just view other devices. Keep publishing off on the collecting hub. Token storage is a separate **sync.token** beside the client.

Without **localEnvironmentId**, the hub only aggregates. To collect locally, set it to the value of the T3 **environment-id** file. The optional **localDisplayName** defaults to the machine name, safely shortened to 24 UTF-16 units. **localClientConfigPath** defaults to **../app/t3-monitor.config.json** relative to the hub. **localUserDataDir** overrides that file's **CustomT3UserDataDir**, then the running user's default is used. The collector reloads the last saved settings on each sample and keeps the last valid ones on read errors. It never saves desktop settings.

Core and Hub target .NET 10. For Linux, use **dotnet publish src/T3Monitor.Hub -c Release -r linux-x64 --self-contained false -o /path/to/new/folder**, install the matching ASP.NET Core runtime, provision the two files there and run **dotnet T3Monitor.Hub.dll** from that directory. Linux deployment has not been verified on a Linux host.

## Endpoints

Listeners accept explicit IPv4:port and [IPv6]:port with ports 1–65535. Wildcards require **allowWildcardListen=true**. Client origins allow HTTPS and only the root path. HTTP defaults to localhost, loopback, RFC 1918, CGNAT and IPv6 ULA literals. IPv4-mapped addresses follow IPv4 rules. Other HTTP destinations require **AllowInsecureHttp=true**. Userinfo, query strings, fragments, redirects and forwarding proxies are disabled. The hub itself speaks HTTP.

~~~text
GET /api/v2/health
GET /api/v2/environments/snapshots
PUT /api/v2/environments/{environmentId}/snapshot
PUT /api/v2/environments/{environmentId}/dispositions
~~~

All requests require exactly one **Authorization: Bearer** header. Missing or invalid credentials get an empty 401. Authenticated v1 requests get 426. JSON is camelCase with named enums and UTC times. See [wire records](../src/T3Monitor.Core/SyncContracts.cs). Unknown and duplicate properties are rejected. Health returns server time, protocol version, stale threshold and **ok** or **degraded**. A list includes receipt times, revisions, snapshots and visible dispositions.

Snapshot creation uses **If-None-Match** with a single asterisk. Updates use **If-Match** with the quoted decimal snapshot revision. A successful PUT returns HTTP 200 after durable replacement. On 409 fetch a fresh page and recapture locally. Never replay stale actions. Invalid payloads return 400, reserved environment writes 403, oversized requests 413 and persistence or capacity failures 503. Limits are 524288 bytes per PUT, 32 environments, 4096 retained and visible disposition records per environment and 33 times the PUT limit per page.

A disposition carries **protocolVersion=2**, **threadId**, **messageFingerprint** and **action** (done, pin, unpin). Its independent quoted revision starts at zero. Done clears a pin. Repinning and unpinning preserves done. Neither suppresses a real block or wake. A changed fingerprint expires the old disposition. Hidden threads retain private state without exposing it via GET. Offline, hidden or changed items reject stale actions with 409. An uncertain receipt requires reconciliation.

## Privacy and compatibility

Only the source computes intent from a completed, non-streaming assistant reply for the current run. The final nonblank line must be a complete tag outside top-level backtick or tilde fences. One tight pair of double asterisks is allowed. Quotes, lists, multiple tags on one line and ordinary requests do not trigger. English tags and both Chinese bracket forms map to PendingChoice, PendingConfirm and PendingAction. Custom tags are literal bracketed letters, digits, dashes or underscores. Reviewer reminders remain excluded.

The source projects visible IDs or stable aliases, sanitized titles, roles, model labels, states, relative times, subagent summaries, counts and dispositions. The fingerprint is the first 16 bytes of SHA-256 over length-prefixed environment, thread and message IDs, encoded in hex. Message bodies, raw message IDs, paths, tool details and credentials are excluded. Avoid secrets in titles and aliases. Sensitive titles become **[redacted]**. Clients also accept the earlier **已隐藏** marker.

Generic sources send **Direct** for wire compatibility. Older clients and Charter-enabled receivers may display it. Review-only progress still means all running threads are confirmed reviewers. Generic clients hide collaboration chips and preserve the source visibility. Languages never alter enum values.

The client polls every 5 seconds and resamples every 10 seconds plus WAL changes. The hub also collects every 10 seconds and on WAL changes. Offline starts strictly after the configured threshold (default 30 seconds), based on server receipt age plus monotonic elapsed time. Missing samples remain unknown. Valid empty samples count as zero. Offline timers freeze and previous reminders leave live counts. Dispositions do not renew freshness. Cache recovery validates primary then backup and quarantines corrupt files. Legacy v1 cache import cannot invent a current fingerprint. Rollback restores matching saved files together and cannot replay subsequent changes automatically.
