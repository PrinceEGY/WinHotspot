# WinHotspot CLI contract v1

Run `WinHotspot.Cli.exe describe` to get commands, flags, session fields, limits and exits without calling Windows networking. Use `capabilities --json` for a live read-only probe. For steering a real AP, see [manual checks](validation.md).

## Responses

Use UTF-8. Each ordinary command with `--json` emits one line. `describe` and `session` always use JSON. Examples of complete envelopes follow.

```json
{"v":1,"ok":true,"data":{"state":"closed"}}
{"v":1,"ok":false,"error":{"code":"stale_session","message":"Connection is no longer active.","exit":4}}
```

Branch on `ok` and `error.code`. Ignore unknown response fields. Ordinary exit codes match `error.exit`.

| Exit | Meaning | Codes |
|---|---|---|
| 0 | Success or orderly session EOF | |
| 2 | Usage or input | invalid_argument, invalid_json, invalid_version |
| 3 | Feature or access unavailable | unsupported, access_denied |
| 4 | State conflict | busy, closed, no_unique_client, stale_session, unknown_device, scheduled |
| 5 | Backend failure | publisher_failed, operation_failed, timeout |
| 130 | Interrupted | cancelled |

## Discovery

The four top-level commands are `help`, `describe`, `capabilities` and `session`. Use `describe` for the offline contract. The session operations `start`, `status` and `stop` require the same long-running owner process.

`capabilities --json` reads `windowsVersion`, `managedPublisherApi`, `tetheringActive` and `directInterfaceActive`. The last two flags are nullable. True indicates observed tethering (including a transition) or an active Wi-Fi Direct interface with IPv4. Null means unknown. Startup rejects observed conflicts and can proceed when a check is inconclusive. Only a live start can confirm that the adapter and driver accept the publisher.

**Upgrading from preview.3 or earlier.** The Windows Mobile Hotspot control commands and C# types have been removed. Replace `MobileHotspot.Discover()` with `ManagedHotspot.Discover()` for publisher checks. Profile and adapter lists are no longer returned. The managed session wire format stays at v1.

## Managed subprocess

Launch **one** child with `session`, redirect stdin and stdout privately, send one JSON object per line, flush and read one reply before sending the next. Send `start` first. Keep stdin open for the lifetime of the AP. No network control socket, prompt or startup banner. Do not log requests. Handle a terminal publisher failure or EOF even between commands. A request error returns an error envelope and the session usually remains usable. The process exit code describes the owner lifecycle. After a timeout discard the pipe and close the child before starting another. Allow at least 30 seconds for startup plus cleanup.

Every request requires numeric `v` equal to 1 and a case-sensitive `op`. Unknown or duplicate fields fail. Use null or omit limit at startup for automatic capacity. Positive integer limits count admitted handles. Lowering the limit preserves existing clients and closes new arrivals until room is available.

| op | Additional fields | Result |
|---|---|---|
| start | ssid, passphrase, optional limit | Start autonomous legacy AP |
| status | | Snapshot |
| lookup | address | Only a unique active match returns sessionId |
| disconnect | sessionId | Close once, clear schedule, allow rejoining |
| block | sessionId, seconds | Close the current handle and attempt to close each retry during the cooldown |
| schedule | sessionId, graceSeconds, optional blockSeconds | Release after grace, then optionally block |
| cancel, unblock | deviceId | Clear a pending release or block |
| policy | limit | Positive integer or null |
| stop | | Dispose, reply with closed state and exit |

Durations are integer seconds from 1 to 86400. For schedule, omitted or zero blockSeconds means disconnect only. Grace follows the same Windows device identity across early departure and rejoin. Mutations require the current connection's opaque sessionId, except cancellation by publisher-local deviceId. No durable identifiers. Capture sessionId when associating work with a connection. Never resolve an old IP again to perform a delayed action.

Except for lookup and stop, data is a snapshot with state, limit, clientCount, hostAddress, connectionErrors, closeErrors and devices. Each device has deviceId, sessionId, address, graceSeconds, blockSeconds and retryCloses. Offline devices with pending timers have null sessionId and address. IPv4 endpoints may be unknown. Retry counts record close attempts. Even when closeErrors is zero, Windows may have briefly admitted the phone. Check actual connectivity separately. A block cannot enforce access control.

Before a client connects, hostAddress is a best-effort hint based on a unique active Wi-Fi Direct interface IPv4 address. It may initially be null. Poll status until available and validate before binding a service. A connected client's local endpoint takes precedence. Startup rejects a pre-existing active Wi-Fi Direct IPv4 interface as busy.

### Simulation

Pipe these lines to `session --simulate`. Only that mode accepts join (device string and address), leave (device) and advance (seconds). Its clock advances only on command. Credentials here are a fixture.

```jsonl
{"v":1,"op":"start","ssid":"Demo","passphrase":"fixture-only","limit":1}
{"v":1,"op":"join","device":"a","address":"192.0.2.2"}
{"v":1,"op":"lookup","address":"192.0.2.2"}
{"v":1,"op":"leave","device":"a"}
{"v":1,"op":"advance","seconds":5}
{"v":1,"op":"stop"}
```

### Migrating from the prototype bridge

Replace the old managed flag with `session`. Add v=1 to each command and unwrap data or error. Rename password to passphrase. Read hostAddress from status when available. Replace the numeric device number and external run identifier with deviceId scoped to this subprocess. Replace the old per-connection key with sessionId from lookup or status. Replace the old check-in operation with schedule on that captured sessionId and rename grace/block to graceSeconds/blockSeconds. Use policy with null for automatic. Keep application-specific decisions and network services in the calling program. Close stdin on launcher exit.
